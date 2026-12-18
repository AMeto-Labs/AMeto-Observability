using System.Buffers;
using System.Buffers.Binary;
using System.Text;
using Ameto.Core;

namespace Ameto.Indexing;

/// <summary>
/// What a page index was built with that a question to it depends on: the table its text was
/// folded with, the shape of its grams, and which filters it has at all.
/// </summary>
public readonly record struct PageIndexShape(
    ulong FoldFingerprint, int GramLength, int GramWindow, bool HasTrigrams, bool HasGrams);

/// <summary>
/// What one filter asks of every page: the hashes a page must hold to be worth opening, worked
/// out once for all the sections of one <see cref="PageIndexShape"/>.
///
/// <para>Three kinds of demand, and a page must meet all of them:</para>
/// <list type="bullet">
/// <item>for every equality the filter requires (<c>P = v</c>, a level set, a template), ONE of
/// its terms — the value under each spelling the scan would accept (<see cref="IndexValueForms"/>),
/// in each bucket the property may be filed in;</item>
/// <item>for every text the filter requires, EVERY trigram of it;</item>
/// <item>and every kept gram of it.</item>
/// </list>
///
/// <para>A demand is made only where its answer can be believed. A spelling this host compares
/// otherwise than the section's table folds it is not asked about, nor anything at all on a host
/// whose comparer equates a non-ASCII character with an ASCII one — the rule
/// <c>SegmentBloomFilter.MightContain</c> keeps for the row index's bloom. A question that asks
/// nothing leaves every page to be read.</para>
/// </summary>
public sealed class PageIndexQuestion
{
    private readonly ulong[][] _anyOf;
    private readonly ulong[]   _trigrams;
    private readonly ulong[]   _grams;

    private PageIndexQuestion(PageIndexShape shape, ulong[][] anyOf, ulong[] trigrams, ulong[] grams)
    {
        Shape     = shape;
        _anyOf    = anyOf;
        _trigrams = trigrams;
        _grams    = grams;
    }

    public PageIndexShape Shape { get; }

    /// <summary>True when the index can rule no page out for this filter.</summary>
    public bool AsksNothing => _anyOf.Length == 0 && _trigrams.Length == 0 && _grams.Length == 0;

    /// <summary>Equalities asked about, trigrams and kept grams: what a test or a probe reports.</summary>
    public (int Equalities, int Trigrams, int Grams) Size => (_anyOf.Length, _trigrams.Length, _grams.Length);

    /// <summary>The most trigrams one text is asked through, as the row index's <c>MaxStackKeys</c>.</summary>
    private const int MaxTrigramsPerText = 256;

    /// <param name="shape">The sections the question is for.</param>
    /// <param name="equalities">The filter's required equalities, by index bucket (<c>CompiledFilter.GetInvertedHints</c>).</param>
    /// <param name="hasTemplate">Whether the filter requires the message template to equal <paramref name="template"/>.</param>
    /// <param name="template">The template asked for.</param>
    /// <param name="levels">The level set of the query, one array per level with the level's hint first; null for none.</param>
    /// <param name="texts">The texts the filter requires (<c>CompiledFilter.GetTrigramHints</c>).</param>
    public static PageIndexQuestion Build(
        PageIndexShape shape,
        IReadOnlyList<(string property, object? value)> equalities,
        bool hasTemplate, object? template,
        (string, object?)[][]? levels,
        IReadOnlyList<(string property, string text)> texts)
    {
        if (CaseFold.HostDisagreesOnAscii) return new PageIndexQuestion(shape, [], [], []);

        var anyOf = new List<ulong[]>(equalities.Count + 2);
        var terms = new List<ulong>(16);
        IndexValueForms.Buffer buffer = default;
        Span<string?> forms = buffer;

        for (int i = 0; i < equalities.Count; i++)
        {
            var (property, value) = equalities[i];
            terms.Clear();
            if (AddTerms(terms, shape, property, forms[..IndexValueForms.Serialised(value, forms)]))
                anyOf.Add(terms.ToArray());
        }

        // The template is a value of no bucket a filter can name: it is asked for by its text, as
        // the row index's bloom is (IndexValueForms.Plain).
        if (hasTemplate)
        {
            terms.Clear();
            if (AddTerms(terms, shape, PageIndexFormat.Bucket(PageIndexFormat.TemplateBucket),
                         forms[..IndexValueForms.Plain(template, forms)]))
                anyOf.Add(terms.ToArray());
        }

        // A level set is one demand: a page must hold one of its levels.
        if (levels is { Length: > 0 })
        {
            terms.Clear();
            bool believed = true;
            for (int i = 0; i < levels.Length && believed; i++)
            {
                var (property, value) = levels[i][0];
                believed = AddTerms(terms, shape, property, forms[..IndexValueForms.Serialised(value, forms)]);
            }
            if (believed) anyOf.Add(terms.ToArray());
        }

        var trigrams = new HashSet<ulong>();
        var grams    = new HashSet<ulong>();
        for (int i = 0; i < texts.Count; i++)
            AddText(trigrams, grams, shape, texts[i].text);

        ulong[] t = [.. trigrams], g = [.. grams];
        return new PageIndexQuestion(shape, anyOf.ToArray(), t, g);
    }

    /// <summary>
    /// Adds the terms of one value in every bucket <paramref name="property"/> may be filed in: its
    /// own, its dotted spelling when the path has one, and the name an earlier build gave it —
    /// the three the row index's reader unions (<c>SegmentIndexReader.BucketsFor</c>).
    /// </summary>
    private static bool AddTerms(List<ulong> terms, PageIndexShape shape, string property, ReadOnlySpan<string?> forms)
    {
        if (!AddTerms(terms, shape, BucketOf(property), forms)) return false;

        Span<char> spelling = stackalloc char[SegmentInvertedIndex.MaxFlatKeyChars];
        if (SegmentInvertedIndex.TryFlatSpelling(property, spelling))
            AddTerms(terms, shape, BucketOf(spelling[..property.Length]), forms);
        if (SegmentInvertedIndex.LegacyBucket(property) is { } renamedFrom)
            AddTerms(terms, shape, BucketOf(renamedFrom), forms);
        return true;
    }

    /// <summary>False when a spelling cannot be believed, and then nothing is to be asked of the value at all.</summary>
    private static bool AddTerms(List<ulong> terms, PageIndexShape shape, ulong bucket, ReadOnlySpan<string?> forms)
    {
        bool sameTable = shape.FoldFingerprint == CaseFold.Fingerprint;
        for (int i = 0; i < forms.Length; i++)
        {
            string form = forms[i]!;
            if (sameTable ? CaseFold.HostDisagreesWithAny(form) : !Ascii.IsValid(form)) return false;
        }
        for (int i = 0; i < forms.Length; i++)
            terms.Add(PageIndexFormat.Term(bucket, ValueOf(forms[i]!)));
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

    /// <summary>Whether a page with these three filters may hold a row for the filter.</summary>
    internal bool MayMatch(ReadOnlySpan<byte> terms, int termProbes,
                           ReadOnlySpan<byte> trigrams, int trigramProbes,
                           ReadOnlySpan<byte> grams, int gramProbes)
    {
        for (int i = 0; i < _anyOf.Length; i++)
        {
            ulong[] any  = _anyOf[i];
            bool    held = false;
            for (int j = 0; j < any.Length && !held; j++)
                held = PageIndexFormat.MayHold(terms, any[j], termProbes);
            if (!held) return false;
        }
        for (int i = 0; i < _grams.Length; i++)
            if (!PageIndexFormat.MayHold(grams, _grams[i], gramProbes)) return false;
        for (int i = 0; i < _trigrams.Length; i++)
            if (!PageIndexFormat.MayHold(trigrams, _trigrams[i], trigramProbes)) return false;
        return true;
    }
}

/// <summary>
/// One group's page index, opened over the section's bytes (<see cref="PageIndexFormat"/>).
/// </summary>
public readonly ref struct PageIndexSection
{
    private readonly ReadOnlySpan<byte> _bytes;
    private readonly int _termProbes, _trigramProbes, _gramProbes;

    private PageIndexSection(ReadOnlySpan<byte> bytes, PageIndexShape shape, int pages,
                             int termProbes, int trigramProbes, int gramProbes)
    {
        _bytes         = bytes;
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
    /// <para>The checksum is over every byte, and is checked here every time. A filter with one
    /// bit lost would deny a page its row, and nothing downstream could tell.</para>
    /// </summary>
    public static bool TryOpen(ReadOnlySpan<byte> section, int expectedPages, out PageIndexSection opened)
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

        uint pages = BinaryPrimitives.ReadUInt32LittleEndian(section[12..]);
        if (pages != (uint)expectedPages) return false;

        long directory = (long)pages * PageIndexFormat.DirectoryEntry;
        long filters   = section.Length - PageIndexFormat.HeaderSize - directory - 4;
        if (filters < 0) return false;

        long held = 0;
        var  d    = section.Slice(PageIndexFormat.HeaderSize, (int)directory);
        for (int i = 0; i < d.Length; i += 4) held += BinaryPrimitives.ReadUInt32LittleEndian(d[i..]);
        if (held != filters) return false;

        int covered = section.Length - 4;
        if (Crc32c.Append(0, section[..covered]) != BinaryPrimitives.ReadUInt32LittleEndian(section[covered..])) return false;

        var shape = new PageIndexShape(
            BinaryPrimitives.ReadUInt64LittleEndian(section[16..]), gramLength, gramWindow,
            HasTrigrams: trigramProbes != 0, HasGrams: gramProbes != 0);
        opened = new PageIndexSection(section, shape, (int)pages, termProbes, trigramProbes, gramProbes);
        return true;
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

        var directory = _bytes.Slice(PageIndexFormat.HeaderSize, Pages * PageIndexFormat.DirectoryEntry);
        int at   = PageIndexFormat.HeaderSize + directory.Length;
        int left = 0;
        for (int p = 0; p < Pages; p++)
        {
            var entry    = directory.Slice(p * PageIndexFormat.DirectoryEntry, PageIndexFormat.DirectoryEntry);
            int terms    = (int)BinaryPrimitives.ReadUInt32LittleEndian(entry);
            int trigrams = (int)BinaryPrimitives.ReadUInt32LittleEndian(entry[4..]);
            int grams    = (int)BinaryPrimitives.ReadUInt32LittleEndian(entry[8..]);

            if (question.MayMatch(_bytes.Slice(at, terms), _termProbes,
                                  _bytes.Slice(at + terms, trigrams), _trigramProbes,
                                  _bytes.Slice(at + terms + trigrams, grams), _gramProbes))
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
