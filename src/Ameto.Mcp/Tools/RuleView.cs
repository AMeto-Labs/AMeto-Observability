using System.Globalization;
using System.Text;
using Ameto.Alerts;
using Ameto.Mcp.Masking;
using Ameto.Query;
using Ameto.Query.Filtering;
using Ameto.Tracing.TraceQL;

namespace Ameto.Mcp.Tools;

/// <summary>
/// An alert rule as a profile may read it, or null for one that is not its to know of.
///
/// <para><b>A rule says no more than a search of the profile's own would.</b> Its value is the answer to its filter, asked
/// again and again. So a profile limited to services is told of the rules that are of those services by themselves and of no
/// other; a value is shown where the profile might have asked the same itself, and hidden where the rule orders or sums what is
/// hidden from it; in the filter a hidden value is hidden, for a person may have typed one in; and its groups come in no order
/// of what is hidden in them (<see cref="Pick"/>).</para>
/// </summary>
internal sealed class RuleView
{
    /// <summary>A number of this size may be an identifier, or a sum of some: no answer adds those up, and a check does.</summary>
    private const double MayIdentify = 1e9;

    /// <summary>A part of a group's key that the rule has cut: no detector knows a value by a half of it, and the end is a hash of the whole.</summary>
    private const string LongText = "(a text too long to show)";

    private delegate string? PartMask(int key, string value, MaskStats stats);

    private delegate string NumberMask(double value, MaskStats stats);

    private RuleView(AlertRule rule, string name, string reads, string measure, MaskStats stats, PartMask parts, NumberMask? number = null, NumberMask? threshold = null)
    {
        Rule = rule; Name = name; Reads = reads; Measure = measure; _stats = stats; _parts = parts;
        _number = number ?? Plain; _threshold = threshold ?? _number;
    }

    private readonly MaskStats  _stats;
    private readonly PartMask   _parts;
    private readonly NumberMask _number, _threshold;

    public AlertRule Rule { get; }

    public string Name { get; }

    /// <summary>What the rule is over, as the arguments of <c>alerts_create</c> say it.</summary>
    public string Reads { get; }

    public string Measure { get; }

    /// <summary>The value of the rule is not the profile's to see.</summary>
    public bool HidesValues { get; private init; }

    public string Number(double value) => Number(value, _stats);

    private string Number(double value, MaskStats stats) =>
        HidesValues ? FilterMask.Hidden : double.IsFinite(value) ? _number(value, stats) : "no data";

    /// <summary>A threshold is no value of the data: somebody wrote it.</summary>
    public string Threshold(double value) => HidesValues ? FilterMask.Hidden : _threshold(value, _stats);

    public string Condition
    {
        get
        {
            var sb = new StringBuilder(48);
            if (Rule.IsSilenceRule) sb.Append("no event arrives");
            else sb.Append(Rule.Comparator switch
            {
                AlertComparator.GreaterThan => ">", AlertComparator.LessThan => "<", AlertComparator.LessOrEqual => "<=", _ => ">=",
            }).Append(' ').Append(Threshold(Rule.Threshold));
            sb.Append(" over ").Append(Span(Rule.Window));
            if (Rule.For > TimeSpan.Zero) sb.Append(", held for ").Append(Span(Rule.For));
            return sb.ToString();
        }
    }

    /// <summary>The label of a group, each part of its key as an answer shows it.</summary>
    public string Group(IReadOnlyList<string?> key)
    {
        var parts = new string[key.Count];
        for (int i = 0; i < parts.Length; i++) parts[i] = key[i] is { } value ? _parts(i, value, _stats) ?? "(none)" : "(none)";
        return EventTable.OneLine(string.Join(" · ", parts), 200);
    }

    /// <summary>
    /// The first groups of a rule with their labels: by <paramref name="rank"/>, the furthest past the threshold first.
    ///
    /// <para><b>The order is made of what is shown.</b> A reading has the groups of one value in the order of their keys as they
    /// are stored, and values that are hidden in the order of those: told with the labels, either would say which hidden value is
    /// the greater, and with an open key beside them what it is. So a hidden value has no place by its size, equal ones come by
    /// the labels the answer gives them, and which of too many equal ones are left out is decided by no order at all.</para>
    /// </summary>
    public List<(T Group, string Label)> Pick<T>(IEnumerable<T> groups, int most, Func<T, IReadOnlyList<string?>> key, Func<T, double> value, Func<T, int>? rank = null)
    {
        var unshown = new MaskStats();
        return [.. groups.Select(group => (Group: group, Rank: rank?.Invoke(group) ?? 0, Place: PlaceOf(value(group))))
                         .OrderBy(static one => one.Rank).ThenBy(static one => one.Place)
                         .ThenBy(one => string.Join('\u0001', key(one.Group)).GetHashCode(StringComparison.Ordinal))   // seeded anew in every process
                         .Take(most)
                         .Select(one => (one.Group, one.Rank, one.Place, Label: Group(key(one.Group))))
                         .OrderBy(static one => one.Rank).ThenBy(static one => one.Place).ThenBy(static one => one.Label, StringComparer.Ordinal)
                         .Select(static one => (one.Group, one.Label))];

        double PlaceOf(double one) =>
            Number(one, unshown) == FilterMask.Hidden ? double.NegativeInfinity
            : !double.IsFinite(one) ? double.PositiveInfinity
            : Rule.FiresAbove ? -one : one;
    }

    public static string Span(TimeSpan span) =>
        span.TotalSeconds % 86_400 == 0 ? $"{span.TotalDays:0}d"
        : span.TotalSeconds % 3_600 == 0 ? $"{span.TotalHours:0}h"
        : span.TotalSeconds % 60 == 0    ? $"{span.TotalMinutes:0}m"
        : $"{span.TotalSeconds:0}s";

    private static string Plain(double value, MaskStats _) =>
        value == Math.Floor(value) && Math.Abs(value) < 1e15 ? ((long)value).ToString(CultureInfo.InvariantCulture)
                                                             : value.ToString("0.###", CultureInfo.InvariantCulture);

    // ── By what the rule is over ──────────────────────────────────────────────

    /// <param name="isOwn">A draft of the profile's own, with its tokens in it: it was judged when it was written.</param>
    public static RuleView? Of(AlertRule rule, ToolCall call, TokenVault vault, MaskStats stats, bool isOwn = false)
    {
        try
        {
            return rule.Source switch
            {
                AlertSource.Log    => call.ReadsLogs ? OfLogs(rule, call, vault, stats, isOwn) : null,
                AlertSource.Trace  => !call.MayQuerySpans ? null
                                      : rule.IsTraceCount ? OfTraceCount(rule, call, stats)
                                      : rule.IsTraceQuery ? OfSpans(rule, call, vault, stats, isOwn)
                                      : OfServiceStats(rule, call, stats),
                AlertSource.Metric => call.ReadsMetrics ? OfMetric(rule, call, stats) : null,
                _                  => null,
            };
        }
        // A rule of a grammar this build does not read is nobody's here: what it is of cannot be told.
        catch (Exception e) when (e is FormatException or InvalidOperationException or NotSupportedException or TraceQLException or ArgumentException) { return null; }
    }

    private const string NotAskable = "(not shown: it asks for what this profile may not)";

    private static RuleView? OfLogs(AlertRule rule, ToolCall call, TokenVault vault, MaskStats stats, bool isOwn)
    {
        var profile = call.Profile;
        var policy  = call.Policy;
        var traces  = call.MayQuerySpans ? call.TracesPolicy : null;

        var node = string.IsNullOrWhiteSpace(rule.Filter) ? null : FilterGuard.Read(rule.Filter, QuerySource.Events);
        if (!ServiceScope.IsConfinedThroughout(node, profile) || ServiceScope.FirstUnseen(node, profile) is not null) return null;
        if (!isOwn && ServiceScope.WatchesTheCalls(rule, node, profile)) return null;

        bool   asks   = isOwn || node is null || FilterGuard.PrepareParsed(node, policy, vault, profile.Services).Error is null;
        string filter = node is null ? "(every event)" : asks && !ServiceScope.MentionsUnseen(node, profile) ? Shown() : NotAskable;

        string Shown()
        {
            var hidden = new FilterMask(source => source == QuerySource.Events ? policy : QueryGuard.PolicyOf(source, policy, traces), profile.Services, stats)
                .Hide(node, QuerySource.Events);
            return FilterGuard.Describe(hidden) == FilterGuard.Describe(node) ? rule.Filter!.Trim() : FilterGuard.Write(hidden);
        }

        var measure = rule.EffectiveMeasure;
        if (!AlertLogQuery.TryBuild(rule.Filter, measure, rule.GroupBy, out _, out var query, out _, out _) || query is null) return null;
        string? property = measure.IsCount ? null : query.Aggregates[0].Property;
        string  path     = property is null ? "" : FilterGuard.RulePath(property);
        bool    isOpen   = property is null || BuiltinFields.TryResolve(property, out _) || policy.KeepsEverywhere(path, profile.Services);

        return new RuleView(rule, Written(rule.Name), $"logs · filter: {filter}", MeasureOf(rule, Name(measure)), stats,
            (i, value, into) => i >= query.Keys.Count ? FilterMask.Hidden
                : AlertGroup.IsCut(value) && !FilterGuard.IsShownAsStored(query.Keys[i].Property)
                                          && !policy.KeepsEverywhere(FilterGuard.RulePath(query.Keys[i].Property), profile.Services) ? LongText
                : LogTools.GroupKey(query.Keys[i].Property, value, policy, into, profile.Services),
            // What the profile tries out is made of the values an answer takes, and is shown as an answer shows it.
            (value, into) => isOwn || Math.Abs(value) < MayIdentify ? AsInATable(value, into) : isOpen ? Plain(value, into) : FilterMask.Hidden,
            isOwn ? Plain : AsInATable)
        {
            HidesValues = !asks || property is not null && FilterGuard.IsHidden(policy, property, profile.Services),
        };

        string AsInATable(double value, MaskStats into) =>
            isOpen || !IsToken(policy.MaskNumber(path, value, into, profile.Services)) ? Plain(value, into) : FilterMask.Hidden;

        string Written(string text) => FilterMask.Text(text, policy, stats);
        static bool IsToken(string shown) => shown.Contains(MaskToken.Prefix, StringComparison.Ordinal) || shown.StartsWith('(');
        static string Name(AlertMeasure measure) => measure.Kind switch
        {
            AlertMeasureKind.Count   => "count",
            AlertMeasureKind.CountOf => $"count_of {measure.Property}",
            _                        => $"{measure.Kind.ToString().ToLowerInvariant()} {measure.Property}",
        };
    }

    private static RuleView? OfSpans(AlertRule rule, ToolCall call, TokenVault vault, MaskStats stats, bool isOwn)
    {
        var profile = call.Profile;
        var policy  = call.TracesPolicy;
        if (!AlertTraceQuery.TryBuild(rule.Filter, rule.Measure, rule.GroupBy, out var query, out _, out _) || query is null) return null;
        var filter = query.Predicate;
        if (profile.Services.Count > 0 && !TraceGuard.IsConfined(filter, profile) || TraceGuard.FirstUnseen(filter, profile) is not null) return null;

        // What is refused for the profile's scope tells of other services: whether a span has a parent, for one.
        var judged = isOwn ? null : TraceGuard.PrepareParsed(filter, policy, vault, profile, null);
        if (judged is { Kind: RefusalKind.Scope }) return null;
        bool   asks = judged?.Error is null;
        string text = filter is TruePredicate ? "(every span)" : asks && !TraceGuard.MentionsUnseen(filter, profile) ? Shown() : NotAskable;

        string Shown()
        {
            var hidden = TraceFilterText.Hide(filter, policy, profile.Services, stats);
            return TraceFilterText.Spell(hidden) == TraceFilterText.Spell(filter) ? rule.Filter!.Trim() : $"{{ {TraceFilterText.Spell(hidden)} }}";
        }

        return new RuleView(rule, FilterMask.Text(rule.Name, policy, stats), $"traces · filter: {text}", MeasureOf(rule, NameOf(rule.Measure!.Kind)), stats,
            (i, value, into) => i >= query.Keys.Count ? FilterMask.Hidden : query.Keys[i] switch
            {
                { Field: SpanGroupField.Attribute, Attribute: { } key } => KeyPart(MaskingPolicy.AttributePath(key), value, policy, into, profile),
                { Field: SpanGroupField.Name }                          => KeyPart(McpMaskRule.SpanName, value, policy, into, profile),
                { Field: SpanGroupField.HttpStatus } when HidesHttpStatus(policy, profile) => FilterMask.Hidden,
                _                                                       => value,
            }) { HidesValues = !asks };
    }

    private static string? KeyPart(string path, string value, MaskingPolicy policy, MaskStats stats, McpProfile profile) =>
        AlertGroup.IsCut(value) && !policy.KeepsEverywhere(path, profile.Services) ? LongText : policy.MaskGroupKey(path, value, stats, profile.Services);

    internal static bool HidesHttpStatus(MaskingPolicy policy, McpProfile profile) =>
        TraceGuard.HttpStatusKeys.Any(key => policy.HidesField(key, profile.Services));

    /// <summary>
    /// A rule that counts the traces the Traces page lists. A trace is of more services than one, and all but the service of the
    /// search is asked of the whole of it: a limited profile is shown the rules that ask for one of its services and no more.
    /// </summary>
    private static RuleView? OfTraceCount(AlertRule rule, ToolCall call, MaskStats stats)
    {
        var profile = call.Profile;
        var policy  = call.TracesPolicy;
        var search  = rule.TraceSearch!;
        if (search.Service is { } service && !FilterGuard.MaySee(profile, service)) return null;
        if (profile.Services.Count > 0 && (search.Service is null || search != new AlertTraceSearch { Service = search.Service })) return null;

        bool hidesName   = search.Name is not null && policy.HidesField(McpMaskRule.SpanName, profile.Services);
        bool hidesStatus = search.HttpStatus is not null && HidesHttpStatus(policy, profile);
        var  fields      = new List<string>(6);
        Add("service", search.Service);
        Add("name", hidesName ? FilterMask.Hidden : search.Name is { } name ? FilterMask.Text(name, policy, stats) : null);
        Add("status", search.Status);
        Add("minDurationMs", search.MinDurationMs?.ToString("R", CultureInfo.InvariantCulture));
        Add("maxDurationMs", search.MaxDurationMs?.ToString("R", CultureInfo.InvariantCulture));
        Add("httpStatus", hidesStatus ? FilterMask.Hidden : search.HttpStatus);
        return new RuleView(rule, FilterMask.Text(rule.Name, policy, stats),
            $"traces · trace_search: {(fields.Count == 0 ? "(every trace)" : string.Join(", ", fields))}", "measure: traces", stats,
            static (_, _, _) => FilterMask.Hidden) { HidesValues = hidesName || hidesStatus };

        void Add(string field, string? value) { if (value is not null) fields.Add($"{field} {value}"); }
    }

    /// <summary>The rules from before TraceQL ones: a service and a statistic.</summary>
    private static RuleView? OfServiceStats(AlertRule rule, ToolCall call, MaskStats stats)
    {
        string? service = string.IsNullOrWhiteSpace(rule.Service) ? null : rule.Service;
        if (service is null ? call.Profile.Services.Count > 0 : !FilterGuard.MaySee(call.Profile, service)) return null;
        return new RuleView(rule, FilterMask.Text(rule.Name, call.TracesPolicy, stats),
            $"traces · filter: {(service is null ? "(every span)" : $"{{ service = {TraceQLString.Quote(service)} }}")}",
            MeasureOf(rule, rule.TraceMetric switch
            {
                TraceMetricKind.ErrorRatePct => "error_rate", TraceMetricKind.P50Ms => "p50", TraceMetricKind.P95Ms => "p95",
                TraceMetricKind.P99Ms => "p99", TraceMetricKind.AvgDurationMs => "avg", _ => "count",
            }), stats, static (_, _, _) => FilterMask.Hidden);
    }

    /// <summary>What a metric rule's label filter calls the service its points came from.</summary>
    internal const string ServiceLabel = "service.name";

    private static RuleView? OfMetric(AlertRule rule, ToolCall call, MaskStats stats)
    {
        var profile = call.Profile;
        var policy  = call.MetricsPolicy;
        string? asked = rule.Labels?.GetValueOrDefault(ServiceLabel);
        if (profile.Services.Count > 0 && (asked is null || !Array.TrueForAll(asked.Split('|'), one => FilterGuard.MaySee(profile, one)))) return null;

        var sb = new StringBuilder("metrics · metric: ").Append(FilterMask.Text(rule.Metric ?? "", policy, stats));
        if (rule.Labels is { Count: > 0 } labels)
            sb.Append(" · labels: ").AppendJoin(", ", labels.Select(one => $"{one.Key}={ValueOf(one.Key, one.Value)}"));
        string aggregation = string.IsNullOrWhiteSpace(rule.Aggregation) ? "last" : rule.Aggregation;
        if (rule.Quantile is { } quantile && aggregation == "quantile") aggregation += " " + quantile.ToString("R", CultureInfo.InvariantCulture);
        return new RuleView(rule, FilterMask.Text(rule.Name, policy, stats), sb.ToString(), MeasureOf(rule, aggregation, "aggregation"), stats,
            (i, value, into) => i >= (rule.GroupBy?.Length ?? 0) ? FilterMask.Hidden
                : rule.GroupBy![i] == ServiceLabel ? value : KeyPart(rule.GroupBy[i], value, policy, into, profile));

        string ValueOf(string label, string value) =>
            label == ServiceLabel ? value
            : string.Join('|', value.Split('|').Select(one => MaskToken.TryParse(one, out _) ? one
                : policy.HidesField(label, profile.Services) ? FilterMask.Hidden : FilterMask.Text(one, policy, stats)));
    }

    /// <summary>A label's value out of the data, as an answer shows it.</summary>
    internal static string? LabelValue(string label, string value, MaskingPolicy policy, MaskStats stats, IReadOnlyList<string> services) =>
        label == ServiceLabel ? value : policy.MaskGroupKey(label, value, stats, services);

    private static string MeasureOf(AlertRule rule, string measure, string what = "measure")
    {
        string text = $"{what}: {measure}";
        if (rule.GroupBy is { Length: > 0 } keys)
            text += $" · group_by: {string.Join(", ", keys)} ({(rule.PerGroup ? "an alert for each group" : "one alert, for the group furthest past the threshold")})";
        return text;
    }

    private static string NameOf(AlertMeasureKind kind) => kind == AlertMeasureKind.ErrorRate ? "error_rate" : kind.ToString().ToLowerInvariant();
}
