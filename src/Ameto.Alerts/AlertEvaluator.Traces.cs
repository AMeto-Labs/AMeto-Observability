using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Ameto.Tracing.Storage;
using Ameto.Tracing.TraceQL;

namespace Ameto.Alerts;

/// <summary>
/// Trace rules: a TraceQL rule — a filter, a measure, keys — read from its spans or from the
/// per-service statistics, and a rule saved before measures existed, read as it always was but
/// for the two corrections named on <see cref="TraceLegacyAsync"/>.
/// </summary>
public sealed partial class AlertEvaluator
{
    /// <summary>The most spans one read of a trace rule takes, newest first: the N of "by the newest N spans".</summary>
    public const int MaxTraceSpans = 10_000;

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
    /// reading: a TraceQL rule's query decides (<see cref="AlertTraceQuery.ByStats"/>); a rule saved
    /// before measures reads the statistics but for a mean (<see cref="LegacyReadsSpans"/>). Null for a
    /// rule that is not a trace rule, or whose query does not build.
    /// </summary>
    public static AlertReadRoad? TraceRoadOf(AlertRule rule)
    {
        if (rule.Source != AlertSource.Trace) return null;
        if (!rule.IsTraceQuery) return LegacyReadsSpans(rule) ? AlertReadRoad.Spans : AlertReadRoad.Stats;
        return AlertTraceQuery.TryBuild(rule.Filter, rule.Measure, rule.GroupBy, out var q, out _, out _)
            ? q!.ByStats ? AlertReadRoad.Stats : AlertReadRoad.Spans
            : null;
    }

    /// <summary>A trace rule saved before measures reads its spans for a mean only: the statistics keep no sum.</summary>
    private static bool LegacyReadsSpans(AlertRule rule) => rule.TraceMetric == TraceMetricKind.AvgDurationMs;

    /// <summary>
    /// A trace rule's reading: a TraceQL rule's (<see cref="TraceQueryAsync"/>), or a rule saved
    /// before measures existed (<see cref="TraceLegacyAsync"/>). Neither takes a search slot: the
    /// slots guard the log store, and a span read is bounded by its span limit and the rule's budget.
    /// </summary>
    private Task<AlertReading> TraceReadingAsync(
        AlertRule rule, DateTimeOffset from, DateTimeOffset to, DateTimeOffset readAt, CancellationToken ct, bool preview) =>
        rule.IsTraceQuery ? TraceQueryAsync(rule, from, to, readAt, ct, preview) : TraceLegacyAsync(rule, from, to, readAt, ct, preview);

    /// <summary>
    /// A TraceQL rule: its spans' measure, per group. From the per-service statistics when the rule
    /// asks nothing they do not hold (<see cref="AlertTraceQuery.ByStats"/>), else from the window's
    /// newest <see cref="MaxTraceSpans"/> spans. A read that stopped there is a sample
    /// (<see cref="AlertReading.Sampled"/>): its count is a floor and decides what a floor can; its
    /// error rate, percentiles, max and mean are those of the spans read, and decide
    /// (<see cref="UsableOnPartial"/>), "by the newest N spans of the window".
    /// </summary>
    private async Task<AlertReading> TraceQueryAsync(
        AlertRule rule, DateTimeOffset from, DateTimeOffset to, DateTimeOffset readAt, CancellationToken ct, bool preview)
    {
        var built = TraceQueryOf(rule);
        if (built.Query is not { } q) return AlertReading.Failed(built.Error ?? "The rule's query could not be built.");

        if (q.ByStats)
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
                foreach (var s in stats)
                {
                    if (s.SpanCount == 0) continue;
                    if (q.StatsService is not null && !s.ServiceName.Equals(q.StatsService, StringComparison.OrdinalIgnoreCase)) continue;
                    var one = new SpanFigures();
                    one.Add(s);
                    values.Add(new AlertGroupValue(AlertGroup.Of([s.ServiceName]), one.Measure(q.Measure)));
                }
            }
            SortWorstFirst(values, rule);
            return new AlertReading { Values = values, GroupsFound = values.Count, Road = AlertReadRoad.Stats };
        }

        var agg = await AggregateSpansAsync(rule, q.Predicate, from, to, q.Keys, ct, preview).ConfigureAwait(false);
        if (agg is null) return AlertReading.Expired();

        // Absent and complex both read as "no value" — as an array or a map does in a log group —
        // so two engine groups can be one alert group: their figures are summed before measuring.
        var merged = new Dictionary<AlertGroup, SpanFigures>();
        foreach (var g in agg.Groups)
        {
            var parts = new string?[g.Key.Count];
            for (int i = 0; i < parts.Length; i++) parts[i] = g.Key[i].Kind == SpanKeyKind.Value ? g.Key[i].Text : null;
            var group = AlertGroup.Of(parts);
            if (!merged.TryGetValue(group, out var figures)) merged[group] = figures = new SpanFigures();
            figures.Add(g);
        }
        var groupValues = new List<AlertGroupValue>(merged.Count);
        foreach (var (group, figures) in merged) groupValues.Add(new AlertGroupValue(group, figures.Measure(q.Measure)));
        SortWorstFirst(groupValues, rule);

        return SpanReading(rule, groupValues, merged.Count + (agg.GroupsFound - agg.Groups.Count), agg, to, readAt, preview);
    }

    /// <summary>
    /// A trace rule saved before measures existed: <see cref="AlertRule.Service"/> and
    /// <see cref="AlertRule.TraceMetric"/>, from the per-service statistics, an empty window 0 —
    /// as it always was, but for two corrections:
    /// <list type="bullet">
    /// <item>a rule that names no service reads EVERY service of the window — it read the first one
    /// the statistics listed, whichever that was;</item>
    /// <item><see cref="TraceMetricKind.AvgDurationMs"/> is the mean of the spans' durations — it
    /// was their median. The statistics keep no sum, so the mean is read from the spans: up to
    /// <see cref="MaxTraceSpans"/> of them, and in a window with more it is the mean of the newest
    /// that many, as the notification says.</item>
    /// </list>
    /// </summary>
    private async Task<AlertReading> TraceLegacyAsync(
        AlertRule rule, DateTimeOffset from, DateTimeOffset to, DateTimeOffset readAt, CancellationToken ct, bool preview)
    {
        if (LegacyReadsSpans(rule))
        {
            SpanPredicate predicate = string.IsNullOrEmpty(rule.Service)
                ? TruePredicate.Instance
                : new ServicePredicate(TraceQLOp.Eq, rule.Service);
            var agg = await AggregateSpansAsync(rule, predicate, from, to, [], ct, preview).ConfigureAwait(false);
            if (agg is null) return AlertReading.Expired();

            var figures = new SpanFigures();
            foreach (var g in agg.Groups) figures.Add(g);
            double mean = figures.Count > 0 ? figures.Measure(AlertMeasureKind.Avg) : 0;   // an empty window: 0, as it always was
            return SpanReading(rule, [new AlertGroupValue(AlertGroup.None, mean)], 1, agg, to, readAt, preview);
        }

        var stats = await _traceStats.GetAggregateStatsAsync(from, to, ct).ConfigureAwait(false);
        var all   = new SpanFigures();
        foreach (var s in stats)
            if (string.IsNullOrEmpty(rule.Service) || s.ServiceName.Equals(rule.Service, StringComparison.OrdinalIgnoreCase))
                all.Add(s);

        double value = rule.TraceMetric switch
        {
            TraceMetricKind.ErrorRatePct => all.Count > 0 ? (double)all.Errors / all.Count * 100.0 : 0,
            TraceMetricKind.SpanCount    => all.Count,
            TraceMetricKind.P95Ms        => HistogramBuckets.Percentile(all.Buckets, 0.95),
            TraceMetricKind.P99Ms        => HistogramBuckets.Percentile(all.Buckets, 0.99),
            _                            => HistogramBuckets.Percentile(all.Buckets, 0.50),   // P50Ms
        };
        return new AlertReading
        {
            Values = [new AlertGroupValue(AlertGroup.None, value)], GroupsFound = 1, Road = AlertReadRoad.Stats,
        };
    }

    /// <summary>
    /// The span read of a trace rule, under the rule's budget. Null when the budget ran out: the
    /// read is then abandoned whole — a span scan says how far it got only when it stops by itself
    /// — and the check passes the rule by, as one with no search slot (<see cref="AlertReading.OutOfTime"/>).
    /// </summary>
    private async Task<SpanAggregation?> AggregateSpansAsync(
        AlertRule rule, SpanPredicate predicate, DateTimeOffset from, DateTimeOffset to,
        IReadOnlyList<SpanGroupKey> keys, CancellationToken ct, bool preview)
    {
        var traces = _traces ?? throw new InvalidOperationException("No trace store to read spans from.");
        using var budget = StartRuleBudget(ct);
        try
        {
            // The group limit is the span limit, so no group is dropped: the engine keeps the largest,
            // and a rule that fires below its threshold has its smallest for its worst. The worst are
            // picked here (SortWorstFirst), as a log rule picks them from its aggregation's groups.
            return await TraceQLExecutor.AggregateAsync(
                traces, predicate, from, to, keys,
                spanLimit: MaxTraceSpans, groupLimit: MaxTraceSpans, ct: budget.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            if (!preview) WarnOutOfTime(rule);
            return null;
        }
    }

    /// <summary>
    /// The reading of a span read: a sample (<see cref="AlertReading.Sampled"/>) when the scan stopped
    /// at its limit — every span of the window after the point it stopped at — or met trace data it
    /// could not read; its measures are those of the spans read, and its count a floor. A scan that
    /// stopped at its limit says how much of the window it covers, from that point to <paramref name="to"/>
    /// (<see cref="AlertReading.SampleCovers"/>), and how long a span it read can have run: from that
    /// point to <paramref name="readAt"/>, when the read was made (<see cref="AlertReading.SampleLongestMs"/>).
    /// </summary>
    private AlertReading SpanReading(
        AlertRule rule, List<AlertGroupValue> values, int groupsFound, SpanAggregation agg,
        DateTimeOffset to, DateTimeOffset readAt, bool preview)
    {
        TimeSpan? covers = null, longest = null;
        if (agg.Truncated)
        {
            var floor = DateTimeOffset.UnixEpoch.AddTicks(agg.ScanFloorNano / TimeSpan.NanosecondsPerTick);
            covers  = to - floor     > TimeSpan.Zero ? to - floor     : TimeSpan.Zero;
            longest = readAt - floor > TimeSpan.Zero ? readAt - floor : TimeSpan.Zero;
        }
        string? why = agg.Truncated
            ? $"only the newest {agg.SpansRead.ToString("N0", System.Globalization.CultureInfo.InvariantCulture)} spans of the window were read"
            : agg.Unreadable ? "part of the window's trace data could not be read" : null;
        if (why is not null && !preview)
            WarnPartialRead(rule, covers is { } c ? $"{why} — its last {AlertReading.Duration(c)}" : why, sampled: true);
        return new AlertReading
        {
            Values          = values,
            Partial         = why is not null,
            Sampled         = why is not null,
            PartialReason   = why,
            SpansRead       = agg.Truncated ? agg.SpansRead : null,
            SampleCovers    = covers,
            SampleLongestMs = longest?.TotalMilliseconds,
            Scanned         = agg.SpansRead,
            GroupsFound     = groupsFound,
            Road            = AlertReadRoad.Spans,
        };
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
