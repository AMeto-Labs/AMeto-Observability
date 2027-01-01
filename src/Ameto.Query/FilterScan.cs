using System.Collections;
using System.Globalization;
using System.Runtime.CompilerServices;
using Ameto.Core;
using Ameto.Query.Filtering;
using Ameto.Storage;

namespace Ameto.Query;

/// <summary>
/// A filter with its subqueries answered, and the scan it then drives:
/// <c>@tr in (select @tr where ['1'].ServiceId = 9)</c> is every event of the traces that have such an
/// event, whichever of their events it is.
///
/// <para>The inner query runs once, over the same window as the outer one, and leaves a set of values,
/// which is a predicate over ONE scan. A single value is written into the filter as an equality instead,
/// so that the index answers it. Several are not looked up one by one: measured on 80 000 events with
/// bodies of 1.5 KB, a lookup of a trace costs 8 to 15 ms and the whole scan about 130, so that ten of them
/// are no faster and sixty are five times slower.</para>
///
/// <para>An <see cref="IQueryExecutor"/>, so that whatever runs a query over events runs one with a
/// subquery in it without knowing. The filter is this object's own: <see cref="QueryRequest.Filter"/>
/// and <see cref="QueryRequest.Prepared"/> of a request put to it are not read.</para>
/// </summary>
public sealed class FilterScan : IColumnScan
{
    /// <summary>
    /// Values one subquery may give. The newest ones are kept, and an answer made with some of them
    /// says so (<see cref="PartialReason"/>).
    /// </summary>
    public const int MaxValues = 10_000;

    /// <summary>
    /// Memory the values of all the subqueries of a filter may take together, about. A trace id is
    /// small, but the property may as well be a body of a megabyte.
    /// </summary>
    public const long MaxValueBytes = 8L * 1024 * 1024;

    private readonly IQueryExecutor _executor;
    private readonly ISpanSource?   _spans;
    private readonly QuerySource    _source;
    private readonly SpanScanReport _report = new();
    private readonly string?        _missing;

    /// <summary>What the query's filters, the subqueries' among them, may still read again.</summary>
    internal RegexRepeats Repeats { get; }

    /// <summary>The filter, ready to be asked of an event.</summary>
    public CompiledFilter Filter { get; }

    /// <summary>
    /// Why the answer is only a part of it, or null: a subquery's values are not all here, or — known once the scan has run —
    /// some of the spans could not be read, or the filter's pattern ran out of time on some values.
    /// </summary>
    public string? PartialReason => Unread ?? Filter.PartialReason;

    /// <summary><see cref="PartialReason"/> without the filter's own part, for a caller that has a reason to put before it.</summary>
    internal string? Unread => _missing ?? _report.PartialReason;

    /// <summary>A subquery found nothing, and without it no event matches: there is nothing to scan for.</summary>
    public bool MatchesNothing { get; }

    /// <summary>Whether a filter's text asks for a subquery, which is when there is anything here to do.</summary>
    public static bool HasSubquery(string? filter) =>
        !string.IsNullOrWhiteSpace(filter) && Find(FilterParser.ParseWithSubqueries(filter)).Count > 0;

    /// <summary>What the subqueries of a filter read, those inside one another too; 0 when it has none.</summary>
    public static QuerySource SourcesOf(string? filter) =>
        string.IsNullOrWhiteSpace(filter) ? 0 : SourcesOf(FilterParser.ParseWithSubqueries(filter));

    internal static QuerySource SourcesOf(FilterNode root)
    {
        QuerySource all = 0;
        foreach (var subquery in Find(root)) all |= subquery.Source | SourcesOf(subquery.Where);
        return all;
    }

    /// <summary>
    /// Runs the subqueries of a filter. Without any this is the filter compiled, and its scan is the
    /// executor's own. Throws <see cref="FormatException"/> for a filter that does not parse.
    /// </summary>
    /// <param name="scanBudget">Events one subquery may read, as <see cref="AggregationExecutor.MaxScanned"/>.</param>
    /// <param name="source">What the filter is asked of, and what a subquery reads that does not say.</param>
    /// <param name="spans">Where spans come from; needed when anything here reads them.</param>
    public static async ValueTask<FilterScan> PrepareAsync(
        IQueryExecutor    executor,
        string?           filter,
        DateTimeOffset?   fromUtc,
        DateTimeOffset?   toUtc,
        CancellationToken ct         = default,
        int               scanBudget = AggregationExecutor.MaxScanned,
        int               maxValues  = MaxValues,
        long              valueBudget = MaxValueBytes,
        QuerySource       source      = QuerySource.Events,
        ISpanSource?      spans       = null)
    {
        var resolver = new Resolver(executor, spans, fromUtc, toUtc, scanBudget, maxValues, valueBudget);
        var root     = await resolver.ResolveAsync(FilterParser.ParseWithSubqueries(filter, source), ct).ConfigureAwait(false);
        return new FilterScan(executor, spans, source, filter, root, nothing: resolver.Unanswerable, resolver.Repeats, resolver.Reason);
    }

    private FilterScan(
        IQueryExecutor executor, ISpanSource? spans, QuerySource source, string? text, FilterNode root, bool nothing,
        RegexRepeats repeats, string? missing = null)
    {
        _executor      = executor;
        _spans         = spans;
        _source        = source;
        _missing       = missing;
        Repeats        = repeats;
        Filter         = CompiledFilter.OfTree(text, root, repeats);
        MatchesNothing = nothing || HasEmptySet(root);
    }

    public IAsyncEnumerable<LogEvent> ExecuteAsync(QueryRequest request, CancellationToken ct = default)
    {
        if (MatchesNothing) return Nothing();
        return _source switch
        {
            QuerySource.Events => Events(request, ct),
            QuerySource.Spans  => Spans(request, ct),
            _                  => NewestFirst(Events(request, ct), Spans(request, ct), ct),
        };
    }

    /// <summary>
    /// Of the events alone, and where the executor under this one offers them. A table of spans, or
    /// of both, is read as a stream: spans have pages of their own.
    /// </summary>
    bool IColumnScan.OffersColumns =>
        !MatchesNothing && _source == QuerySource.Events && _executor is IColumnScan { OffersColumns: true };

    IAsyncEnumerable<LogEvent> IColumnScan.ExecuteAsync(QueryRequest request, PageRowSink? sink, CancellationToken ct) =>
        sink is not null && ((IColumnScan)this).OffersColumns
            ? ((IColumnScan)_executor).ExecuteAsync(OfEvents(request), sink, ct)
            : ExecuteAsync(request, ct);

    /// <summary>
    /// Shows <paramref name="take"/> every row a request finds, until it answers false: for a reader that asks for no order and
    /// keeps no row. Rows that are all spans come in no promised order and through one object (<see cref="ISpanSource.FoldAsync"/>).
    /// </summary>
    internal static async ValueTask ShowAsync(IQueryExecutor executor, QueryRequest request, Func<LogEvent, bool> take, CancellationToken ct)
    {
        if (executor is FilterScan { _source: QuerySource.Spans, _spans: { } spans } scan)
        {
            if (!scan.MatchesNothing)
                await spans.FoldAsync(scan.Filter, request.PropertiesRead, request.FromUtc, request.ToUtc, take, scan._report, ct).ConfigureAwait(false);
            return;
        }
        await foreach (var ev in executor.ExecuteAsync(request, ct).ConfigureAwait(false))
            if (!take(ev)) return;
    }

    private IAsyncEnumerable<SpanEvent> Spans(QueryRequest request, CancellationToken ct)
    {
        if (_spans is null) throw new InvalidOperationException("The query reads spans, and nothing here has them.");
        if (request.Direction != QueryDirection.Backward) throw new NotSupportedException("Spans are read newest first.");
        return _spans.ScanAsync(Filter, request.PropertiesRead, request.FromUtc, request.ToUtc, request.Count, _report, ct);
    }

    /// <summary>The rows of two scans that are each newest first, as one that is.</summary>
    private static async IAsyncEnumerable<LogEvent> NewestFirst(
        IAsyncEnumerable<LogEvent> events, IAsyncEnumerable<SpanEvent> spans, [EnumeratorCancellation] CancellationToken ct)
    {
        await using var ofEvents = events.GetAsyncEnumerator(ct);
        await using var ofSpans  = spans.GetAsyncEnumerator(ct);
        bool hasEvent = await ofEvents.MoveNextAsync().ConfigureAwait(false);
        bool hasSpan  = await ofSpans.MoveNextAsync().ConfigureAwait(false);
        while (hasEvent || hasSpan)
        {
            // A scan that ran out of time ends without a word. What the other still has is older than what this one
            // did not get to, and beside a gap it would read as the whole.
            if ((!hasEvent || !hasSpan) && ct.IsCancellationRequested) yield break;

            if (hasEvent && (!hasSpan || ofEvents.Current.Timestamp >= ofSpans.Current.Timestamp))
            {
                yield return ofEvents.Current;
                hasEvent = await ofEvents.MoveNextAsync().ConfigureAwait(false);
            }
            else
            {
                yield return ofSpans.Current;
                hasSpan = await ofSpans.MoveNextAsync().ConfigureAwait(false);
            }
        }
    }

    private IAsyncEnumerable<LogEvent> Events(QueryRequest request, CancellationToken ct) =>
        _executor.ExecuteAsync(OfEvents(request), ct);

    /// <summary>The request with this object's filter in place of its own.</summary>
    private QueryRequest OfEvents(QueryRequest request) => new()
    {
        Filter              = Filter.Expression,
        Prepared            = Filter,
        FromUtc             = request.FromUtc,
        ToUtc               = request.ToUtc,
        Count               = request.Count,
        Direction           = request.Direction,
        AfterEventId        = request.AfterEventId,
        AfterTimestampTicks = request.AfterTimestampTicks,
        Levels              = request.Levels,
        PropertiesRead      = request.PropertiesRead,
    };

    private static async IAsyncEnumerable<LogEvent> Nothing()
    {
        await Task.CompletedTask;
        yield break;
    }

    // ── The tree ──────────────────────────────────────────────────────────────

    private static List<InSubqueryNode> Find(FilterNode root)
    {
        var found = new List<InSubqueryNode>();
        var left  = new Stack<FilterNode>();
        left.Push(root);
        while (left.TryPop(out var node))
            switch (node)
            {
                case AndNode and:            left.Push(and.Right); left.Push(and.Left); break;
                case OrNode or:              left.Push(or.Right);  left.Push(or.Left);  break;
                case NotNode not:            left.Push(not.Operand); break;
                case InSubqueryNode subquery: found.Add(subquery); break;
            }
        return found;
    }

    /// <summary>Whether every match would have to be in a set that holds nothing.</summary>
    private static bool HasEmptySet(FilterNode node) => node switch
    {
        AndNode and   => HasEmptySet(and.Left) || HasEmptySet(and.Right),
        InSetNode set => set.Values.Count == 0,
        _             => false,
    };

    /// <summary>
    /// What stands for a subquery that found these values. One value is compared as the filter would
    /// have compared it written out: a trace id by `=`, which reads it as the number it is, and
    /// anything else by `in`, as `=` takes a text that looks like a number for one.
    /// </summary>
    private static FilterNode Answer(InSubqueryNode subquery, List<string> values) =>
        values.Count != 1 ? new InSetNode(subquery.Property, values)
        : BuiltinFields.TryResolve(subquery.Property, out var field) && field == BuiltinField.TraceId
            ? new CompareNode(subquery.Property, CompareOp.Eq, values[0])
        : new InNode(subquery.Property, [values[0]]);

    /// <summary>Puts the answer of every subquery in its place, the inner ones first.</summary>
    private sealed class Resolver(
        IQueryExecutor executor, ISpanSource? spans, DateTimeOffset? fromUtc, DateTimeOffset? toUtc, int scanBudget, int maxValues, long valueBudget)
    {
        private long _bytes;    // of the values of every subquery so far: they are all held until the scan ends

        /// <summary>One for the whole query: what a subquery spends, the filter around it does not have.</summary>
        public RegexRepeats Repeats { get; } = new();

        public string? Reason { get; private set; }

        /// <summary>
        /// Values are missing where their absence would ADD events (under a <c>not</c>): what such a
        /// filter finds is not a part of the answer but something else, and nothing is shown instead.
        /// </summary>
        public bool Unanswerable { get; private set; }

        public async ValueTask<FilterNode> ResolveAsync(FilterNode root, CancellationToken ct)
        {
            root = ChainBalancer.Balance(root);     // what follows recurses over it
            var subqueries = Find(root);
            if (subqueries.Count == 0) return root;

            var answers = new Dictionary<FilterNode, (FilterNode Answer, bool Complete)>(ReferenceEqualityComparer.Instance);
            foreach (var subquery in subqueries)
            {
                string? before = Reason;
                Reason = null;
                var where  = await ResolveAsync(subquery.Where, ct).ConfigureAwait(false);
                var values = await ValuesAsync(subquery, where, ct).ConfigureAwait(false);
                answers.Add(subquery, (Answer(subquery, values), Reason is null));
                Reason = before ?? Reason;
            }
            return Place(root, answers, negated: false);
        }

        private FilterNode Place(FilterNode node, Dictionary<FilterNode, (FilterNode Answer, bool Complete)> answers, bool negated)
        {
            switch (node)
            {
                case AndNode and: return new AndNode(Place(and.Left, answers, negated), Place(and.Right, answers, negated));
                case OrNode or:   return new OrNode(Place(or.Left, answers, negated), Place(or.Right, answers, negated));
                case NotNode not: return new NotNode(Place(not.Operand, answers, !negated));
                case InSubqueryNode:
                    var (answer, complete) = answers[node];
                    if (negated && !complete) Unanswerable = true;
                    return answer;
                default: return node;
            }
        }

        private async ValueTask<List<string>> ValuesAsync(InSubqueryNode subquery, FilterNode where, CancellationToken ct)
        {
            var values = new List<string>();
            var seen   = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var inner  = new FilterScan(executor, spans, subquery.Source, "subquery", where, nothing: false, Repeats);
            long scanned = 0;
            var request  = new QueryRequest
            {
                FromUtc = fromUtc, ToUtc = toUtc, Direction = QueryDirection.Backward,
                Count   = scanBudget + 1,    // one more, to see that there was more (see AggregationExecutor)
                PropertiesRead = [subquery.Selected],
            };
            try
            {
                await foreach (var ev in inner.ExecuteAsync(request, ct).ConfigureAwait(false))
                {
                    if (scanned == scanBudget)
                    {
                        Reason ??= string.Create(CultureInfo.InvariantCulture, $"more than {scanBudget:N0} {QuerySources.NameOf(subquery.Source)} matched the subquery — narrow the window or its filter");
                        break;
                    }
                    scanned++;
                    if (!Take(FilterEvaluator.ReadProperty(ev, subquery.Selected))) break;
                }
            }
            catch (OperationCanceledException) { /* said below, like a scan that stops without a word */ }
            if (ct.IsCancellationRequested) Reason ??= "the query ran out of time in its subquery — narrow the window or the filter";
            Reason ??= inner.PartialReason;
            return values;

            bool Take(object? value)
            {
                if (value is IList list and not byte[])
                {
                    foreach (object? item in list)
                        if (item is not null && !Take(item)) return false;
                    return true;
                }
                if (TextOf(value) is not { } text || seen.Contains(text)) return true;
                if (values.Count == maxValues)
                {
                    Reason ??= string.Create(CultureInfo.InvariantCulture, $"the subquery has more than {maxValues:N0} values, and only the newest of them were used — narrow the window or its filter");
                    return false;
                }
                // The text, and its places in the list and in the set the filter asks.
                long bytes = 80 + 2L * text.Length;
                if (_bytes + bytes > valueBudget)
                {
                    Reason ??= string.Create(CultureInfo.InvariantCulture, $"the values of the subquery take more than {valueBudget / (1024 * 1024d):0.#} MB, and only the newest of them were used — narrow the window or its filter");
                    return false;
                }
                _bytes += bytes;
                seen.Add(text);
                values.Add(text);
                return true;
            }
        }
    }

    /// <summary>
    /// A value as the one text it is grouped and compared by, or null for what is no single value: a
    /// map, an array, bytes.
    /// </summary>
    internal static string? TextOf(object? value) => value switch
    {
        null          => null,
        string s      => s,
        bool b        => b ? "true" : "false",
        IEnumerable   => null,
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _             => value.ToString(),
    };
}
