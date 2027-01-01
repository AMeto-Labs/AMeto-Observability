using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.Logging;
using Ameto.Tracing;
using Ameto.Tracing.Storage;
using Ameto.Tracing.TraceQL;

namespace Ameto.Alerts;

/// <summary>
/// Trace rules: a TraceQL rule — a filter, a measure, keys — read from the window's per-service
/// statistics when it is one they can answer and they vouch for the window, and from its spans
/// otherwise; and a rule saved before measures existed, read as it always was but for the
/// corrections named on <see cref="TraceLegacyAsync"/>.
/// </summary>
public sealed partial class AlertEvaluator
{
    /// <summary>
    /// The span limit of one read of a trace rule, newest first. A read that stops inside an instant
    /// takes up to as many again of it, and past those cuts it (<see cref="SpanScanFloor.InstantCut"/>):
    /// up to twice this many spans. The N of "by the newest N spans" is the count it took.
    /// </summary>
    public const int MaxTraceSpans = 10_000;

    /// <summary>
    /// The span limit a read takes: <see cref="MaxTraceSpans"/>. Internal and settable for tests only,
    /// as <see cref="RuleEvaluationBudget"/> is: a lower one sends a window of a few spans the way a
    /// window of more than 10 000 goes — to the statistics, for a rule they can answer — without
    /// writing 10 000 of them.
    /// </summary>
    internal int TraceSpanLimit { get; set; } = MaxTraceSpans;

    /// <summary>A TraceQL rule's query, built once per definition, or why it cannot be built.</summary>
    private sealed record BuiltTraceQuery(AlertTraceQuery? Query, string? Error);

    /// <summary>Bounded like <see cref="_logQueries"/>: keyed by caller-supplied text, and the preview mints new keys.</summary>
    private readonly ConcurrentDictionary<string, BuiltTraceQuery> _traceQueries = new();

    private BuiltTraceQuery TraceQueryOf(AlertRule rule)
    {
        if (_traceQueries.Count >= MaxCachedShapes) _traceQueries.Clear();
        return _traceQueries.GetOrAdd(GroupDefinition(rule), static (_, r) => BuildTraceQuery(r), rule);
    }

    private static BuiltTraceQuery BuildTraceQuery(AlertRule rule) =>
        AlertTraceQuery.TryBuild(rule.Filter, rule.Measure, rule.GroupBy, out var query, out var error, out _)
            ? new BuiltTraceQuery(query, null)
            : new BuiltTraceQuery(null, error);

    /// <summary>
    /// Where a trace rule's numbers come from — what its read does, so the editor can say so before reading: one that counts
    /// traces walks the list of them; a rule the per-service statistics can answer (<see cref="AlertTraceQuery.ByStats"/>, or
    /// one saved before measures but for a mean) reads them, and its spans when they cannot vouch for the window
    /// (<see cref="AlertReadRoad.StatsOrSpans"/>); any other rule reads its spans. Null for a rule that is not a trace rule, or
    /// whose query does not build.
    /// </summary>
    public static AlertReadRoad? TraceRoadOf(AlertRule rule)
    {
        if (rule.Source != AlertSource.Trace) return null;
        if (rule.IsTraceCount) return AlertReadRoad.Traces;
        if (!rule.IsTraceQuery) return LegacyNeedsSpans(rule) ? AlertReadRoad.Spans : AlertReadRoad.StatsOrSpans;
        return AlertTraceQuery.TryBuild(rule.Filter, rule.Measure, rule.GroupBy, out var q, out _, out _)
            ? q!.ByStats ? AlertReadRoad.StatsOrSpans : AlertReadRoad.Spans
            : null;
    }

    /// <summary>
    /// A trace rule saved before measures that only its spans answer: a mean. The statistics hold a
    /// sum of durations only where this release wrote them — a segment an older release wrote has
    /// none until it is rebuilt — so a mean is read from the spans alone, as for a TraceQL rule.
    /// </summary>
    private static bool LegacyNeedsSpans(AlertRule rule) => rule.TraceMetric == TraceMetricKind.AvgDurationMs;

    /// <summary>
    /// The span limit a read asks for: <see cref="TraceSpanLimit"/>, as the engine bounds it. A read cut
    /// inside an instant takes up to twice it (<see cref="TraceQLExecutor.MostAggregatedSpans"/>).
    /// </summary>
    private int SpanLimit => Math.Clamp(TraceSpanLimit, 1, TraceQLExecutor.MaxAggregateSpans);

    /// <summary>
    /// The scan stopped of itself above the window's start — at its span limit, or at the spans it may
    /// examine or its time (<see cref="SpanAggregation.StopCause"/>): what it read is the window's newest
    /// matching spans, every one above the point it stopped at — or at it, when it cut that instant.
    /// </summary>
    private static bool StoppedAtLimit(SpanAggregation read) => read.StopCause != SpanScanStop.None;

    /// <summary>
    /// The scan met a segment it could not open right now — a compaction handing it over, a file another
    /// process held — which the store answers as "ask me again" (<see cref="SpanAggregation.RetryAboveNano"/>),
    /// going on to older segments.
    /// </summary>
    private static bool AskAgain(SpanAggregation read) => read.RetryAboveNano is not null;

    /// <summary>
    /// A span read that gives a rule the statistics can answer back to them — read because they
    /// could not vouch for the window (<see cref="Vouches"/>): none — it ran out of the rule's budget —
    /// or one that stopped at its span limit, or met trace data the store cannot read. The statistics
    /// cover the whole window, saying what they could not vouch for; such a read covers less. Any
    /// other read is the rule's reading, whole or not: one whose scan stopped short at a segment it
    /// could not open, on the second ask as on the first (<see cref="AggregateSpansAsync"/>), is a
    /// sample of the window as any rule's would be, not a reason to change roads.
    /// </summary>
    private bool TurnsToStats([NotNullWhen(false)] SpanAggregation? read) =>
        read is null || read.Unreadable || StoppedAtLimit(read);

    /// <summary>
    /// Statistics that vouch for a rule's window: the whole of it read, and every span they counted
    /// of the service the rule reads — of every service, for a rule of all of them — placed by its own
    /// start. Part of the window unread belongs to no service in particular: what it held is unknown.
    /// </summary>
    private static bool Vouches(TraceStatsRead stats, string? service)
    {
        if (stats.Unreadable || service is null && stats.OutsideAtMost > 0) return false;
        foreach (var s in stats.Services)
            if (s.OutsideAtMost > 0 && (service is null || s.ServiceName.Equals(service, StringComparison.OrdinalIgnoreCase)))
                return false;
        return true;
    }

    /// <summary>
    /// A trace rule's reading: of one that counts traces (<see cref="TraceCountAsync"/>), a TraceQL rule's
    /// (<see cref="TraceQueryAsync"/>), or a rule saved before measures existed (<see cref="TraceLegacyAsync"/>).
    /// None takes a search slot: the slots guard the log store, a span read is bounded by its span limit,
    /// and what every one of them reads of the files by the rule's budget.
    /// </summary>
    private Task<AlertReading> TraceReadingAsync(
        AlertRule rule, DateTimeOffset from, DateTimeOffset to, DateTimeOffset readAt, CancellationToken ct, bool preview) =>
        rule.IsTraceCount   ? TraceCountAsync(rule, from, to, ct, preview)
        : rule.IsTraceQuery ? TraceQueryAsync(rule, from, to, readAt, ct, preview)
                            : TraceLegacyAsync(rule, from, to, readAt, ct, preview);

    /// <summary>
    /// How many traces the Traces page lists for the rule's search in the window, as the page's own read finds them
    /// (<see cref="ITraceSummaryProvider.CountTracesAsync"/>): every one of them, with no limit to their number.
    ///
    /// <para>NOT ALL OF A WINDOW MAY BE READ, for want of time or because some of the data cannot be. What was counted is then
    /// taken for the least there can be, and decides what such a number can (<see cref="UsableOnPartial"/>). Data that may be
    /// there on a second ask is asked for twice, both within the rule's budget, and the better answer is taken: a whole one, or
    /// the greater of two that are not.</para>
    ///
    /// <para>For want of time it is the least, whatever is asked for: a walk that is stopped has whole rows. Of a trace that has a
    /// part in data that cannot be read the row is made of the rest, as the page's own is, and it may be counted for what
    /// that part would have spoken against: a failure, where traces that are well are counted.</para>
    /// </summary>
    private async Task<AlertReading> TraceCountAsync(
        AlertRule rule, DateTimeOffset from, DateTimeOffset to, CancellationToken ct, bool preview)
    {
        // A save refuses such a search, so this is one that another build took.
        if (!rule.TraceSearch!.TryRead(out var filter, out string? refusal)) return AlertReading.Failed(refusal);
        var traces = _traceLists ?? throw new InvalidOperationException("No trace store to count traces in.");

        using var budget = StartRuleBudget(ct);
        var read = await traces.CountTracesAsync(filter, from, to, budget.Token, ct).ConfigureAwait(false);
        if (read.AskAgain && !read.Stopped)
        {
            try
            {
                var again = await traces.CountTracesAsync(filter, from, to, budget.Token, ct).ConfigureAwait(false);
                if (again.IsWhole || again.Traces > read.Traces) read = again;
            }
            catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
            {
                if (!preview)
                    _logger.LogWarning(ex,
                        "Alert rule {Rule}: its count of traces met trace data it could not open, and asked again; "
                      + "the second read failed, so the first one stands, with that data unread", rule.Id);
            }
        }
        if (read.IsWhole) return Reading(null);

        string why = (read.Stopped, IsUnread()) switch
        {
            (true, true) => $"{AlertReading.OutOfTimeReason}; {AlertReading.DataUnreadReason}",
            (true, _)    => AlertReading.OutOfTimeReason,
            _            => AlertReading.DataUnreadReason,
        };
        if (!preview) WarnPartialRead(rule, why, sampled: false);
        return Reading(why);

        AlertReading Reading(string? whyNotWhole) => new()
        {
            Values        = [new AlertGroupValue(AlertGroup.None, read.Traces)],
            GroupsFound   = 1,
            Partial       = whyNotWhole is not null,
            PartialReason = whyNotWhole,
            Sampled       = IsUnread(),
            UnreadData    = IsUnread(),
            Road          = AlertReadRoad.Traces,
        };

        bool IsUnread() => read.AskAgain || read.Unreadable;
    }

    /// <summary>
    /// A TraceQL rule: its spans' measure, per group.
    /// <list type="bullet">
    /// <item>A rule the per-service statistics can answer (<see cref="AlertTraceQuery.ByStats"/>)
    /// reads them first: every span that started in the window, with no span limit, at next to no
    /// cost. When they vouch for the window (<see cref="Vouches"/>) that is its reading, exact. When
    /// they do not, it reads its spans and takes that read when it took the window; when it did not
    /// — it stopped at its limit, met data the store cannot read, or ran out of time
    /// (<see cref="TurnsToStats"/>) — the statistics are its reading after all, deciding only what
    /// they can vouch for and saying the rest (<see cref="StatsReading"/>).</item>
    /// <item>Any other rule reads the window's newest <see cref="TraceSpanLimit"/> spans. A read that
    /// stopped at its limit, or left part of the window's data unread — a segment it could not open
    /// on either ask, for any rule — is a sample (<see cref="AlertReading.Sampled"/>): its count is a
    /// floor and decides what a floor can; its error rate, percentiles, max and mean are those of the
    /// spans read, and decide (<see cref="UsableOnPartial"/>), as its note says
    /// (<see cref="SpanReading"/>).</item>
    /// </list>
    /// </summary>
    private async Task<AlertReading> TraceQueryAsync(
        AlertRule rule, DateTimeOffset from, DateTimeOffset to, DateTimeOffset readAt, CancellationToken ct, bool preview)
    {
        var built = TraceQueryOf(rule);
        if (built.Query is not { } q) return AlertReading.Failed(built.Error ?? "The rule's query could not be built.");

        SpanAggregation? agg;
        try
        {
            if (q.ByStats)
            {
                var stats = await _traceStats.GetWindowStatsAsync(from, to, ct).ConfigureAwait(false);
                // A host with no span store — a test's — has the statistics alone.
                if (_traces is null || Vouches(stats, q.StatsService)) return StatsReading(rule, q, stats, preview);
                agg = await AggregateSpansAsync(rule, q.Predicate, from, to, q.Keys, ct, preview, statsAfter: true).ConfigureAwait(false);
                if (TurnsToStats(agg)) return StatsReading(rule, q, stats, preview, agg);
            }
            else
            {
                agg = await AggregateSpansAsync(rule, q.Predicate, from, to, q.Keys, ct, preview, statsAfter: false).ConfigureAwait(false);
                if (agg is null) return AlertReading.Expired();
            }
        }
        catch (TraceQLException ex) when (preview)
        {
            // THE FILTER'S OWN FAULT, MET WHILE IT RAN: a regular expression past its clock on one
            // value, or the read's matches past their budget (TraceQLMatchBudget) — a second ask's
            // included (AggregateSpansAsync). A preview and a history check say it as a reading's error,
            // its words naming the pattern, rather than failing whole with a 500: the preview as a 400
            // on `filter`; the history as `history.error` in its 200 when its newest point meets it, and
            // as where it stopped, after the newer points it read, when an older one does
            // (BacktestAsync). A scheduled check lets it through to its catch-all, `skipped: failed`
            // with these words (AlertSkip.Error) and a line in the log: a reading's error there is a
            // filter that does not parse and cannot fire until it is edited, and this one may answer over
            // the next window's spans.
            return AlertReading.Failed(ex.Message);
        }

        // Absent and complex both read as "no value" — as an array or a map does in a log group —
        // so two engine groups can be one alert group: their figures are summed before measuring.
        // So are a service's spellings (q.Folded), and a value and the cut form of it (AlertGroup.OfTrace).
        var merged = new Dictionary<AlertGroup, SpanFigures>();
        foreach (var g in agg.Groups)
        {
            var group = GroupOf(g, q.Folded);
            if (!merged.TryGetValue(group, out var figures)) merged[group] = figures = new SpanFigures();
            figures.Add(g);
        }
        var groupValues = new List<AlertGroupValue>(merged.Count);
        foreach (var (group, figures) in merged) groupValues.Add(new AlertGroupValue(group, figures.Measure(q.Measure)));
        SortWorstFirst(groupValues, rule);

        return SpanReading(rule, groupValues, merged.Count + (agg.GroupsFound - agg.Groups.Count), agg, to, readAt, preview);
    }

    /// <summary>
    /// The alert group of an engine group: its key values — absent and complex both "no value" — each
    /// cut and folded as <see cref="AlertGroup.OfTrace"/> does, so that every road names a group alike.
    /// </summary>
    private static AlertGroup GroupOf(SpanGroupStats g, bool[] folded)
    {
        var parts = new string?[g.Key.Count];
        for (int i = 0; i < parts.Length; i++) parts[i] = PartOf(g.Key[i]);
        return AlertGroup.OfTrace(parts, folded);
    }

    /// <summary>
    /// A key value as <see cref="AlertGroup.OfTrace"/> takes it. One the engine kept shortened — longer than
    /// <see cref="SpanKeyPart.MaxPartLength"/> — is cut here as a group cuts the whole value: its first
    /// <see cref="AlertGroup.KeptPrefixLength"/> characters and the engine's hash of the whole, which is the
    /// group's own (<see cref="SpanKeyPart.Hash"/>) — so the group the whole value names.
    /// </summary>
    internal static string? PartOf(SpanKeyPart part)
    {
        if (part.Kind != SpanKeyKind.Value) return null;
        if (!part.Shortened) return part.Text;
        string text = part.Text!;
        int cut = char.IsHighSurrogate(text[AlertGroup.KeptPrefixLength - 1]) ? AlertGroup.KeptPrefixLength - 1 : AlertGroup.KeptPrefixLength;
        return string.Concat(text.AsSpan(0, cut), "… #", part.Hash);
    }

    /// <summary>
    /// A rule the per-service statistics can answer, from them (<see cref="TraceStatsRead"/>): every
    /// span that started in the window, per service, with no span limit (<see cref="AlertReadRoad.Stats"/>).
    /// A service's group is the same group whatever spelling names it (<see cref="AlertTraceQuery.Folded"/>):
    /// its rows are summed before measuring, as the span road sums the engine's groups of one alert
    /// group, and it is named by the least of the spellings the statistics met, in ordinal order — as
    /// a span read names it among the spans it read — so a rule that changes roads keeps its groups.
    /// <list type="bullet">
    /// <item>Statistics that vouch for the window (<see cref="Vouches"/>) are a whole read, exact:
    /// nothing to say.</item>
    /// <item>Part of the window they could not read (<see cref="TraceStatsRead.Unreadable"/>): its
    /// spans are missing from the counts, not estimated, so the reading is partial as a span read that
    /// met data it could not read is (<see cref="AlertReading.UnreadData"/>) — a count a floor; an
    /// error rate, percentile or max that of the spans counted — and says so. A count's floor is never
    /// below what the span read that sent the rule here counted (<paramref name="spans"/>): each span
    /// it counted started in the window, of a group the statistics may not hold at all
    /// (<see cref="SpanFigures.Proven"/>) — which is in the reading then, with no value of any other
    /// measure. Nor has one they hold, every span counted of which may have started outside the
    /// window: the span read's spans of it may all be of the part they could not read
    /// (<see cref="SpanFigures.HoldsCounted"/>). Either is in the window with its value unknown: by
    /// its worst group, a rule waits for it unless a group with a value is past the threshold
    /// (<see cref="ValueOf"/>).</item>
    /// <item>Spans counted that may have started outside the window
    /// (<see cref="ServiceSegmentStats.OutsideAtMost"/>): each value is held only where the threshold
    /// lies outside what those spans allow (<see cref="BoundedValue"/>) — a count never below what the
    /// span read placed in the window — and the reading says how many they are
    /// (<see cref="AlertReading.OutsideAtMost"/>). A group whose every span counted may be one of them,
    /// and none of whose spans the span read placed in the window, may be missing from it
    /// (<see cref="AlertGroupValue.MayBeMissing"/>).</item>
    /// </list>
    /// </summary>
    private AlertReading StatsReading(AlertRule rule, AlertTraceQuery q, TraceStatsRead stats, bool preview, SpanAggregation? spans = null)
    {
        var merged = new Dictionary<AlertGroup, SpanFigures>();
        foreach (var s in stats.Services)
        {
            if (s.SpanCount == 0) continue;
            if (q.StatsService is not null && !s.ServiceName.Equals(q.StatsService, StringComparison.OrdinalIgnoreCase)) continue;
            var group = q.Keys.Count == 0 ? AlertGroup.None : AlertGroup.OfTrace([s.ServiceName], AlertTraceQuery.ServiceFolded);
            if (!merged.TryGetValue(group, out var figures)) merged[group] = figures = new SpanFigures();
            figures.Add(s);
        }
        // The span read that sent the rule here, filtered as the rule is and grouped by its keys — none,
        // or the service — placed each span it counted in the window by its start: a group's spans show
        // it there, whatever the measure, and are a floor under its count (SpanFigures.Proven). A group
        // the statistics do not hold is of the part of the window they could not read, when there is
        // one, and joins the reading — with no value but a count's floor. When they read the window
        // whole, it is of spans stored since they were read: not the window as they read it, and left out.
        if (spans is not null)
            foreach (var g in spans.Groups)
            {
                var group = GroupOf(g, q.Folded);
                if (!merged.TryGetValue(group, out var figures))
                {
                    if (!stats.Unreadable) continue;
                    merged[group] = figures = new SpanFigures();
                }
                figures.Proven += g.Count;
            }
        // A window that holds none of a group's spans reads as a whole read of it would. Split by its
        // groups, a rule reads a count of a group it tracks at 0, one it does not as no group, and any
        // other measure of the group as none. By its worst group, a window that may hold no group at all
        // holds a count of 0 (ValueOf) and no value of any other measure — but when another group is
        // surely in the window, it holds a group, and one that may be missing is no group there,
        // whatever the measure.
        var empty = !rule.IsPerGroup && merged.Values.Any(static f => !f.MayBeEmpty) ? EmptyWindow.Absent
            : q.Measure != AlertMeasureKind.Count ? EmptyWindow.NoValue
            : q.Keys.Count > 0 ? EmptyWindow.GroupCount : EmptyWindow.Zero;
        var  values  = new List<AlertGroupValue>(merged.Count);
        long outside = 0;
        foreach (var (group, figures) in merged)
        {
            outside += figures.Outside;
            values.Add(new AlertGroupValue(group,
                BoundedValue(rule, figures, figures.Measure(q.Measure), q.Measure, stats.Unreadable, empty))
                { MayBeMissing = figures.MayBeEmpty });
        }
        SortWorstFirst(values, rule);
        return StatsReadingOf(rule, values, stats.Unreadable, outside, preview);
    }

    /// <summary>
    /// What a window that holds no span of a group reads as (<see cref="BoundedValue"/>):
    /// what a whole read of such a window reads.
    /// </summary>
    private enum EmptyWindow
    {
        /// <summary>0: a count without keys, and any rule saved before measures existed.</summary>
        Zero,
        /// <summary>
        /// A count by keys. Split by its groups, a rule reads a group it tracks at 0
        /// (<see cref="GroupValue"/>) and one it does not as no group, not past the threshold. By its
        /// worst group, with no group surely in the window, the window may hold no group at all — a
        /// count of 0 (<see cref="ValueOf"/>) — and holds this one or not: past the threshold, it decides
        /// only if it is there. The value counted agrees with every case only where neither it nor 0 is
        /// past the threshold.
        /// </summary>
        GroupCount,
        /// <summary>
        /// No value, the state kept: a measure other than a count — of a rule without keys, of a group
        /// of a rule split by its groups, of a rule by its worst group with no group surely in the
        /// window — as a whole read that holds none of a group's spans, or none at all, holds none.
        /// </summary>
        NoValue,
        /// <summary>
        /// No group: of a rule by its worst group when another group is surely in the window. The
        /// window holds a group then, and the worst is that of the groups it holds: one that may be
        /// missing changes it only where it is past the threshold. Held where it is not — missing, it is
        /// no group; there, it is not past — and left undecided where it is.
        /// </summary>
        Absent,
    }

    /// <summary>
    /// The reading of a statistics read: whole and exact, or partial for the part of the window it
    /// could not read (<paramref name="unread"/>) — taken as a span read's unread data is — and saying
    /// how many of the spans it counted may have started outside the window (<paramref name="outside"/>).
    /// A check says either in the server log, once a minute per rule (<see cref="WarnStatsRead"/>).
    /// </summary>
    private AlertReading StatsReadingOf(AlertRule rule, List<AlertGroupValue> values, bool unread, long outside, bool preview)
    {
        var reading = new AlertReading
        {
            Values        = values,
            GroupsFound   = values.Count,
            Road          = AlertReadRoad.Stats,
            Partial       = unread,
            Sampled       = unread,
            UnreadData    = unread,
            PartialReason = unread ? AlertReading.DataUnreadReason : null,
            OutsideAtMost = outside,
        };
        if (!preview && reading.ReadNote is { } note) WarnStatsRead(rule, note, unread, outside > 0);
        return reading;
    }

    /// <summary>
    /// The value a statistics read holds for a group — or for a rule with none: as counted when every
    /// span it counted started in the window. When up to <see cref="SpanFigures.Outside"/> of them may
    /// have started outside it, the window's own value is known only between bounds
    /// (<see cref="SpanFigures.Bounds"/>) — and, when that many are all it counted and the span read
    /// placed no span of the group in the window, it may hold none (<paramref name="empty"/>). The
    /// value is held as counted where every value the window can have gives the verdict it gives: the
    /// threshold lies outside the bounds, and an empty window reads the same. It is NaN, no value,
    /// where they part: the group, or the rule, is left undecided, and a check says so
    /// (<c>skipped: partial</c>). Comparators are monotone, so the two bounds stand for every value
    /// between them.
    /// <para>On a read that missed part of the window (<paramref name="unread"/>) a count is held as
    /// its floor — what is left when every span that may have started outside did, and never less
    /// than the span read that sent the rule here counted (<see cref="SpanFigures.Proven"/>) — which
    /// decides what a floor can (<see cref="UsableOnPartial"/>), the spans of the part missed uncounted.
    /// Any other measure of a group the span read placed in the window is NaN when every span counted
    /// of it may have started outside — or none was counted: the group is there, but its spans there
    /// may all be of the part missed, and the spans counted say nothing of them
    /// (<see cref="SpanFigures.HoldsCounted"/>) — of a rule saved before measures too, whose window
    /// reads 0 only when it holds no span. Nor is it a group that may be missing
    /// (<paramref name="empty"/>): held where it is not past the threshold, it would be decided by
    /// spans that may all have started outside.</para>
    /// </summary>
    private static double BoundedValue(
        AlertRule rule, SpanFigures f, double counted, AlertMeasureKind kind, bool unread, EmptyWindow empty)
    {
        if (kind == AlertMeasureKind.Count && unread) return Math.Max(Math.Max(f.Count - f.Outside, 0), f.Proven);
        if (!f.MayBeEmpty && !f.HoldsCounted(unread)) return double.NaN;
        if (f.Outside == 0 || double.IsNaN(counted)) return counted;
        var (lo, hi) = f.Bounds(kind);
        if (double.IsNaN(lo) || double.IsNaN(hi)) return double.NaN;
        var (cmp, threshold) = (rule.EffectiveComparator, rule.EffectiveThreshold);
        bool past = Compare(lo, cmp, threshold);
        if (past != Compare(hi, cmp, threshold)) return double.NaN;
        if (f.MayBeEmpty && empty switch
            {
                EmptyWindow.Zero       => Compare(0, cmp, threshold) != past,
                EmptyWindow.GroupCount => past || Compare(0, cmp, threshold),
                EmptyWindow.Absent     => past,
                _                      => true,
            })
            return double.NaN;
        return counted;
    }

    /// <summary>
    /// Says once a minute per rule that its statistics did not vouch for its window, and what a check
    /// does with it: part of the window unread, as a span read's (<see cref="WarnPartialRead"/>);
    /// spans counted that may have started outside it — a value decided only where the threshold
    /// lies outside what they allow.
    /// </summary>
    private void WarnStatsRead(AlertRule rule, string why, bool unread, bool outside)
    {
        if (!outside) { WarnPartialRead(rule, why, sampled: true); return; }
        if (!PartialWarnDue(rule)) return;
        if (unread)
            _logger.LogWarning(
                "Alert rule {Rule} read only part of its window from the per-service statistics — {Why}. A count read so "
              + "is a floor and decides only what a floor can; an error rate, percentile or max is decided only where the "
              + "threshold lies outside what the spans counted allow, and left undecided where it lies within "
              + "(skipped: partial). Said at most once a minute per rule",
                rule.Id, why);
        else
            _logger.LogWarning(
                "Alert rule {Rule} read its window from the per-service statistics — {Why}. A value is decided only where "
              + "the threshold lies outside what those spans allow, and left undecided where it lies within "
              + "(skipped: partial). Said at most once a minute per rule",
                rule.Id, why);
    }

    /// <summary>
    /// A trace rule saved before measures existed: <see cref="AlertRule.Service"/> and
    /// <see cref="AlertRule.TraceMetric"/>, an empty window 0 — as it always was, but for three
    /// corrections:
    /// <list type="bullet">
    /// <item>it reads the window's per-service statistics as a TraceQL rule they can answer does
    /// (<see cref="TraceQueryAsync"/>): every span that started in the window — they counted a stored
    /// segment that overlapped it whole — and its spans when they cannot vouch for the window and one
    /// span read takes it;</item>
    /// <item>a rule that names no service reads EVERY service of the window — it read the first one
    /// the statistics listed, whichever that was;</item>
    /// <item><see cref="TraceMetricKind.AvgDurationMs"/> is the mean of the spans' durations — it
    /// was their median — read from the spans alone (<see cref="LegacyNeedsSpans"/>): up to
    /// <see cref="MaxTraceSpans"/> of them, and in a window with more it is the mean of the newest
    /// that many, as the notification says.</item>
    /// </list>
    /// </summary>
    private async Task<AlertReading> TraceLegacyAsync(
        AlertRule rule, DateTimeOffset from, DateTimeOffset to, DateTimeOffset readAt, CancellationToken ct, bool preview)
    {
        string? service = string.IsNullOrEmpty(rule.Service) ? null : rule.Service;
        SpanPredicate predicate = service is null ? TruePredicate.Instance : new ServicePredicate(TraceQLOp.Eq, service);

        SpanAggregation? agg;
        if (LegacyNeedsSpans(rule))
        {
            agg = await AggregateSpansAsync(rule, predicate, from, to, [], ct, preview, statsAfter: false).ConfigureAwait(false);
            if (agg is null) return AlertReading.Expired();
        }
        else
        {
            var stats = await _traceStats.GetWindowStatsAsync(from, to, ct).ConfigureAwait(false);
            // A host with no span store — a test's — has the statistics alone.
            if (_traces is null || Vouches(stats, service)) return LegacyStatsReading(rule, stats, service, preview);
            agg = await AggregateSpansAsync(rule, predicate, from, to, [], ct, preview, statsAfter: true).ConfigureAwait(false);
            if (TurnsToStats(agg)) return LegacyStatsReading(rule, stats, service, preview, agg);
        }

        var figures = new SpanFigures();
        foreach (var g in agg.Groups) figures.Add(g);
        return SpanReading(rule, [new AlertGroupValue(AlertGroup.None, LegacyValue(rule, figures))], 1, agg, to, readAt, preview);
    }

    /// <summary>
    /// A rule saved before measures, from the statistics: the services it names — every one, when it
    /// names none — summed, held as <see cref="StatsReading"/> holds a TraceQL rule's value, a count's
    /// floor never below the spans the span read that sent the rule here counted (<paramref name="spans"/>);
    /// an empty window 0. A window that span read placed spans in is not empty, though statistics that
    /// could not read part of it count none: any other statistic has no value then (<see cref="BoundedValue"/>).
    /// </summary>
    private AlertReading LegacyStatsReading(AlertRule rule, TraceStatsRead stats, string? service, bool preview, SpanAggregation? spans = null)
    {
        var all = new SpanFigures();
        foreach (var s in stats.Services)
            if (service is null || s.ServiceName.Equals(service, StringComparison.OrdinalIgnoreCase))
                all.Add(s);
        if (spans is not null)
            foreach (var g in spans.Groups) all.Proven += g.Count;   // of the service it names, or of every one
        double value = BoundedValue(rule, all, LegacyValue(rule, all), LegacyMeasure(rule), stats.Unreadable, EmptyWindow.Zero);
        return StatsReadingOf(rule, [new AlertGroupValue(AlertGroup.None, value)], stats.Unreadable, all.Outside, preview);
    }

    /// <summary>A rule saved before measures: its statistic, in its unit, from the spans or the statistics alike; an empty window 0, as it always was.</summary>
    private static double LegacyValue(AlertRule rule, SpanFigures f) => rule.TraceMetric switch
    {
        TraceMetricKind.ErrorRatePct  => f.Count > 0 ? (double)f.Errors / f.Count * 100.0 : 0,
        TraceMetricKind.SpanCount     => f.Count,
        TraceMetricKind.AvgDurationMs => f.Count > 0 ? f.Measure(AlertMeasureKind.Avg) : 0,
        TraceMetricKind.P95Ms         => f.Percentile(0.95),
        TraceMetricKind.P99Ms         => f.Percentile(0.99),
        _                             => f.Percentile(0.50),   // P50Ms
    };

    /// <summary>The measure a rule saved before measures reads from the statistics, for its bounds (<see cref="BoundedValue"/>).</summary>
    private static AlertMeasureKind LegacyMeasure(AlertRule rule) => rule.TraceMetric switch
    {
        TraceMetricKind.ErrorRatePct => AlertMeasureKind.ErrorRate,
        TraceMetricKind.SpanCount    => AlertMeasureKind.Count,
        TraceMetricKind.P95Ms        => AlertMeasureKind.P95,
        TraceMetricKind.P99Ms        => AlertMeasureKind.P99,
        TraceMetricKind.P50Ms        => AlertMeasureKind.P50,
        _                            => AlertMeasureKind.Avg,   // never read from the statistics: no bounds, so no value
    };

    /// <summary>
    /// The span read of a trace rule, under the rule's budget. Null when the budget ran out: the
    /// read is then abandoned whole — a span scan says how far it got only when it stops by itself.
    /// A rule the statistics can answer reads them instead (<paramref name="statsAfter"/>), and
    /// nothing is said; any other rule is passed by, as one with no search slot
    /// (<see cref="AlertReading.OutOfTime"/>), and the log says so.
    ///
    /// <para>A scan that stopped short at a segment it could not open right now (<see cref="AskAgain"/>)
    /// is read once more, under the same budget: the store's answer to such a segment is "ask me
    /// again", and the next read usually opens it. When the second read runs out of the budget, or
    /// fails, the first one stands; a failure is said in the log.</para>
    ///
    /// <para><b>Not the filter's own fault</b> (<see cref="TraceQLException"/>): a pattern past its
    /// clock on a value the first read did not reach goes up as it would from the first read — a
    /// preview's 400, a check's <c>skipped: failed</c> — and is no failure of the store's. The two
    /// reads are one query, so their matches are timed against one <see cref="TraceQLMatchBudget"/>:
    /// 5 s for both together, as docs/API.md says of a read.</para>
    /// </summary>
    private async Task<SpanAggregation?> AggregateSpansAsync(
        AlertRule rule, SpanPredicate predicate, DateTimeOffset from, DateTimeOffset to,
        IReadOnlyList<SpanGroupKey> keys, CancellationToken ct, bool preview, bool statsAfter)
    {
        var traces = _traces ?? throw new InvalidOperationException("No trace store to read spans from.");
        using var budget = StartRuleBudget(ct);
        var matches = new TraceQLMatchBudget();
        SpanAggregation? read = null;
        try
        {
            read = await Aggregate(budget.Token).ConfigureAwait(false);
            if (AskAgain(read))
            {
                try { read = await Aggregate(budget.Token).ConfigureAwait(false); }
                catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException or TraceQLException))
                {
                    if (!preview)
                        _logger.LogWarning(ex,
                            "Alert rule {Rule}: its span read stopped at trace data it could not open, and asked again; "
                          + "the second read failed, so the first one is read — with that data unread", rule.Id);
                }
            }
            return read;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            if (read is not null) return read;
            if (!preview && !statsAfter) WarnOutOfTime(rule);
            return null;
        }

        // The group limit is the most spans the read can fold — its span limit, and as many again of
        // the instant it stops at — so no group is dropped: the engine keeps the largest, and a rule
        // that fires below its threshold has its smallest for its worst. The worst are picked here
        // (SortWorstFirst), as a log rule picks them from its aggregation's groups.
        Task<SpanAggregation> Aggregate(CancellationToken token) => TraceQLExecutor.AggregateAsync(
            traces, predicate, from, to, keys, spanLimit: SpanLimit,
            groupLimit: TraceQLExecutor.MostAggregatedSpans(SpanLimit), matches: matches, ct: token);
    }

    /// <summary>
    /// The reading of a span read: a sample (<see cref="AlertReading.Sampled"/>) when the scan stopped
    /// at its limit — every span of the window after the point it stopped at — or did not read part
    /// of the window's data (<see cref="AlertReading.UnreadData"/>); its measures are those of the
    /// spans read, and its count a floor.
    /// <list type="bullet">
    /// <item>Only a scan that stopped at its limit is the window's newest spans: it says how many,
    /// how much of the window they cover, from the point it stopped at to <paramref name="to"/>
    /// (<see cref="AlertReading.SampleCovers"/>), and how long a span it read can have run: from that
    /// point to <paramref name="readAt"/>, when the read was made (<see cref="AlertReading.SampleLongestMs"/>).</item>
    /// <item>A scan that met a segment the store cannot read, or one it could not open on either ask,
    /// went on to the older segments: what it read is the window but that segment, so no time is said
    /// of it and no span it read is bounded — "part of the window's trace data could not be read".</item>
    /// <item>Both at once: both said.</item>
    /// </list>
    /// </summary>
    private AlertReading SpanReading(
        AlertRule rule, List<AlertGroupValue> values, int groupsFound, SpanAggregation agg,
        DateTimeOffset to, DateTimeOffset readAt, bool preview)
    {
        bool atLimit = StoppedAtLimit(agg);
        bool unread  = agg.Unreadable || agg.RetryAboveNano is not null;
        TimeSpan? covers = null, longest = null;
        if (atLimit)
        {
            var floor = DateTimeOffset.UnixEpoch.AddTicks(agg.StopFloorNano / TimeSpan.NanosecondsPerTick);
            covers  = to - floor     > TimeSpan.Zero ? to - floor     : TimeSpan.Zero;
            longest = readAt - floor > TimeSpan.Zero ? readAt - floor : TimeSpan.Zero;
        }
        string? newest = atLimit
            ? $"only the newest {agg.SpansMatched.ToString("N0", System.Globalization.CultureInfo.InvariantCulture)} spans of the window were read"
            : null;
        string? why = Both(newest, unread ? AlertReading.DataUnreadReason : null);
        if (why is not null && !preview)
            WarnPartialRead(rule,
                Both(newest is not null && covers is { } c ? $"{newest} — its last {AlertReading.Duration(c)}" : newest,
                     unread ? AlertReading.DataUnreadReason : null)!,
                sampled: true);
        return new AlertReading
        {
            Values          = values,
            Partial         = why is not null,
            Sampled         = why is not null,
            PartialReason   = why,
            UnreadData      = unread,
            SpansRead       = atLimit ? agg.SpansMatched : null,
            SampleCovers    = covers,
            SampleLongestMs = longest?.TotalMilliseconds,
            Scanned         = agg.SpansExamined,
            GroupsFound     = groupsFound,
            Road            = AlertReadRoad.Spans,
        };

        static string? Both(string? a, string? b) => a is null ? b : b is null ? a : $"{a}; {b}";
    }

    /// <summary>Says once a minute per rule that its span read ran out of time and the check passed it by.</summary>
    private void WarnOutOfTime(AlertRule rule)
    {
        if (!PartialWarnDue(rule)) return;
        _logger.LogWarning(
            "Alert rule {Rule} was not evaluated: reading its spans took longer than a rule may ({Budget}). "
          + "It keeps its state and nothing is sent; a narrower filter or a shorter window reads fewer spans. "
          + "Said at most once a minute per rule",
            rule.Id, RuleEvaluationBudget);
    }

    /// <summary>A group's span figures, summed from the statistics or from the span read: what every trace measure is computed from.</summary>
    private sealed class SpanFigures
    {
        public long   Count, Errors, MaxNanos, MinNanos = long.MaxValue;
        /// <summary>The spans' durations summed, for a mean: a span read's only — a mean is never read from the statistics.</summary>
        public double TotalNanos = double.NaN;
        public readonly uint[] Buckets = new uint[HistogramBuckets.Count];

        /// <summary>
        /// Of <see cref="Count"/>, how many may have started outside the window: a statistics read's
        /// <see cref="ServiceSegmentStats.OutsideAtMost"/>, summed. 0 for a span read, which places every
        /// span by its start.
        /// </summary>
        public long   Outside;

        /// <summary>
        /// How many spans of the group the span read that sent the rule to the statistics counted, by
        /// its own count — apart from <see cref="Count"/>: each started in the window. So the window
        /// holds the group (<see cref="MayBeEmpty"/>), and a count of it at least that many — the floor
        /// of a count read in part (<see cref="BoundedValue"/>), the low bound of one read whole
        /// (<see cref="Bounds"/>). They are not always among the spans counted
        /// (<see cref="HoldsCounted"/>): not a span of a part of the window the statistics could not
        /// read, nor one stored after they were read, which a span read made after them may count. Such
        /// a span may show a group the statistics read whole hold in the window while every span they
        /// counted of it started outside — its bounds still those of the spans they counted: a race over
        /// the time between the two reads, left as it is. 0 where there was no such read.
        /// </summary>
        public long   Proven;

        /// <summary>
        /// The window may hold no span of the group at all: every span counted may have started outside
        /// it, and the span read placed no span of the group in it. Otherwise the group is surely in
        /// the window (<see cref="Proven"/>) — but a measure other than a count is known from the spans
        /// counted only where one of them surely is (<see cref="HoldsCounted"/>).
        /// </summary>
        public bool   MayBeEmpty => Outside >= Count && Proven == 0;

        /// <summary>
        /// The window surely holds one of the spans counted, which the bounds of a measure stand on
        /// (<see cref="Bounds"/>): more were counted than may have started outside it, or the span read
        /// placed a span of the group in it while the statistics read the window whole — a span they
        /// counted, but for one stored between the two reads (<see cref="Proven"/>). When they could not
        /// read part of the window (<paramref name="unread"/>), the span read's spans may all be of that
        /// part, none of them counted: the group is in the window, and its value there is not known
        /// from the spans counted.
        /// </summary>
        public bool   HoldsCounted(bool unread) => Count > Outside || Proven > 0 && !unread;

        public void Add(ServiceSegmentStats s)
        {
            Count   += s.SpanCount;
            Errors  += s.ErrorCount;
            Outside += Math.Min(s.OutsideAtMost, s.SpanCount);
            if (s.MaxDurationNanos > MaxNanos) MaxNanos = s.MaxDurationNanos;
            if (s.SpanCount > 0 && s.MinDurationNanos < MinNanos) MinNanos = s.MinDurationNanos;
            for (int i = 0; i < Buckets.Length; i++) Buckets[i] += s.Buckets[i];
        }

        public void Add(SpanGroupStats g)
        {
            Count  += g.Count;
            Errors += g.Errors;
            if (g.MaxDurationNanos > MaxNanos) MaxNanos = g.MaxDurationNanos;
            if (g.MinDurationNanos < MinNanos) MinNanos = g.MinDurationNanos;
            for (int i = 0; i < Buckets.Length; i++) Buckets[i] += g.Buckets[i];
            TotalNanos = (double.IsNaN(TotalNanos) ? 0 : TotalNanos) + g.TotalDurationNanos;
        }

        /// <summary>The percentile of the spans' durations, in ms, between the shortest and the longest of them; 0 of none.</summary>
        public double Percentile(double p) => HistogramBuckets.Percentile(Buckets, p, MinNanos, MaxNanos);

        /// <summary>The measure, in its unit — spans, percent, ms. NaN when there is no span to compute it from.</summary>
        public double Measure(AlertMeasureKind kind)
        {
            if (kind == AlertMeasureKind.Count) return Count;
            if (Count == 0) return double.NaN;
            return kind switch
            {
                AlertMeasureKind.ErrorRate => Errors * 100.0 / Count,
                AlertMeasureKind.P50       => Percentile(0.50),
                AlertMeasureKind.P95       => Percentile(0.95),
                AlertMeasureKind.P99       => Percentile(0.99),
                AlertMeasureKind.Max       => MaxNanos / 1_000_000.0,
                AlertMeasureKind.Avg       => TotalNanos / Count / 1_000_000.0,
                _                          => double.NaN,
            };
        }

        /// <summary>
        /// The least and the most the measure can be over the spans counted that started in the window,
        /// when up to <see cref="Outside"/> of them may not have and the window holds one of them at least
        /// (<see cref="HoldsCounted"/>) — <see cref="MayBeEmpty"/> is the case of a window that may hold no
        /// span of the group at all. In the measure's unit; NaN for a measure with no bounds here — a
        /// mean, never read from the statistics.
        /// <list type="bullet">
        /// <item>A count: down to what is left when all of them go — or to what the span read placed in
        /// the window (<see cref="Proven"/>), when more — but not above the count: a span read made after
        /// the statistics may count spans stored since, which they do not, and the statistics stand.</item>
        /// <item>An error rate: down by as many errors as may go, up by as many of the rest.</item>
        /// <item>A percentile: removing r spans moves the k-th shortest of what is left between the
        /// k-th and the (k+r)-th shortest counted, so the percentile lies between the lower edge of
        /// the bucket of the one it falls on when all of them go and the upper edge of the bucket the
        /// most it can move up reaches (<see cref="PercentileBounds"/>) — each edge drawn in to the
        /// shortest and the longest counted, which no span that stays is outside of.</item>
        /// <item>The longest span: at most the longest counted, and at least the lower edge of the
        /// bucket of the longest that must stay, drawn in alike.</item>
        /// </list>
        /// </summary>
        public (double Low, double High) Bounds(AlertMeasureKind kind)
        {
            if (Count == 0) return (double.NaN, double.NaN);
            long gone = Math.Min(Outside, Count - 1);   // the window keeps one at least
            switch (kind)
            {
                case AlertMeasureKind.Count:
                    return (Math.Min(Math.Max(Math.Max(Count - Outside, Proven), 1), Count), Count);
                case AlertMeasureKind.ErrorRate:
                {
                    long errorsGone = Math.Min(gone, Errors), restGone = Math.Min(gone, Count - Errors);
                    return ((Errors - errorsGone) * 100.0 / (Count - errorsGone), Errors * 100.0 / (Count - restGone));
                }
                case AlertMeasureKind.P50: return PercentileBounds(0.50);
                case AlertMeasureKind.P95: return PercentileBounds(0.95);
                case AlertMeasureKind.P99: return PercentileBounds(0.99);
                case AlertMeasureKind.Max:
                {
                    long n = Bucketed;
                    double high = MaxNanos / 1_000_000.0;
                    if (n == 0) return (0, high);
                    double low = EdgesMs(BucketOf(n - Math.Min(Outside, n - 1))).Low;
                    return (Math.Min(low, high), high);
                }
                default:
                    return (double.NaN, double.NaN);
            }
        }

        /// <summary>
        /// The bounds of the p-th percentile as <see cref="HistogramBuckets.Percentile"/> computes it
        /// — over n spans, the ⌈p·n⌉-th shortest, interpolated within its bucket — of any n − r of the
        /// n counted, r up to <see cref="Outside"/> and n − r one at least. The rank ⌈p·(n − r)⌉ is
        /// least when r is most; the k-th shortest of what is left is at least the k-th counted; it is
        /// at most the (k + r)-th counted, and ⌈p·(n − r)⌉ + r is most when r is most too.
        ///
        /// <para>In the last bucket the upper bound is the longest span counted, not the edge: that bucket
        /// reaches twice its shortest span, and the shortest of what is left may be longer than the one
        /// counted — of a span of half an hour and one of a day, the day's alone.</para>
        /// </summary>
        private (double Low, double High) PercentileBounds(double p)
        {
            long n = Bucketed;
            if (n == 0) return (double.NaN, double.NaN);
            long gone  = Math.Min(Outside, n - 1);
            long least = Math.Max((long)Math.Ceiling(p * (n - gone)), 1);
            long most  = Math.Min(least + gone, n);
            int    last = BucketOf(most);
            double high = EdgesMs(last).High;
            if (last == HistogramBuckets.Count - 1) high = Math.Max(high, MaxNanos / 1_000_000.0);
            return (EdgesMs(BucketOf(least)).Low, high);
        }

        /// <summary>The spans the histogram holds: what a percentile is over.</summary>
        private long Bucketed
        {
            get
            {
                long n = 0;
                foreach (var b in Buckets) n += b;
                return n;
            }
        }

        /// <summary>The bucket of the k-th shortest span counted, k from 1.</summary>
        private int BucketOf(long k)
        {
            long seen = 0;
            for (int i = 0; i < Buckets.Length; i++)
            {
                seen += Buckets[i];
                if (seen >= k) return i;
            }
            return Buckets.Length - 1;
        }

        /// <summary>The edges <see cref="HistogramBuckets.Percentile"/> interpolates between in a bucket, in ms.</summary>
        private (double Low, double High) EdgesMs(int bucket) => HistogramBuckets.EdgesMs(bucket, MinNanos, MaxNanos);
    }
}
