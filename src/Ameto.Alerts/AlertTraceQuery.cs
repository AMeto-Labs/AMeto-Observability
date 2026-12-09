using Ameto.Tracing.TraceQL;

namespace Ameto.Alerts;

/// <summary>
/// A TraceQL rule as the Traces page would ask it: its filter parsed by the page's own parser
/// (<see cref="TraceQLParser"/>), its keys read by the engine's (<see cref="SpanGroupKey.Parse"/>),
/// its measure one of a trace rule's. Nothing here reads a filter or a key by rules of its own.
/// Built by the save — a rule that does not build is refused — and by the check, where a rule
/// saved under another build that no longer builds is an error in its state.
/// </summary>
public sealed class AlertTraceQuery
{
    private AlertTraceQuery(
        SpanPredicate predicate, SpanGroupKey[] keys, AlertMeasureKind measure, bool byStats, string? statsService)
    {
        Predicate = predicate; Keys = keys; Measure = measure; ByStats = byStats; StatsService = statsService;
        Folded = FoldedOf(keys);
    }

    private static bool[] FoldedOf(SpanGroupKey?[] keys) =>
        Array.Exists(keys, static k => k?.Field == SpanGroupField.Service)
            ? Array.ConvertAll(keys, static k => k?.Field == SpanGroupField.Service)
            : [];

    /// <summary>
    /// <see cref="Folded"/> of a rule's keys, read by themselves — the filter plays no part in it, so
    /// a restart folds the rows of a rule whose filter no longer parses as its read folded them. A key
    /// that does not parse folds nothing. It does not throw: a restart reads it as it starts.
    /// </summary>
    public static bool[] FoldedOf(string[]? groupBy)
    {
        var texts = groupBy ?? [];
        var keys  = new SpanGroupKey?[texts.Length];
        for (int i = 0; i < keys.Length; i++)
        {
            try { keys[i] = texts[i] is { } text ? SpanGroupKey.Parse(text) : null; }
            catch (Exception ex) when (ex is not OutOfMemoryException) { keys[i] = null; }
        }
        return FoldedOf(keys);
    }

    /// <summary>The filter, parsed: <see cref="TruePredicate"/> for an empty one, every span.</summary>
    public SpanPredicate                Predicate    { get; }
    public IReadOnlyList<SpanGroupKey>  Keys         { get; }
    public AlertMeasureKind             Measure      { get; }

    /// <summary>
    /// For each of <see cref="Keys"/>, whether its part folds case in a group's identity
    /// (<see cref="AlertGroup.OfTrace"/>): the service's, as the engine keys a service in any case. Empty
    /// when no key is the service. The read and a restart's restore of a group fold the same parts.
    /// </summary>
    public bool[]                       Folded       { get; }

    /// <summary>The fold of the one key of a rule the statistics read by service.</summary>
    internal static readonly bool[] ServiceFolded = [true];

    /// <summary>
    /// A rule the per-service statistics — the figures the Traces page's service table and Latency
    /// tab show — can answer: the filter is every span or one service, the keys none or the service,
    /// and the measure one they hold for every segment (not <see cref="AlertMeasureKind.Avg"/>: a
    /// segment an older release wrote keeps no sum of durations). It reads the window's statistics
    /// first (<see cref="Ameto.Tracing.ITraceStatsProvider.GetWindowStatsAsync"/>): every span that
    /// started in the window, with no span limit, at next to no cost — exact when they say so. When
    /// they cannot vouch for the window it reads its spans as every rule does
    /// (<see cref="TraceQLExecutor.AggregateAsync"/>, newest first, up to
    /// <see cref="AlertEvaluator.MaxTraceSpans"/>), and keeps the statistics, with what they could
    /// not vouch for said, only when that read cannot take the whole window.
    /// </summary>
    public bool                         ByStats      { get; }

    /// <summary>With <see cref="ByStats"/>, the one service the filter names; null for every service.</summary>
    public string?                      StatsService { get; }

    /// <summary>
    /// Builds the rule's query. False with the parser's message when it cannot be built;
    /// <paramref name="field"/> then names the part at fault: <c>filter</c>, <c>measure</c> or <c>groupBy</c>.
    /// </summary>
    public static bool TryBuild(
        string? filter, AlertMeasure? measure, string[]? groupBy,
        out AlertTraceQuery? query, out string? error, out string? field)
    {
        query = null;
        if (measure is null || !measure.IsTraceMeasure)
            return Fail("A trace rule measures count, errorRate, p50, p95, p99, max or avg.", "measure", out error, out field);
        if (!string.IsNullOrEmpty(measure.Property))
            return Fail("A trace rule's measure reads the spans' durations: it names no property.", "measure", out error, out field);

        SpanPredicate predicate;
        try { predicate = string.IsNullOrWhiteSpace(filter) ? TruePredicate.Instance : TraceQLParser.Parse(filter); }
        catch (TraceQLException ex) { return Fail(ex.Message, "filter", out error, out field); }

        var keyTexts = groupBy ?? [];
        if (keyTexts.Length > TraceQLExecutor.MaxAggregateKeys)
            return Fail($"A trace rule groups by at most {TraceQLExecutor.MaxAggregateKeys} keys.", "groupBy", out error, out field);
        var keys = new SpanGroupKey[keyTexts.Length];
        for (int i = 0; i < keys.Length; i++)
        {
            if (keyTexts[i] is not { } text) return Fail("Each key to group by is named: a key is null.", "groupBy", out error, out field);
            try { keys[i] = SpanGroupKey.Parse(text); }
            catch (TraceQLException ex) { return Fail($"'{text}': {ex.Message}", "groupBy", out error, out field); }
        }
        for (int i = 0; i < keys.Length; i++)
            for (int j = 0; j < i; j++)
                if (keys[i].Field == keys[j].Field && string.Equals(keys[i].Attribute, keys[j].Attribute, StringComparison.Ordinal))
                    return Fail($"'{keyTexts[j]}' and '{keyTexts[i]}' are the same key.", "groupBy", out error, out field);

        string? service = predicate is ServicePredicate { Op: TraceQLOp.Eq } sp ? sp.Value : null;
        bool byStats = (predicate is TruePredicate || service is not null)
            && measure.Kind != AlertMeasureKind.Avg
            && (keys.Length == 0 || (keys.Length == 1 && keys[0].Field == SpanGroupField.Service));

        query = new AlertTraceQuery(predicate, keys, measure.Kind, byStats, byStats ? service : null);
        error = null; field = null;
        return true;
    }

    private static bool Fail(string message, string part, out string? error, out string? field)
    {
        error = message; field = part;
        return false;
    }
}
