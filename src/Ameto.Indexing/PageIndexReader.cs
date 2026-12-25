using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Text;
using Ameto.Core;

namespace Ameto.Indexing;

/// <summary>
/// What a page index was built with that a question to it depends on: the table its text was
/// folded with, the shape of its grams, which filters it has at all, and how many map levels
/// below the top its properties were flattened (<c>Indexing.MaxPropertyFlattenDepth</c> as it was
/// when the section was written — a deeper value was not walked, and nothing of it is here; -1
/// when no property was walked at all, and nothing of any property is here).
/// </summary>
public readonly record struct PageIndexShape(
    ulong FoldFingerprint, int GramLength, int GramWindow, bool HasTrigrams, bool HasGrams, int Depth);

/// <summary>
/// What one filter asks of every page, worked out once for all the sections of one
/// <see cref="PageIndexShape"/>: a tree of demands, and a page that cannot meet it is not opened.
///
/// <para>Three kinds of demand are its leaves:</para>
/// <list type="bullet">
/// <item>for an equality the filter requires (<c>P = v</c>, <c>P in [v, w]</c>, a level set, a
/// template), ONE of its terms — each value under each spelling the scan would accept
/// (<see cref="IndexValueForms"/>), in each bucket the property may be filed in;</item>
/// <item>for a text the filter requires, EVERY trigram of it;</item>
/// <item>and every kept gram of it.</item>
/// </list>
///
/// <para>Demands are put together the two ways a filter puts its predicates together: ALL of
/// them for an <c>and</c>, ANY one of them for an <c>or</c> (<see cref="Maker"/>). What nothing
/// can be asked about is no demand at all, and the two take that differently. An <c>and</c> goes
/// on without it: its other parts still hold of every row that matches. An <c>or</c> cannot: a
/// row may match through that part alone, so the whole <c>or</c> asks nothing.</para>
///
/// <para>A demand is made only where its answer can be believed. A spelling this host compares
/// otherwise than the section's table folds it is not asked about, nor anything at all on a host
/// whose comparer equates a non-ASCII character with an ASCII one — the rule
/// <c>SegmentBloomFilter.MightContain</c> keeps too. And an equality is put
/// to a section only when the section knows one of the buckets it names
/// (<see cref="PageIndexSection.Knows"/>). Where it knows none, the property itself is asked for
/// (<see cref="PageIndexSection.Has"/>): a section none of whose rows has the property holds no
/// row for the equality, and one that has it says nothing — every page of it may hold such a
/// row, which under an <c>or</c> is every page for the <c>or</c>. A question that asks nothing
/// leaves every page to be read.</para>
/// </summary>
public sealed class PageIndexQuestion
{
    /// <summary>
    /// What a group's own lists say of an equality before any page is asked
    /// (<see cref="PageIndexSection.Narrow"/>): the page's filter is to say; or every page may
    /// hold a row for it, as far as the group can tell; or no page of the group does.
    /// </summary>
    internal const byte PageSays = 0, EveryPage = 1, NoPage = 2;

    private readonly Demand?           _root;
    private readonly Demand.Equality[] _equalities;   // the tree's, each at its Place
    private readonly int               _trigrams, _grams;

    private PageIndexQuestion(PageIndexShape shape, Demand? root, Demand.Equality[] equalities, int trigrams, int grams)
    {
        Shape       = shape;
        _root       = root;
        _equalities = equalities;
        _trigrams   = trigrams;
        _grams      = grams;
    }

    /// <summary>The equalities asked about: a group answers for each before its pages are asked.</summary>
    internal int Equalities => _equalities.Length;

    /// <summary>The buckets equality <paramref name="equality"/> may be filed in.</summary>
    internal ReadOnlySpan<ulong> BucketsOf(int equality) => _equalities[equality].Buckets;

    /// <summary>
    /// The properties equality <paramref name="equality"/>'s value is read through
    /// (<c>PageIndexFormat.Name</c>): a row that meets it has one of them. Empty where that cannot
    /// be said, and then a section that knows none of the equality's buckets says nothing.
    /// </summary>
    internal ReadOnlySpan<ulong> NamesOf(int equality) => _equalities[equality].Names;

    public PageIndexShape Shape { get; }

    /// <summary>True when the index can rule no page out for this filter.</summary>
    public bool AsksNothing => _root is null;

    /// <summary>Equalities asked about, and the trigrams and kept grams of its texts: what a test or a probe reports.</summary>
    public (int Equalities, int Trigrams, int Grams) Size => (_equalities.Length, _trigrams, _grams);

    /// <summary>
    /// What a group's answers for the equalities (<see cref="PageSays"/>, <see cref="EveryPage"/>,
    /// <see cref="NoPage"/>, one for each) make of the whole question, before any page is asked.
    /// </summary>
    internal byte InGroup(ReadOnlySpan<byte> answers) => _root is null ? EveryPage : _root.InGroup(answers);

    /// <summary>Whether a page with these filters may hold a row for the filter, in a group that answered <paramref name="answers"/>.</summary>
    internal bool MayHold(ReadOnlySpan<byte> answers, in PageFilters page) => _root is null || _root.MayHold(answers, in page);

    /// <summary>The most trigrams one text is asked through.</summary>
    private const int MaxTrigramsPerText = 256;

    /// <summary>
    /// The question of a filter that requires all it is given — every equality, the template, a
    /// level of the set, every text: a <see cref="Maker"/>'s <see cref="Maker.All"/> of them.
    /// </summary>
    /// <param name="shape">The sections the question is for.</param>
    /// <param name="equalities">The filter's required equalities, by index bucket.</param>
    /// <param name="hasTemplate">Whether the filter requires the message template to equal <paramref name="template"/>.</param>
    /// <param name="template">The template asked for.</param>
    /// <param name="levels">The level set of the query, one array per level with the level's hint first; null for none.</param>
    /// <param name="texts">The texts the filter requires.</param>
    /// <param name="reachedThrough">
    /// For each of <paramref name="equalities"/>, the keys of an event's own map its value can be
    /// read through — EVERY one of them: a group none of whose rows has any is taken to hold no
    /// row for the equality. Null where that cannot be said (a field of the header is read off
    /// no map), and for the whole list when it can be said of none.
    /// </param>
    public static PageIndexQuestion Build(
        PageIndexShape shape,
        IReadOnlyList<(string property, object? value)> equalities,
        bool hasTemplate, object? template,
        (string, object?)[][]? levels,
        IReadOnlyList<(string property, string text)> texts,
        IReadOnlyList<string[]?>? reachedThrough = null)
    {
        var maker = new Maker(shape);
        var parts = new Demand?[equalities.Count + 3];
        int n     = 0;

        for (int i = 0; i < equalities.Count; i++)
            parts[n++] = maker.Equal(equalities[i].property, [equalities[i].value], reachedThrough?[i]);

        if (hasTemplate) parts[n++] = maker.Template([template]);

        // A level set is one demand: a page must hold one of its levels.
        if (levels is { Length: > 0 })
        {
            var oneOf = new (string property, object? value)[levels.Length];
            for (int i = 0; i < levels.Length; i++) oneOf[i] = levels[i][0];
            parts[n++] = maker.Equal(oneOf);
        }

        var runs = new string[texts.Count];
        for (int i = 0; i < runs.Length; i++) runs[i] = texts[i].text;
        parts[n++] = maker.Text(runs);

        return maker.Ask(maker.All(parts.AsSpan(0, n)));
    }

    /// <summary>The names of the keys given, hashed as the builder hashes a key of an event's own map.</summary>
    private static ulong[] NamesOf(string[]? keys)
    {
        if (keys is null || keys.Length == 0) return [];

        var names = new ulong[keys.Length];
        for (int i = 0; i < keys.Length; i++) names[i] = BucketOf(keys[i]);   // PageIndexFormat.Name is the key's bucket
        return names;
    }

    /// <summary>
    /// Adds the terms of one value in every bucket <paramref name="property"/> may be filed in: its
    /// own, and its dotted spelling when the path has one — the name of ONE key of an event's own
    /// map that the scan reads the path through as well.
    /// </summary>
    private static bool AddTerms(List<ulong> terms, List<ulong> buckets, PageIndexShape shape, string property, ReadOnlySpan<string?> forms)
    {
        if (!AddTerms(terms, buckets, shape, BucketOf(property), forms)) return false;

        Span<char> spelling = stackalloc char[MaxFlatKeyChars];
        if (TryFlatSpelling(property, spelling))
            AddTerms(terms, buckets, shape, BucketOf(spelling[..property.Length]), forms);
        return true;
    }

    /// <summary>Longest path given a flat alternate — matches
    /// <c>FilterEvaluator.MaxFlatKeyChars</c>, which decides the same thing on the scan side.</summary>
    private const int MaxFlatKeyChars = 512;

    /// <summary>U+0002, the subscript marker <c>PropertyPath</c> writes for <c>Foo[0]</c>. A
    /// path carrying one is not a flat key name, so it gets no dotted alternate.</summary>
    private const char PathIndexMarker = (char)2;

    /// <summary>
    /// Writes the dotted spelling of an encoded path into the first <c>property.Length</c> chars
    /// of <paramref name="flat"/> (at least <see cref="MaxFlatKeyChars"/> long) and returns true,
    /// or returns false when the path has no such spelling.
    /// </summary>
    private static bool TryFlatSpelling(string property, Span<char> flat)
    {
        if (property.Length > MaxFlatKeyChars ||
            property.IndexOf(ClefFields.PropertyPathSeparator) < 0 ||
            property.IndexOf(PathIndexMarker) >= 0)
            return false;

        for (int i = 0; i < property.Length; i++)
            flat[i] = property[i] == ClefFields.PropertyPathSeparator ? '.' : property[i];
        return true;
    }

    /// <summary>False when a spelling cannot be believed, and then nothing is to be asked of the value at all.</summary>
    private static bool AddTerms(List<ulong> terms, List<ulong> buckets, PageIndexShape shape, ulong bucket, ReadOnlySpan<string?> forms)
    {
        bool sameTable = shape.FoldFingerprint == CaseFold.Fingerprint;
        for (int i = 0; i < forms.Length; i++)
        {
            string form = forms[i]!;
            if (sameTable ? CaseFold.HostDisagreesWithAny(form) : !Ascii.IsValid(form)) return false;
        }
        for (int i = 0; i < forms.Length; i++)
            terms.Add(PageIndexFormat.Term(bucket, ValueOf(forms[i]!)));
        buckets.Add(bucket);
        return true;
    }

    private static ulong BucketOf(ReadOnlySpan<char> property)
    {
        int max = Encoding.UTF8.GetMaxByteCount(property.Length);
        byte[]? rented = max > 512 ? ArrayPool<byte>.Shared.Rent(max) : null;
        Span<byte> utf8 = rented is null ? stackalloc byte[512] : rented;
        ulong bucket = PageIndexFormat.Bucket(utf8[..Encoding.UTF8.GetBytes(property, utf8)]);
        if (rented is not null) ArrayPool<byte>.Shared.Return(rented);
        return bucket;
    }

    /// <summary>The value hash of a spelling, folded as the builder folds what it files.</summary>
    internal static ulong ValueOf(ReadOnlySpan<char> form)
    {
        char[]? rentedUnits = form.Length > 256 ? ArrayPool<char>.Shared.Rent(form.Length) : null;
        Span<char> units = rentedUnits is null ? stackalloc char[256] : rentedUnits;
        int n = CaseFold.FoldUtf16(form, units);

        byte[]? rentedBytes = n * 3 > 768 ? ArrayPool<byte>.Shared.Rent(n * 3) : null;
        Span<byte> utf8 = rentedBytes is null ? stackalloc byte[768] : rentedBytes;
        ulong value = PageIndexFormat.Value(utf8[..Encoding.UTF8.GetBytes(units[..n], utf8)]);

        if (rentedBytes is not null) ArrayPool<byte>.Shared.Return(rentedBytes);
        if (rentedUnits is not null) ArrayPool<char>.Shared.Return(rentedUnits);
        return value;
    }

    private static void AddText(HashSet<ulong> trigrams, HashSet<ulong> grams, PageIndexShape shape, string text)
    {
        if (text.Length < 3) return;

        char[] units   = ArrayPool<char>.Shared.Rent(text.Length);
        bool[] trusted = ArrayPool<bool>.Shared.Rent(text.Length);
        try
        {
            int n = PageIndexFormat.FoldAsked(text, shape.FoldFingerprint, units, trusted);
            if (n < 3) return;

            if (shape.HasTrigrams)
            {
                int asked = 0;
                for (int i = 0; i + 3 <= n && asked < MaxTrigramsPerText; i++)
                {
                    if (!(trusted[i] && trusted[i + 1] && trusted[i + 2])) continue;
                    trigrams.Add(PageIndexFormat.Trigram(units[i], units[i + 1], units[i + 2]));
                    asked++;
                }
            }

            // A kept gram is the least of a window, so it can be asked for only where the whole
            // window is believed: one doubted character anywhere and the text has no kept grams
            // this host may rely on.
            if (!shape.HasGrams || trusted.AsSpan(0, n).Contains(false)) return;
            int count = n - shape.GramLength + 1;
            if (count < shape.GramWindow) return;

            ulong[] kept = ArrayPool<ulong>.Shared.Rent(count);
            int k = PageIndexFormat.KeptGrams(units.AsSpan(0, n), shape.GramLength, shape.GramWindow, kept);
            for (int i = 0; i < k; i++) grams.Add(kept[i]);
            ArrayPool<ulong>.Shared.Return(kept);
        }
        finally
        {
            ArrayPool<char>.Shared.Return(units);
            ArrayPool<bool>.Shared.Return(trusted);
        }
    }

    /// <summary>
    /// One node of a question's tree: a demand a page meets or does not. Made by a
    /// <see cref="Maker"/>, and part of that maker's question alone.
    /// </summary>
    public abstract class Demand
    {
        private protected Demand(Maker owner) => Owner = owner;

        /// <summary>The maker it is of: a demand keeps its place in ONE question's answers.</summary>
        internal Maker Owner { get; }

        /// <summary>Whether a page with these filters may hold a row that meets the demand, in a group that answered <paramref name="answers"/>.</summary>
        internal abstract bool MayHold(ReadOnlySpan<byte> answers, in PageFilters page);

        /// <summary>What the group's answers make of the demand for all of its pages at once.</summary>
        internal abstract byte InGroup(ReadOnlySpan<byte> answers);

        /// <summary>One of <see cref="Terms"/> in the page's filter of terms — where the group knows a bucket of it.</summary>
        internal sealed class Equality(Maker owner, ulong[] terms, ulong[] buckets, ulong[] names) : Demand(owner)
        {
            public readonly ulong[] Terms = terms, Buckets = buckets, Names = names;

            /// <summary>Its place among the question's equalities, and in a group's answers; -1 until the question is asked.</summary>
            public int Place = -1;

            internal override bool MayHold(ReadOnlySpan<byte> answers, in PageFilters page)
            {
                byte answer = answers[Place];
                if (answer != PageSays) return answer == EveryPage;

                ulong[] any = Terms;
                for (int j = 0; j < any.Length; j++)
                    if (PageIndexFormat.MayHold(page.Terms, any[j], page.TermProbes)) return true;
                return false;
            }

            internal override byte InGroup(ReadOnlySpan<byte> answers) => answers[Place];
        }

        /// <summary>Every kept gram and every trigram of the texts asked for. Text is under no bucket, and is asked of every page.</summary>
        internal sealed class Text(Maker owner, ulong[] trigrams, ulong[] grams) : Demand(owner)
        {
            public readonly ulong[] Trigrams = trigrams, Grams = grams;

            internal override bool MayHold(ReadOnlySpan<byte> answers, in PageFilters page)
            {
                for (int i = 0; i < Grams.Length; i++)
                    if (!PageIndexFormat.MayHold(page.Grams, Grams[i], page.GramProbes)) return false;
                for (int i = 0; i < Trigrams.Length; i++)
                    if (!PageIndexFormat.MayHold(page.Trigrams, Trigrams[i], page.TrigramProbes)) return false;
                return true;
            }

            internal override byte InGroup(ReadOnlySpan<byte> answers) => PageSays;
        }

        /// <summary>Every part: a filter's <c>and</c>.</summary>
        internal sealed class All(Maker owner, Demand[] parts) : Demand(owner)
        {
            public readonly Demand[] Parts = parts;

            internal override bool MayHold(ReadOnlySpan<byte> answers, in PageFilters page)
            {
                for (int i = 0; i < Parts.Length; i++)
                    if (!Parts[i].MayHold(answers, in page)) return false;
                return true;
            }

            internal override byte InGroup(ReadOnlySpan<byte> answers)
            {
                byte all = EveryPage;
                for (int i = 0; i < Parts.Length; i++)
                {
                    byte part = Parts[i].InGroup(answers);
                    if (part == NoPage) return NoPage;
                    if (part == PageSays) all = PageSays;
                }
                return all;
            }
        }

        /// <summary>One part or another: a filter's <c>or</c>.</summary>
        internal sealed class Any(Maker owner, Demand[] parts) : Demand(owner)
        {
            public readonly Demand[] Parts = parts;

            internal override bool MayHold(ReadOnlySpan<byte> answers, in PageFilters page)
            {
                for (int i = 0; i < Parts.Length; i++)
                    if (Parts[i].MayHold(answers, in page)) return true;
                return false;
            }

            internal override byte InGroup(ReadOnlySpan<byte> answers)
            {
                byte any = NoPage;
                for (int i = 0; i < Parts.Length; i++)
                {
                    byte part = Parts[i].InGroup(answers);
                    if (part == EveryPage) return EveryPage;
                    if (part == PageSays) any = PageSays;
                }
                return any;
            }
        }
    }

    /// <summary>
    /// Makes the demands of one question, leaves first, and then the question
    /// (<see cref="Ask"/>). A method gives NULL where nothing can be asked: a value whose
    /// spelling this host cannot be believed about, a text too short to have a trigram, a
    /// section with no filter for it. <see cref="All"/> leaves a null out; <see cref="Any"/> is
    /// null with one.
    /// </summary>
    public sealed class Maker(PageIndexShape shape)
    {
        // On a host whose comparer equates a non-ASCII character with an ASCII one nothing is asked at all.
        private readonly bool _mute = CaseFold.HostDisagreesOnAscii;
        private bool _asked;

        /// <summary>
        /// The property equals one of <paramref name="values"/>: each under every spelling the
        /// scan would accept, in every bucket the property may be filed in.
        /// </summary>
        /// <param name="property">The property's index bucket (<c>CompiledFilter</c>'s hint key).</param>
        /// <param name="values">The values, none of them null.</param>
        /// <param name="reachedThrough">
        /// The keys of an event's own map the value can be read through — EVERY one of them: a
        /// group none of whose rows has any is taken to hold no row for the equality. Null where
        /// that cannot be said (a field of the header is read off no map).
        /// </param>
        public Demand? Equal(string property, ReadOnlySpan<object?> values, string[]? reachedThrough = null)
        {
            if (_mute || values.IsEmpty) return null;

            var terms   = new List<ulong>(values.Length * 4);
            var buckets = new List<ulong>(2);
            IndexValueForms.Buffer buffer = default;
            Span<string?> forms = buffer;

            for (int i = 0; i < values.Length; i++)
                if (!AddTerms(terms, buckets, shape, property, forms[..IndexValueForms.Serialised(values[i], forms)])) return null;
            return new Demand.Equality(this, terms.ToArray(), Distinct(buckets), NamesOf(reachedThrough));
        }

        /// <summary>
        /// One of several equalities, each a property and a value: a level set, where a page must
        /// hold a row of one level. Null when one of them cannot be asked about — a page would be
        /// asked for the others alone.
        /// </summary>
        public Demand? Equal(ReadOnlySpan<(string property, object? value)> oneOf)
        {
            if (_mute || oneOf.IsEmpty) return null;

            var terms   = new List<ulong>(oneOf.Length * 4);
            var buckets = new List<ulong>(2);
            IndexValueForms.Buffer buffer = default;
            Span<string?> forms = buffer;

            for (int i = 0; i < oneOf.Length; i++)
                if (!AddTerms(terms, buckets, shape, oneOf[i].property, forms[..IndexValueForms.Serialised(oneOf[i].value, forms)])) return null;
            return new Demand.Equality(this, terms.ToArray(), Distinct(buckets), []);
        }

        /// <summary>
        /// The message template is one of <paramref name="values"/>. The template is a value of no
        /// bucket a filter can name: it is asked for by its text (<see cref="IndexValueForms.Plain"/>).
        /// </summary>
        public Demand? Template(ReadOnlySpan<object?> values)
        {
            if (_mute || values.IsEmpty) return null;

            var terms   = new List<ulong>(values.Length * 2);
            var buckets = new List<ulong>(1);
            IndexValueForms.Buffer buffer = default;
            Span<string?> forms = buffer;

            ulong bucket = PageIndexFormat.Bucket(PageIndexFormat.TemplateBucket);
            for (int i = 0; i < values.Length; i++)
                if (!AddTerms(terms, buckets, shape, bucket, forms[..IndexValueForms.Plain(values[i], forms)])) return null;
            return new Demand.Equality(this, terms.ToArray(), Distinct(buckets), []);
        }

        /// <summary>Every one of <paramref name="texts"/> somewhere in the row: all their trigrams and kept grams.</summary>
        public Demand? Text(ReadOnlySpan<string> texts)
        {
            if (_mute) return null;

            var trigrams = new HashSet<ulong>();
            var grams    = new HashSet<ulong>();
            for (int i = 0; i < texts.Length; i++) AddText(trigrams, grams, shape, texts[i]);
            return trigrams.Count == 0 && grams.Count == 0 ? null : new Demand.Text(this, [.. trigrams], [.. grams]);
        }

        /// <summary>
        /// Every one of <paramref name="parts"/> that asks something; null when none does. The
        /// equalities come first and the texts after them, as one demand: a page is turned down
        /// by the first part it fails, and an equality is the fewest probes.
        /// </summary>
        public Demand? All(ReadOnlySpan<Demand?> parts)
        {
            var flat = new List<Demand>(parts.Length);
            for (int i = 0; i < parts.Length; i++)
            {
                if (parts[i] is not { } part) continue;
                if (Mine(part) is Demand.All all) flat.AddRange(all.Parts);
                else flat.Add(part);
            }

            var ordered = new List<Demand>(flat.Count);
            foreach (var part in flat)
                if (part is Demand.Equality) ordered.Add(part);

            Demand.Text? text = null;
            HashSet<ulong>? trigrams = null, grams = null;
            foreach (var part in flat)
            {
                if (part is not Demand.Text more) continue;
                if (text is null) { text = more; continue; }

                trigrams ??= [.. text.Trigrams];
                grams    ??= [.. text.Grams];
                trigrams.UnionWith(more.Trigrams);
                grams.UnionWith(more.Grams);
            }
            if (text is not null) ordered.Add(trigrams is null ? text : new Demand.Text(this, [.. trigrams], [.. grams!]));

            foreach (var part in flat)
                if (part is not (Demand.Equality or Demand.Text)) ordered.Add(part);

            return ordered.Count switch { 0 => null, 1 => ordered[0], _ => new Demand.All(this, ordered.ToArray()) };
        }

        /// <summary>
        /// One of <paramref name="parts"/>, whichever; null when any of them is null — a row may
        /// match through the part nothing can be asked about — and when there are none.
        /// </summary>
        public Demand? Any(ReadOnlySpan<Demand?> parts)
        {
            var flat = new List<Demand>(parts.Length);
            for (int i = 0; i < parts.Length; i++)
            {
                if (parts[i] is not { } part) return null;
                if (Mine(part) is Demand.Any any) flat.AddRange(any.Parts);
                else flat.Add(part);
            }
            return flat.Count switch { 0 => null, 1 => flat[0], _ => new Demand.Any(this, flat.ToArray()) };
        }

        /// <summary>The question whose tree is <paramref name="root"/>; one that asks nothing for null. A maker makes one.</summary>
        public PageIndexQuestion Ask(Demand? root)
        {
            if (_asked) throw new InvalidOperationException("A maker makes one question.");
            _asked = true;

            var equalities = new List<Demand.Equality>(4);
            int trigrams = 0, grams = 0;
            if (root is not null) Place(Mine(root), equalities, ref trigrams, ref grams);
            return new PageIndexQuestion(shape, root, equalities.ToArray(), trigrams, grams);
        }

        private static void Place(Demand demand, List<Demand.Equality> equalities, ref int trigrams, ref int grams)
        {
            switch (demand)
            {
                case Demand.Equality equality:
                    // One demand may stand in two places of the tree: it has one place among the answers.
                    if (equality.Place < 0)
                    {
                        equality.Place = equalities.Count;
                        equalities.Add(equality);
                    }
                    break;

                case Demand.Text text:
                    trigrams += text.Trigrams.Length;
                    grams    += text.Grams.Length;
                    break;

                case Demand.All all:
                    foreach (var part in all.Parts) Place(part, equalities, ref trigrams, ref grams);
                    break;

                case Demand.Any any:
                    foreach (var part in any.Parts) Place(part, equalities, ref trigrams, ref grams);
                    break;
            }
        }

        private Demand Mine(Demand demand) =>
            ReferenceEquals(demand.Owner, this) ? demand : throw new ArgumentException("The demand was made for another question.", nameof(demand));

        /// <summary>The buckets as a set: every value of one property names the same ones.</summary>
        private static ulong[] Distinct(List<ulong> buckets)
        {
            var kept = new List<ulong>(2);
            foreach (ulong bucket in buckets)
                if (!kept.Contains(bucket)) kept.Add(bucket);
            return kept.ToArray();
        }
    }
}

/// <summary>The three filters of one page, and the probes each is asked with: what a <see cref="PageIndexQuestion"/> is put to.</summary>
internal readonly ref struct PageFilters(
    ReadOnlySpan<byte> terms, int termProbes,
    ReadOnlySpan<byte> trigrams, int trigramProbes,
    ReadOnlySpan<byte> grams, int gramProbes)
{
    public readonly ReadOnlySpan<byte> Terms = terms, Trigrams = trigrams, Grams = grams;
    public readonly int TermProbes = termProbes, TrigramProbes = trigramProbes, GramProbes = gramProbes;
}

/// <summary>
/// One group's page index, opened over the section's bytes (<see cref="PageIndexFormat"/>).
/// </summary>
public readonly ref struct PageIndexSection
{
    private readonly ReadOnlySpan<byte> _bytes;
    private readonly int _termProbes, _trigramProbes, _gramProbes;
    private readonly int _bucketsAt, _buckets, _namesAt, _names, _filtersAt;

    private PageIndexSection(ReadOnlySpan<byte> bytes, PageIndexShape shape, int pages,
                             int termProbes, int trigramProbes, int gramProbes,
                             int bucketsAt, int buckets, int namesAt, int names, int filtersAt)
    {
        _bytes         = bytes;
        _bucketsAt     = bucketsAt;
        _buckets       = buckets;
        _namesAt       = namesAt;
        _names         = names;
        _filtersAt     = filtersAt;
        Shape          = shape;
        Pages          = pages;
        _termProbes    = termProbes;
        _trigramProbes = trigramProbes;
        _gramProbes    = gramProbes;
    }

    public PageIndexShape Shape { get; }

    public int Pages { get; }

    /// <summary>The first four bytes of a page index section, as a little-endian number.</summary>
    public const uint Magic = PageIndexFormat.Magic;

    /// <summary>
    /// Opens a section, or says it cannot be used: not a page index, of a version this build does
    /// not read, of another count of pages than its group has blocks, shorter or longer than its
    /// own directory says, or with a checksum that does not match. A section that cannot be used
    /// says nothing about its pages, and all of them are read.
    ///
    /// <para>The checksum is over every byte: a filter with one bit lost would deny a page its
    /// row, and nothing downstream could tell. It is checked here unless the caller says these
    /// very bytes were found sound a moment ago (<see cref="PageIndexChecks"/>) — or means to ask
    /// <see cref="ChecksumHolds()"/> itself, once it knows it has a question at all.</para>
    /// </summary>
    public static bool TryOpen(ReadOnlySpan<byte> section, int expectedPages, out PageIndexSection opened, bool checksum = true)
    {
        opened = default;
        if (section.Length < PageIndexFormat.HeaderSize + 4) return false;
        if (BinaryPrimitives.ReadUInt32LittleEndian(section) != PageIndexFormat.Magic) return false;
        if (section[4] != PageIndexFormat.Version) return false;

        int termProbes = section[5], trigramProbes = section[6], gramProbes = section[7];
        int gramLength = section[8], gramWindow = section[9];
        if (termProbes is < 1 or > PageIndexFormat.MaxProbes ||
            trigramProbes > PageIndexFormat.MaxProbes || gramProbes > PageIndexFormat.MaxProbes) return false;
        if (gramProbes != 0 &&
            (gramLength is < PageIndexFormat.MinGramLength or > PageIndexFormat.MaxGramLength ||
             gramWindow is < 1 or > PageIndexFormat.MaxGramWindow)) return false;

        // A flag this build does not know changes what the lists mean: the section is not used.
        if ((section[11] & ~(PageIndexFormat.BucketsCut | PageIndexFormat.NamesCut)) != 0) return false;

        uint pages = BinaryPrimitives.ReadUInt32LittleEndian(section[12..]);
        if (pages != (uint)expectedPages) return false;

        long directory = (long)pages * PageIndexFormat.DirectoryEntry;
        long bucketsAt = PageIndexFormat.HeaderSize + directory;
        if (section.Length - 4 < bucketsAt + 4) return false;
        uint buckets   = BinaryPrimitives.ReadUInt32LittleEndian(section[(int)bucketsAt..]);
        long namesAt   = bucketsAt + 4 + (long)buckets * PageIndexFormat.BucketEntry;
        if (section.Length - 4 < namesAt + 4) return false;
        uint names     = BinaryPrimitives.ReadUInt32LittleEndian(section[(int)namesAt..]);
        long filtersAt = namesAt + 4 + (long)names * PageIndexFormat.NameEntry;
        long filters   = section.Length - filtersAt - 4;
        if (filters < 0) return false;

        long held = 0;
        var  d    = section.Slice(PageIndexFormat.HeaderSize, (int)directory);
        for (int i = 0; i < d.Length; i += 4) held += BinaryPrimitives.ReadUInt32LittleEndian(d[i..]);
        if (held != filters) return false;

        if (checksum && !ChecksumHolds(section)) return false;

        var shape = new PageIndexShape(
            BinaryPrimitives.ReadUInt64LittleEndian(section[16..]), gramLength, gramWindow,
            HasTrigrams: trigramProbes != 0, HasGrams: gramProbes != 0, Depth: PageIndexFormat.DepthOf(section[10]));
        opened = new PageIndexSection(section, shape, (int)pages, termProbes, trigramProbes, gramProbes,
                                      (int)bucketsAt + 4, (int)buckets, (int)namesAt + 4, (int)names, (int)filtersAt);
        return true;
    }

    /// <summary>Whether the section's bytes are the ones its builder wrote: every byte of it is read.</summary>
    public bool ChecksumHolds() => ChecksumHolds(_bytes);

    /// <summary>
    /// Whether a builder set this way makes its filters as this section's were made: the same
    /// count of bits set for an entry, the same grams, the same depth of walk, the same folding
    /// table. It is what has to hold before a page's filters are moved from here into that
    /// builder's own section. How many bits a filter was GIVEN for an entry may differ: a filter
    /// carries its size, and a reader asks it by that.
    /// </summary>
    internal bool MadeAs(int termProbes, int trigramProbes, int gramProbes, int gramLength, int gramWindow, int depth) =>
        _termProbes == termProbes && _trigramProbes == trigramProbes && _gramProbes == gramProbes &&
        (gramProbes == 0 || (Shape.GramLength == gramLength && Shape.GramWindow == gramWindow)) &&
        Shape.Depth == depth && Shape.FoldFingerprint == CaseFold.Fingerprint;

    /// <summary>The three filters of page <paramref name="page"/>, end to end as they lie here, and the bytes of each.</summary>
    internal ReadOnlySpan<byte> FiltersOf(int page, out int terms, out int trigrams, out int grams)
    {
        var  directory = _bytes.Slice(PageIndexFormat.HeaderSize, Pages * PageIndexFormat.DirectoryEntry);
        long at        = _filtersAt;
        for (int i = 0; i < page * 3; i++) at += BinaryPrimitives.ReadUInt32LittleEndian(directory[(i * 4)..]);

        var entry = directory.Slice(page * PageIndexFormat.DirectoryEntry, PageIndexFormat.DirectoryEntry);
        terms     = (int)BinaryPrimitives.ReadUInt32LittleEndian(entry);
        trigrams  = (int)BinaryPrimitives.ReadUInt32LittleEndian(entry[4..]);
        grams     = (int)BinaryPrimitives.ReadUInt32LittleEndian(entry[8..]);
        return _bytes.Slice((int)at, terms + trigrams + grams);
    }

    /// <summary>The buckets the section knows, as it lists them: eight bytes each.</summary>
    internal ReadOnlySpan<byte> BucketList => _bytes.Slice(_bucketsAt, _buckets * PageIndexFormat.BucketEntry);

    /// <summary>The names of the properties its rows have, as it lists them: eight bytes each.</summary>
    internal ReadOnlySpan<byte> NameList => _bytes.Slice(_namesAt, _names * PageIndexFormat.NameEntry);

    private static bool ChecksumHolds(ReadOnlySpan<byte> section)
    {
        Interlocked.Increment(ref PageIndexChecks.Computed);
        int covered = section.Length - 4;
        return Crc32c.Append(0, section[..covered]) == BinaryPrimitives.ReadUInt32LittleEndian(section[covered..]);
    }

    /// <summary>
    /// Whether the bucket list holds every bucket a row of the group filed a value in. A list cut
    /// short (<see cref="PageIndexFormat.MaxListed"/>) holds the first the group met.
    /// </summary>
    public bool ListsEveryBucket => (_bytes[11] & PageIndexFormat.BucketsCut) == 0;

    /// <summary>
    /// Whether the property list holds every property a row of the group has. Of a property a
    /// list cut short does not hold, nothing is known: <see cref="Has"/> answers no for it, and
    /// no is then not an answer — <see cref="Narrow"/> does not take it for one.
    /// </summary>
    public bool ListsEveryName => (_bytes[11] & PageIndexFormat.NamesCut) == 0;

    /// <summary>
    /// Whether a row of the group filed a value under <paramref name="bucket"/>
    /// (<c>PageIndexFormat.Bucket</c> of its name). Exact where it says yes: the section lists
    /// its buckets. A bucket it does not know is one the section can say nothing about — not one
    /// whose values are absent — whether the list is whole or was cut short.
    /// </summary>
    public bool Knows(ulong bucket) => Lists(_bytes.Slice(_bucketsAt, _buckets * PageIndexFormat.BucketEntry), bucket);

    /// <summary>The buckets the section lists — what a probe weighs.</summary>
    public int Buckets => _buckets;

    /// <summary>
    /// Whether a row of the group has a property of this name (<c>PageIndexFormat.Name</c> of a
    /// key of the event's own map) — whatever its value, and whether anything was filed under
    /// it. Exact where the list is whole (<see cref="ListsEveryName"/>): a property taken for
    /// absent by mistake would cost the rows that have it.
    /// </summary>
    public bool Has(ulong name) => Lists(_bytes.Slice(_namesAt, _names * PageIndexFormat.NameEntry), name);

    /// <summary>The properties the section lists.</summary>
    public int Names => _names;

    /// <summary>Whether an ascending list of 64-bit numbers holds <paramref name="wanted"/>.</summary>
    private static bool Lists(ReadOnlySpan<byte> list, ulong wanted)
    {
        int lo = 0, hi = (list.Length >> 3) - 1;
        while (lo <= hi)
        {
            int   mid = (int)(((uint)lo + (uint)hi) >> 1);
            ulong at  = BinaryPrimitives.ReadUInt64LittleEndian(list[(mid << 3)..]);
            if (at == wanted) return true;
            if (at < wanted) lo = mid + 1; else hi = mid - 1;
        }
        return false;
    }

    /// <summary>
    /// Sets in <paramref name="pages"/> — zeroed, one bit a page, in the group's block order — the
    /// pages that may hold a row for <paramref name="question"/>, and returns how many they are.
    /// The question must be one built for this section's <see cref="Shape"/>.
    /// </summary>
    public int Narrow(PageIndexQuestion question, Span<ulong> pages)
    {
        if (question.Shape != Shape)
            throw new ArgumentException("The question was built for sections of another shape.", nameof(question));

        // An equality is put to the pages only when the group knows a bucket it may be filed in.
        // Where it knows none, the property is asked for: the value is read through one of a
        // few keys, and a group none of whose rows has any of them holds no row for the
        // equality. A property list that was cut short cannot say that of a key it does not
        // hold; of such a group, and of one that has the property, nothing is known — any page
        // may hold a row for the equality.
        int equalities = question.Equalities;
        Span<byte> answers = equalities <= 64 ? stackalloc byte[64] : new byte[equalities];
        answers = answers[..equalities];
        for (int i = 0; i < equalities; i++)
        {
            var  buckets = question.BucketsOf(i);
            bool known   = false;
            for (int b = 0; b < buckets.Length && !known; b++) known = Knows(buckets[b]);
            if (known)
            {
                answers[i] = PageIndexQuestion.PageSays;
                continue;
            }

            var  names = question.NamesOf(i);
            bool has   = names.IsEmpty || !ListsEveryName;
            for (int n = 0; n < names.Length && !has; n++) has = Has(names[n]);
            answers[i] = has ? PageIndexQuestion.EveryPage : PageIndexQuestion.NoPage;
        }

        // What those answers settle for every page at once, no page's filter is asked about: no
        // row for a filter that requires an equality the group cannot hold, and nothing to rule
        // out where every demand left is one the group says nothing of.
        switch (question.InGroup(answers))
        {
            case PageIndexQuestion.NoPage:
                return 0;

            case PageIndexQuestion.EveryPage:
                for (int p = 0; p < Pages; p++) pages[p >> 6] |= 1UL << (p & 63);
                return Pages;
        }

        var directory = _bytes.Slice(PageIndexFormat.HeaderSize, Pages * PageIndexFormat.DirectoryEntry);
        int at   = _filtersAt;
        int left = 0;
        for (int p = 0; p < Pages; p++)
        {
            var entry    = directory.Slice(p * PageIndexFormat.DirectoryEntry, PageIndexFormat.DirectoryEntry);
            int terms    = (int)BinaryPrimitives.ReadUInt32LittleEndian(entry);
            int trigrams = (int)BinaryPrimitives.ReadUInt32LittleEndian(entry[4..]);
            int grams    = (int)BinaryPrimitives.ReadUInt32LittleEndian(entry[8..]);

            var filters = new PageFilters(
                _bytes.Slice(at, terms), _termProbes,
                _bytes.Slice(at + terms, trigrams), _trigramProbes,
                _bytes.Slice(at + terms + trigrams, grams), _gramProbes);
            if (question.MayHold(answers, in filters))
            {
                pages[p >> 6] |= 1UL << (p & 63);
                left++;
            }
            at += terms + trigrams + grams;
        }
        return left;
    }

    /// <summary>The bytes of page <paramref name="page"/>'s three filters — what a probe weighs.</summary>
    public (int Terms, int Trigrams, int Grams) FilterBytes(int page)
    {
        var entry = _bytes.Slice(PageIndexFormat.HeaderSize + page * PageIndexFormat.DirectoryEntry, PageIndexFormat.DirectoryEntry);
        return ((int)BinaryPrimitives.ReadUInt32LittleEndian(entry),
                (int)BinaryPrimitives.ReadUInt32LittleEndian(entry[4..]),
                (int)BinaryPrimitives.ReadUInt32LittleEndian(entry[8..]));
    }
}

/// <summary>
/// WHICH PAGE INDEX SECTIONS WERE FOUND SOUND, AND WHEN — so that a query does not read a whole
/// section to answer a question that touches a few bits of it.
///
/// <para>A section's checksum is over every byte, megabytes for a group; the question a query
/// puts to it reads a few cache lines a page. Checked on every query, the checksum WAS the cost
/// of the query: a lookup that opens one page of a million events spent nine tenths of its time
/// proving again what the query before it had proved. So the proof is remembered: by the file's
/// path and the group, for the very bytes it was made of (<see cref="IndexGroupFingerprint"/> —
/// a file replaced under its name is another file), and for a while only. After
/// <see cref="Holds"/> the section is read through again by the next query that asks it, so a
/// file that rots on disk under a long-lived server is still noticed, at the cost of one pass a
/// group in that time.</para>
///
/// <para>What is kept is a fingerprint and a time a group. The table is emptied when it reaches
/// <see cref="MaxEntries"/> — files are merged away and their entries with them are never asked
/// for again — and an emptied table costs one more pass a group.</para>
/// </summary>
public sealed class PageIndexChecks
{
    /// <summary>How long a section found sound is taken to be.</summary>
    public static readonly TimeSpan Holds = TimeSpan.FromMinutes(10);

    public const int MaxEntries = 1 << 16;

    private readonly ConcurrentDictionary<(string Path, int Group), (IndexGroupFingerprint Bytes, long At)> _sound = new();
    private readonly TimeProvider _time;

    public PageIndexChecks() : this(TimeProvider.System) { }

    internal PageIndexChecks(TimeProvider time) => _time = time;

    /// <summary>
    /// Checksums computed over a section — every one, whoever asked (<see cref="PageIndexSection"/>)
    /// — and sections taken on the word of an earlier pass, over the process: what a test counts,
    /// and the only sign that a query read megabytes it had no need of.
    /// </summary>
    internal static long Computed, Remembered;

    /// <summary>True when these bytes of this group were found sound within <see cref="Holds"/>.</summary>
    public bool IsSound(string path, int group, in IndexGroupFingerprint bytes)
    {
        if (_sound.TryGetValue((path, group), out var known) && known.Bytes == bytes &&
            _time.GetElapsedTime(known.At) < Holds)
        {
            Interlocked.Increment(ref Remembered);
            return true;
        }
        return false;
    }

    /// <summary>Records that the checksum of these bytes of this group has just been found to hold.</summary>
    public void FoundSound(string path, int group, in IndexGroupFingerprint bytes)
    {
        if (_sound.Count >= MaxEntries) _sound.Clear();
        _sound[(path, group)] = (bytes, _time.GetTimestamp());
    }
}
