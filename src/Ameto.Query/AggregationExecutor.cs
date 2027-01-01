using System.Globalization;
using System.Numerics;
using System.Text;
using Ameto.Columnar;
using Ameto.Storage;
using Ameto.Core;
using Ameto.Indexing;
using Ameto.Query.Filtering;

namespace Ameto.Query;

/// <summary>One row of an aggregation: the group's key values and its computed columns.</summary>
public sealed class AggregationRow
{
    /// <summary>Key values in <c>group by</c> order. Null means the event carried no such property.</summary>
    public required string?[] Key { get; init; }

    /// <summary>Computed values in select order. Null where the group had nothing to compute from.</summary>
    public required double?[] Values { get; init; }

    /// <summary>Under <see cref="AggregationQuery.Apart"/>, the service of the row the group was made for, which stands for all of it.</summary>
    internal string? Service { get; init; }
}

/// <summary>The table an aggregation answers with, plus what it had to leave out.</summary>
public sealed class AggregationResult
{
    public required IReadOnlyList<string>         KeyColumns   { get; init; }
    public required IReadOnlyList<string>         ValueColumns { get; init; }
    public required IReadOnlyList<AggregationRow> Rows         { get; init; }

    /// <summary>
    /// Events read. NOT the number matched — this counts what the query looked at, which is why
    /// it can exceed the row counts below and why the UI prints it as "events read".
    ///
    /// <para>What "looked at" means differs by road, and the difference is visible. The event
    /// scan counts events the filter YIELDED, because that is all it ever sees. The header scan
    /// counts every in-window HEADER it walked, before its service filter — so the same question
    /// answered the fast way can report a larger number. Both are
    /// honest answers to "how much did this cost"; neither is a count of matches, and no client
    /// should read it as one.</para>
    /// </summary>
    public required long Scanned { get; init; }

    /// <summary>Distinct groups seen, which can exceed <see cref="Rows"/> when a limit applied.</summary>
    public required int GroupsFound { get; init; }

    /// <summary>
    /// True when the answer is a floor rather than a count: the scan hit its time budget, its
    /// event budget, or the cap on distinct groups, or the header scan met a segment in the
    /// window it could not read. A partial aggregation that says it is
    /// complete is worse than no aggregation at all — it looks like an answer.
    /// </summary>
    public required bool Partial { get; init; }

    /// <summary>Why, in a sentence, when <see cref="Partial"/>. Null otherwise.</summary>
    public string? PartialReason { get; init; }
}

/// <summary>
/// Runs an <see cref="AggregationQuery"/> over the ordinary scan.
///
/// <para>It deliberately owns no reading of its own: the where-clause goes to
/// <see cref="IQueryExecutor"/> as filter text, so an aggregation gets the same index hints,
/// level pruning, time-bound folding and tier merge as the search it is spelled beside. What
/// this adds is the accumulation, and the accounting for what it could not finish.</para>
///
/// <para>Over this server's own executor it does not need the events either. Where a page of a
/// cold segment can say for certain which of its rows match, the scan offers those rows as
/// columns (<see cref="ColumnRows"/>), and the keys and values are read off them: no event is
/// built for a row counted that way. Every other row still arrives as an event and is counted
/// as it always was, into the same groups.</para>
/// </summary>
/// <param name="scanBudget">
/// Overrides <see cref="MaxScanned"/>. Exists so a test can reach the cap without writing two
/// million events — the branch that reports a truncated answer is the one that must not be
/// taken on trust.
/// </param>
public sealed class AggregationExecutor(
    IQueryExecutor executor,
    int scanBudget = AggregationExecutor.MaxScanned,
    Ameto.Storage.StorageEngine? headerScan = null)
{
    /// <summary>
    /// Events one aggregation may read. A group-by has no natural stopping point — it is the
    /// whole window by definition — so this is the difference between a slow answer and a
    /// server one query can occupy. Reaching it marks the result partial rather than
    /// truncating it silently.
    /// </summary>
    public const int MaxScanned = 2_000_000;

    public Task<AggregationResult> ExecuteAsync(
        AggregationQuery   query,
        DateTimeOffset?    fromUtc,
        DateTimeOffset?    toUtc,
        CancellationToken  ct = default) =>
        ExecuteAsync(query, prepared: null, fromUtc, toUtc, ct);

    /// <summary>
    /// The aggregation, with the filter a caller compiled once and keeps — an alert rule between its checks — so that
    /// its regexes are not built again on each run. Taken only when it was compiled from the query's own filter text;
    /// otherwise the filter is compiled here. Either way once, for both roads: the header count's shape and the scan.
    /// </summary>
    public async Task<AggregationResult> ExecuteAsync(
        AggregationQuery   query,
        CompiledFilter?    prepared,
        DateTimeOffset?    fromUtc,
        DateTimeOffset?    toUtc,
        CancellationToken  ct = default)
    {
        // A filter that does not compile is the scan's error to report, as it was: the header road declines, and the
        // scan, given no prepared filter, compiles the text and throws the parser's message.
        var filter = prepared is not null && string.Equals(prepared.Expression, query.FilterText, StringComparison.Ordinal)
            ? prepared
            : TryCompile(query.FilterText);

        // A shape the header scan can answer never reaches the event scan at all.
        if (await TryHeaderCountAsync(query, filter, fromUtc, toUtc, ct).ConfigureAwait(false) is { } headerAnswer)
            return headerAnswer;

        var keys  = query.Keys;
        var aggs  = query.Aggregates;
        var tally = new Tally(query, scanBudget);
        var groups = tally.Groups;
        bool apart = query.Apart is not null;

        var request = new QueryRequest
        {
            Filter    = query.FilterText,
            Prepared  = filter,
            FromUtc   = fromUtc,
            ToUtc     = toUtc,
            // ONE MORE than the budget, so the loop below can SEE that there was more. Asking
            // for exactly the budget makes the two caps disagree by one: QueryExecutor stops at
            // `count >= limit`, emitting the budget and never one event beyond it, so an
            // in-loop test for having exceeded it can never be true. The scan would then end
            // normally, nothing would set the flag, and a result truncated to the newest two
            // million events would be reported as the whole window. AlertEvaluator pairs the
            // same two numbers correctly; this is that pairing.
            Count     = scanBudget + 1,
            Direction = QueryDirection.Backward,
        };

        // The scan is wrapped because cancellation does NOT arrive uniformly. Most of the
        // executor turns an expired token into a quiet `yield break`, but the cold prefilter
        // runs under Parallel.ForEachAsync with the token in ParallelOptions, and that THROWS.
        // Unwrapped, a timeout landing during the prefilter escaped to the endpoint and became
        // a bare 504 — losing the groups already counted and, worse, replacing the documented
        // `partial: true` answer with something that looks like a different failure entirely.
        try
        {
        // This server's own executor is asked for the rows a page can vouch for as columns; what
        // it hands over that way is not in the stream, and the stream is counted as before. Any
        // other executor — a test's, a decorator's — has only the stream, which is then all of it.
        var scan    = executor as IColumnScan;
        var columns = scan is { OffersColumns: true } ? ColumnRows.TryCreate(tally, apart) : null;
        var events  = columns is not null
            ? scan!.ExecuteAsync(request, columns, ct)
            : executor.ExecuteAsync(request, ct);

        await foreach (var ev in events.ConfigureAwait(false))
        {
            // Checked BEFORE accounting for this event, so `scanned` ends at the budget rather
            // than one past it, and a window holding exactly the budget is not called partial.
            if (!tally.TryCount()) break;

            // The key is built before the lookup, and probed as a SPAN, so a group that already
            // exists — which is the overwhelmingly common case — costs one dictionary probe and
            // no allocation at all.
            groups.Key.Begin();
            for (int i = 0; i < keys.Count; i++)
            {
                if (Stringify(FilterEvaluator.ReadProperty(ev, keys[i].Property)) is { } part) groups.Key.Part(part);
                else groups.Key.Absent();
            }
            if (groups.Of(ofSpan: false, apart ? ev.ServiceName : null) is not { } group) continue;
            if (tally.KeepsNewest) group.Seen(ev.Timestamp.UtcTicks, ev.Id.RawValue);
            group.Add(ev, aggs, query.Admits);
        }
        }
        catch (OperationCanceledException) { /* reported as partial below, like every other stop */ }

        bool timedOut    = ct.IsCancellationRequested;
        long scanned     = tally.Scanned;
        bool hitScanCap  = tally.HitScanCap;
        bool hitGroupCap = groups.HitCap;

        var rows = OrderAndLimit(
            groups.Groups.Select(a => (new AggregationRow { Key = a.Key, Values = a.Snapshot(aggs), Service = a.Service }, a.Newest)),
            query.Limit, query.TiesByKey);

        string? reason =
            timedOut    ? "the query ran out of time — narrow the window or the filter" :
            hitScanCap  ? string.Create(CultureInfo.InvariantCulture, $"more than {scanBudget:N0} events matched — narrow the window or the filter") :
            hitGroupCap ? string.Create(CultureInfo.InvariantCulture, $"more than {AggregationParser.MaxGroups:N0} distinct groups — group by something coarser") :
            filter?.PartialReason;

        return new AggregationResult
        {
            KeyColumns    = keys.Select(k => k.Alias).ToArray(),
            ValueColumns  = aggs.Select(a => a.Alias).ToArray(),
            Rows          = rows,
            Scanned       = scanned,
            GroupsFound   = groups.Count,
            Partial       = reason is not null,
            PartialReason = reason,
        };
    }

    /// <summary>
    /// Biggest first, ties broken by the key so the answer is stable, then the caller's limit.
    /// ONE spelling of the row order, shared by the scan and the header scan — two orderings
    /// that were meant to agree would eventually stop agreeing.
    ///
    /// <para>Nothing here is the order the groups were MET in: rows taken off columns are not met
    /// newest first, so that order would be another for the same events once they are stored. Keys
    /// that read the same one after the other (<c>['a','bc']</c> and <c>['ab','c']</c>) are told
    /// apart part by part; where the keys may not have a say, the group with the newest event is
    /// first (<see cref="AggregationQuery.TiesByKey"/>).</para>
    /// </summary>
    private static AggregationRow[] OrderAndLimit(
        IEnumerable<(AggregationRow Row, (long Ticks, ulong Id) Newest)> rows, int limit, bool tiesByKey = true)
    {
        var ordered = rows.OrderByDescending(static r => r.Row.Values.Length > 0 ? r.Row.Values[0] ?? double.MinValue : 0d);
        ordered = tiesByKey
            ? ordered.ThenBy(static r => string.Concat(r.Row.Key), StringComparer.Ordinal).ThenBy(static r => r.Row.Key, PartByPart)
            : ordered.ThenByDescending(static r => r.Newest);
        return ordered.Take(limit).Select(static r => r.Row).ToArray();
    }

    /// <summary>The first part that differs decides; a value that is not there is before any that is.</summary>
    private static readonly Comparer<string?[]> PartByPart = Comparer<string?[]>.Create(static (a, b) =>
    {
        for (int i = 0; i < a.Length; i++)
            if (string.CompareOrdinal(a[i], b[i]) is var order && order != 0) return order;
        return 0;
    });

    /// <summary>
    /// The query's filter compiled, or null where it does not compile: the header road then declines, and the scan,
    /// which compiles it again, says why in the parser's words.
    /// </summary>
    private static CompiledFilter? TryCompile(string? filterText)
    {
        try { return CompiledFilter.Compile(filterText); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { return null; }
    }

    // ── The header-only shortcut ──────────────────────────────────────────────

    /// <summary>
    /// What the header scan can be asked to group by.
    ///
    /// <para>There is no <c>Service</c> member, and its absence is a correctness decision, not
    /// an omission — see <see cref="TryHeaderCountAsync"/>.</para>
    /// </summary>
    private enum HeaderGrouping { None, Level }

    /// <summary>
    /// Answers a <c>count(*)</c> whose grouping and where-clause live entirely in the event
    /// HEADER, without materialising a single <see cref="LogEvent"/>.
    ///
    /// <para><c>select count(*) group by @l</c> over a wide window used to run the full ordered
    /// k-way merge — every event decoded, its properties copied, its exception rebuilt — to look
    /// at three header columns: level, service and timestamp. The header aggregator behind
    /// <c>/api/events/counts</c> already reads exactly those three columns, in parallel across
    /// segments, and the alert evaluator already trusts <c>TryGetHeaderOnlyShape</c> to say when
    /// a filter is expressible that way. This routes the aggregation down the same road. The
    /// shape that motivated it, <c>group by @service</c>, is NOT one of them: it is
    /// declined for the reasons given below.</para>
    ///
    /// <para>DELIBERATELY NARROW; anything unrecognised returns null and the ordinary scan runs.
    /// Every aggregate must be <c>count(*)</c>, there may be at most one group key and it must
    /// be <c>@l</c>, and the filter must reduce to a header-only shape (which excludes any
    /// <c>@t</c> bound — those compile to a TimeCompareNode, which that shape rejects) that
    /// constrains NO level.</para>
    ///
    /// <para>A LEVEL IN THE WHERE-CLAUSE KEEPS THE SCAN ROAD, for the reason the alert evaluator
    /// gives in <c>LogValueAsync</c>: the header aggregator consults no index and decompresses
    /// every block of every segment in the window, while the scan gets an exact level hint and
    /// level-pure flushes leave it a small segment set. <c>where @l = 'Error'</c> over a day of a
    /// busy store would decode all the Information and Debug volume only to discard it, and on a
    /// store large enough to run out of time that turns a count the scan could give into a
    /// partial answer with no rows at all. The header road is taken exactly where the scan has
    /// nothing to narrow with.</para>
    ///
    /// <para>GROUPING BY <c>@service</c> (under any of its spellings) IS DECLINED, although it is the shape that would
    /// gain most, because the header aggregator cannot reproduce the scan's groups exactly and
    /// an aggregation is read as a fact. It keys services case-INSENSITIVELY and a series keeps
    /// whichever casing reached it first, which the aggregator's own contract admits can flap
    /// between refreshes as parallel workers merge in completion order; the scan road keys
    /// ordinally, so <c>Billing</c> and <c>billing</c> are two rows there and one
    /// nondeterministically-labelled row here. It also cannot tell an event with no service
    /// from one whose service is the empty string or literally <c>(unknown)</c> — all three
    /// collapse together. None of that matters to a volume chart, which is what the aggregator
    /// was built for; all of it matters to a table of counts by service. Grouping by
    /// <c>@l</c> has neither problem: the levels are a closed set of canonical spellings.</para>
    ///
    /// <para>A service EQUALITY in the where-clause is fine and is passed through, because the
    /// evaluator compares service names with <c>OrdinalIgnoreCase</c> too, and
    /// <c>IsUsableServiceLiteral</c> has already refused the empty and <c>(unknown)</c>
    /// literals before this is reached.</para>
    ///
    /// <para>ONE REMAINING DIFFERENCE FROM THE SCAN PATH, deliberate and in the direction of a
    /// better answer: this path reads the WHOLE window rather than the newest
    /// <see cref="MaxScanned"/> events, so a window that the scan would have reported as
    /// partial comes back complete — and it genuinely is.</para>
    /// </summary>
    private async Task<AggregationResult?> TryHeaderCountAsync(
        AggregationQuery query, CompiledFilter? filter, DateTimeOffset? fromUtc, DateTimeOffset? toUtc, CancellationToken ct)
    {
        if (headerScan is null) return null;

        var aggs = query.Aggregates;
        if (aggs.Count == 0) return null;
        for (int i = 0; i < aggs.Count; i++)
            if (aggs[i].Kind != AggregateKind.Count || aggs[i].Property is not null) return null;

        var keys = query.Keys;
        if (keys.Count > 1) return null;

        var grouping = HeaderGrouping.None;
        if (keys.Count == 1)
        {
            if (!BuiltinFields.TryResolve(keys[0].Property, out var field)) return null;
            if (field != BuiltinField.Level) return null;       // including @service — see above
            grouping = HeaderGrouping.Level;
        }

        // A level constraint declines: it is exactly what the scan's index hint narrows by, and
        // exactly what this road would have to decode the whole window to apply. A filter that
        // will not compile (null) is the scan path's error to report.
        if (filter is null || !filter.TryGetHeaderOnlyShape(out var levels, out string? service) || levels is not null)
            return null;

        LogVolumeCounts counts;
        try
        {
            // nBuckets = 1 with a one-second axis: every in-window event lands OUTSIDE the
            // single column, which is exactly right here — the aggregator counts totals before
            // it considers the axis, so the totals are exact and the per-bucket arrays (which
            // this path never reads) stay one long each.
            counts = await headerScan.AggregateLogVolumeAsync(
                fromUtc ?? DateTimeOffset.MinValue,
                toUtc   ?? DateTimeOffset.MaxValue,
                minBucket: 0, bucketSeconds: 1, nBuckets: 1,
                serviceFilter: service, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // A cancelled header road must NOT fall through to the scan road. Its
            // Parallel.ForEach throws on expiry and the counts its workers had already merged
            // die with it — and the scan road would then run with a token that is already
            // cancelled, yielding nothing. For a `count(*)` with no `group by` that road seeds
            // one group with a count of 0 up front and reports it: zero, presented as the
            // answer, after the server spent the whole budget computing a real number. It is
            // the very thing Accumulator.Snapshot refuses to do two screens down ("reporting 0
            // would be a number the data does not contain"), and it is a regression against the
            // pre-header-road behaviour, where the scan reported however many events it had
            // counted when the budget ran out — a floor, but a true one.
            //
            // So answer "timed out, with no rows" — the flag the client already renders as a
            // partial result, and no fabricated row underneath it. An OperationCanceledException
            // that is NOT this query's deadline still falls through, because then the scan road
            // has a live token and can genuinely answer.
            if (!ct.IsCancellationRequested) return null;

            return new AggregationResult
            {
                KeyColumns    = keys.Select(k => k.Alias).ToArray(),
                ValueColumns  = aggs.Select(a => a.Alias).ToArray(),
                Rows          = [],
                Scanned       = 0,
                GroupsFound   = 0,
                Partial       = true,
                PartialReason = "the query ran out of time — narrow the window or the filter",
            };
        }

        var rows = new List<AggregationRow>();
        switch (grouping)
        {
            case HeaderGrouping.Level:
                foreach (var l in counts.Levels)
                    rows.Add(Row([l.Name], l.Count, aggs.Count));
                break;

            default:
                // One row, even when the answer is zero — the same guarantee the scan path
                // makes by seeding its single group up front.
                rows.Add(Row([], counts.Total, aggs.Count));
                break;
        }

        bool hitGroupCap = rows.Count > AggregationParser.MaxGroups;
        if (hitGroupCap) rows.RemoveRange(AggregationParser.MaxGroups, rows.Count - AggregationParser.MaxGroups);

        // A segment the header scan could not read is left out of every count, and the scan
        // carries on — right for a volume chart, wrong for an answer read as a fact. The event
        // scan is no model to copy here: a torn BLOCK fails its query outright, but a file whose
        // header or footer SegmentReader.Open rejects is skipped by ScanSegmentAsync — named in
        // the server log once since #114, and still with nothing in the ANSWER to say so — and
        // its count comes back quietly low. That is the worst of the three outcomes, so this
        // road reports the total as the floor it is, whichever part of the file is torn.
        //
        // A segment a merge rewrote under the scan is left out too, for a different reason and
        // with its own words: nothing is damaged and nothing is logged above Debug, so pointing
        // the user at the server log would send them hunting for a fault that does not exist.
        // The merged output holds those events, and a rerun reads it. The unreadable reason wins
        // when both apply, since a rerun does not clear that one.
        string? reason =
            counts.SkippedSegments > 0
                ? string.Create(CultureInfo.InvariantCulture, $"{counts.SkippedSegments:N0} storage segment(s) in the window could not be read — the counts are a floor; the server log names the segments")
                : counts.MergedAwaySegments > 0
                    ? string.Create(CultureInfo.InvariantCulture, $"storage changed during the scan — a merge rewrote {counts.MergedAwaySegments:N0} segment(s) in the window before they were read, so the counts are a floor; run the query again")
                    : hitGroupCap
                        ? string.Create(CultureInfo.InvariantCulture, $"more than {AggregationParser.MaxGroups:N0} distinct groups — group by something coarser")
                        : null;

        return new AggregationResult
        {
            KeyColumns    = keys.Select(k => k.Alias).ToArray(),
            ValueColumns  = aggs.Select(a => a.Alias).ToArray(),
            Rows          = OrderAndLimit(rows.Select(static r => (r, default((long, ulong)))), query.Limit),
            Scanned       = counts.Scanned,
            GroupsFound   = rows.Count,
            Partial       = reason is not null,
            PartialReason = reason,
        };

        static AggregationRow Row(string?[] key, long count, int columns)
        {
            var values = new double?[columns];
            for (int i = 0; i < columns; i++) values[i] = count;   // every column is count(*)
            return new AggregationRow { Key = key, Values = values };
        }
    }

    /// <summary>
    /// The running state of one aggregation: its groups, and what it has read against its budget.
    /// The stream of events and the rows taken off columns (<see cref="ColumnRows"/>) both count
    /// here, one after the other on the scan's own thread, so a row is in the same group and
    /// against the same caps whichever way it came.
    /// </summary>
    private sealed class Tally
    {
        public readonly IReadOnlyList<GroupKeySpec>  Keys;
        public readonly IReadOnlyList<AggregateSpec> Aggregates;
        public readonly Func<AggregateSpec, object, bool>? Admits;

        public readonly GroupTable<Accumulator> Groups;
        public readonly int Budget;

        public long Scanned;
        public bool HitScanCap;

        /// <summary>Whether a group has to know its newest event: what puts rows alike in their first value in order.</summary>
        public readonly bool KeepsNewest;

        public Tally(AggregationQuery query, int budget)
        {
            Keys         = query.Keys;
            Aggregates   = query.Aggregates;
            Admits       = query.Admits;
            Budget       = budget;
            KeepsNewest  = !query.TiesByKey && Keys.Count > 0;

            // The service of a row has a say only where something tells the keys apart.
            var apart = query.Apart;
            Groups = new GroupTable<Accumulator>(
                Keys.Count,
                apart is null ? null : (i, part, _, service) => apart(Keys[i], part, service),
                (key, _, service) => new Accumulator(key, Aggregates.Count, apart is null ? null : service));
            if (Keys.Count == 0) Groups.Seed();
        }

        /// <summary>How many more events the budget has room for.</summary>
        public long Room => Budget - Scanned;

        /// <summary>Counts one more event as read; false, and the cap noted, when the budget is spent.</summary>
        public bool TryCount()
        {
            if (Scanned == Budget) { HitScanCap = true; return false; }
            Scanned++;
            return true;
        }
    }

    /// <summary>
    /// A group key has to be one value. Anything the decoder hands back as a CONTAINER — an
    /// array, a nested map, a byte string — is reported as absent rather than stringified:
    /// none of those types overrides ToString(), so every array collapsed to the single group
    /// "System.Object[]" and every nested object to a Dictionary type name, merging values
    /// that are not remotely equal and putting a .NET type into the public response. OTLP
    /// array attributes and destructured CLEF objects both arrive here.
    /// </summary>
    private static string? Stringify(object? v) => v switch
    {
        null                                 => null,
        string s                             => s,
        bool b                               => b ? "true" : "false",
        // Arrays, lists and maps — the decoder's object[] / Dictionary / byte[]. Matched by
        // IEnumerable rather than by type so a future decoder shape cannot slip past.
        System.Collections.IEnumerable       => null,
        IFormattable f                       => f.ToString(null, CultureInfo.InvariantCulture),
        _                                    => v.ToString(),
    };

    // ── Rows counted off a page's columns ────────────────────────────────────

    /// <summary>
    /// The rows of a page that match the where-clause for certain, counted without one of them
    /// being built: each key and each value read off the column the page keeps it in.
    ///
    /// <para>WHAT IS READ IS WHAT THE EVENT WOULD HAVE GIVEN. A key is the text
    /// <see cref="Stringify"/> makes of the value <see cref="FilterEvaluator.ReadProperty"/>
    /// returns for the built row, and a value is put to the aggregate as
    /// <see cref="Accumulator.Add"/> puts it; <see cref="ColumnSource"/> says how each kind of value
    /// keeps to that. A row with a value the columns do not hand out as one — a list, a nested
    /// map, a name the event has twice, an event the page keeps whole — is LEFT, and reaches the
    /// stream as an event like any row no page vouched for. So the two ways of counting never
    /// have to agree about anything hard: whatever is not plainly one value is counted the old way.</para>
    ///
    /// <para>The budget and the cap on groups are the stream's own (<see cref="Tally"/>). The rows
    /// come a page at a time and not newest first, so a scan that runs out of budget has counted
    /// two million matching events that are not exactly the newest two million — as partial an
    /// answer as before, and reported as one.</para>
    /// </summary>
    private sealed class ColumnRows : PageRowSink
    {
        private readonly Tally           _tally;
        private readonly ColumnSources   _sources;  // each property the aggregation reads, once
        private readonly ColumnSource[]  _keys;
        private readonly ColumnSource?[] _values;   // null for count(*)
        private readonly ColumnSource?   _service;  // the service of a row, where it tells the keys apart
        private bool _full;

        private ColumnRows(Tally tally, ColumnSources sources, ColumnSource[] keys, ColumnSource?[] values, ColumnSource? service)
        {
            _tally   = tally;
            _sources = sources;
            _keys    = keys;
            _values  = values;
            _service = service;
        }

        /// <summary>
        /// Null when a key or a value is something no column holds (<see cref="ColumnSource.TryCreate"/>):
        /// such an aggregation reads events, all of them.
        /// </summary>
        public static ColumnRows? TryCreate(Tally tally, bool apart)
        {
            var sources = new ColumnSources();

            var keys = new ColumnSource[tally.Keys.Count];
            for (int i = 0; i < keys.Length; i++)
            {
                if (sources.Find(tally.Keys[i].Property) is not { } source) return null;
                keys[i] = source;
            }

            var values = new ColumnSource?[tally.Aggregates.Count];
            for (int i = 0; i < values.Length; i++)
            {
                if (tally.Aggregates[i].Property is not { } property) continue;
                // The number an event's id is is none to add up, and the text it is read as here is one.
                if (tally.Aggregates[i].Kind != AggregateKind.Count
                    && BuiltinFields.TryResolve(property, out var field) && field == BuiltinField.EventId) return null;
                if ((values[i] = sources.Find(property)) is null) return null;
            }
            return new ColumnRows(tally, sources, keys, values, apart ? sources.Find(ClefFields.ServiceName) : null);
        }

        public override bool Full => _full;

        public override void Take(PageColumns page, Span<ulong> rows)
        {
            if (_full) return;

            // Nothing to read: every row is one more for every count(*), up to the budget.
            if (_sources.Count == 0)
            {
                long offered = 0;
                for (int w = 0; w < rows.Length; w++) offered += BitOperations.PopCount(rows[w]);

                long taken = Math.Min(offered, _tally.Room);
                if (taken > 0)
                {
                    _tally.Scanned += taken;
                    _tally.Groups.Key.Begin();
                    if (_tally.Groups.Of(ofSpan: false, null) is { } all)
                        for (int i = 0; i < _values.Length; i++) all.Count(i, taken);
                }
                if (taken < offered)
                {
                    // The rest are neither counted nor built: a full sink ends the read.
                    _tally.HitScanCap = true;
                    _full = true;
                    return;
                }
                rows.Clear();
                return;
            }

            _sources.Open(page);
            var ticks = _tally.KeepsNewest ? page.Timestamps : default;
            var ids   = _tally.KeepsNewest ? page.Ids : default;

            var aggregates = _tally.Aggregates;
            for (int w = 0; w < rows.Length; w++)
            {
                ulong bits = rows[w];
                while (bits != 0)
                {
                    int   row = (w << 6) + BitOperations.TrailingZeroCount(bits);
                    ulong bit = bits & (0UL - bits);
                    bits ^= bit;

                    // A value the columns do not hand out, in any column asked: the row is left,
                    // before anything is counted for it.
                    if (!_sources.Readable(row)) continue;

                    if (!_tally.TryCount())
                    {
                        _full = true;
                        return;
                    }
                    rows[w] &= ~bit;

                    _tally.Groups.Key.Begin();
                    foreach (var key in _keys) key.AppendKey(row, _tally.Groups.Key);
                    if (_tally.Groups.Of(ofSpan: false, _service?.TextOf(row)) is not { } group) continue;      // past the cap on groups: read, and in none
                    if (_tally.KeepsNewest) group.Seen(ticks[row], (ulong)ids[row]);

                    for (int i = 0; i < _values.Length; i++)
                    {
                        if (_values[i] is not { } value) { group.Count(i); continue; }
                        if (!value.Has(row)) continue;
                        if (aggregates[i].Kind == AggregateKind.Count) { group.Count(i); continue; }
                        if (_tally.Admits is { } admits && !admits(aggregates[i], value.ValueOf(row)!)) continue;
                        if (value.TryNumber(row, out double number)) group.Take(i, number);
                    }
                }
            }
        }
    }

    /// <summary>The number a value of <c>sum</c>, <c>min</c>, <c>max</c> or <c>avg</c> is; false for one that is none.</summary>
    internal static bool TryNumber(object v, out double d)
    {
        switch (v)
        {
            // Every case BREAKS rather than returning, so all of them go through the finite
            // check below. A `double` straight off the wire is the commonest way NaN gets
            // in, so the arm that returned early was the one that mattered most.
            case long l:    d = l; break;
            case int i:     d = i; break;
            case double x:  d = x; break;
            case float f:   d = f; break;
            case decimal m: d = (double)m; break;
            case bool b:    d = b ? 1 : 0; break;
            // TryParse accepts "NaN", "Infinity" and "-Infinity" — the likelier route in,
            // since a CLEF producer writes whatever its serialiser will emit.
            case string s:  if (!double.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out d)) return false;
                            break;
            default:        d = 0; return false;
        }

        // NOT A NUMBER IS NOT A VALUE. NaN compares false against everything, so it would
        // slip past `d < _mins[i]` while still bumping the count — and Snapshot, which
        // gates on the count, would hand back the double.MaxValue/MinValue seeds as if the
        // data contained them, with min above max. Infinity is worse: it poisons the sum,
        // and Utf8JsonWriter refuses to write it, from OUTSIDE the endpoint's try/catch
        // (Results.Json only builds the result; serialisation happens after the handler
        // returns), so the client would get an unlogged 500 with a half-written body.
        return double.IsFinite(d);
    }

    /// <summary>Per-group running state. One array per aggregate, no boxing of the running values.</summary>
    private sealed class Accumulator(string?[] key, int columns, string? service = null)
    {
        public string?[] Key     { get; } = key;
        public string?   Service { get; } = service;

        /// <summary>The time and the id of the newest of its events, where <see cref="Tally.KeepsNewest"/>.</summary>
        public (long Ticks, ulong Id) Newest { get; private set; } = (long.MinValue, 0);

        public void Seen(long ticks, ulong id)
        {
            if (ticks > Newest.Ticks || (ticks == Newest.Ticks && id > Newest.Id)) Newest = (ticks, id);
        }

        private readonly long[]   _counts = new long[columns];
        private readonly RunningSum[] _sums = new RunningSum[columns];
        private readonly double[] _mins   = Filled(columns, double.MaxValue);
        private readonly double[] _maxs   = Filled(columns, double.MinValue);

        private static double[] Filled(int n, double v)
        {
            var a = new double[n];
            Array.Fill(a, v);
            return a;
        }

        public void Add(LogEvent ev, IReadOnlyList<AggregateSpec> aggs, Func<AggregateSpec, object, bool>? admits)
        {
            for (int i = 0; i < aggs.Count; i++)
            {
                var spec = aggs[i];
                if (spec.Property is null) { _counts[i]++; continue; }   // count(*)

                object? raw = FilterEvaluator.ReadProperty(ev, spec.Property);
                if (raw is null) continue;                               // absent: contributes nothing

                if (spec.Kind == AggregateKind.Count) { _counts[i]++; continue; }
                if (admits is not null && !admits(spec, raw)) continue;   // see AggregationQuery.Admits
                if (!TryNumber(raw, out double d)) continue;             // sum('abc') is not an error, just no data

                Take(i, d);
            }
        }

        /// <summary><paramref name="events"/> more for a column that counts: <c>count(*)</c>, or a value that is there.</summary>
        public void Count(int i, long events = 1) => _counts[i] += events;

        /// <summary>A number for <c>sum</c>, <c>min</c>, <c>max</c> or <c>avg</c>: one <see cref="TryNumber"/> let through.</summary>
        public void Take(int i, double d)
        {
            _counts[i]++;
            _sums[i].Add(d);
            if (d < _mins[i]) _mins[i] = d;
            if (d > _maxs[i]) _maxs[i] = d;
        }

        public double?[] Snapshot(IReadOnlyList<AggregateSpec> aggs)
        {
            var values = new double?[aggs.Count];
            for (int i = 0; i < aggs.Count; i++)
            {
                // An empty group has no minimum and no average — reporting 0 would be a
                // number the data does not contain.
                values[i] = aggs[i].Kind switch
                {
                    AggregateKind.Count => _counts[i],
                    AggregateKind.Sum   => _counts[i] > 0 ? _sums[i].Value : null,
                    AggregateKind.Min   => _counts[i] > 0 ? _mins[i] : null,
                    AggregateKind.Max   => _counts[i] > 0 ? _maxs[i] : null,
                    AggregateKind.Avg   => _counts[i] > 0 ? _sums[i].Value / _counts[i] : null,
                    _                   => null,
                };

                // Belt and braces against a sum that overflowed to infinity on the way: a
                // value JSON cannot express must not reach the serialiser, which throws where
                // the endpoint cannot catch it.
                if (values[i] is { } v && !double.IsFinite(v)) values[i] = null;
            }
            return values;
        }
    }
}
