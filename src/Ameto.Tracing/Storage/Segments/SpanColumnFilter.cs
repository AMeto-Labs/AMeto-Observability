using System.Numerics;
using System.Text;
using Ameto.Columnar;
using Ameto.Core;
using Ameto.Tracing.TraceQL;

namespace Ameto.Tracing.Storage.Segments;

/// <summary>
/// A TRACEQL FILTER ASKED OF A PAGE'S COLUMNS: which of its rows it selects, found without building a
/// span. A question about a duration reads the durations and nothing else; one about a text is
/// answered once for each distinct text of the page, however many rows have it.
///
/// <para><b>The answer is <see cref="SpanPredicateEvaluator"/>'s, row by row</b>: the same three
/// values, the same readers of an attribute, the same comparisons. A row whose columns do not say
/// what a filter would find in it (a list, a name that is there twice, a map no page can pull
/// apart) has its map built and asked; a predicate this type does not know is asked of the span,
/// built.</para>
///
/// <para><b>One set of rows a question.</b> The filter is compiled with the answer that is wanted of
/// each part of it, <c>!</c> pushed down to the comparisons, so that every part has one thing to do:
/// take out of a set of rows those that do not give that answer. All of several parts is one after
/// another; any of them is what each finds among the rows the ones before it did not. A row that
/// cannot answer (no such attribute) gives neither answer, and is taken out for both. The parts
/// are asked in order of what they cost, a pattern after the numbers and the texts, so no more
/// texts are matched than row by row.</para>
///
/// <para><b>Which pages at all</b> is <see cref="May(in PageEntry)"/>, from the table of the pages, and
/// then from the page's index. NEVER A FALSE "NO".</para>
///
/// <para>For one reader at a time: the page in hand and what was read of it are the instance's.</para>
/// </summary>
internal sealed class SpanColumnFilter : IDisposable
{
    private readonly Node                _root;
    private readonly TraceQLMatchBudget? _budget;
    private readonly SpanStringPools?    _pools;

    /// <param name="budget">What the matches of the query's patterns are timed against, all together.</param>
    /// <param name="pools">Where the names of a span built for a predicate are looked up.</param>
    public SpanColumnFilter(SpanPredicate predicate, TraceQLMatchBudget? budget = null, SpanStringPools? pools = null)
    {
        _root   = Compile(predicate, wanted: true);
        _budget = budget;
        _pools  = pools;
    }

    // ── Which pages ─────────────────────────────────────────────────────

    /// <summary>False when no span of the page is one the filter selects, by what the table of the pages says.</summary>
    public bool May(in PageEntry page) => _root.May(in page, null);

    /// <summary><see cref="May(in PageEntry)"/>, and by what the page's index says too.</summary>
    public bool May(in PageEntry page, SpanPageIndex index) => _root.May(in page, index);

    /// <summary>Whether an index can say more of a page than the table does.</summary>
    public bool AsksIndex => _root.AsksIndex;

    // ── Which rows ───────────────────────────────────────────────────────

    /// <summary>Takes out of <paramref name="rows"/> every row the filter does not select.</summary>
    /// <exception cref="TraceQLException">The patterns of the query ran past their time.</exception>
    public void Narrow(SpanPage page, Span<ulong> rows)
    {
        _turn++;
        if (_budget is null)
        {
            _root.Narrow(this, page, rows);
            return;
        }
        var outer = TraceQLMatchBudget.Enter(_budget);
        try { _root.Narrow(this, page, rows); }
        finally { TraceQLMatchBudget.Leave(outer); }
    }

    // ── What the questions share ───────────────────────────────────────────

    /// <summary>What a page's rows hold under one key.</summary>
    private sealed class KeyValues
    {
        public byte[]? Key;
        public long    Turn;
        public int     TextColumn;
        public readonly Pooled<PageValueKind> Kinds  = new();
        public readonly Pooled<long>          Values = new();
    }

    // A filter that names a key several times reads its column once. A few keys' at a time: a
    // filter may name hundreds, and the values of a page's rows are some tens of kilobytes a key.
    private readonly KeyValues[] _keys = [new(), new(), new(), new()];
    private int  _nextKey;
    private long _turn;

    private readonly Pooled<byte>       _verdicts = new(), _shared = new();
    private readonly PooledBytes        _map      = new();
    private readonly Stack<Pooled<ulong>> _sets   = new();
    private readonly SpanRecord         _draft    = new();
    private readonly List<NarrowMaps>   _maps     = [];

    private KeyValues ValuesOf(SpanPage page, byte[] key)
    {
        foreach (var known in _keys)
            if (known.Turn == _turn && known.Key.AsSpan().SequenceEqual(key)) return known;

        var values = _keys[_nextKey];
        _nextKey = (_nextKey + 1) % _keys.Length;
        values.Turn = 0;
        page.ReadValues(key, values.Kinds.Resize(page.RowCount), values.Values.Resize(page.RowCount), out values.TextColumn);
        values.Key  = key;
        values.Turn = _turn;
        return values;
    }

    private Pooled<ulong> RentSet(int words)
    {
        if (!_sets.TryPop(out var set)) set = new();
        set.Resize(words);
        return set;
    }

    private void ReturnSet(Pooled<ulong> set) => _sets.Push(set);

    private static Span<byte> Cleared(Pooled<byte> marks, int count)
    {
        var all = marks.Resize(count);
        all.Clear();
        return all;
    }

    /// <summary>The page's maps for a reader of these attributes that asks for so many rows; null for one that may look at any.</summary>
    private NarrowMaps? MapsFor(SpanAttributeKeys? keys, SpanPage page, int rows)
    {
        if (keys is null) return null;
        NarrowMaps? maps = null;
        foreach (var known in _maps)
            if (ReferenceEquals(known.Keys, keys)) maps = known;
        if (maps is null) _maps.Add(maps = new NarrowMaps(keys));
        maps.Start(page, rows);
        return maps;
    }

    /// <summary>The whole attribute map of a row; good until the next row's is asked for.</summary>
    private ReadOnlyMemory<byte> MapOf(SpanPage page, int row)
    {
        _map.Clear();
        page.WriteAttributes(row, _map);
        return _map.WrittenMemory;
    }

    public void Dispose()
    {
        foreach (var key in _keys)
        {
            key.Kinds.Dispose();
            key.Values.Dispose();
        }
        _verdicts.Dispose();
        _shared.Dispose();
        _map.Dispose();
        foreach (var maps in _maps) maps.Dispose();
        while (_sets.TryPop(out var set)) set.Dispose();
    }

    // ── Compiling ──────────────────────────────────────────────────────

    /// <summary>
    /// The order questions are asked in, by what they cost a row: a number in a column of its own, a
    /// text the page has a few of, a name looked for among the attributes, and last a pattern or a
    /// span to build. Those two stay in the order the filter has them, whichever costs more: what a
    /// predicate turns away before a pattern is then never matched, as it is not span by span.
    /// </summary>
    private enum Cost { Number, OwnText, Attribute, Dear }

    /// <summary>
    /// The question that keeps the rows <paramref name="p"/> gives the answer <paramref name="wanted"/>
    /// for. A chain of one connective is gathered without recursion, as the row-by-row evaluator
    /// gathers it, so this goes as deep as the filter is nested and no deeper for more terms.
    /// </summary>
    private static Node Compile(SpanPredicate p, bool wanted)
    {
        while (p is NotPredicate not) (p, wanted) = (not.Inner, !wanted);
        switch (p)
        {
            case AndPredicate or OrPredicate:
            {
                bool and   = p is AndPredicate;
                var  chain = SpanPredicateEvaluator.Gather(p, and);
                var  parts = new Node[chain.Count];
                for (int i = 0; i < parts.Length; i++) parts[i] = Compile(chain[i], wanted);
                Node[] cheapFirst = [.. parts.OrderBy(static part => part.Cost)];
                return and == wanted ? new All(cheapFirst) : new Any(cheapFirst);
            }

            case TruePredicate:                 return new Durations(wanted ? Interval.Everything : Interval.Everything.Others);
            case SoughtAttributePredicate sought when wanted: return new Sought(sought);
            case DurationPredicate d:           return new Durations(Wanted(Interval.Of(d.Op, d.Nanos), wanted));
            case StatusPredicate s:             return new Statuses(Wanted(Same(s.Op, (int)s.Value), wanted));
            case KindPredicate k:               return new Kinds(Wanted(Same(k.Op, (int)k.Kind), wanted));
            case RootSpanPredicate root:        return new Roots(root.Root == wanted);
            case HttpStatusCodePredicate http:  return new HttpStatuses(Wanted(Interval.Of(http.Op, http.Code), wanted));
            case HttpStatusPresencePredicate h: return new HttpPresence(h.Present == wanted);

            case NamePredicate { Value: not null } name:
                return new OwnTexts(SpanPage.NameText, Compared.WithText(SpanTerms.Name, name.Op, name.Value, wanted));
            case ServicePredicate { Value: not null } service:
                return new OwnTexts(SpanPage.ServiceText, Compared.WithText(SpanTerms.Service, service.Op, service.Value, wanted));
            case RegexPredicate { Target: RegexTarget.Name } regex:
                return new OwnTexts(SpanPage.NameText, new Matched(regex, wanted));
            case RegexPredicate { Target: RegexTarget.Service } regex:
                return new OwnTexts(SpanPage.ServiceText, new Matched(regex, wanted));

            case AttributePredicate a:
                return new Attributes(a.KeyUtf8, Compared.WithAttribute(SpanTerms.Key(a.KeyUtf8), a.Op, a.Value, wanted));
            case AttributePresencePredicate a:
                return new Attributes(a.KeyUtf8, new Present(a.Present == wanted));
            case RegexPredicate { Target: RegexTarget.Attribute } regex:
                return new Attributes(regex.KeyUtf8!, new Matched(regex, wanted));

            case SpanMorePredicate m:           return new Mores(m, wanted);

            default:                            return new Spans(p, wanted);
        }

        static Interval Wanted(Interval of, bool wanted) => wanted ? of : of.Others;

        // A status and a kind have no order: every comparison but these two is false of them.
        static Interval Same(TraceQLOp op, int value) =>
            op is TraceQLOp.Eq or TraceQLOp.Neq ? Interval.Of(op, value) : Interval.Everything.Others;
    }

    /// <summary>A part of the filter and the answer wanted of it.</summary>
    private abstract class Node(Cost cost)
    {
        public readonly Cost Cost = cost;

        public virtual bool AsksIndex => false;

        /// <summary>False when no row of the page gives the answer. Without an <paramref name="index"/>, by the table alone.</summary>
        public virtual bool May(in PageEntry page, SpanPageIndex? index) => true;

        /// <summary>Takes the rows that do not give the answer out of <paramref name="rows"/>.</summary>
        public abstract void Narrow(SpanColumnFilter of, SpanPage page, Span<ulong> rows);
    }

    // ── Connectives ──────────────────────────────────────────────────────

    /// <summary>The rows every part keeps.</summary>
    private sealed class All : Node
    {
        private readonly Node[] _parts;
        private readonly bool   _roots;

        public All(Node[] parts) : base(parts[^1].Cost)
        {
            _parts = parts;
            _roots = parts.Any(static part => part is Roots { Root: true });
        }

        public override bool AsksIndex => _parts.Any(static part => part.AsksIndex);

        public override bool May(in PageEntry page, SpanPageIndex? index)
        {
            foreach (var part in _parts)
            {
                if (!part.May(in page, index)) return false;
                // A long span the page has need not be a root of it, and the table knows the roots apart.
                if (_roots && part is Durations durations && !durations.Those.Meets(page.RootDurations)) return false;
            }
            return true;
        }

        public override void Narrow(SpanColumnFilter of, SpanPage page, Span<ulong> rows)
        {
            foreach (var part in _parts)
            {
                if (RowBits.IsEmpty(rows)) return;
                part.Narrow(of, page, rows);
            }
        }
    }

    /// <summary>The rows some part keeps; a part is asked of those no part before it kept.</summary>
    private sealed class Any(Node[] parts) : Node(parts[^1].Cost)
    {
        public override bool AsksIndex => parts.Any(static part => part.AsksIndex);

        public override bool May(in PageEntry page, SpanPageIndex? index)
        {
            foreach (var part in parts)
                if (part.May(in page, index)) return true;
            return false;
        }

        public override void Narrow(SpanColumnFilter of, SpanPage page, Span<ulong> rows)
        {
            var left = of.RentSet(rows.Length);
            var kept = of.RentSet(rows.Length);
            try
            {
                rows.CopyTo(left.Span);
                foreach (var part in parts)
                {
                    if (RowBits.IsEmpty(left.Span)) break;
                    left.Span.CopyTo(kept.Span);
                    part.Narrow(of, page, kept.Span);
                    for (int w = 0; w < rows.Length; w++) left[w] &= ~kept[w];
                }
                for (int w = 0; w < rows.Length; w++) rows[w] &= ~left[w];
            }
            finally      // a part may throw: a damaged column, a pattern out of time
            {
                of.ReturnSet(kept);
                of.ReturnSet(left);
            }
        }
    }

    // ── What every span has ─────────────────────────────────────────────────

    private sealed class Durations(Interval those) : Node(Cost.Number)
    {
        public readonly Interval Those = those;
        public override bool May(in PageEntry page, SpanPageIndex? index) => Those.Meets(page.Durations);
        public override void Narrow(SpanColumnFilter of, SpanPage page, Span<ulong> rows) => RowBits.Keep(page.Durations, Those, rows);
    }

    private sealed class Statuses(Interval those) : Node(Cost.Number)
    {
        private const long Error = (long)SpanStatusCode.Error;
        private readonly ulong _entry = SpanTerms.Number(SpanTerms.Status, those.From);

        public override bool AsksIndex => those.IsOne;

        public override bool May(in PageEntry page, SpanPageIndex? index)
        {
            if (those.From == Error && those.To == Error && (those.Outside ? page.Errors == page.Rows : page.Errors == 0)) return false;
            return index is null || !those.IsOne || index.MayHold(_entry);
        }

        public override void Narrow(SpanColumnFilter of, SpanPage page, Span<ulong> rows) => RowBits.Keep(page.Statuses, those, rows);
    }

    private sealed class Kinds(Interval those) : Node(Cost.Number)
    {
        private readonly ulong _entry = SpanTerms.Number(SpanTerms.Kind, those.From);

        public override bool AsksIndex => those.IsOne;
        public override bool May(in PageEntry page, SpanPageIndex? index) => index is null || !those.IsOne || index.MayHold(_entry);
        public override void Narrow(SpanColumnFilter of, SpanPage page, Span<ulong> rows) => RowBits.Keep(page.Kinds, those, rows);
    }

    private sealed class Roots(bool root) : Node(Cost.Number)
    {
        public readonly bool Root = root;
        public override bool May(in PageEntry page, SpanPageIndex? index) => Root ? page.Roots > 0 : page.Roots < page.Rows;
        public override void Narrow(SpanColumnFilter of, SpanPage page, Span<ulong> rows) => RowBits.Keep(page.Parents, new Interval(0, 0, Outside: !Root), rows);
    }

    /// <summary>A span given no HTTP status, 0 in its column, is neither one of <paramref name="those"/> nor one of the others.</summary>
    private sealed class HttpStatuses(Interval those) : Node(Cost.Number)
    {
        private readonly ulong _entry = SpanTerms.Number(SpanTerms.Http, those.From);

        public override bool AsksIndex => true;

        public override bool May(in PageEntry page, SpanPageIndex? index)
        {
            if (index is null) return true;
            if (!index.MayHold(SpanTerms.Http) || (those.IsOne && !index.MayHold(_entry))) return false;
            return !index.TryRange(SpanTerms.Http, out double min, out double max) || those.Meets(new TimeRange { From = (long)min, To = (long)max });
        }

        public override void Narrow(SpanColumnFilter of, SpanPage page, Span<ulong> rows)
        {
            RowBits.Keep(page.HttpStatuses, those, rows);
            RowBits.Keep(page.HttpStatuses, new Interval(0, 0, Outside: true), rows);
        }
    }

    private sealed class HttpPresence(bool has) : Node(Cost.Number)
    {
        public override bool AsksIndex => has;
        public override bool May(in PageEntry page, SpanPageIndex? index) => index is null || !has || index.MayHold(SpanTerms.Http);
        public override void Narrow(SpanColumnFilter of, SpanPage page, Span<ulong> rows) => RowBits.Keep(page.HttpStatuses, new Interval(0, 0, Outside: has), rows);
    }

    // ── Values that are compared, matched, or only looked for ─────────────────────────

    /// <summary>What is asked of a value found under a name, and of an index about such values.</summary>
    private abstract class Question(bool pattern = false)
    {
        public readonly bool IsPattern = pattern;

        /// <summary>Whether the answer to a value, <see cref="SpanAttrKind.Missing"/> for none, is the one wanted.</summary>
        public abstract bool Keeps(in SpanAttrValue value);

        /// <summary>Whether only a span that has the name can give the answer.</summary>
        public virtual bool NeedsName => true;

        /// <summary>Whether an index can say anything of the values, beyond the name's being there.</summary>
        public virtual bool AsksValues => false;

        /// <summary>False when no value the page has under the name gives the answer.</summary>
        public virtual bool May(SpanPageIndex index) => true;

        /// <summary>Whether a text that is too long to have an entry (<see cref="SpanPageIndex.LongestFiled"/>) may give the answer.</summary>
        public virtual bool MayBeLong => true;
    }

    private sealed class Compared : Question
    {
        private readonly TraceQLOp    _op;
        private readonly TraceQLValue _value;
        private readonly bool         _wanted;

        // What an index is asked. For the value itself, when only one equal to it gives the answer: a
        // number, or a text that this host and the table the page was folded with see alike. Or
        // whether the numbers it knows of reach where the answer is.
        private readonly ulong  _bucket, _entry;
        private readonly bool   _asksEntry, _asksRange, _trustSame = true, _trustOther = true;
        private readonly double _number;

        private Compared(ulong bucket, TraceQLOp op, TraceQLValue value, bool wanted, bool numbers)
        {
            _bucket    = bucket;
            _op        = op;
            _value     = value;
            _wanted    = wanted;
            bool equal = op == (wanted ? TraceQLOp.Eq : TraceQLOp.Neq);

            byte[] utf8 = Encoding.UTF8.GetBytes(value.StringVal ?? string.Empty);
            bool number = value.IsNumber ? !double.IsNaN(value.Number) : numbers && equal && SpanTerms.TryNumber(utf8, out _number);
            if (value.IsNumber) _number = value.Number;
            _asksRange = number && !equal;
            _asksEntry = equal && (number || !value.IsNumber);

            // Texts equal but for their case have as many UTF-16 units, and a unit is three bytes at the most. A number may have any
            // number of zeros before it.
            MayBeLong  = !_asksEntry || number || value.StringVal?.Length > SpanPageIndex.LongestFiled / 3;
            if (number) _entry = SpanTerms.Number(bucket, _number);
            else if (_asksEntry)
            {
                using var room = new PooledBytes();
                _entry      = SpanTerms.Text(bucket, utf8, room);
                _trustSame  = !CaseFold.HostDisagreesOnAscii && !CaseFold.HostDisagreesWithAny(value.StringVal);
                _trustOther = !CaseFold.HostDisagreesOnAscii && Ascii.IsValid(value.StringVal);
            }
        }

        /// <summary>An attribute's values: an index has every one that reads as a number as that number.</summary>
        public static Compared WithAttribute(ulong bucket, TraceQLOp op, TraceQLValue value, bool wanted) => new(bucket, op, value, wanted, numbers: true);

        /// <summary>The names or the services: an index has them as the texts they are.</summary>
        public static Compared WithText(ulong bucket, TraceQLOp op, string value, bool wanted) => new(bucket, op, TraceQLValue.FromString(value), wanted, numbers: false);

        public override bool Keeps(in SpanAttrValue value) => AttributePredicate.CompareAttr(in value, _op, in _value) == _wanted;

        public override bool AsksValues => _asksEntry || _asksRange;

        public override bool MayBeLong { get; }

        public override bool May(SpanPageIndex index)
        {
            if (_asksEntry) return !(index.SameFold ? _trustSame : _trustOther) || index.MayHold(_entry);
            if (!_asksRange || !index.TryRange(_bucket, out double min, out double max)) return true;
            return (_op, _wanted) switch
            {
                (TraceQLOp.Lt,  true) or (TraceQLOp.Gte, false) => min < _number,
                (TraceQLOp.Lte, true) or (TraceQLOp.Gt,  false) => min <= _number,
                (TraceQLOp.Gt,  true) or (TraceQLOp.Lte, false) => max > _number,
                (TraceQLOp.Gte, true) or (TraceQLOp.Lt,  false) => max >= _number,
                (TraceQLOp.Neq, true) or (TraceQLOp.Eq,  false) => min != _number || max != _number,
                _ => true,
            };
        }
    }

    private sealed class Matched(RegexPredicate pattern, bool wanted) : Question(pattern: true)
    {
        public override bool Keeps(in SpanAttrValue value) => pattern.Match(in value) == wanted;
    }

    /// <summary>A list, a nested map and a nil are no value to a filter: the name is then as good as not there.</summary>
    private sealed class Present(bool has) : Question
    {
        public override bool NeedsName => has;
        public override bool Keeps(in SpanAttrValue value) => value.Kind is not (SpanAttrKind.Missing or SpanAttrKind.Null or SpanAttrKind.Other) == has;
    }

    // What is known of a text of the page, or of a resource.
    private const byte Kept = 1, Dropped = 2, Unreadable = 4, Readable = 8;

    /// <summary>A question about the spans' names, or their services.</summary>
    private sealed class OwnTexts(int column, Question question) : Node(question.IsPattern ? Cost.Dear : Cost.OwnText)
    {
        public override bool AsksIndex => question.AsksValues;
        public override bool May(in PageEntry page, SpanPageIndex? index) => index is null || question.May(index);

        public override void Narrow(SpanColumnFilter of, SpanPage page, Span<ulong> rows)
        {
            var slots    = page.SlotsOf(column);
            var verdicts = Cleared(of._verdicts, page.TextSlots(column));
            var value    = new SpanAttrValue { Kind = SpanAttrKind.Utf8String };
            for (int w = 0; w < rows.Length; w++)
                for (ulong left = rows[w]; left != 0; left &= left - 1)
                {
                    int slot = slots[(w << 6) + BitOperations.TrailingZeroCount(left)];
                    if (verdicts[slot] == 0)
                    {
                        value.Utf8     = page.TextMemory(column, slot);
                        verdicts[slot] = question.Keeps(in value) ? Kept : Dropped;
                    }
                    if (verdicts[slot] == Dropped) rows[w] &= ~(left & (0 - left));
                }
        }
    }

    /// <summary>A question about one attribute: of the span's own, or else of its resource.</summary>
    private sealed class Attributes(byte[] key, Question question) : Node(question.IsPattern ? Cost.Dear : Cost.Attribute)
    {
        private readonly ulong    _bucket = SpanTerms.Key(key);
        private readonly byte[][] _one    = [key];

        public override bool AsksIndex => question.NeedsName;

        public override bool May(in PageEntry page, SpanPageIndex? index) =>
            index is null || !question.NeedsName || (index.MayHold(_bucket) && question.May(index));

        public override void Narrow(SpanColumnFilter of, SpanPage page, Span<ulong> rows)
        {
            var own       = of.ValuesOf(page, key);
            var kinds     = own.Kinds.Span;
            var values    = own.Values.Span;
            var resources = page.SlotsOf(SpanPage.ResourceText);
            var shared    = Cleared(of._shared, page.TextSlots(SpanPage.ResourceText));
            var verdicts  = Cleared(of._verdicts, own.TextColumn < 0 ? 0 : page.TextSlots(own.TextColumn));

            // Rows one after another often have one number, and a pattern or a text makes that number a text.
            PageValueKind lastKind = PageValueKind.Absent;
            long          lastBits = 0;
            bool          lastKept = false;

            for (int w = 0; w < rows.Length; w++)
                for (ulong left = rows[w]; left != 0; left &= left - 1)
                {
                    int row      = (w << 6) + BitOperations.TrailingZeroCount(left);
                    int resource = resources[row];
                    var kind     = kinds[row];
                    if (shared[resource] == 0) shared[resource] = LookInto(page, resource);

                    bool keeps;
                    if (kind == PageValueKind.Other || (shared[resource] & Unreadable) != 0)
                        keeps = KeepsWhole(of.MapOf(page, row));
                    else if (kind == PageValueKind.Absent)
                    {
                        if ((shared[resource] & (Kept | Dropped)) == 0)
                            shared[resource] |= KeepsWhole(page.Resource(resource)) ? Kept : Dropped;
                        keeps = (shared[resource] & Kept) != 0;
                    }
                    else if (kind == PageValueKind.Text)
                    {
                        int slot = (int)values[row];
                        if (verdicts[slot] == 0)
                        {
                            var text = new SpanAttrValue { Kind = SpanAttrKind.Utf8String, Utf8 = page.TextMemory(own.TextColumn, slot) };
                            verdicts[slot] = question.Keeps(in text) ? Kept : Dropped;
                        }
                        keeps = verdicts[slot] == Kept;
                    }
                    else
                    {
                        if (kind != lastKind || values[row] != lastBits || kind is not (PageValueKind.Integer or PageValueKind.Double))
                        {
                            var value = ValueOf(kind, values[row]);
                            (lastKind, lastBits, lastKept) = (kind, values[row], question.Keeps(in value));
                        }
                        keeps = lastKept;
                    }
                    if (!keeps) rows[w] &= ~(left & (0 - left));
                }
        }

        /// <summary>
        /// A span's map is its resource's pairs and then its own, and a filter walks them as one: what
        /// stops it among the resource's (a value under this key that it cannot read) leaves the
        /// span without the key, whatever its own pairs have.
        /// </summary>
        private byte LookInto(SpanPage page, int resource)
        {
            var slots = new AttrSlots();
            return SpanAttributeBlob.TryFindValues(page.Resource(resource), _one, slots, out _) ? Readable : Unreadable;
        }

        private bool KeepsWhole(ReadOnlyMemory<byte> map)
        {
            if (!SpanAttributeBlob.TryFind(map, key, out var value)) value = default;
            return question.Keeps(in value);
        }

        private static SpanAttrValue ValueOf(PageValueKind kind, long bits) => kind switch
        {
            PageValueKind.Integer => new() { Kind = SpanAttrKind.Integer, Integer = bits },
            PageValueKind.Double  => new() { Kind = SpanAttrKind.Float, Float = BitConverter.Int64BitsToDouble(bits) },
            PageValueKind.True    => new() { Kind = SpanAttrKind.Boolean, Boolean = true },
            PageValueKind.False   => new() { Kind = SpanAttrKind.Boolean },
            _                     => new() { Kind = SpanAttrKind.Null },
        };
    }

    /// <summary>
    /// A question about the spans' events, or the texts of their status: asked once of what several spans have alike. The rows without
    /// any of it all give one answer, and where that is not the wanted one the page need not say what the others have.
    /// </summary>
    private sealed class Mores : Node
    {
        private readonly SpanMorePredicate _asked;
        private readonly Question?         _question;      // of a value that gives the span the answer; none when any does, as to a test for nil
        private readonly ulong             _bucket;
        private readonly bool              _wanted, _ofNone;

        public Mores(SpanMorePredicate asked, bool wanted) : base(asked.Asked is RegexPredicate ? Cost.Dear : Cost.Attribute)
        {
            _asked  = asked;
            _wanted = wanted;
            _ofNone = asked.Ask(default) == wanted;
            _bucket = asked.Field switch
            {
                SpanMoreField.StatusText => SpanTerms.StatusText,
                SpanMoreField.EventName  => SpanTerms.EventName,
                _                        => SpanTerms.EventKey(asked.KeyUtf8),
            };
            _question = asked.Asked switch
            {
                AttributePredicate a         => Compared.WithAttribute(_bucket, a.Op, a.Value, wanted),
                AttributePresencePredicate   => null,
                RegexPredicate regex         => new Matched(regex, wanted),
                _                            => throw new ArgumentException($"A {asked.Asked.GetType().Name} is not asked of one value.", nameof(asked)),
            };
        }

        public override bool AsksIndex => !_ofNone;

        public override bool May(in PageEntry page, SpanPageIndex? index) =>
            _ofNone || index is not { KnowsMore: true }
            || (index.MayHold(_bucket) && (_question is null || _question.May(index) || (_question.MayBeLong && index.Disowns(SpanTerms.Unfiled(_bucket)))));

        public override void Narrow(SpanColumnFilter of, SpanPage page, Span<ulong> rows)
        {
            var have     = page.RowsWithMore;
            var verdicts = Span<byte>.Empty;
            for (int w = 0; w < rows.Length; w++)
            {
                ulong with = have.IsEmpty ? 0 : have[w];
                if (!_ofNone) rows[w] &= with;
                for (ulong left = rows[w] & with; left != 0; left &= left - 1)
                {
                    if (verdicts.IsEmpty) verdicts = Cleared(of._verdicts, page.MoreSlots);
                    int slot = page.MoreSlotOf((w << 6) + BitOperations.TrailingZeroCount(left));
                    if (verdicts[slot] == 0) verdicts[slot] = _asked.Ask(page.MoreAt(slot)) == _wanted ? Kept : Dropped;
                    if (verdicts[slot] == Dropped) rows[w] &= ~(left & (0 - left));
                }
            }
        }
    }

    // ── What another language cannot do without ───────────────────────────────────────

    /// <summary>
    /// <see cref="SoughtAttributePredicate"/>, asked of the index alone. It has no entry for some of what that language finds, and
    /// says so (<see cref="SpanPageIndex.Disowns"/>): there its answer is not taken.
    /// </summary>
    private sealed class Sought : Node
    {
        private readonly ulong?    _key, _within;
        private readonly double    _least, _greatest;
        private readonly Compared? _value;

        public Sought(SoughtAttributePredicate sought) : base(Cost.Number)
        {
            if (sought.Within is { } within) _within = SpanTerms.Key(Encoding.UTF8.GetBytes(within));
            if (sought.Key is not { } key) return;
            _key                = SpanTerms.Key(Encoding.UTF8.GetBytes(key));
            (_least, _greatest) = (sought.Least, sought.Greatest);
            if (sought.Value is { } value) _value = Compared.WithAttribute(_key.Value, TraceQLOp.Eq, TraceQLValue.FromString(value), wanted: true);
        }

        public override bool AsksIndex => true;

        public override bool May(in PageEntry page, SpanPageIndex? index)
        {
            if (index is null || (_within is { } within && index.Disowns(SpanTerms.Unfiled(within)))) return true;
            if (_key is not { } key) return false;
            if (index.Disowns(SpanTerms.Unfiled(key))) return true;
            if (_value is not null) return _value.May(index);
            if (!index.MayHold(key)) return false;
            return !index.TryRange(key, out double min, out double max) || (min <= _greatest && max >= _least) || index.Disowns(SpanTerms.TextsBesideRange(key));
        }

        public override void Narrow(SpanColumnFilter of, SpanPage page, Span<ulong> rows) { }
    }

    // ── What only a span can answer ─────────────────────────────────────────────

    /// <summary>A predicate of another's making: it reads of a span what it reads, so it is given one.</summary>
    private sealed class Spans(SpanPredicate predicate, bool wanted) : Node(Cost.Dear)
    {
        public override void Narrow(SpanColumnFilter of, SpanPage page, Span<ulong> rows)
        {
            var maps      = of.MapsFor(predicate.AttributesRead, page, RowBits.Count(rows));
            var firstRows = page.FirstRows;
            int trace     = 0;
            for (int w = 0; w < rows.Length; w++)
                for (ulong left = rows[w]; left != 0; left &= left - 1)
                {
                    int row = (w << 6) + BitOperations.TrailingZeroCount(left);
                    while (firstRows[trace + 1] <= row) trace++;
                    page.Redraft(of._draft, row, trace, of._map, of._pools, maps);
                    if (predicate.Evaluate(of._draft) != wanted) rows[w] &= ~(left & (0 - left));
                }
        }
    }
}
