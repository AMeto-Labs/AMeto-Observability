using System.Globalization;
using System.Numerics;
using System.Text;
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
        var columns = executor is QueryExecutor ? ColumnRows.TryCreate(tally) : null;
        var events  = columns is not null
            ? ((QueryExecutor)executor).ExecuteAsync(request, columns, ct)
            : executor.ExecuteAsync(request, ct);

        await foreach (var ev in events.ConfigureAwait(false))
        {
            // Checked BEFORE accounting for this event, so `scanned` ends at the budget rather
            // than one past it, and a window holding exactly the budget is not called partial.
            if (!tally.TryCount()) break;

            // The key is built before the lookup, and probed as a SPAN, so a group that already
            // exists — which is the overwhelmingly common case — costs one dictionary probe and
            // no allocation at all.
            tally.Key.Build(ev);
            tally.Group(tally.Apart is null ? null : ev.ServiceName)?.Add(ev, aggs, query.Admits);
        }
        }
        catch (OperationCanceledException) { /* reported as partial below, like every other stop */ }

        bool timedOut    = ct.IsCancellationRequested;
        long scanned     = tally.Scanned;
        bool hitScanCap  = tally.HitScanCap;
        bool hitGroupCap = tally.HitGroupCap;

        var rows = OrderAndLimit(
            groups.Values.Select(a => new AggregationRow { Key = a.Key, Values = a.Snapshot(aggs), Service = a.Service }),
            query.Limit, query.TiesByKey);

        string? reason =
            timedOut    ? "the query ran out of time — narrow the window or the filter" :
            hitScanCap  ? $"more than {scanBudget:N0} events matched — narrow the window or the filter" :
            hitGroupCap ? $"more than {AggregationParser.MaxGroups:N0} distinct groups — group by something coarser" :
            null;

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
    /// </summary>
    private static AggregationRow[] OrderAndLimit(IEnumerable<AggregationRow> rows, int limit, bool tiesByKey = true) =>
        rows.OrderByDescending(r => r.Values.Length > 0 ? r.Values[0] ?? double.MinValue : 0d)
            .ThenBy(r => tiesByKey ? string.Concat(r.Key) : "", StringComparer.Ordinal)
            .Take(limit)
            .ToArray();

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
                ? $"{counts.SkippedSegments:N0} storage segment(s) in the window could not be read — the counts are a floor; the server log names the segments"
                : counts.MergedAwaySegments > 0
                    ? $"storage changed during the scan — a merge rewrote {counts.MergedAwaySegments:N0} segment(s) in the window before they were read, so the counts are a floor; run the query again"
                    : hitGroupCap
                        ? $"more than {AggregationParser.MaxGroups:N0} distinct groups — group by something coarser"
                        : null;

        return new AggregationResult
        {
            KeyColumns    = keys.Select(k => k.Alias).ToArray(),
            ValueColumns  = aggs.Select(a => a.Alias).ToArray(),
            Rows          = OrderAndLimit(rows, query.Limit),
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
    /// The group's identity, built ONCE per event into reusable storage.
    ///
    /// <para>The composite used to be a <c>string.Join</c> over a LINQ <c>Select</c> over a
    /// fresh <c>string?[]</c>, with a <c>char.ToString()</c> for every absent part — three to
    /// four heap objects per event, for a lookup that almost always finds a group that already
    /// exists. Here the parts land in a buffer owned by the aggregation, the composite is
    /// written into a second one, and the dictionary is probed through its span alternate
    /// lookup; nothing is allocated until a group is genuinely NEW, and then exactly once.</para>
    ///
    /// <para>The encoding is unchanged and load-bearing: the control characters the path
    /// encoding already relies on being absent from msgpack keys and values — U+0001 between
    /// parts, so <c>['a','b']</c> and <c>['ab']</c> stay different groups, and U+0002 for a
    /// value the event did not carry, so "absent" does not merge with the group whose value is
    /// genuinely the empty string.</para>
    /// </summary>
    private sealed class GroupKeyBuilder
    {
        private readonly IReadOnlyList<GroupKeySpec> _keys;
        private readonly int[] _starts;     // where each part begins in the buffer; -1 for an absent one
        private readonly int[] _lengths;
        private char[] _buffer = new char[256];
        private int    _length, _count;

        public GroupKeyBuilder(IReadOnlyList<GroupKeySpec> keys)
        {
            _keys    = keys;
            _starts  = new int[keys.Count];
            _lengths = new int[keys.Count];
        }

        /// <summary>The composite key of the parts given since <see cref="Begin"/>, and of what <see cref="TellApart"/> put behind them.</summary>
        public ReadOnlySpan<char> Composite => _buffer.AsSpan(0, _length);

        /// <summary>The key of <paramref name="ev"/>: each of its parts as the event holds it.</summary>
        public void Build(LogEvent ev)
        {
            Begin();
            for (int i = 0; i < _keys.Count; i++)
            {
                string? part = Stringify(FilterEvaluator.ReadProperty(ev, _keys[i].Property));
                if (part is not null) Part(part);
                else Absent();
            }
        }

        /// <summary>
        /// The current key in a row of <paramref name="service"/>: behind the parts the service, and behind that its
        /// length, so that no other parts and service read the same. The key itself stays as it was.
        /// </summary>
        public ReadOnlySpan<char> InRowOf(string? service)
        {
            int length = service is null ? 0 : service.Length + 1;      // none is not the empty one
            Span<char> dest = Room(length + 2);
            int at = _length;
            service.AsSpan().CopyTo(dest[at..]);
            at += service.AsSpan().Length;
            dest[at++] = (char)(length >> 16);
            dest[at++] = (char)length;
            return dest[..at];
        }

        /// <summary>
        /// After the parts, for each of them the marker and what else tells it apart in a row of the service
        /// (<see cref="AggregationQuery.Apart"/>). The parts a group is named by are not touched.
        /// </summary>
        /// <param name="parts">What <see cref="TakeParts"/> gave.</param>
        public void TellApart(string?[] parts, string? service, Func<GroupKeySpec, string, string?, string?> apart)
        {
            for (int i = 0; i < parts.Length; i++)
            {
                string more = parts[i] is { } part ? apart(_keys[i], part, service) ?? "" : "";
                Span<char> dest = Room(1 + more.Length);
                dest[_length++] = PropertyPath.IndexMarker;
                more.CopyTo(dest[_length..]);
                _length += more.Length;
            }
        }

        /// <summary>
        /// Starts a key whose parts are given one at a time, in <c>group by</c> order, by
        /// <see cref="Part"/> and <see cref="Absent"/>: for a reader that has the values and no
        /// event to read them from.
        /// </summary>
        public void Begin() => _length = _count = 0;

        public void Part(ReadOnlySpan<char> text)
        {
            Span<char> dest = Room(text.Length + 1);
            int at = _length;
            if (_count > 0) dest[at++] = PropertyPath.Separator;
            _starts[_count]    = at;
            _lengths[_count++] = text.Length;
            text.CopyTo(dest[at..]);
            _length = at + text.Length;
        }

        /// <summary>A part the event did not carry: one marker character, which no value is.</summary>
        public void Absent()
        {
            Span<char> dest = Room(2);
            int at = _length;
            if (_count > 0) dest[at++] = PropertyPath.Separator;
            _starts[_count++] = -1;
            dest[at++] = PropertyPath.IndexMarker;
            _length = at;
        }

        private Span<char> Room(int more)
        {
            if (_length + more > _buffer.Length)
                Array.Resize(ref _buffer, Math.Max(_length + more, _buffer.Length * 2));
            return _buffer;
        }

        /// <summary>
        /// The parts of the current key, copied out for a group that is being created: the
        /// buffer is reused for the next key, so the accumulator cannot hold it.
        /// </summary>
        public string?[] TakeParts()
        {
            if (_count == 0) return [];
            var parts = new string?[_count];
            for (int i = 0; i < parts.Length; i++)
                parts[i] = _starts[i] < 0 ? null : new string(_buffer, _starts[i], _lengths[i]);
            return parts;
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

        public readonly Dictionary<string, Accumulator> Groups = new(StringComparer.Ordinal);
        public readonly GroupKeyBuilder Key;
        public readonly int Budget;

        private readonly Dictionary<string, Accumulator>.AlternateLookup<ReadOnlySpan<char>> _byComposite;

        /// <summary>
        /// What tells the keys apart beside their values (<see cref="AggregationQuery.Apart"/>), null where nothing does.
        /// It is asked of a key and the service of its row, once for each two of them: <see cref="_byRow"/> has the group
        /// they came to — null for one past the cap on groups — and a row after the first costs one probe, as in a table
        /// whose keys nothing tells apart.
        /// </summary>
        public readonly Func<GroupKeySpec, string, string?, string?>? Apart;

        private readonly Dictionary<string, Accumulator?> _byRow = new(StringComparer.Ordinal);
        private readonly Dictionary<string, Accumulator?>.AlternateLookup<ReadOnlySpan<char>> _byRowKey;
        private int _remembered;

        /// <summary>Characters <see cref="_byRow"/> may take: a key may be a whole document. Of what is past it each row is asked again.</summary>
        public const int MostRemembered = 2_000_000;

        /// <summary>What an entry takes beside its text, in characters.</summary>
        private const int EntryOverhead = 40;

        public long Scanned;
        public bool HitScanCap, HitGroupCap;

        public Tally(AggregationQuery query, int budget)
        {
            Keys         = query.Keys;
            Aggregates   = query.Aggregates;
            Admits       = query.Admits;
            Budget       = budget;
            Apart        = query.Apart;
            Key          = new GroupKeyBuilder(Keys);
            _byComposite = Groups.GetAlternateLookup<ReadOnlySpan<char>>();
            _byRowKey    = _byRow.GetAlternateLookup<ReadOnlySpan<char>>();

            // A query with no `group by` asks one question and must get one answer, even when the
            // answer is zero. Seeding the single group here rather than discovering it from the
            // first event is the difference between "no errors" and "no result" — and the second
            // reads as a broken query.
            if (Keys.Count == 0)
                Groups.Add("", new Accumulator([], Aggregates.Count));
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

        /// <summary>
        /// The group of the key <see cref="Key"/> holds, in a row of <paramref name="service"/>, made if
        /// it is new. Null past the cap on distinct groups: the event was read, and is in no group.
        /// </summary>
        /// <param name="service">Has a say only where <see cref="Apart"/> does.</param>
        public Accumulator? Group(string? service)
        {
            if (Apart is not null) return GroupInRowOf(service, Apart);
            return _byComposite.TryGetValue(Key.Composite, out var acc) ? acc : New(null, null);
        }

        private Accumulator? GroupInRowOf(string? service, Func<GroupKeySpec, string, string?, string?> apart)
        {
            var row = Key.InRowOf(service);
            if (_byRowKey.TryGetValue(row, out var known)) return known;

            int     size = row.Length + EntryOverhead;
            string? kept = size <= MostRemembered - _remembered ? new string(row) : null;     // before the key is written on

            var parts = Key.TakeParts();
            Key.TellApart(parts, service, apart);
            if (!_byComposite.TryGetValue(Key.Composite, out var acc)) acc = New(parts, service);

            if (kept is not null)
            {
                _byRow.Add(kept, acc);
                _remembered += size;
            }
            return acc;
        }

        private Accumulator? New(string?[]? parts, string? service)
        {
            if (Groups.Count >= AggregationParser.MaxGroups) { HitGroupCap = true; return null; }

            var acc = new Accumulator(parts ?? Key.TakeParts(), Aggregates.Count, service);
            Groups.Add(new string(Key.Composite), acc);
            return acc;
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
    /// <see cref="Accumulator.Add"/> puts it; <see cref="Source"/> says how each kind of value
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
        private readonly Tally    _tally;
        private readonly Source[] _sources;      // each property the aggregation reads, once
        private readonly int[]    _keySource;    // for each key, its source
        private readonly int[]    _valueSource;  // for each aggregate, its source; -1 for count(*)
        private readonly Source?  _service;      // the service of a row, where it tells the keys apart
        private bool _full;

        private ColumnRows(Tally tally, Source[] sources, int[] keySource, int[] valueSource, Source? service)
        {
            _tally       = tally;
            _sources     = sources;
            _keySource   = keySource;
            _valueSource = valueSource;
            _service     = service;
        }

        /// <summary>
        /// Null when a key or a value is something no column holds: the timestamp or an id as
        /// text, a position in a list, a path that can only be walked. Such an aggregation reads
        /// events, all of them.
        /// </summary>
        public static ColumnRows? TryCreate(Tally tally)
        {
            var names   = new List<string>();
            var sources = new List<Source>();

            var keySource = new int[tally.Keys.Count];
            for (int i = 0; i < keySource.Length; i++)
                if ((keySource[i] = Find(tally.Keys[i].Property)) < 0) return null;

            var valueSource = new int[tally.Aggregates.Count];
            for (int i = 0; i < valueSource.Length; i++)
            {
                valueSource[i] = -1;
                if (tally.Aggregates[i].Property is { } property && (valueSource[i] = Find(property)) < 0) return null;
            }
            int service = tally.Apart is null ? -1 : Find(ClefFields.ServiceName);
            return new ColumnRows(tally, sources.ToArray(), keySource, valueSource, service < 0 ? null : sources[service]);

            int Find(string property)
            {
                int known = names.IndexOf(property);
                if (known >= 0) return known;

                Source? source = null;
                if (BuiltinFields.TryResolve(property, out var field))
                {
                    source = field switch
                    {
                        BuiltinField.Level           => new Source(Origin.Level, null, null),
                        BuiltinField.ServiceName     => new Source(Origin.Service, null, null),
                        BuiltinField.MessageTemplate => new Source(Origin.Template, null, null),

                        BuiltinField.ExceptionType         => new Source(Origin.Exception, null, null, ExceptionInfo.Field.Type),
                        BuiltinField.ExceptionMessage      => new Source(Origin.Exception, null, null, ExceptionInfo.Field.Message),
                        BuiltinField.ExceptionStack        => new Source(Origin.Exception, null, null, ExceptionInfo.Field.StackTrace),
                        BuiltinField.InnerExceptionType    => new Source(Origin.Exception, null, null, ExceptionInfo.Field.InnerType),
                        BuiltinField.InnerExceptionMessage => new Source(Origin.Exception, null, null, ExceptionInfo.Field.InnerMessage),
                        BuiltinField.ExceptionExists       => new Source(Origin.ExceptionPresence, null, null),

                        _                            => null,
                    };
                }
                else if (PageFilter.TryNameColumn(property, out byte[]? key, out byte[]? firstSegment))
                {
                    source = new Source(Origin.Property, key, firstSegment);
                }
                if (source is null) return -1;

                names.Add(property);
                sources.Add(source);
                return sources.Count - 1;
            }
        }

        public override bool Full => _full;

        public override void Take(PageColumns page, Span<ulong> rows)
        {
            if (_full) return;

            // Nothing to read: every row is one more for every count(*), up to the budget.
            if (_sources.Length == 0)
            {
                long offered = 0;
                for (int w = 0; w < rows.Length; w++) offered += BitOperations.PopCount(rows[w]);

                long taken = Math.Min(offered, _tally.Room);
                if (taken > 0)
                {
                    _tally.Scanned += taken;
                    _tally.Key.Begin();
                    if (_tally.Group(null) is { } all)
                        for (int i = 0; i < _valueSource.Length; i++) all.Count(i, taken);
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

            for (int i = 0; i < _sources.Length; i++) _sources[i].Open(page);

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
                    bool readable = true;
                    for (int i = 0; i < _sources.Length && readable; i++) readable = _sources[i].Readable(row);
                    if (!readable) continue;

                    if (!_tally.TryCount())
                    {
                        _full = true;
                        return;
                    }
                    rows[w] &= ~bit;

                    _tally.Key.Begin();
                    for (int k = 0; k < _keySource.Length; k++) _sources[_keySource[k]].AppendKey(row, _tally.Key);
                    if (_tally.Group(_service?.TextOf(row)) is not { } group) continue;      // past the cap on groups: read, and in none

                    for (int i = 0; i < _valueSource.Length; i++)
                    {
                        if (_valueSource[i] < 0) group.Count(i);
                        else _sources[_valueSource[i]].AddTo(group, i, aggregates[i], row, _tally.Admits);
                    }
                }
            }
        }
    }

    private enum Origin : byte { Level, Service, Template, Property, Exception, ExceptionPresence }

    /// <summary>
    /// One property an aggregation reads, as the open page holds it for every row: what kind of
    /// value, and the value. Each member below gives what the event path gives for the same row.
    ///
    /// <list type="bullet">
    ///   <item>The level is the name <c>ToSeqString</c> gives the level the row is built with; the
    ///         message template is the row's string, empty or not; the service is the row's
    ///         string, or NOTHING when the page holds none for it — a built row has null there.</item>
    ///   <item>A property that is not there, or is nil, is nothing: no key part, no value.</item>
    ///   <item>A text is decoded as the event's reader decodes it, once for each text of the page.</item>
    ///   <item>A number as a KEY is the text <see cref="IndexValueForms.WritePlainText(long, Span{char})"/>
    ///         writes, which is the invariant text <see cref="Stringify"/> makes of it; a bool is
    ///         <c>true</c> or <c>false</c>.</item>
    ///   <item>A VALUE is admitted by the same callback, handed the same object, and becomes a
    ///         number by <see cref="Accumulator.TryNumber"/>'s rules.</item>
    ///   <item>A field of the exception is the string <see cref="ExceptionInfo.ReadField"/> gives the
    ///         event, read off the same bytes (<see cref="ExceptionInfo.TryReadFieldUtf8"/>): nothing
    ///         for a row with no exception, and a row whose payload does not read is the event's.
    ///         Whether there is an exception is the bool <see cref="LogEvent.HasException"/> is.</item>
    /// </list>
    /// </summary>
    private sealed class Source(Origin origin, byte[]? key, byte[]? firstSegment, ExceptionInfo.Field field = default)
    {
        private const byte Decoded = 1, Parsed = 2, IsNumber = 4;
        private const int  LevelSlots = 256;

        private static readonly object BoxedTrue = true, BoxedFalse = false;

        private PageValueKind[] _kinds  = [];
        private long[]          _values = [];
        private PageText        _text;

        // One entry for each text of the page's column, filled as rows ask.
        private string?[] _slotText   = [];
        private double[]  _slotNumber = [];
        private byte[]    _slotState  = [];
        private int       _slots;

        private readonly char[] _digits = new char[IndexValueForms.MaxNumberTextChars];

        // A field of the exception is in no column. It is read off a row's payload when the row
        // is asked about — a row the filter did not pass is never read — and kept, as the
        // characters an event's string would have, until another row is asked about: a row is
        // asked whether it reads, then for its key, then for its values.
        private PageColumns?  _page;
        private int           _row = -1;
        private PageValueKind _rowKind;
        private char[]        _chars = [];
        private int           _charCount;

        public void Open(PageColumns page)
        {
            if (origin == Origin.Exception)
            {
                _page = page;
                _row  = -1;
                return;
            }

            int rows = page.RowCount;
            if (_kinds.Length < rows)
            {
                _kinds  = new PageValueKind[Math.Max(rows, 4096)];
                _values = new long[_kinds.Length];
            }
            var kinds  = _kinds.AsSpan(0, rows);
            var values = _values.AsSpan(0, rows);

            switch (origin)
            {
                case Origin.Level:
                {
                    // The level a row is built with is the column's number as the byte a level is.
                    var levels = page.Levels;
                    for (int r = 0; r < rows; r++) values[r] = (byte)(LogLevel)levels[r];
                    kinds.Fill(PageValueKind.Text);
                    _text  = default;
                    _slots = LevelSlots;
                    break;
                }

                case Origin.Service:
                case Origin.Template:
                    _text = origin == Origin.Service ? page.Services : page.Templates;
                    for (int r = 0; r < rows; r++) values[r] = _text.SlotOf(r);
                    kinds.Fill(PageValueKind.Text);
                    _slots = _text.Slots;
                    break;

                case Origin.ExceptionPresence:
                    for (int r = 0; r < rows; r++)
                        kinds[r] = ExceptionInfo.IsPresent(page.ExceptionOf(r).Span) ? PageValueKind.True : PageValueKind.False;
                    _text  = default;
                    _slots = 0;
                    break;

                default:
                    PageFilter.ReadColumn(page, key!, firstSegment, kinds, values, out _text);
                    _slots = _text.Slots;
                    break;
            }

            if (_slotState.Length < _slots)
            {
                int size = Math.Max(_slots, 256);
                _slotText   = new string?[size];
                _slotNumber = new double[size];
                _slotState  = new byte[size];
            }
            else
            {
                Array.Clear(_slotState, 0, _slots);
                Array.Clear(_slotText, 0, _slots);
            }
        }

        /// <summary>What <paramref name="row"/> holds: off the column, or — a field of the exception — off the row's payload.</summary>
        private PageValueKind KindOf(int row)
        {
            if (origin != Origin.Exception) return _kinds[row];
            if (row != _row) ReadException(row);
            return _rowKind;
        }

        /// <summary>
        /// The field of the exception of <paramref name="row"/>: nothing where the row has no
        /// exception or the field is not there, its characters where it reads, and
        /// <see cref="PageValueKind.Other"/> — the event's to read — where the payload does not.
        /// </summary>
        private void ReadException(int row)
        {
            _row = row;
            if (!ExceptionInfo.TryReadFieldUtf8(_page!.ExceptionOf(row), field, out var utf8, out bool isNull))
            {
                _rowKind = PageValueKind.Other;
                return;
            }
            if (isNull)
            {
                _rowKind = PageValueKind.Absent;
                return;
            }

            // The string a reader of the event decodes these bytes to; never more characters than bytes.
            if (_chars.Length < utf8.Length) _chars = new char[Math.Max(utf8.Length, Math.Max(256, _chars.Length * 2))];
            _charCount = Encoding.UTF8.GetChars(utf8, _chars);
            _rowKind   = PageValueKind.Text;
        }

        /// <summary>False for a row whose value the columns do not hand out: it is the event's to read.</summary>
        public bool Readable(int row) => KindOf(row) != PageValueKind.Other;

        /// <summary>The text of a row of kind <see cref="PageValueKind.Text"/>; null where the event has none.</summary>
        public string? TextOf(int row)
        {
            long slot = _values[row];
            if ((ulong)slot >= (ulong)_slots) throw new InvalidDataException("A page's row names a text its column does not have.");

            int s = (int)slot;
            if ((_slotState[s] & Decoded) == 0)
            {
                string? text;
                if (origin == Origin.Level) text = ((LogLevel)s).ToSeqString();
                else
                {
                    var utf8 = _text.Utf8(s);
                    text = origin == Origin.Service && utf8.IsEmpty ? null : Encoding.UTF8.GetString(utf8);
                }
                _slotText[s]   = text;
                _slotState[s] |= Decoded;
            }
            return _slotText[s];
        }

        /// <summary>The row's value as the next part of a group key.</summary>
        public void AppendKey(int row, GroupKeyBuilder to)
        {
            switch (KindOf(row))
            {
                case PageValueKind.Text:
                    if (origin == Origin.Exception) to.Part(_chars.AsSpan(0, _charCount));
                    else if (TextOf(row) is { } text) to.Part(text);
                    else to.Absent();
                    break;

                case PageValueKind.Integer:
                    to.Part(_digits.AsSpan(0, IndexValueForms.WritePlainText(_values[row], _digits)));
                    break;

                case PageValueKind.Double:
                    to.Part(_digits.AsSpan(0, IndexValueForms.WritePlainText(BitConverter.Int64BitsToDouble(_values[row]), _digits)));
                    break;

                case PageValueKind.True:  to.Part("true");  break;
                case PageValueKind.False: to.Part("false"); break;

                default: to.Absent(); break;        // not there, or nil
            }
        }

        /// <summary>The row's value put to aggregate <paramref name="i"/> of <paramref name="group"/>.</summary>
        public void AddTo(Accumulator group, int i, AggregateSpec spec, int row, Func<AggregateSpec, object, bool>? admits)
        {
            var     kind = KindOf(row);
            string? text = null;
            bool    ofException = origin == Origin.Exception;
            if (kind is PageValueKind.Absent or PageValueKind.Nil) return;
            if (kind == PageValueKind.Text && !ofException && (text = TextOf(row)) is null) return;

            if (spec.Kind == AggregateKind.Count) { group.Count(i); return; }

            // A field of the exception that is more than counted — admitted, summed, compared —
            // is asked about as the string the event gives: made here, for this one row.
            if (ofException) text = new string(_chars, 0, _charCount);

            if (admits is not null)
            {
                object raw = kind switch
                {
                    PageValueKind.Text    => text!,
                    PageValueKind.Integer => _values[row],
                    PageValueKind.Double  => BitConverter.Int64BitsToDouble(_values[row]),
                    PageValueKind.True    => BoxedTrue,
                    _                     => BoxedFalse,
                };
                if (!admits(spec, raw)) return;
            }

            double d;
            switch (kind)
            {
                case PageValueKind.Integer: d = _values[row]; break;
                case PageValueKind.True:    d = 1; break;
                case PageValueKind.False:   d = 0; break;

                case PageValueKind.Double:
                    d = BitConverter.Int64BitsToDouble(_values[row]);
                    if (!double.IsFinite(d)) return;
                    break;

                default:
                {
                    if (ofException)
                    {
                        if (!Accumulator.TryNumber(text!, out d)) return;
                        break;
                    }

                    // A text that reads as a number, asked once for each text of the page.
                    int s = (int)_values[row];
                    if ((_slotState[s] & Parsed) == 0)
                    {
                        bool number = Accumulator.TryNumber(text!, out double parsed);
                        _slotNumber[s] = parsed;
                        _slotState[s] |= number ? (byte)(Parsed | IsNumber) : Parsed;
                    }
                    if ((_slotState[s] & IsNumber) == 0) return;
                    d = _slotNumber[s];
                    break;
                }
            }
            group.Take(i, d);
        }
    }

    /// <summary>Per-group running state. One array per aggregate, no boxing of the running values.</summary>
    private sealed class Accumulator(string?[] key, int columns, string? service = null)
    {
        public string?[] Key     { get; } = key;
        public string?   Service { get; } = service;

        private readonly long[]   _counts = new long[columns];
        private readonly double[] _sums   = new double[columns];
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
            _sums[i] += d;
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
                    AggregateKind.Sum   => _counts[i] > 0 ? _sums[i] : null,
                    AggregateKind.Min   => _counts[i] > 0 ? _mins[i] : null,
                    AggregateKind.Max   => _counts[i] > 0 ? _maxs[i] : null,
                    AggregateKind.Avg   => _counts[i] > 0 ? _sums[i] / _counts[i] : null,
                    _                   => null,
                };

                // Belt and braces against a sum that overflowed to infinity on the way: a
                // value JSON cannot express must not reach the serialiser, which throws where
                // the endpoint cannot catch it.
                if (values[i] is { } v && !double.IsFinite(v)) values[i] = null;
            }
            return values;
        }

        public static bool TryNumber(object v, out double d)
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
    }
}
