using Ameto.Core;

namespace Ameto.Query.Filtering;

/// <summary>
/// A parsed, reusable filter, and what it lets an index be asked.
///
/// What an index is asked: the equalities and the runs of text no matching row is without, as a
/// tree that follows the filter's own <c>and</c> and <c>or</c> (<see cref="IndexDemand"/>). The
/// query executor puts it to a group's page index, which says which pages of the group cannot
/// hold a matching row; those are not opened. The demands of the AND-chain are also there as
/// lists (<see cref="GetInvertedHints"/>, <see cref="GetTrigramHints"/>, <see cref="TryGetIndexHint"/>).
/// </summary>
public sealed class CompiledFilter : IPreparedFilter
{
    private readonly FilterNode _root;

    // What the filter requires of a row, as an index can be asked it (IndexDemand). Worked out
    // once at compile time: the prefilter asks for it inside a per-segment parallel loop.
    private readonly IndexDemand? _demand;

    // The demands of the filter's AND-chain as lists, read off the tree (ChainOf).
    private readonly IReadOnlyList<(string property, string text)>    _trigramHints;
    private readonly IReadOnlyList<(string property, object? value)>  _invertedHints;
    private readonly bool    _hasHint;
    private readonly string  _hintProperty;
    private readonly object? _hintValue;

    private readonly HeaderPredicate? _headerPredicate;
    private readonly PageFilter? _pageFilter;
    private readonly PageFilter? _pageVouch;

    // How deep an index this filter's hints may rely on (see ForIndexDepth), and the one
    // shallower copy of it a section built shallower is asked through, made on first use.
    private readonly int     _indexDepth;
    private CompiledFilter?  _atShallowerDepth;

    // What this filter's read spends on patterns that may run out of time; null when it has none.
    private RegexTries? _tries;

    private CompiledFilter(string? expression, FilterNode root, int indexDepth, RegexRepeats? repeats = null)
    {
        // First, before anything below recurses over the tree: a long `and` / `or` chain
        // arrives from the parser as deep as it is long. See ChainBalancer.
        root           = ChainBalancer.Balance(root);
        root           = RewriteTimeCompares(root);
        Expression     = expression;
        _root          = root;
        _indexDepth    = Math.Min(indexDepth, FullIndexDepth);
        _demand        = DemandOf(root, _indexDepth);
        _hasHint       = ChainOf(_demand, out _invertedHints, out _trigramHints, out _hintProperty, out _hintValue);
        _headerPredicate = Filtering.HeaderPredicate.TryBuild(root);
        _pageFilter      = PageFilter.TryBuild(root);
        _pageVouch       = PageFilter.TryBuildVouching(root);

        long? min = null, max = null;
        CollectTimeBounds(root, ref min, ref max);
        MinTimestampTicks = min;
        MaxTimestampTicks = max;
        ComparesTheTimeToALiteral = HasTimeCompare(root);
        ReadsTheClock             = HasNowCompare(root);
        _tries                    = HasPatternWithAClock(root) ? new RegexTries(repeats) : null;
    }

    /// <summary>
    /// <paramref name="source"/> with its hints worked out again for a shallower index: the tree,
    /// the header predicate and the time bounds are the source's own — none depends on the depth.
    /// </summary>
    private CompiledFilter(CompiledFilter source, int indexDepth)
    {
        Expression     = source.Expression;
        _root          = source._root;
        _indexDepth    = indexDepth;
        _demand        = DemandOf(_root, indexDepth);
        _hasHint       = ChainOf(_demand, out _invertedHints, out _trigramHints, out _hintProperty, out _hintValue);
        _headerPredicate  = source._headerPredicate;
        _pageFilter       = source._pageFilter;
        _pageVouch        = source._pageVouch;
        MinTimestampTicks = source.MinTimestampTicks;
        MaxTimestampTicks = source.MaxTimestampTicks;
        ComparesTheTimeToALiteral = source.ComparesTheTimeToALiteral;
        ReadsTheClock             = source.ReadsTheClock;
        _tries                    = source._tries;   // of the same read
    }

    public static CompiledFilter Compile(string? expression) =>
        new(expression, FilterParser.Parse(expression), FullIndexDepth);

    /// <summary>
    /// A filter over a tree that no text parses to: one whose subqueries have been answered
    /// (<see cref="FilterScan"/>). <paramref name="expression"/> is the text a request carries beside
    /// it, which is what makes an executor trust it (see <see cref="IPreparedFilter"/>).
    /// </summary>
    /// <param name="repeats">The repeats of the query the filter is of, where that has other filters too.</param>
    internal static CompiledFilter OfTree(string? expression, FilterNode root, RegexRepeats? repeats = null) =>
        new(expression, root, FullIndexDepth, repeats);

    /// <summary>
    /// This filter as asked of an index that flattened nested properties only
    /// <paramref name="depth"/> map levels below the top (<c>Indexing.MaxPropertyFlattenDepth</c>,
    /// which <c>IndexWalk</c> stops at): the same predicate — <see cref="Matches"/> and
    /// everything else about the filter are unchanged — with only the hints such an index holds
    /// the values for.
    ///
    /// <para>A hint on a user property path with more levels than that, a substring hint on one,
    /// and free text (which <see cref="FilterEvaluator"/> searches <see cref="FullIndexDepth"/>
    /// deep whatever the index holds) are left out: a page's filters hold nothing of a value the
    /// builder never walked down to, and holding nothing reads as proof that no row of the page
    /// has it — the page would be passed over with the row in it. Without the hint the rows are
    /// read instead. Header fields are filed at any depth and keep their hints.</para>
    ///
    /// <para>At <see cref="FullIndexDepth"/> or deeper this is the filter itself — every hint it
    /// gives asks for no more than that. Below it, a copy is made the first time and kept on this
    /// filter, so a filter that is asked again (the live tail's prepared filter, once per poll)
    /// pays for it once. Never adds a hint this filter does not give.</para>
    /// </summary>
    internal CompiledFilter ForIndexDepth(int depth)
    {
        if (depth >= _indexDepth) return this;

        var kept = Volatile.Read(ref _atShallowerDepth);
        if (kept is not null && kept._indexDepth == depth) return kept;

        // A race makes two equal copies and keeps the last; either answers the same.
        var made = new CompiledFilter(this, depth);
        Volatile.Write(ref _atShallowerDepth, made);
        return made;
    }

    /// <inheritdoc/>
    public string? Expression { get; }

    // ── Header pushdown ───────────────────────────────────────────────────────

    /// <summary>
    /// The part of this filter the hot-tier scan can answer from the event HEADER before it
    /// materialises anything — level, trace / span id, service — or null when the AND-chain
    /// constrains none of those. Three-valued: it only ever says "cannot match"; every event
    /// it lets through is still put to <see cref="Matches"/>. See <see cref="HeaderPredicate"/>.
    /// </summary>
    public IHotHeaderPredicate? HeaderPredicate => _headerPredicate;

    /// <summary>
    /// The set of levels the filter's AND-chain admits, or null when it does not constrain
    /// the level. Exact — computed by running the evaluator's own comparison per level — so
    /// it can stand in for a <c>levels</c> parameter the caller did not pass: the cold
    /// prefilter then prunes level-split segments through their page indexes for
    /// <c>@l in ('Error', 'Fatal')</c> or <c>not @l = 'Debug'</c> the way it already does for
    /// an explicit level list. May be empty (<c>@l = 'Info'</c> matches nothing: the alias
    /// is not the spelling the evaluator compares against).
    /// </summary>
    public HashSet<LogLevel>? DerivedLevels => _headerPredicate?.DerivedLevels;

    // ── Column pushdown ─────────────────────────────────────────────────────

    /// <summary>
    /// The part of this filter a cold segment's pages can answer from their columns, before a row
    /// is built, or null when there is none. Like <see cref="HeaderPredicate"/> it only ever says
    /// "cannot match": every row it leaves is still put to <see cref="Matches"/>. The type of the
    /// same name says what it answers for.
    /// </summary>
    internal PageFilter? PageFilter => _pageFilter;

    /// <summary>
    /// <see cref="PageFilter"/> with both of its answers: besides the rows that cannot match, the
    /// rows of a page that match FOR CERTAIN, which a reader that wants a count or a sum of them
    /// takes off the columns without building one (<see cref="QueryExecutor"/>'s read with a
    /// <see cref="Ameto.Storage.PageRowSink"/>). Null when the columns can vouch for no row.
    /// </summary>
    internal PageFilter? PageVouch => _pageVouch;

    // ── @t bounds ─────────────────────────────────────────────────────────────

    /// <summary>
    /// Tightest lower/upper bound (UTC ticks, inclusive) the filter's AND-chain places on
    /// <c>@t</c>, or null. The executor intersects these with the request window, so the
    /// catalog filter, the zone map and the hot-tier header scan prune with them — a
    /// <c>@t &gt;= '...'</c> filter used to be evaluated per event over the whole catalog.
    /// The evaluator still re-checks every event (OR/NOT branches keep their own nodes),
    /// so these may only ever SKIP work.
    /// </summary>
    public long? MinTimestampTicks { get; }

    /// <inheritdoc cref="MinTimestampTicks"/>
    public long? MaxTimestampTicks { get; }

    /// <summary>
    /// True when the filter compares <c>@t</c> to a literal, anywhere in it (<see cref="TimeCompareNode"/>). The literal
    /// is read once, when the filter is compiled: one without a date takes that day's, one without a year that year's,
    /// and so do the bounds above. A caller that keeps a filter past the day it was compiled on — an alert rule between
    /// its checks — compiles one of these for each use instead, as every query does.
    /// </summary>
    public bool ComparesTheTimeToALiteral { get; }

    /// <summary>Whether <see cref="RewriteTimeCompares"/> put a <see cref="TimeCompareNode"/> in the tree: it walks the same nodes.</summary>
    private static bool HasTimeCompare(FilterNode node) => node switch
    {
        TimeCompareNode => true,
        AndNode a       => HasTimeCompare(a.Left) || HasTimeCompare(a.Right),
        OrNode o        => HasTimeCompare(o.Left) || HasTimeCompare(o.Right),
        NotNode n       => HasTimeCompare(n.Operand),
        _               => false,
    };

    /// <summary>
    /// True when the filter asks what time it is (<c>now()</c>), anywhere in it: the same event
    /// then matches at one moment and not at another.
    /// </summary>
    public bool ReadsTheClock { get; }

    private static bool HasNowCompare(FilterNode node) => node switch
    {
        NowCompareNode => true,
        AndNode a      => HasNowCompare(a.Left) || HasNowCompare(a.Right),
        OrNode o       => HasNowCompare(o.Left) || HasNowCompare(o.Right),
        NotNode n      => HasNowCompare(n.Operand),
        _              => false,
    };

    // ── Patterns that may run out of time ─────────────────────────────────────

    /// <summary>
    /// Why an answer made with some of its events undecided is a part, in the words every reader shows
    /// (<see cref="PartialReason"/>).
    /// </summary>
    public const string RanOutOfTime = "a pattern ran out of time on some values";

    /// <summary>
    /// True when the filter has a pattern the linear engine does not run — a lookaround, a backreference, an atomic group, a condition — anywhere in it.
    /// Such a pattern has a clock, so whether it finds an answer may depend on the load.
    /// </summary>
    public bool MayRunOutOfTime => _tries is not null;

    /// <summary>
    /// Why what the filter let through so far may lack some of its matches, or null: a pattern ran out of time on a value,
    /// and without that value the filter has no answer for its event. Such an event does not match, under a <c>not</c> no
    /// more than without one. Read it when the read is over.
    /// </summary>
    public string? PartialReason => _tries is { Undecided: > 0 } ? RanOutOfTime : null;

    /// <summary>
    /// This filter for one read of the events: itself, unless it may run out of time (<see cref="MayRunOutOfTime"/>), and
    /// then a copy that counts for itself. A caller that keeps a filter for many reads — an alert rule between its checks,
    /// a live tail that has given a row — takes one for each: what one read spent, or left undecided, is not the next one's.
    /// </summary>
    public CompiledFilter ForOneRead() => ForOneRead(repeats: null);

    /// <summary>
    /// As <see cref="ForOneRead()"/>, where the read is one of several that repeat no more together than one query may —
    /// the windows of a history check, the polls of a live tail over the same events: each says for itself that it is a part.
    /// </summary>
    public CompiledFilter ForPartOfARead() => ForOneRead(_tries?.Repeats);

    internal CompiledFilter ForOneRead(RegexRepeats? repeats)
    {
        if (_tries is null) return this;
        var copy = (CompiledFilter)MemberwiseClone();
        copy._tries            = new RegexTries(repeats) { RunsOutForTest = _tries.RunsOutForTest };
        copy._atShallowerDepth = null;   // it counts into the tries of the filter it was made of
        return copy;
    }

    /// <summary>This filter by the rule before undecided events: each value is read once, and one that ran out of time does not match.</summary>
    internal CompiledFilter ReadOnce()
    {
        var copy = (CompiledFilter)MemberwiseClone();
        copy._tries            = null;
        copy._atShallowerDepth = null;
        return copy;
    }

    /// <summary>For a test: what this read spends, and the way to have a value run out of time.</summary>
    internal RegexTries? Tries => _tries;

    private static bool HasPatternWithAClock(FilterNode node) => node switch
    {
        RegexMatchNode m          => HasAClock(m.Compiled),
        RegexExtractCompareNode e => HasAClock(e.Compiled),
        AndNode a                 => HasPatternWithAClock(a.Left) || HasPatternWithAClock(a.Right),
        OrNode o                  => HasPatternWithAClock(o.Left) || HasPatternWithAClock(o.Right),
        NotNode n                 => HasPatternWithAClock(n.Operand),
        _                         => false,
    };

    private static bool HasAClock(System.Text.RegularExpressions.Regex pattern) =>
        pattern.MatchTimeout != System.Text.RegularExpressions.Regex.InfiniteMatchTimeout;

    /// <summary>
    /// Rewrites <c>@t op parseable-literal</c> comparisons into <see cref="TimeCompareNode"/>
    /// so the literal is parsed once and comparison is chronological (see the node's doc).
    /// Nodes are rebuilt only on the paths that actually changed.
    /// </summary>
    private static FilterNode RewriteTimeCompares(FilterNode node)
    {
        switch (node)
        {
            case CompareNode { RightProperty: null } cmp
                when cmp.Value is string s
                  && BuiltinFields.TryResolve(cmp.Property, out var field)
                  && field == BuiltinField.Timestamp
                  && TryParseTimeLiteral(s, out long ticks):
                return new TimeCompareNode(cmp.Op, ticks);

            // `@tr = 'hex32'` / `@sp = 'hex16'` (and !=): the id is compared as the integers
            // the header stores (see TraceIdCompareNode). Only a literal that IS the exact
            // rendering — fixed width, every character a hex digit — is rewritten; the
            // helper's parser tolerates whitespace, so the shape is checked here first.
            case CompareNode { RightProperty: null, Op: CompareOp.Eq or CompareOp.Ne } idCmp
                when idCmp.Value is string idText
                  && BuiltinFields.TryResolve(idCmp.Property, out var idField)
                  && (idField is BuiltinField.TraceId or BuiltinField.SpanId)
                  && TryParseIdLiteral(idText, idField == BuiltinField.SpanId, out ulong hi, out ulong lo):
                return new TraceIdCompareNode(idCmp.Op, idField == BuiltinField.SpanId, hi, lo, idCmp.Property);

            case AndNode and:
            {
                var l = RewriteTimeCompares(and.Left);
                var r = RewriteTimeCompares(and.Right);
                return ReferenceEquals(l, and.Left) && ReferenceEquals(r, and.Right) ? and : new AndNode(l, r);
            }
            case OrNode or:
            {
                var l = RewriteTimeCompares(or.Left);
                var r = RewriteTimeCompares(or.Right);
                return ReferenceEquals(l, or.Left) && ReferenceEquals(r, or.Right) ? or : new OrNode(l, r);
            }
            case NotNode not:
            {
                var inner = RewriteTimeCompares(not.Operand);
                return ReferenceEquals(inner, not.Operand) ? not : new NotNode(inner);
            }
            default:
                return node;
        }
    }

    /// <summary>
    /// Exactly 32 (trace) or 16 (span) hex digits, nothing else — the shape
    /// <c>TraceIdHelper.FormatTraceId</c> / <c>FormatSpanId</c> render, so an ordinal-ignore-case
    /// string equality against the rendering and an integer equality agree.
    /// </summary>
    private static bool TryParseIdLiteral(string s, bool isSpan, out ulong hi, out ulong lo)
    {
        hi = lo = 0;
        if (s.Length != (isSpan ? 16 : 32)) return false;
        foreach (char c in s)
            if (!char.IsAsciiHexDigit(c)) return false;
        return isSpan
            ? TraceIdHelper.TryParseSpanId(s, out lo)
            : TraceIdHelper.TryParseTraceId(s, out hi, out lo);
    }

    /// <summary>Invariant, offset-less literals assumed UTC — matching how events are stored.</summary>
    private static bool TryParseTimeLiteral(string s, out long ticks)
    {
        if (DateTimeOffset.TryParse(s, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AllowWhiteSpaces,
                out var dto))
        {
            ticks = dto.UtcTicks;
            return true;
        }
        ticks = 0;
        return false;
    }

    private static void CollectTimeBounds(FilterNode node, ref long? min, ref long? max)
    {
        switch (node)
        {
            case TimeCompareNode t:
                switch (t.Op)
                {
                    case CompareOp.Ge: min = Math.Max(min ?? long.MinValue, t.Ticks); break;
                    // Ticks are integral: a > b ⇔ a >= b+1 (clamped at the type edge).
                    case CompareOp.Gt: min = Math.Max(min ?? long.MinValue, t.Ticks == long.MaxValue ? long.MaxValue : t.Ticks + 1); break;
                    case CompareOp.Le: max = Math.Min(max ?? long.MaxValue, t.Ticks); break;
                    case CompareOp.Lt: max = Math.Min(max ?? long.MaxValue, t.Ticks == long.MinValue ? long.MinValue : t.Ticks - 1); break;
                    case CompareOp.Eq:
                        min = Math.Max(min ?? long.MinValue, t.Ticks);
                        max = Math.Min(max ?? long.MaxValue, t.Ticks);
                        break;
                    // Ne bounds nothing.
                }
                break;

            case AndNode and:
                CollectTimeBounds(and.Left,  ref min, ref max);
                CollectTimeBounds(and.Right, ref min, ref max);
                break;

            // OR/NOT: a bound taken from one branch would exclude the other's matches.
        }
    }

    public bool IsMatchAll => _root is MatchAllNode;

    /// <summary>The condition as it is asked, for what makes hints of its own (<see cref="SpanDemand"/>).</summary>
    internal FilterNode Root => _root;

    /// <summary>The properties the filter looks at, as it names them, an event's own fields among them; null when it may look at any.</summary>
    public IReadOnlyCollection<string>? PropertiesRead => QueryReads.By(_root);

    /// <summary>Whether the event is one of the filter's. One it could not decide is not, and is counted (<see cref="PartialReason"/>).</summary>
    public bool Matches(LogEvent ev)
    {
        if (_tries is null) return FilterEvaluator.Matches(_root, ev);

        bool? decided = FilterEvaluator.Decide(_root, ev, _tries);
        if (decided is null) _tries.CountUndecided();
        return decided == true;
    }

    // ── Index hints ───────────────────────────────────────────────────────────

    /// <summary>
    /// The first equality of the filter's AND-chain whose VALUE an index holds: the first
    /// single-valued equality of <see cref="IndexDemand"/> that every matching row must meet.
    /// Resolved once in the constructor; this is a field read.
    ///
    /// <para>A predicate on a field whose value no index is given (the exception message or
    /// stack, <c>@t</c>, <c>@id</c>) must not be offered here: an index would answer "no" for a
    /// value it was never given, and pages would be passed over with the row in them. Nor may a
    /// value an index is never given for that field: the empty string of a header field
    /// (<see cref="IsUnfiledHeaderValue"/>).</para>
    ///
    /// <para><paramref name="propertyName"/> is the bucket the value is filed under — or EMPTY
    /// for the field whose value is filed under no bucket, the message template: it is asked
    /// for by its text alone. A bucket named after the filter's own spelling of it
    /// (<c>Message</c>, <c>@mt</c>) is a CLIENT property's wherever one goes by that name, and
    /// it answered for the template: known bucket, no such value, the group dropped with the
    /// row in it. No hint key is ever empty otherwise — <see cref="TryIndexKey"/> refuses an
    /// empty property name.</para>
    /// </summary>
    public bool TryGetIndexHint(out string propertyName, out object? value)
    {
        propertyName = _hintProperty;
        value        = _hintValue;
        return _hasHint;
    }

    // ── Header-only shape ─────────────────────────────────────────────────────

    /// <summary>
    /// True when this filter can be answered from event HEADERS alone — the level and the
    /// service name — reporting which of each it selects. Null <paramref name="levels"/>
    /// means every level; null <paramref name="service"/> means every service.
    ///
    /// <para>What it buys: a caller that only needs a COUNT can then use the header
    /// aggregator, which decodes three columns per block instead of materialising every
    /// event. That is the whole cost of the alert evaluator's most common rule — "errors
    /// in service X over the last five minutes" — repeated for every rule every fifteen
    /// seconds.</para>
    ///
    /// <para>Deliberately conservative: anything not recognised answers false and the
    /// caller falls back to the scan. A wrong "true" here would silently change what an
    /// alert fires on, so the shapes accepted are exactly the ones that can be proven
    /// equivalent — an AND-chain of level constraints and one service equality, plus
    /// OR-groups whose every leaf is a level constraint.</para>
    /// </summary>
    public bool TryGetHeaderOnlyShape(out HashSet<LogLevel>? levels, out string? service)
    {
        levels  = null;
        service = null;
        return CollectHeaderShape(_root, ref levels, ref service);
    }

    private static bool CollectHeaderShape(FilterNode node, ref HashSet<LogLevel>? levels, ref string? service)
    {
        switch (node)
        {
            case MatchAllNode:
                return true;

            case LevelNode lvl:
                IntersectLevels(ref levels, [lvl.Level]);
                return true;

            case CompareNode { Op: CompareOp.Eq, RightProperty: null } cmp when cmp.Value is string s:
                if (IsBuiltin(cmp.Property, BuiltinField.Level))
                {
                    if (!TryCanonicalLevel(s, out var parsed)) return false;
                    IntersectLevels(ref levels, [parsed]);
                    return true;
                }
                if (IsBuiltin(cmp.Property, BuiltinField.ServiceName))
                {
                    if (!IsUsableServiceLiteral(s)) return false;
                    // Two different services ANDed match nothing; the header aggregator
                    // cannot express that, so hand it back to the scan.
                    if (service is not null && !service.Equals(s, StringComparison.OrdinalIgnoreCase))
                        return false;
                    service = s;
                    return true;
                }
                return false;

            case InNode inNode when IsBuiltin(inNode.Property, BuiltinField.Level):
            {
                var set = new HashSet<LogLevel>();
                foreach (var v in inNode.Values)
                {
                    if (v is not string sv || !TryCanonicalLevel(sv, out var l)) return false;
                    set.Add(l);
                }
                IntersectLevels(ref levels, set);
                return true;
            }

            case AndNode and:
                return CollectHeaderShape(and.Left,  ref levels, ref service)
                    && CollectHeaderShape(and.Right, ref levels, ref service);

            case OrNode or:
            {
                // Only a union of LEVELS: an OR that reaches any other field (or a service)
                // is a set this shape cannot describe.
                HashSet<LogLevel>? branch  = null;
                string?            noSvc   = null;
                if (!CollectLevelUnion(or, ref branch, ref noSvc) || branch is null || noSvc is not null)
                    return false;
                IntersectLevels(ref levels, branch);
                return true;
            }

            default:
                return false;
        }
    }

    /// <summary>Collects an OR-tree whose every leaf constrains the level, as a union.</summary>
    private static bool CollectLevelUnion(FilterNode node, ref HashSet<LogLevel>? union, ref string? service)
    {
        if (node is OrNode or)
            return CollectLevelUnion(or.Left, ref union, ref service)
                && CollectLevelUnion(or.Right, ref union, ref service);

        HashSet<LogLevel>? leaf = null;
        string?            svc  = null;
        if (!CollectHeaderShape(node, ref leaf, ref svc) || leaf is null || svc is not null) return false;

        (union ??= new HashSet<LogLevel>()).UnionWith(leaf);
        return true;
    }

    /// <summary>
    /// A level literal is usable here ONLY if it is the canonical spelling the scan would
    /// match. <c>LogLevelExtensions.TryParse</c> also accepts aliases — 'Info', 'Warn' —
    /// but the evaluator compares the literal against <c>Level.ToSeqString()</c>, so those
    /// spellings match NOTHING. Reading them as their level would turn a rule that has
    /// never fired into one that counts the entire level.
    /// </summary>
    private static bool TryCanonicalLevel(string literal, out LogLevel level)
        => LogLevelExtensions.TryParse(literal.AsSpan(), out level)
        && level.ToSeqString().Equals(literal, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Service literals the header aggregator would read as something other than "this
    /// exact service": the empty string, which it treats as NO filter (counting every
    /// service), and its own display name for events that carry no service, which the
    /// scan can never match because it compares against a null.
    /// </summary>
    private static bool IsUsableServiceLiteral(string literal)
        => literal.Length > 0
        && !literal.Equals("(unknown)", StringComparison.OrdinalIgnoreCase);

    private static void IntersectLevels(ref HashSet<LogLevel>? levels, IReadOnlyCollection<LogLevel> with)
    {
        if (levels is null) { levels = new HashSet<LogLevel>(with); return; }
        levels.IntersectWith(with);
    }

    private static bool IsBuiltin(string property, BuiltinField expected) =>
        BuiltinFields.TryResolve(property, out var f) && f == expected;

    // ── Filter name → index key ───────────────────────────────────────────────

    /// <summary>
    /// The deepest index a hint ever relies on: <c>IndexWalk</c>'s default flatten
    /// depth, five map levels below the top. A user property path is hinted only while it has at
    /// most that many levels below its first segment (six segments, array subscripts not
    /// counted), and free text — which <see cref="FilterEvaluator"/> searches exactly this deep —
    /// relies on all of them. Filters are compiled for an index this deep; a section built
    /// shallower is asked through <see cref="ForIndexDepth"/>, and one built deeper holds more
    /// than any hint asks for.
    /// </summary>
    internal const int FullIndexDepth = IndexingOptions.DefaultMaxPropertyFlattenDepth;

    /// <summary>
    /// Translates a filter-side property name into the index bucket that holds it,
    /// or returns false when the index holds nothing for it.
    ///
    /// <para>This is the one place a hint key is decided. Built-ins go through
    /// <see cref="BuiltinFields"/>, the same table the evaluator resolves aliases with, so
    /// <c>@x</c>, <c>Exception</c>, <c>@x.type</c> and <c>Exception.Type</c> all land on the
    /// bucket the builder wrote (<c>@x.type</c>) instead of on their own spelling. User
    /// property paths already share the evaluator's separator with the index, and only need
    /// their array subscripts removed — and must lie within the depth the index was flattened
    /// to (<see cref="TryFlattenedKey"/>).</para>
    ///
    /// <para>A user path that may reach a list through a key of digits gets none
    /// (<see cref="MayReachAListByAKey"/>): no one bucket holds what it reads.</para>
    ///
    /// <para>Returning false means "emit no hint": the segment gets scanned, which is
    /// slower and correct. Emitting a key the index does not have is neither.</para>
    /// </summary>
    private static bool TryIndexKey(string property, int indexDepth, out string indexKey)
    {
        if (BuiltinFields.TryResolve(property, out var field))
        {
            string? key = BuiltinFields.InvertedKey(field);
            indexKey    = key ?? string.Empty;
            return key is not null;
        }

        if (MayReachAListByAKey(property))
        {
            indexKey = string.Empty;
            return false;
        }

        return TryFlattenedKey(property, indexDepth, out indexKey);
    }

    /// <summary>
    /// True when a segment after the first is a key, not a subscript, that reads as a position
    /// (<see cref="PropertyPath.TryReadPosition"/>): <c>P.0</c>, <c>P['0']</c>, <c>Q.Items.0.Name</c>. The
    /// evaluator reads such a segment as a key on a map and as a position on a list, and the
    /// builder files the two apart: a map's value under <c>P.0</c>, a list's elements under the
    /// list's own name, <c>P</c>. Asked through <c>P.0</c>, a group whose maps made that bucket
    /// known answered that no row holds a value its list holds. So such a path gets no hint, and
    /// the group is read.
    ///
    /// <para>A subscript (<c>[0]</c>, <c>[%]</c>) reaches only a list and is stripped to the list's
    /// bucket (<see cref="TryFlattenedKey"/>); the first segment is a key of the event's own map.
    /// A page's filters of text hold it under no bucket, so a substring hint is not asked this.</para>
    /// </summary>
    internal static bool MayReachAListByAKey(string property)
    {
        var path  = property.AsSpan();
        int first = path.IndexOf(PropertyPath.Separator);
        if (first < 0) return false;

        var rest = path[(first + 1)..];
        foreach (var range in rest.Split(PropertyPath.Separator))
        {
            var segment = rest[range];
            if (!PropertyPath.IsIndexSegment(segment) && PropertyPath.TryReadPosition(segment, out _)) return true;
        }
        return false;
    }

    /// <summary>
    /// The same mapping, asked whether the field's VALUE is ever handed to an index at all
    /// (<see cref="EqualDemand"/>). The key is EMPTY for the field whose value is filed under no
    /// bucket — the message template.
    /// </summary>
    private static bool TryBloomHintKey(string property, int indexDepth, out string key)
    {
        if (BuiltinFields.TryResolve(property, out var field))
        {
            if (!BuiltinFields.IsBloomIndexed(field)) { key = string.Empty; return false; }
            key = BuiltinFields.InvertedKey(field) ?? string.Empty;
            return true;
        }

        // A user property's value is filed exactly when the property is indexed at all.
        return TryIndexKey(property, indexDepth, out key);
    }

    /// <summary>
    /// The bucket a USER property path is filed under, when an index flattened to
    /// <paramref name="indexDepth"/> files it at all: the path without its array subscripts —
    /// <c>IndexWalk</c> files every element of an array under the bare key, and an
    /// array adds no level — with at most <paramref name="indexDepth"/> map levels below its
    /// first segment, the deepest the builder walks down to. Deeper, the builder skips the map
    /// unread: no bucket and no filter of text holds its values. Also asked by the
    /// substring hints (<see cref="IsTrigramCovered"/>), which rely on the same walk.
    /// </summary>
    private static bool TryFlattenedKey(string property, int indexDepth, out string key)
    {
        key = PropertyPath.StripIndexSegments(property);
        if (key.Length == 0 || PropertyPath.SegmentCount(key) - 1 > indexDepth)
        {
            key = string.Empty;
            return false;
        }
        return true;
    }

    /// <summary>
    /// True for the one literal no header field is ever filed under: the empty string, on a
    /// built-in field. <c>IndexWalk</c> files the template, the service and the
    /// exception types only when they are not empty, and a level, a trace id or a span id never
    /// is — so no header bucket holds the empty value. The scan,
    /// meanwhile, matches <c>@mt = ''</c> against an event that has no template — the filter the
    /// client's "find all like this" builds for one — and <c>@x.type = ''</c> and
    /// <c>@x.inner.type = ''</c> against an exception whose type is empty. So such a predicate
    /// gives no hint and is answered by reading the rows; another conjunct of the filter still
    /// narrows them. A user property's empty string IS filed, and keeps its hint.
    ///
    /// <para>The rule is the builder's, not the scan's, so it covers every built-in alike —
    /// including those no event can match with <c>''</c> (an event logged without a service
    /// carries none, not an empty one): those read their rows to find nothing, which costs
    /// time on a filter nobody means, where a rule per field would cost rows the day an ingest
    /// path starts handing one of them an empty value.</para>
    /// </summary>
    private static bool IsUnfiledHeaderValue(string property, object value) =>
        value is string { Length: 0 } && BuiltinFields.TryResolve(property, out _);

    // ── What an index is asked ────────────────────────────────────────────────

    /// <summary>
    /// What this filter requires of every row it matches, as an index can be asked it: the tree
    /// the query executor puts to a group's page index (<c>QueryExecutor.PageQuestions</c>).
    /// Null when the filter requires nothing an index holds, and then no page is ruled out.
    /// Worked out once at <see cref="Compile"/> time — a field read for a query.
    /// </summary>
    internal IndexDemand? IndexDemand => _demand;

    /// <summary>
    /// The runs of text the filter's AND-chain requires (from Contains / StartsWith / EndsWith /
    /// Like nodes and free text): the text leaves of <see cref="IndexDemand"/> that every
    /// matching row must meet. What stands under an <c>or</c> is in the tree and not here.
    /// </summary>
    public IReadOnlyList<(string property, string text)> GetTrigramHints() => _trigramHints;

    /// <summary>
    /// The equalities on ONE value the filter's AND-chain requires, by index bucket: the
    /// single-valued equalities of <see cref="IndexDemand"/> that every matching row must meet.
    /// An <c>in</c> of several values and what stands under an <c>or</c> are in the tree and not
    /// here.
    /// </summary>
    public IReadOnlyList<(string property, object? value)> GetInvertedHints() => _invertedHints;

    /// <summary>
    /// The most alternatives one demand is made of: the values of an <c>in</c>, the branches of
    /// an <c>or</c>. A page is asked for each of them, and a page's filter says "maybe" to a
    /// value it does not hold once in so many times: past a few hundred alternatives nearly
    /// every page says maybe to one of them, and the asking is all cost. A longer list or chain
    /// has no demand, and its rows are read.
    /// </summary>
    internal const int MaxAlternatives = 256;

    /// <summary>
    /// The demand of a filter's tree (<see cref="Filtering.IndexDemand"/>): an <c>and</c>
    /// requires the demand of each part that has one, an <c>or</c> the demand of one branch or
    /// another — and has none when a branch has none, or the consumer would ask a page for the
    /// other branches alone and pass over the rows that match through that one. Hints gathered
    /// across the branches of an <c>or</c> and required TOGETHER did worse: they narrowed
    /// <c>contains(a) or contains(b)</c> to the rows that hold both, and a branch whose term a
    /// group did not hold dropped the whole group.
    ///
    /// <para>A <c>not</c> has no demand: what an index holds says where a value may be, never
    /// where it is not.</para>
    /// </summary>
    private static IndexDemand? DemandOf(FilterNode node, int indexDepth)
    {
        switch (node)
        {
            case AndNode:
            {
                var parts = new List<IndexDemand>(4);
                GatherAll(node, indexDepth, parts);
                return Every(parts);
            }

            case OrNode:
            {
                var branches = new List<IndexDemand>(4);
                return GatherAny(node, indexDepth, branches) ? new IndexDemand.Any(branches.ToArray()) : null;
            }

            default:
                return LeafDemand(node, indexDepth);
        }
    }

    /// <summary>The demands of an and-chain's parts, in the order the chain names them; a part with none is left out.</summary>
    private static void GatherAll(FilterNode node, int indexDepth, List<IndexDemand> parts)
    {
        if (node is AndNode and)
        {
            GatherAll(and.Left,  indexDepth, parts);
            GatherAll(and.Right, indexDepth, parts);
            return;
        }

        switch (DemandOf(node, indexDepth))
        {
            case null:
                break;

            // The runs of one LIKE, the terms of one free text: each is required as the chain's own parts are.
            case IndexDemand.All all:
                parts.AddRange(all.Parts);
                break;

            case { } one:
                parts.Add(one);
                break;
        }
    }

    /// <summary>
    /// The demands of an or-chain's branches; false when a branch has none, and when there are
    /// more than <see cref="MaxAlternatives"/> — the chain then has no demand at all.
    /// </summary>
    private static bool GatherAny(FilterNode node, int indexDepth, List<IndexDemand> branches)
    {
        if (node is OrNode or)
            return GatherAny(or.Left, indexDepth, branches) && GatherAny(or.Right, indexDepth, branches);

        if (branches.Count == MaxAlternatives || DemandOf(node, indexDepth) is not { } branch) return false;
        branches.Add(branch);
        return true;
    }

    private static IndexDemand? LeafDemand(FilterNode node, int indexDepth)
    {
        // Asked first, because the node kinds it reads are ones the switch below gives no demand
        // for (has / isDefined) or the wrong one (`@x.exists = …`, whose field has no value
        // bucket to ask).
        if (SelectsEventsWithAnException(node))
            return new IndexDemand.Equal(ExceptionPresentHint.Property, [ExceptionPresentHint.Value], marker: true);

        switch (node)
        {
            // `X = null` is deliberately not asked about: the evaluator treats a missing property
            // as null and matches, but the index only files events that carried an explicit
            // nil, so what it holds is a subset of the matches. `A = B` is not asked about
            // either — its right side is read off the event, so there is no value to look up.
            // Nor is a header field's empty string, which no bucket holds (IsUnfiledHeaderValue).
            case CompareNode { Op: CompareOp.Eq, RightProperty: null } cmp when cmp.Value is not null:
                return EqualDemand(cmp.Property, [cmp.Value], indexDepth);

            // An ordering against a number is answered from the range of the numbers a page holds
            // under the property (PageIndexFormat). Of a client's property only: a field of the
            // header is no number, and is compared as its text. A STRING the property holds is
            // compared as text too, and that is the index's to know — it asks no range where a
            // group filed one. Nor is one asked for a literal that is text, even text that reads
            // as a number: the comparison with it is another one (IndexValueForms.CompareNumber).
            case CompareNode { Op: CompareOp.Lt or CompareOp.Le or CompareOp.Gt or CompareOp.Ge, RightProperty: null } cmp
                when cmp.Value is not null && FilterEvaluator.IsNumeric(cmp.Value)
                  && !BuiltinFields.TryResolve(cmp.Property, out _)
                  && TryIndexKey(cmp.Property, indexDepth, out string rangeKey):
                return new IndexDemand.Range(rangeKey, cmp.Value, cmp.Op);

            // The demand the CompareNode it replaced would have given, in the index's spelling.
            case TraceIdCompareNode { Op: CompareOp.Eq } tid:
                return TryIndexKey(tid.Property, indexDepth, out string tidKey)
                    ? new IndexDemand.Equal(tidKey, [tid.Canonical])
                    : null;

            case LevelNode lvl:
                return new IndexDemand.Equal(ClefFields.Level, [lvl.Level.ToSeqString()]);

            // One demand for the list: a row that matches has ONE of the values, and has it as
            // the equality on that value alone would find it (FilterEvaluator's InAgainst is the
            // list's items tried one after another).
            case InNode inNode when inNode.Values.Length is > 0 and <= MaxAlternatives:
                return EqualDemand(inNode.Property, inNode.Values, indexDepth);

            case ContainsNode ct:
                return TextDemand(ct.Property, ct.Text, indexDepth);

            case StartsWithNode sw:
                return TextDemand(sw.Property, sw.Prefix, indexDepth);

            // The end of a value is a run of its text like its start, and is read the same way
            // (FilterEvaluator.EvalEndsWith): a page that holds no such run holds no such value.
            case EndsWithNode ew:
                return TextDemand(ew.Property, ew.Suffix, indexDepth);

            case LikeNode like when IsTrigramCovered(like.Property, indexDepth):
            {
                // Every non-wildcard run long enough for a filter of text.
                var runs = new List<IndexDemand>(2);
                foreach (var run in like.Pattern.Split(LikeWildcards))
                    if (run.Length >= 3) runs.Add(new IndexDemand.Text(like.Property, run));
                return Every(runs);
            }

            // Each 3+ char term is put to a page's filters of text, which hold text under no
            // property. Only from an index that filed the text of every level free text searches:
            // FilterEvaluator matches a term in a string FullIndexDepth levels down, and an index
            // flattened less never held it.
            case FreeTextNode ft when indexDepth >= FilterEvaluator.MaxFlattenDepth:
            {
                var terms = new List<IndexDemand>(2);
                foreach (var term in ft.Terms)
                    if (term.Length >= 3) terms.Add(new IndexDemand.Text(string.Empty, term));
                return Every(terms);
            }

            default:
                return null;
        }
    }

    /// <summary>All of <paramref name="parts"/>: null for none, the part itself for one.</summary>
    private static IndexDemand? Every(List<IndexDemand> parts) => parts.Count switch
    {
        0 => null,
        1 => parts[0],
        _ => new IndexDemand.All(parts.ToArray()),
    };

    /// <summary>
    /// The demand of an equality on one of <paramref name="values"/>; null when an index holds
    /// nothing for the property, or not every one of the values — a page asked for the others
    /// alone would be passed over with the row in it.
    /// </summary>
    private static IndexDemand? EqualDemand(string property, object?[] values, int indexDepth)
    {
        foreach (object? value in values)
            if (value is null || IsUnfiledHeaderValue(property, value)) return null;

        if (TryIndexKey(property, indexDepth, out string key)) return new IndexDemand.Equal(key, values);

        // The one field whose value is filed and has no bucket a filter can name — the message
        // template: its demand has the empty key (TryBloomHintKey).
        return TryBloomHintKey(property, indexDepth, out key) && key.Length == 0
            ? new IndexDemand.Equal(string.Empty, values)
            : null;
    }

    /// <summary>The demand of a run of text a predicate requires of <paramref name="property"/>; null for a run too short to have a trigram, and for a property whose text an index is never given.</summary>
    private static IndexDemand? TextDemand(string property, string run, int indexDepth) =>
        run.Length >= 3 && IsTrigramCovered(property, indexDepth) ? new IndexDemand.Text(property, run) : null;

    /// <summary>
    /// The demands of the filter's AND-chain as the lists a test or a probe reads them as
    /// (<see cref="GetInvertedHints"/>, <see cref="GetTrigramHints"/>, <see cref="TryGetIndexHint"/>):
    /// the parts of <paramref name="demand"/> every matching row must meet — its own parts when
    /// it is an <c>and</c>, itself when it is one leaf, none when it is an <c>or</c>. Returns
    /// whether one of them is an equality on a value an index holds, and gives the first.
    /// </summary>
    private static bool ChainOf(
        IndexDemand? demand,
        out IReadOnlyList<(string property, object? value)> equalities,
        out IReadOnlyList<(string property, string text)> texts,
        out string hintProperty, out object? hintValue)
    {
        List<(string property, object? value)>? equal = null;
        List<(string property, string text)>?   text  = null;
        bool hasHint = false;
        hintProperty = string.Empty;
        hintValue    = null;

        IndexDemand[] chain = demand switch
        {
            null or IndexDemand.Any => [],
            IndexDemand.All all     => all.Parts,
            _                       => [demand],
        };

        foreach (var part in chain)
        {
            switch (part)
            {
                case IndexDemand.Text run:
                    (text ??= new(4)).Add((run.Property, run.Run));
                    break;

                case IndexDemand.Equal { Values.Length: 1 } one:
                    // The template's demand has no bucket to be listed under, and the mark of an
                    // exception's presence is no value of the field it marks.
                    if (one.Key.Length != 0) (equal ??= new(4)).Add((one.Key, one.Values[0]));
                    if (!hasHint && !one.Marker)
                    {
                        hasHint      = true;
                        hintProperty = one.Key;
                        hintValue    = one.Values[0];
                    }
                    break;
            }
        }

        equalities = equal is null ? [] : equal;
        texts      = text  is null ? [] : text;
        return hasHint;
    }

    // ── Exception presence: the one question the marker bucket can answer ─────

    /// <summary>
    /// "Which rows carry an exception", as an equality hint: the bucket
    /// <c>IndexWalk</c> files every such row under, and the one value it files there.
    ///
    /// <para>This is NOT the field <c>@x.exists</c> being hinted by value — that field has no
    /// value bucket (see its row in <see cref="BuiltinFields"/>): the marker holds "true" and
    /// nothing else, so asking it for <c>false</c> would be answered "no such row" about a
    /// group full of them. It is the single positive question, emitted only for a predicate
    /// that <see cref="SelectsEventsWithAnException"/> proves is that question. Every index
    /// group knows the marker's bucket, filed in or not: a page without the mark holds no such
    /// row, and a group none of whose pages has it is not read.</para>
    /// </summary>
    internal static readonly (string Property, object? Value) ExceptionPresentHint = (ClefFields.ExceptionExists, "true");

    /// <summary>
    /// True when <paramref name="node"/> matches an event if and only if the event carries an
    /// exception — the predicates the scan answers from <c>LogEvent.HasException</c>, which is
    /// exactly what the index's marker records.
    ///
    /// <para><c>has(@x)</c> and <c>isDefined(@x)</c> under every spelling
    /// <c>FilterEvaluator.HasProperty</c> answers that way, and <c>@x.exists</c> compared with a
    /// literal that leaves only the events WITH an exception: <c>= true</c>, <c>= 'TRUE'</c>,
    /// <c>!= false</c>, <c>in [true]</c>. Which literals those are is not decided here. The
    /// evaluator's own comparison is run on both values the field can take, so this cannot come
    /// to disagree with the scan about what <c>=</c> means for a bool — the way
    /// <see cref="Filtering.HeaderPredicate"/> computes a level mask. Anything that also admits
    /// an event without an exception (<c>= false</c>, <c>!= true</c>, <c>!= null</c>) or admits
    /// none is not this question and gets no hint.</para>
    /// </summary>
    private static bool SelectsEventsWithAnException(FilterNode node)
    {
        switch (node)
        {
            case HasNode has:
                return IsBuiltin(has.Property, BuiltinField.ExceptionType);

            case IsDefinedNode defined:
                return IsBuiltin(defined.Property, BuiltinField.ExceptionType);

            case CompareNode { RightProperty: null } cmp when IsBuiltin(cmp.Property, BuiltinField.ExceptionExists):
                return FilterEvaluator.CompareValues(true, cmp.Value, cmp.Op)
                   && !FilterEvaluator.CompareValues(false, cmp.Value, cmp.Op);

            case InNode inNode when IsBuiltin(inNode.Property, BuiltinField.ExceptionExists):
                return FilterEvaluator.InValues(true, inNode.Values)
                   && !FilterEvaluator.InValues(false, inNode.Values);

            default:
                return false;
        }
    }

    /// <summary>
    /// Whether <c>IndexWalk</c> hands this filter-side property's text to the index's
    /// filters of text — the <see cref="TryIndexKey"/> question, asked of the other filters.
    ///
    /// <para>It has to be asked separately and it has to be asked at all: a page whose filter
    /// of text does not hold a run of the text asked for is read as proof that no row of it
    /// does, and <c>QueryExecutor</c> passes the page over. So a
    /// <c>contains</c> on <c>@tr</c>, <c>@sp</c>, <c>@l</c>, <c>@id</c>, <c>@service</c>
    /// or the exception stack — none of which is ever trigrammed — returned rows while the
    /// events were hot and zero the moment the segment flushed. Same shape as the seed
    /// defect, different index.</para>
    ///
    /// <para>User properties are covered as far down as the builder flattens them, which is
    /// as far as it trigrams them: every scalar it walks to, and nothing below. The trigram
    /// index is global text, so a hint on a deeper path — <c>contains(a.b.c.d.e.f.g, …)</c> on a
    /// seven-level value — looked up text no group holds and dropped every one, while
    /// <see cref="TryIndexKey"/> had capped the equality on the same path all along.</para>
    /// </summary>
    private static bool IsTrigramCovered(string property, int indexDepth) =>
        BuiltinFields.TryResolve(property, out var field)
            ? BuiltinFields.IsTrigramIndexed(field)
            : TryFlattenedKey(property, indexDepth, out _);

    /// <summary>
    /// Both SQL wildcards, so a LIKE pattern is cut into the literal runs the event text
    /// really contains. Splitting on <c>%</c> alone handed <c>_</c> to the trigram index as
    /// if it were a character of the value: <c>Region like 'ae_dxb'</c> looked up the
    /// trigrams of the PATTERN, found none, and dropped the segment — while the scan's
    /// <c>LikeMatchFast</c> happily matched the stored <c>ae-dxb</c>.
    /// </summary>
    private static readonly char[] LikeWildcards = ['%', '_'];
}
