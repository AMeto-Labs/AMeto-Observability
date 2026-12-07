using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.Logging;
using Ameto.Tracing.Storage;
using Ameto.Tracing.TraceQL;

namespace Ameto.Alerts;

/// <summary>
/// Trace rules: a TraceQL rule — a filter, a measure, keys — read from its spans, or from the
/// per-service statistics when it is one they can answer and its spans cannot all be read; and a
/// rule saved before measures existed, read as it always was but for the corrections named on
/// <see cref="TraceLegacyAsync"/>.
/// </summary>
public sealed partial class AlertEvaluator
{
    /// <summary>The most spans one read of a trace rule takes, newest first: the N of "by the newest N spans".</summary>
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
    /// Where a trace rule's numbers come from — what its read does, so the editor can say so before
    /// reading: a rule the per-service statistics can answer (<see cref="AlertTraceQuery.ByStats"/>,
    /// or one saved before measures but for a mean) reads its spans, and the statistics when its read
    /// stops at its span limit, meets trace data the store cannot read, or runs out of time
    /// (<see cref="AlertReadRoad.SpansOrStats"/>); any other rule reads its spans. Null for a rule
    /// that is not a trace rule, or whose query does not build.
    /// </summary>
    public static AlertReadRoad? TraceRoadOf(AlertRule rule)
    {
        if (rule.Source != AlertSource.Trace) return null;
        if (!rule.IsTraceQuery) return LegacyNeedsSpans(rule) ? AlertReadRoad.Spans : AlertReadRoad.SpansOrStats;
        return AlertTraceQuery.TryBuild(rule.Filter, rule.Measure, rule.GroupBy, out var q, out _, out _)
            ? q!.ByStats ? AlertReadRoad.SpansOrStats : AlertReadRoad.Spans
            : null;
    }

    /// <summary>A trace rule saved before measures that only its spans can answer: a mean — the statistics keep no sum.</summary>
    private static bool LegacyNeedsSpans(AlertRule rule) => rule.TraceMetric == TraceMetricKind.AvgDurationMs;

    /// <summary>The most spans one read takes: <see cref="TraceSpanLimit"/>, as the engine bounds it.</summary>
    private int SpanLimit => Math.Clamp(TraceSpanLimit, 1, TraceQLExecutor.MaxAggregateSpans);

    /// <summary>The scan stopped at the span limit: it handed over as many spans as one read takes.</summary>
    private bool StoppedAtLimit(SpanAggregation read) => read.Truncated && read.SpansRead >= SpanLimit;

    /// <summary>
    /// The scan stopped short of the window, but not at its limit and not at data the store cannot
    /// read: at a segment it could not open right now — a compaction handing it over, a file another
    /// process held — which the store answers as "ask me again", going on to older segments.
    /// </summary>
    private bool AskAgain(SpanAggregation read) => read.Truncated && !read.Unreadable && read.SpansRead < SpanLimit;

    /// <summary>
    /// A span read a rule the statistics can answer turns to them for: none — it ran out of the
    /// rule's budget — or one that stopped at its span limit, or met trace data the store cannot
    /// read. Any other read is the rule's reading, whole or not: one whose scan stopped short at a
    /// segment it could not open, on the second ask as on the first (<see cref="AggregateSpansAsync"/>),
    /// is a sample of the window as any rule's would be, not a reason to change roads.
    /// </summary>
    private bool TurnsToStats([NotNullWhen(false)] SpanAggregation? read) =>
        read is null || read.Unreadable || StoppedAtLimit(read);

    /// <summary>
    /// A trace rule's reading: a TraceQL rule's (<see cref="TraceQueryAsync"/>), or a rule saved
    /// before measures existed (<see cref="TraceLegacyAsync"/>). Neither takes a search slot: the
    /// slots guard the log store, and a span read is bounded by its span limit and the rule's budget.
    /// </summary>
    private Task<AlertReading> TraceReadingAsync(
        AlertRule rule, DateTimeOffset from, DateTimeOffset to, DateTimeOffset readAt, CancellationToken ct, bool preview) =>
        rule.IsTraceQuery ? TraceQueryAsync(rule, from, to, readAt, ct, preview) : TraceLegacyAsync(rule, from, to, readAt, ct, preview);

    /// <summary>
    /// A TraceQL rule: its spans' measure, per group, read from the window's newest
    /// <see cref="TraceSpanLimit"/> spans.
    /// <list type="bullet">
    /// <item>A rule the per-service statistics can answer (<see cref="AlertTraceQuery.ByStats"/>)
    /// takes the spans' figures when the read took the whole window — exact at both of its edges —
    /// and the statistics' when it stopped at its limit, met data the store cannot read, or ran out
    /// of time (<see cref="TurnsToStats"/>, <see cref="StatsReadingAsync"/>).</item>
    /// <item>Any other read that stopped at its limit, or left part of the window's data unread —
    /// a segment it could not open on either ask, for any rule — is a sample
    /// (<see cref="AlertReading.Sampled"/>): its count is a floor and decides what a floor can; its
    /// error rate, percentiles, max and mean are those of the spans read, and decide
    /// (<see cref="UsableOnPartial"/>), as its note says (<see cref="SpanReading"/>).</item>
    /// </list>
    /// </summary>
    private async Task<AlertReading> TraceQueryAsync(
        AlertRule rule, DateTimeOffset from, DateTimeOffset to, DateTimeOffset readAt, CancellationToken ct, bool preview)
    {
        var built = TraceQueryOf(rule);
        if (built.Query is not { } q) return AlertReading.Failed(built.Error ?? "The rule's query could not be built.");

        var agg = q.ByStats && _traces is null
            ? null   // a host with no span store — a test's — has the statistics alone
            : await AggregateSpansAsync(rule, q.Predicate, from, to, q.Keys, ct, preview, statsAfter: q.ByStats).ConfigureAwait(false);
        if (q.ByStats && TurnsToStats(agg)) return await StatsReadingAsync(rule, q, from, to, agg, ct).ConfigureAwait(false);
        if (agg is null) return AlertReading.Expired();

        // Absent and complex both read as "no value" — as an array or a map does in a log group —
        // so two engine groups can be one alert group: their figures are summed before measuring.
        // So are a service's spellings (q.Folded), and a value and the cut form of it (AlertGroup.OfTrace).
        var merged = new Dictionary<AlertGroup, SpanFigures>();
        foreach (var g in agg.Groups)
        {
            var parts = new string?[g.Key.Count];
            for (int i = 0; i < parts.Length; i++) parts[i] = g.Key[i].Kind == SpanKeyKind.Value ? g.Key[i].Text : null;
            var group = AlertGroup.OfTrace(parts, q.Folded);
            if (!merged.TryGetValue(group, out var figures)) merged[group] = figures = new SpanFigures();
            figures.Add(g);
        }
        var groupValues = new List<AlertGroupValue>(merged.Count);
        foreach (var (group, figures) in merged) groupValues.Add(new AlertGroupValue(group, figures.Measure(q.Measure)));
        SortWorstFirst(groupValues, rule);

        return SpanReading(rule, groupValues, merged.Count + (agg.GroupsFound - agg.Groups.Count), agg, to, readAt, preview);
    }

    /// <summary>
    /// A rule the per-service statistics can answer, from them: its span read could not take the
    /// whole window — the window held more spans than one read takes, or trace data the read could
    /// not read, or the read ran out of the rule's budget. The statistics have no span limit, cost
    /// next to nothing, and decide as a whole read does — no sample's caveats; but a stored segment
    /// that overlaps the window counts whole, so at the window's edges their numbers run over the
    /// window's (<see cref="AlertReadRoad.Stats"/>). A service's group is the same group whatever
    /// spelling names it (<see cref="AlertTraceQuery.Folded"/>), so a rule that changes roads keeps its
    /// groups; it is named by the spelling the span read gave it, or — when there was no such read —
    /// the first the statistics met.
    /// </summary>
    /// <param name="read">The span read that could not take the window; null when it ran out of time.</param>
    private async Task<AlertReading> StatsReadingAsync(
        AlertRule rule, AlertTraceQuery q, DateTimeOffset from, DateTimeOffset to, SpanAggregation? read, CancellationToken ct)
    {
        var stats  = await _traceStats.GetAggregateStatsAsync(from, to, ct).ConfigureAwait(false);
        var values = new List<AlertGroupValue>();
        if (q.Keys.Count == 0)
        {
            var all = new SpanFigures();
            foreach (var s in stats)
                if (q.StatsService is null || s.ServiceName.Equals(q.StatsService, StringComparison.OrdinalIgnoreCase))
                    all.Add(s);
            if (all.Count > 0) values.Add(new AlertGroupValue(AlertGroup.None, all.Measure(q.Measure)));
        }
        else
        {
            // A service's spellings are one group, their figures summed before measuring — as the
            // span road sums the engine's groups of one alert group.
            var spelled = ServiceSpellings(read);
            var merged  = new Dictionary<AlertGroup, SpanFigures>();
            foreach (var s in stats)
            {
                if (s.SpanCount == 0) continue;
                if (q.StatsService is not null && !s.ServiceName.Equals(q.StatsService, StringComparison.OrdinalIgnoreCase)) continue;
                string name = spelled is not null && spelled.TryGetValue(s.ServiceName, out var seen) ? seen : s.ServiceName;
                var group = AlertGroup.OfTrace([name], AlertTraceQuery.ServiceFolded);
                if (!merged.TryGetValue(group, out var figures)) merged[group] = figures = new SpanFigures();
                figures.Add(s);
            }
            foreach (var (group, figures) in merged) values.Add(new AlertGroupValue(group, figures.Measure(q.Measure)));
        }
        SortWorstFirst(values, rule);
        return new AlertReading { Values = values, GroupsFound = values.Count, Road = AlertReadRoad.Stats };
    }

    /// <summary>
    /// The spelling a span read grouped each service under — the least it met, in ordinal order —
    /// looked up in any case, as the read and the statistics both fold it. Null when there is none.
    /// </summary>
    private static Dictionary<string, string>? ServiceSpellings(SpanAggregation? read)
    {
        if (read is null || read.Groups.Count == 0) return null;
        var spelled = new Dictionary<string, string>(read.Groups.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var g in read.Groups)
            if (g.Key.Count > 0 && g.Key[0].Kind == SpanKeyKind.Value && g.Key[0].Text is { } name)
                spelled[name] = name;
        return spelled;
    }

    /// <summary>
    /// A trace rule saved before measures existed: <see cref="AlertRule.Service"/> and
    /// <see cref="AlertRule.TraceMetric"/>, an empty window 0 — as it always was, but for three
    /// corrections:
    /// <list type="bullet">
    /// <item>it reads its spans, as a TraceQL rule the statistics can answer does
    /// (<see cref="TraceQueryAsync"/>), and the per-service statistics it always read only when that
    /// read cannot take the whole window: a window of up to <see cref="MaxTraceSpans"/> spans is exact
    /// at both of its edges, where the statistics count a stored segment that overlaps it whole;</item>
    /// <item>a rule that names no service reads EVERY service of the window — it read the first one
    /// the statistics listed, whichever that was;</item>
    /// <item><see cref="TraceMetricKind.AvgDurationMs"/> is the mean of the spans' durations — it
    /// was their median. The statistics keep no sum, so the mean is read from the spans alone: up to
    /// <see cref="MaxTraceSpans"/> of them, and in a window with more it is the mean of the newest
    /// that many, as the notification says.</item>
    /// </list>
    /// </summary>
    private async Task<AlertReading> TraceLegacyAsync(
        AlertRule rule, DateTimeOffset from, DateTimeOffset to, DateTimeOffset readAt, CancellationToken ct, bool preview)
    {
        bool needsSpans = LegacyNeedsSpans(rule);
        SpanPredicate predicate = string.IsNullOrEmpty(rule.Service)
            ? TruePredicate.Instance
            : new ServicePredicate(TraceQLOp.Eq, rule.Service);
        var agg = !needsSpans && _traces is null
            ? null   // a host with no span store — a test's — has the statistics alone
            : await AggregateSpansAsync(rule, predicate, from, to, [], ct, preview, statsAfter: !needsSpans).ConfigureAwait(false);

        if (needsSpans || !TurnsToStats(agg))
        {
            if (agg is null) return AlertReading.Expired();
            var figures = new SpanFigures();
            foreach (var g in agg.Groups) figures.Add(g);
            return SpanReading(rule, [new AlertGroupValue(AlertGroup.None, LegacyValue(rule, figures))], 1, agg, to, readAt, preview);
        }

        var stats = await _traceStats.GetAggregateStatsAsync(from, to, ct).ConfigureAwait(false);
        var all   = new SpanFigures();
        foreach (var s in stats)
            if (string.IsNullOrEmpty(rule.Service) || s.ServiceName.Equals(rule.Service, StringComparison.OrdinalIgnoreCase))
                all.Add(s);
        return new AlertReading
        {
            Values = [new AlertGroupValue(AlertGroup.None, LegacyValue(rule, all))], GroupsFound = 1, Road = AlertReadRoad.Stats,
        };
    }

    /// <summary>A rule saved before measures: its statistic, in its unit, from the spans or the statistics alike; an empty window 0, as it always was.</summary>
    private static double LegacyValue(AlertRule rule, SpanFigures f) => rule.TraceMetric switch
    {
        TraceMetricKind.ErrorRatePct  => f.Count > 0 ? (double)f.Errors / f.Count * 100.0 : 0,
        TraceMetricKind.SpanCount     => f.Count,
        TraceMetricKind.AvgDurationMs => f.Count > 0 ? f.Measure(AlertMeasureKind.Avg) : 0,
        TraceMetricKind.P95Ms         => HistogramBuckets.Percentile(f.Buckets, 0.95),
        TraceMetricKind.P99Ms         => HistogramBuckets.Percentile(f.Buckets, 0.99),
        _                             => HistogramBuckets.Percentile(f.Buckets, 0.50),   // P50Ms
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
    /// </summary>
    private async Task<SpanAggregation?> AggregateSpansAsync(
        AlertRule rule, SpanPredicate predicate, DateTimeOffset from, DateTimeOffset to,
        IReadOnlyList<SpanGroupKey> keys, CancellationToken ct, bool preview, bool statsAfter)
    {
        var traces = _traces ?? throw new InvalidOperationException("No trace store to read spans from.");
        using var budget = StartRuleBudget(ct);
        SpanAggregation? read = null;
        try
        {
            read = await Aggregate(budget.Token).ConfigureAwait(false);
            if (AskAgain(read))
            {
                try { read = await Aggregate(budget.Token).ConfigureAwait(false); }
                catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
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

        // The group limit is the span limit, so no group is dropped: the engine keeps the largest,
        // and a rule that fires below its threshold has its smallest for its worst. The worst are
        // picked here (SortWorstFirst), as a log rule picks them from its aggregation's groups.
        Task<SpanAggregation> Aggregate(CancellationToken token) => TraceQLExecutor.AggregateAsync(
            traces, predicate, from, to, keys, spanLimit: SpanLimit, groupLimit: SpanLimit, ct: token);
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
        bool unread  = agg.Unreadable || agg.Truncated && !atLimit;
        TimeSpan? covers = null, longest = null;
        if (atLimit)
        {
            var floor = DateTimeOffset.UnixEpoch.AddTicks(agg.ScanFloorNano / TimeSpan.NanosecondsPerTick);
            covers  = to - floor     > TimeSpan.Zero ? to - floor     : TimeSpan.Zero;
            longest = readAt - floor > TimeSpan.Zero ? readAt - floor : TimeSpan.Zero;
        }
        string? newest = atLimit
            ? $"only the newest {agg.SpansRead.ToString("N0", System.Globalization.CultureInfo.InvariantCulture)} spans of the window were read"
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
            SpansRead       = atLimit ? agg.SpansRead : null,
            SampleCovers    = covers,
            SampleLongestMs = longest?.TotalMilliseconds,
            Scanned         = agg.SpansRead,
            GroupsFound     = groupsFound,
            Road            = AlertReadRoad.Spans,
        };

        static string? Both(string? a, string? b) => a is null ? b : b is null ? a : $"{a}; {b}";
    }

    /// <summary>Says once a minute per rule that its span read ran out of time and the check passed it by.</summary>
    private void WarnOutOfTime(AlertRule rule)
    {
        var now = DateTimeOffset.UtcNow;
        if (_partialWarned.TryGetValue(rule.Id, out var last) && now - last < TimeSpan.FromMinutes(1)) return;
        _partialWarned[rule.Id] = now;
        _logger.LogWarning(
            "Alert rule {Rule} was not evaluated: reading its spans took longer than a rule may ({Budget}). "
          + "It keeps its state and nothing is sent; a narrower filter or a shorter window reads fewer spans. "
          + "Said at most once a minute per rule",
            rule.Id, RuleEvaluationBudget);
    }

    /// <summary>A group's span figures, summed from the statistics or from the span read: what every trace measure is computed from.</summary>
    private sealed class SpanFigures
    {
        public long   Count, Errors, MaxNanos;
        public double TotalNanos = double.NaN;   // NaN: the statistics keep no sum
        public readonly uint[] Buckets = new uint[HistogramBuckets.Count];

        public void Add(ServiceSegmentStats s)
        {
            Count  += s.SpanCount;
            Errors += s.ErrorCount;
            if (s.MaxDurationNanos > MaxNanos) MaxNanos = s.MaxDurationNanos;
            for (int i = 0; i < Buckets.Length; i++) Buckets[i] += s.Buckets[i];
        }

        public void Add(SpanGroupStats g)
        {
            Count  += g.Count;
            Errors += g.Errors;
            if (g.MaxDurationNanos > MaxNanos) MaxNanos = g.MaxDurationNanos;
            for (int i = 0; i < Buckets.Length; i++) Buckets[i] += g.Buckets[i];
            TotalNanos = (double.IsNaN(TotalNanos) ? 0 : TotalNanos) + g.TotalDurationNanos;
        }

        /// <summary>The measure, in its unit — spans, percent, ms. NaN when there is no span to compute it from.</summary>
        public double Measure(AlertMeasureKind kind)
        {
            if (kind == AlertMeasureKind.Count) return Count;
            if (Count == 0) return double.NaN;
            return kind switch
            {
                AlertMeasureKind.ErrorRate => Errors * 100.0 / Count,
                AlertMeasureKind.P50       => HistogramBuckets.Percentile(Buckets, 0.50),
                AlertMeasureKind.P95       => HistogramBuckets.Percentile(Buckets, 0.95),
                AlertMeasureKind.P99       => HistogramBuckets.Percentile(Buckets, 0.99),
                AlertMeasureKind.Max       => MaxNanos / 1_000_000.0,
                AlertMeasureKind.Avg       => TotalNanos / Count / 1_000_000.0,
                _                          => double.NaN,
            };
        }
    }
}
