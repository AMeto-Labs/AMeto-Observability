using System.Text.Json;
using System.Text.Json.Serialization;
using Ameto.Metrics;
using Ameto.Query.Filtering;
using Ameto.Tracing.TraceQL;

namespace Ameto.Alerts;

/// <summary>
/// A rule out of what a caller wrote (<see cref="AlertRuleRequest"/>), or what is wrong with it: one reading for a rule saved
/// on the Alerts page and for one an AI assistant proposes over MCP, so that what the page would refuse is refused there in
/// the same words.
/// </summary>
public static class AlertRuleReader
{
    /// <summary>Reads the channels of a rule whose definition holds; false with what is wrong with them.</summary>
    public delegate bool ChannelReader(out IReadOnlyList<AlertChannel> channels, out string? error);

    /// <param name="existing">The rule as it is stored, when one is saved over.</param>
    /// <param name="validateAll">Check the filter, measure and keys whether or not they changed —
    /// for a caller that acts on the rule as sent, not as stored.</param>
    /// <param name="channels">Where the rule is sent; null for a rule that has no channels.</param>
    /// <param name="field">The part of the rule an <paramref name="error"/> is about: <c>filter</c>,
    /// <c>traceSearch</c>, <c>measure</c>, <c>groupBy</c>, <c>metric</c>, <c>aggregation</c>, <c>quantile</c>, <c>labels</c>
    /// or <c>channels</c>.</param>
    public static bool TryRead(
        string? id, AlertRuleRequest req, AlertRule? existing, bool validateAll, ChannelReader? channels,
        out AlertRule rule, out string? error, out string? field)
    {
        field = null;
        req.Filter = FilterMeant(req, existing);

        var source = ParseEnum(req.Source, AlertSource.Log);
        bool filterChanged = validateAll || existing is null || existing.Source != source
            || !string.Equals(req.Filter ?? "", existing.Filter ?? "", StringComparison.Ordinal);

        AlertMeasure? measure = null;
        if (req.Measure is { } m)
        {
            if (!Enum.TryParse<AlertMeasureKind>(m.Kind, ignoreCase: true, out var kind) || !Enum.IsDefined(kind)
                || int.TryParse(m.Kind, out _))
            {
                rule  = null!;
                error = source == AlertSource.Trace
                    ? $"Unknown measure '{m.Kind}' — it is one of count, errorRate, p50, p95, p99, max and avg."
                    : $"Unknown measure '{m.Kind}' — it is one of count, countOf, sum, min, max and avg.";
                field = "measure";
                return false;
            }
            measure = new AlertMeasure { Kind = kind, Property = string.IsNullOrWhiteSpace(m.Property) ? null : m.Property.Trim() };
        }

        if (!TryReadTraceSearch(req, source, existing, measure, validateAll, out var search, out error, out field))
        {
            rule = null!;
            return false;
        }

        // A stored rule must stay editable even if a later parser refuses it — the first thing anyone
        // will want to do with it is turn it off. So a filter, measure and keys are held to the parser
        // only when they changed (or for the editor's validate call and the preview, which act on the
        // rule as sent).
        bool definitionChanged = filterChanged || existing is null || !SameMeasure(existing.Measure, measure)
            || !SameKeys(existing.GroupBy, req.GroupBy) || existing.PerGroup != req.PerGroup;

        bool ok = source switch
        {
            AlertSource.Trace when search is not null => true,
            AlertSource.Trace  => TraceDefinitionHolds(req, measure, definitionChanged, out error, out field),
            AlertSource.Metric => MetricDefinitionHolds(req, existing, measure, validateAll, out error, out field),
            _                  => LogDefinitionHolds(req, existing, measure, validateAll, filterChanged, out error, out field),
        };
        if (!ok)
        {
            rule = null!;
            return false;
        }

        IReadOnlyList<AlertChannel> built = [];
        if (channels is not null && !channels(out built, out error))
        {
            rule  = null!;
            field = "channels";
            return false;
        }

        error = null;
        bool deadMans = req.NoData && source == AlertSource.Log;
        rule  = new AlertRule
        {
            Id          = id ?? (string.IsNullOrEmpty(req.Id) ? Guid.NewGuid().ToString("N")[..8] : req.Id!),
            Name        = string.IsNullOrWhiteSpace(req.Name) ? "Unnamed" : req.Name!,
            Enabled     = req.Enabled,
            Severity    = ParseEnum(req.Severity, AlertSeverity.Warning),
            Source      = ParseEnum(req.Source, AlertSource.Log),
            // A dead-man's switch is stored as what it means, count < 1: a build that predates the
            // switch read its comparator and threshold, not the flag — rolled back to, it reads it right.
            Comparator  = deadMans ? AlertComparator.LessThan : ParseEnum(req.Comparator, AlertComparator.GreaterOrEqual),
            Threshold   = deadMans ? 1 : req.Threshold,
            Window      = TimeSpan.FromSeconds(req.WindowSeconds   > 0 ? req.WindowSeconds   : 300),
            For         = TimeSpan.FromSeconds(req.ForSeconds      > 0 ? req.ForSeconds      : 0),
            Cooldown       = TimeSpan.FromSeconds(req.CooldownSeconds > 0 ? req.CooldownSeconds : 900),
            RepeatInterval = TimeSpan.FromSeconds(req.RepeatSeconds > 0 ? req.RepeatSeconds : 0),
            EscalateAfter  = TimeSpan.FromSeconds(req.EscalateSeconds > 0 ? req.EscalateSeconds : 0),
            Filter      = search is null ? req.Filter : search.NearQuery(),
            TraceSearch = search,
            FilterBeforeEscapes = existing?.FilterBeforeEscapes is { } before && before != req.Filter ? before : null,
            NoData      = req.NoData,
            Measure     = search is null ? measure : new AlertMeasure { Kind = AlertMeasureKind.Count },
            PerGroup    = req.PerGroup,
            MaxGroups   = Math.Clamp(req.MaxGroups ?? AlertRule.DefaultMaxGroups, 1, AlertRule.MaxGroupsLimit),
            // Stored as the evaluator reads them: a metric's name without the spaces around it, an
            // aggregation in lower case — the editor's choices are lower case, and a rule saved through
            // the API as "Quantile" would otherwise come back to it as no choice at all.
            Metric      = req.Metric?.Trim(),
            Aggregation = req.Aggregation?.Trim().ToLowerInvariant(),
            Quantile    = req.Quantile,
            GroupBy     = req.GroupBy,
            Labels      = req.Labels,
            Service     = req.Service,
            TraceMetric = ParseEnum(req.TraceMetric, TraceMetricKind.ErrorRatePct),
            Channels    = built,
            Template    = req.Template,
        };
        return true;
    }

    /// <summary>
    /// The filter the caller means. One that read the rule before TraceQL's strings had escapes (#214) — a page
    /// left open over the upgrade, a script that puts the whole rule — sends the text it read, to turn the rule
    /// off as well: read by the rules of now, <c>"\d+"</c> would be refused, and <c>"C:\new"</c> saved as another
    /// filter, with nothing said. So that text is taken for the words the store reads it as, whatever the rule's
    /// filter is by now. A caller that knows the escapes says so
    /// (<see cref="AlertRuleRequest.StringEscapes"/>), and the same text is what it says: <c>"\\d+"</c>,
    /// typed over a rule that had it and asked for a backslash, is digits.
    /// </summary>
    public static string? FilterMeant(AlertRuleRequest req, AlertRule? existing) =>
        !req.StringEscapes && existing?.FilterBeforeEscapes is { } before && req.Filter == before
        && ParseEnum(req.Source, AlertSource.Log) == AlertSource.Trace
            ? TraceQLString.FromBeforeEscapes(before)
            : req.Filter;

    private static readonly JsonSerializerOptions TraceSearchJson =
        new(JsonSerializerDefaults.Web) { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };

    /// <summary>
    /// The search of a rule that counts traces; null for a rule that does not. It is read by the rules of the Traces page, and
    /// refused in their words.
    ///
    /// <para>A CALLER THAT SAYS NOTHING OF IT KEEPS THE ONE THAT IS STORED, when what it sends of the filter, the measure and
    /// the keys is what is stored too: a page left open over the upgrade, or a script from before it, puts the whole rule as it
    /// knows it, to turn it off as well. To say that there is none is to send <c>null</c>.</para>
    /// </summary>
    private static bool TryReadTraceSearch(
        AlertRuleRequest req, AlertSource source, AlertRule? existing, AlertMeasure? measure, bool validateAll,
        out AlertTraceSearch? search, out string? error, out string? field)
    {
        search = null; error = null; field = null;
        var stored = existing is { IsTraceCount: true } ? existing : null;
        if (req.TraceSearch.ValueKind == JsonValueKind.Null) return true;
        if (req.TraceSearch.ValueKind == JsonValueKind.Undefined)
        {
            // No filter and an empty one are the same: what is stored for a rule that counts every trace is the empty one.
            if (source == AlertSource.Trace && stored is not null && (req.Filter ?? "") == (stored.Filter ?? "")
                && SameMeasure(stored.Measure, measure) && req.GroupBy is not { Length: > 0 } && !req.PerGroup)
                search = stored.TraceSearch;
            return true;
        }

        if (source != AlertSource.Trace) return Refuse("Only a rule on traces has a traceSearch.", "traceSearch", out error, out field);
        AlertTraceSearch? asked;
        try { asked = req.TraceSearch.Deserialize<AlertTraceSearch>(TraceSearchJson); }
        catch (JsonException) { asked = null; }
        if (asked is null)
            return Refuse("A traceSearch has the fields of the Traces page and no other: service, name, status, minDurationMs, maxDurationMs "
                        + "and httpStatus, the durations in numbers and the rest in text.", "traceSearch", out error, out field);

        if (!validateAll && asked == stored?.TraceSearch)        search = asked;
        else if (asked.TryRead(out _, out string? refusal))      search = asked.Tidied();
        else return Refuse(refusal, "traceSearch", out error, out field);

        if (measure is { IsCount: false })
            return Refuse("A rule with a traceSearch counts traces: it has no other measure.", "measure", out error, out field);
        if (req.GroupBy is { Length: > 0 } || req.PerGroup)
            return Refuse("A rule that counts traces is not split by groups.", "groupBy", out error, out field);
        if (!string.IsNullOrWhiteSpace(req.Filter) && req.Filter != search.NearQuery() && req.Filter != stored?.Filter)
            return Refuse("A rule on traces has a filter or a traceSearch, not both.", "filter", out error, out field);
        return true;
    }

    /// <summary>No measure and a count are not the same: with a group-by, only the count makes groups (<see cref="AlertRule.IsPlainLogCount"/>).</summary>
    private static bool SameMeasure(AlertMeasure? a, AlertMeasure? b) =>
        (a is null) == (b is null)
        && (a is null || (a.Kind == b!.Kind && string.Equals(a.Property ?? "", b.Property ?? "", StringComparison.Ordinal)));

    private static bool SameKeys(string[]? a, string[]? b) => (a ?? []).SequenceEqual(b ?? [], StringComparer.Ordinal);

    private static bool SameLabels(Dictionary<string, string>? a, Dictionary<string, string>? b) =>
        (a?.Count ?? 0) == (b?.Count ?? 0)
        && (a is null || a.All(kv => b!.TryGetValue(kv.Key, out var v) && string.Equals(v, kv.Value, StringComparison.Ordinal)));

    /// <summary>
    /// A log rule: its filter compiles, and with a measure or groups its <c>select</c> parses
    /// (<see cref="AlertLogQuery.TryBuild"/>) — the Logs page's parser, held to the letter.
    /// </summary>
    private static bool LogDefinitionHolds(
        AlertRuleRequest req, AlertRule? existing, AlertMeasure? measure, bool validateAll, bool filterChanged,
        out string? error, out string? field)
    {
        // A rule is only as good as the query it counts. An unparseable filter was accepted,
        // stored, and then failed on every tick from then on — the evaluator logs a warning
        // per rule and carries on, so a rule that can NEVER fire is indistinguishable from
        // one that simply has not fired yet. Refuse it while someone is looking at it.
        //
        // Only when the filter CHANGED, though: a rule saved before this check exists and no
        // longer compiles must still be editable, and the first thing anyone will want to do
        // with it is turn it off. Refusing the whole upsert would leave it stuck on, firing
        // nothing, with no way to reach it but the database.
        if (filterChanged && AggregationParser.LooksLikeAggregation(req.Filter))
        {
            // An aggregation is a table, and a rule compares one value with a threshold. The
            // evaluator would read this as free text, match nothing, and give back a rule that
            // can never fire — which looks exactly like one that has not fired yet. Its parts
            // have places of their own: the where-clause here, the column in the measure, the
            // keys in the group-by (the draft endpoint takes a select apart into them).
            return Refuse("A rule's filter is the where-part of a query, so it cannot be an aggregation. " +
                          "Put the filter here and choose the measure and the group-by beside it.", "filter", out error, out field);
        }
        if (filterChanged && !string.IsNullOrWhiteSpace(req.Filter))
        {
            try { CompiledFilter.Compile(req.Filter); }
            catch (Exception ex) { return Refuse($"Invalid filter: {ex.Message}", "filter", out error, out field); }
        }

        // The measure and the groups. A log rule with either is read as the Logs page's select,
        // so it is held to the page's parser — the select it builds must parse, and parse back to
        // this filter, measure and keys (AlertLogQuery.TryBuild).
        var probe = new AlertRule
        {
            Id = "probe", Name = "probe", Source = AlertSource.Log, Filter = req.Filter, Measure = measure, GroupBy = req.GroupBy,
            PerGroup = req.PerGroup,
        };
        // A rule that starts to be read as a select — a measure or a split added to keys it
        // already had — is new to the parser even when its filter, measure and keys are not.
        bool definitionChanged = validateAll || existing is null || filterChanged || existing.Source != AlertSource.Log
            || !SameMeasure(existing.Measure, measure) || !SameKeys(existing.GroupBy, req.GroupBy)
            || existing.IsLogAggregation != probe.IsLogAggregation;
        if (probe.IsLogAggregation && definitionChanged
            && !AlertLogQuery.TryBuild(req.Filter, measure, req.GroupBy, out _, out _, out error, out field))
            return false;
        if (req.NoData && measure is { IsCount: false })
            return Refuse("The dead-man's switch fires when no event arrives, so its value is a count. "
                        + "Choose a count, or turn the switch off.", "measure", out error, out field);

        error = null; field = null;
        return true;
    }

    /// <summary>
    /// A trace rule. With a measure it is a TraceQL rule: its filter parsed by the Traces page's
    /// parser, its keys by the engine's, its measure one of a trace rule's (<see cref="AlertTraceQuery.TryBuild"/>).
    /// Without one it is the rule every trace rule was before — a service and a statistic — and a
    /// filter, keys or a split, which it would not read, are refused rather than stored to be ignored.
    /// </summary>
    private static bool TraceDefinitionHolds(
        AlertRuleRequest req, AlertMeasure? measure, bool definitionChanged, out string? error, out string? field)
    {
        if (!definitionChanged) { error = null; field = null; return true; }
        if (measure is null)
        {
            if (!string.IsNullOrWhiteSpace(req.Filter) || req.GroupBy is { Length: > 0 } || req.PerGroup)
                return Refuse("A trace rule with a filter, keys or a split by groups has a measure: "
                            + "count, errorRate, p50, p95, p99, max or avg.", "measure", out error, out field);
            error = null; field = null;
            return true;
        }
        return AlertTraceQuery.TryBuild(req.Filter, measure, req.GroupBy, out _, out error, out field);
    }

    /// <summary>
    /// A metric rule: an aggregation the metric engine has, a quantile in (0, 1] for a quantile,
    /// and every label and key named. The label filter's values are the engine's to compare
    /// (<c>MetricReader.LabelValueMatches</c>), as on the Metrics page; nothing here reads them.
    /// A measure is a log or trace rule's: a metric rule's is its aggregation.
    /// </summary>
    private static bool MetricDefinitionHolds(
        AlertRuleRequest req, AlertRule? existing, AlertMeasure? measure, bool validateAll,
        out string? error, out string? field)
    {
        bool changed = validateAll || existing is null || existing.Source != AlertSource.Metric
            || measure is not null
            // Trimmed on both sides: the save trims the name it stores, but a rule saved before it did
            // keeps its spaces, and a toggle of such a rule changes nothing of its definition. In any
            // case, as the engine finds a metric and as a rule's groups know their definition
            // (AlertEvaluator.GroupDefinition): a name written in another case is the same metric.
            || !string.Equals(req.Metric?.Trim() ?? "", existing.Metric?.Trim() ?? "", StringComparison.OrdinalIgnoreCase)
            || !string.Equals(req.Aggregation ?? "", existing.Aggregation ?? "", StringComparison.OrdinalIgnoreCase)
            || req.Quantile != existing.Quantile || req.PerGroup != existing.PerGroup
            || !SameKeys(existing.GroupBy, req.GroupBy) || !SameLabels(existing.Labels, req.Labels);
        if (!changed) { error = null; field = null; return true; }

        if (measure is not null)
            return Refuse("A metric rule measures by its aggregation — rate, avg, max and the rest — not by a measure.",
                "measure", out error, out field);
        // A rule saved with no metric before this was checked keeps being toggled: only a new or
        // changed definition is held to it.
        if (string.IsNullOrWhiteSpace(req.Metric))
            return Refuse("A metric rule names the metric it reads.", "metric", out error, out field);
        var agg = MetricAggregation.Last;
        if (!string.IsNullOrWhiteSpace(req.Aggregation)
            && (!Enum.TryParse(req.Aggregation, ignoreCase: true, out agg) || !Enum.IsDefined(agg) || int.TryParse(req.Aggregation, out _)))
            return Refuse($"Unknown aggregation '{req.Aggregation}' — it is one of "
                        + string.Join(", ", Enum.GetNames<MetricAggregation>().Select(n => n.ToLowerInvariant())) + ".",
                "aggregation", out error, out field);
        if (agg == MetricAggregation.Quantile && req.Quantile is not (> 0 and <= 1))
            return Refuse("A quantile is a number above 0 and up to 1 — 0.95 for p95.", "quantile", out error, out field);
        if (req.Labels is { } labels && labels.Keys.Any(string.IsNullOrWhiteSpace))
            return Refuse("Each label of the filter is named.", "labels", out error, out field);
        if (req.GroupBy is { } keys && keys.Any(string.IsNullOrWhiteSpace))
            return Refuse("Each label to group by is named.", "groupBy", out error, out field);

        error = null; field = null;
        return true;
    }

    private static bool Refuse(string message, string part, out string? error, out string? field)
    {
        error = message; field = part;
        return false;
    }

    private static T ParseEnum<T>(string? s, T fallback) where T : struct, Enum =>
        Enum.TryParse<T>(s, ignoreCase: true, out var v) ? v : fallback;
}

// ── What a caller sends ─────────────────────────────────────────────────────────

/// <summary>
/// A rule as a caller writes it, but for where it is sent: what the page saves adds the channels to it, and what an AI
/// assistant proposes has no place for one.
/// </summary>
public class AlertRuleRequest
{
    public string?  Id          { get; init; }
    public string?  Name        { get; init; }
    public bool     Enabled     { get; init; } = true;
    public string?  Severity    { get; init; }
    public string?  Source      { get; init; }
    public string?  Comparator  { get; init; }
    public double   Threshold   { get; init; } = 1;
    public int      WindowSeconds   { get; init; } = 300;
    public int      ForSeconds      { get; init; }
    public int      CooldownSeconds { get; init; } = 900;
    public int      RepeatSeconds   { get; init; }
    public int      EscalateSeconds { get; init; }
    public string?  Filter      { get; set; }
    /// <summary>
    /// The caller writes a TraceQL filter's strings with escapes (#214). Without it, the text a rule's filter
    /// had before strings had them is read as it was then.
    /// </summary>
    public bool     StringEscapes { get; init; }
    public bool     NoData      { get; init; }
    public string?  Metric      { get; init; }
    public string?  Aggregation { get; init; }
    public double?  Quantile    { get; init; }
    public string[]? GroupBy    { get; init; }
    public Dictionary<string,string>? Labels { get; init; }
    public string?  Service     { get; init; }
    public string?  TraceMetric { get; init; }
    /// <summary>
    /// Trace rules: count the traces that the Traces page lists for these fields (<see cref="AlertTraceSearch"/>). As it came,
    /// because one that is not there is not the same as <c>null</c> (<c>TryReadTraceSearch</c>).
    /// </summary>
    public JsonElement TraceSearch { get; init; }
    public string?  Template    { get; init; }
    /// <summary>Log rules: what to compute — null is a count of the matching events.</summary>
    public AlertMeasureRequest? Measure { get; init; }
    /// <summary>Log rules with a group-by: one incident per group.</summary>
    public bool     PerGroup    { get; init; }
    public int?     MaxGroups   { get; init; }
    /// <summary><c>POST …/preview</c> only: replay the rule over this much history — 1h, 6h, 24h or 7d.</summary>
    public string?  Range       { get; init; }
}

public sealed class AlertMeasureRequest
{
    /// <summary>count | countOf | sum | min | max | avg.</summary>
    public string? Kind     { get; init; }
    public string? Property { get; init; }
}
