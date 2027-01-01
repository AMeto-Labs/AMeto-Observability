using System.Globalization;
using System.Text.Json;
using Ameto.Alerts;
using Ameto.Mcp.Masking;
using Ameto.Query;

namespace Ameto.Mcp.Tools;

/// <summary>
/// A rule out of the arguments of <c>alerts_create</c> and <c>alerts_preview</c>, or why it is none.
///
/// <para><b>It is judged twice.</b> By the guard, as a search with the same filter is: what a search would refuse is refused in
/// the same words, a token becomes the value it stands for only where a search would compare it, and the services of a limited
/// profile are written into the rule, because it goes on working where no profile is asked. Then by the page's own validation
/// (<see cref="AlertRuleReader"/>), as the same rule with its tokens still in it: a refusal that quoted the values would hand them out.</para>
/// </summary>
internal sealed class KeptRule
{
    public static readonly TimeSpan DefaultWindow = TimeSpan.FromMinutes(5), LeastWindow = TimeSpan.FromMinutes(1), LongestHold = TimeSpan.FromDays(1);

    /// <summary>The rule as it works.</summary>
    public required AlertRule Rule { get; init; }

    /// <summary>The same with the tokens it was asked with, and not their values: what the AI is shown.</summary>
    public required AlertRule Asked { get; init; }

    /// <summary>Whether the profile's services were written into it.</summary>
    public bool Narrowed { get; private init; }

    /// <summary>The stored values a sum, a minimum, a maximum or an average of a preview is made of, as an answer makes one of them; null for all.</summary>
    public Func<object, bool>? Admits { get; private init; }

    /// <summary>The values a preview has left out.</summary>
    public MaskStats LeftOut { get; private init; } = new();

    private sealed class RefusedException(string why, RefusalKind kind) : Exception(why)
    {
        public RefusalKind Kind { get; } = kind;
    }

    private static RefusedException Wrong(string why, RefusalKind kind = RefusalKind.Input) => new(why, kind);

    public static KeptRule? Read(ToolCall call, TokenVault vault, string id, string name, MetricTools metrics, out ToolResult? refusal)
    {
        try
        {
            refusal = null;
            return Read(call, vault, id, name, metrics);
        }
        catch (RefusedException refused)
        {
            refusal = ToolResult.Refused(refused.Kind, refused.Message, call.Str("filter"));
            return null;
        }
    }

    private static KeptRule Read(ToolCall call, TokenVault vault, string id, string name, MetricTools metrics)
    {
        var    profile = call.Profile;
        string? signal = call.Str("signal")?.ToLowerInvariant();
        var source = signal switch
        {
            "logs"    => AlertSource.Log,
            "traces"  => AlertSource.Trace,
            "metrics" => AlertSource.Metric,
            _         => throw Wrong("signal: say what the rule is over: logs, traces or metrics."),
        };
        if (!(source switch { AlertSource.Log => call.ReadsLogs, AlertSource.Trace => call.MayQuerySpans, _ => call.ReadsMetrics }))
            throw Wrong(source switch
            {
                AlertSource.Log    => "signal: this profile has no tool that reads the logs, so it proposes no rule over them.",
                AlertSource.Trace  => $"signal: this profile has no {BuiltInTools.TracesSearch}, so it proposes no rule over traces.",
                _                  => $"signal: this profile has no {BuiltInTools.MetricsCatalog}, so it proposes no rule over metrics.",
            }, RefusalKind.Scope);

        foreach (var (argument, value) in call.Args)
            if (UnseenIn(value) is { } unseen) throw Wrong($"{Clip(argument)}: it holds {unseen}, which does not show. The admin has to read the rule that will work: write it without.");
        // As alerts_list shows a hidden value: in a label and in what traces are searched by, whose texts are values whole. A filter's are its guard's to tell.
        foreach (string argument in (ReadOnlySpan<string>)["labels", "trace_search"])
            if (call.Args.TryGetValue(argument, out var sent) && sent.ValueKind == JsonValueKind.Object
                && sent.EnumerateObject().Any(static one => one.Value.ValueKind == JsonValueKind.String && one.Value.GetString()!.Contains(FilterMask.Hidden, StringComparison.Ordinal)))
                throw Wrong($"{argument}: {KeptQuery.HiddenIsNoValue}");

        string comparator = call.Str("comparator") switch
        {
            null or ">=" => nameof(AlertComparator.GreaterOrEqual), ">" => nameof(AlertComparator.GreaterThan),
            "<"          => nameof(AlertComparator.LessThan),       "<=" => nameof(AlertComparator.LessOrEqual),
            var other    => throw Wrong($"comparator: '{Clip(other)}' is none of >=, >, < and <=."),
        };
        if (!double.TryParse(call.Str("threshold"), NumberStyles.Float, CultureInfo.InvariantCulture, out double threshold) || !double.IsFinite(threshold))
            throw Wrong("threshold: give the number the value is compared with.");
        string severity = call.Str("severity")?.ToLowerInvariant() switch
        {
            null or "warning" => nameof(AlertSeverity.Warning), "info" => nameof(AlertSeverity.Info), "critical" => nameof(AlertSeverity.Critical),
            var other => throw Wrong($"severity: '{Clip(other)}' is none of info, warning and critical."),
        };
        var window = Span(call, "window") ?? DefaultWindow;
        var hold   = Span(call, "for") ?? TimeSpan.Zero;
        if (window < LeastWindow || window > call.MaxWindow)
            throw Wrong($"window: it is between {RuleView.Span(LeastWindow)} and {RuleView.Span(call.MaxWindow)}, the longest time this profile reads at once.");
        if (hold > LongestHold) throw Wrong($"for: it is at most {RuleView.Span(LongestHold)}.");

        string[]? keys     = call.Strings("group_by") is { Count: > 0 } given ? [.. given] : null;
        bool      perGroup = call.Bool("per_group") ?? keys is not null;
        if (perGroup && keys is null) throw Wrong("per_group: there are no groups without group_by.");
        string? measure = call.Str("measure"), property = call.Str("property"), filter = call.Str("filter");

        return source switch
        {
            AlertSource.Log   => OfLogs(),
            AlertSource.Trace => OfTraces(),
            _                 => OfMetric(),
        };

        AlertRuleRequest Request(
            string? filter = null, string? measure = null, string? property = null, JsonElement search = default, Dictionary<string, string>? labels = null) => new()
        {
            Id = id, Name = name, Severity = severity, Source = source.ToString(), Comparator = comparator, Threshold = threshold,
            WindowSeconds = (int)window.TotalSeconds, ForSeconds = (int)hold.TotalSeconds,
            Filter = filter, StringEscapes = true, GroupBy = keys, PerGroup = perGroup,
            Measure = measure is null ? null : new AlertMeasureRequest { Kind = measure, Property = property }, TraceSearch = search,
            Metric = source == AlertSource.Metric ? call.Str("metric") : null, Aggregation = source == AlertSource.Metric ? call.Str("aggregation") : null,
            Quantile = source == AlertSource.Metric ? Quantile() : null, Labels = labels,
        };

        // The same words as on the page, with the argument they are about before them.
        AlertRule Validated(AlertRuleRequest request) =>
            AlertRuleReader.TryRead(id, request, null, validateAll: true, channels: null, out var rule, out string? error, out string? field) ? rule
            : throw Wrong($"{(field switch { "groupBy" => "group_by", "traceSearch" => "trace_search", _ => field })}: {error}");

        // Of the values a token stands for nothing is said but that the rule cannot be kept with them.
        AlertRule WithValues(AlertRuleRequest request)
        {
            try { return Validated(request); }
            catch (RefusedException) { throw Wrong(KeptQuery.NotExact.Error!); }
        }

        KeptRule OfLogs()
        {
            None("trace_search", "metric", "aggregation", "quantile", "labels");
            string kind = (measure ?? "count") is "count_of" ? "countOf" : measure ?? "count";
            var kept = KeptQuery.KeepFilter(filter, call.Policy, call.MayQuerySpans ? call.TracesPolicy : null, vault, profile);
            if (kept.Text is null) throw Wrong("filter: " + kept.Error, kept.Kind);

            var  asked  = Validated(Request(kept.Asked, kind, property));
            var  result = new KeptRule { Rule = WithValues(Request(kept.Text, kind, property)), Asked = asked, Narrowed = kept.Narrowed };
            if (!AlertLogQuery.TryBuild(kept.Asked, asked.Measure, keys, out _, out var query, out _, out _)) return result;
            // A hidden field is counted, and not summed or ranged, here as in an answer.
            var measured = FilterGuard.Measured(query!, null, call.Policy, profile, result.LeftOut);
            if (measured.Query is not { } judged) throw Wrong("property: " + measured.Error, measured.Kind);
            return asked.Measure!.IsCount ? result : new KeptRule
            {
                Rule = result.Rule, Asked = asked, Narrowed = kept.Narrowed, Admits = value => judged.Admits!(judged.Aggregates[0], value), LeftOut = result.LeftOut,
            };
        }

        KeptRule OfTraces()
        {
            None("metric", "aggregation", "quantile", "labels");
            if (property is not null) throw Wrong("property: a rule over traces reads how many spans there are, how long they took and how many failed; it names no property.");
            if (measure is "traces" || call.Args.ContainsKey("trace_search")) return OfTraceCount();
            string kind = (measure ?? "count") is "error_rate" ? "errorRate" : measure ?? "count";
            var kept = TraceGuard.Keep(filter, call.TracesPolicy, vault, profile);
            if (kept.Text is null) throw Wrong("filter: " + kept.Error, kept.Kind);
            return new KeptRule { Asked = Validated(Request(kept.Asked, kind)), Rule = WithValues(Request(kept.Text, kind)), Narrowed = kept.Narrowed };
        }

        KeptRule OfTraceCount()
        {
            if (measure is not (null or "traces")) throw Wrong("trace_search: it counts traces, and no other measure goes with it.");
            if (filter is not null) throw Wrong("filter: a rule that counts traces asks by trace_search, and has no filter.");
            bool narrowed = false;
            var  search   = call.Args.TryGetValue("trace_search", out var sent) ? sent : JsonSerializer.SerializeToElement(new { });
            var  asked    = Validated(Request(search: search)).TraceSearch!;
            if (new[] { asked.Service, asked.Name, asked.HttpStatus }.FirstOrDefault(static text => text is not null && MaskToken.TryParse(text, out _)) is { } token)
                throw Wrong($"trace_search: {token} is a token for a hidden value, and none of these fields is one a token is compared with.", RefusalKind.Masking);
            if (asked.Name is not null && call.TracesPolicy.HidesField(McpMaskRule.SpanName, profile.Services))
                throw Wrong("trace_search: name is hidden, and here it is looked for by a part of it.", RefusalKind.Masking);
            if (asked.HttpStatus?.Contains('x') == true && RuleView.HidesHttpStatus(call.TracesPolicy, profile))
                throw Wrong("trace_search: the HTTP status is hidden: ask for one status, and not for a hundred of them.", RefusalKind.Masking);
            if (asked.Service is { } service && !FilterGuard.MaySee(profile, service))
                throw Wrong("trace_search: " + ServiceScope.Refusal(profile, service, "rule", "service"), RefusalKind.Scope);
            if (profile.Services.Count > 0)
            {
                if (asked.Service is null && profile.Services.Count == 1) { asked = asked with { Service = profile.Services[0] }; narrowed = true; }
                if (asked.Service is null) throw Wrong($"trace_search: name one service in it: this profile reads {ServiceScope.Names(profile)}.", RefusalKind.Scope);
                if (asked != new AlertTraceSearch { Service = asked.Service })
                    throw Wrong("trace_search: this profile is limited to services, and everything but the service is asked of the whole trace, the spans of other services in it. " +
                                "Count the spans instead, by a filter.", RefusalKind.Scope);
            }
            var rule = Validated(Request(search: JsonSerializer.SerializeToElement(asked, JsonSerializerOptions.Web)));
            return new KeptRule { Rule = rule, Asked = rule, Narrowed = narrowed };
        }

        KeptRule OfMetric()
        {
            None("filter", "measure", "property", "trace_search");
            if (call.Str("metric") is not { } metric) throw Wrong($"metric: name the metric, as {BuiltInTools.MetricsCatalog} lists it.");
            if (!metrics.Sees(profile, metric))
                throw Wrong($"metric: there is no metric '{Clip(metric)}'{(profile.Services.Count > 0 ? " from the services this profile reads" : "")}. {BuiltInTools.MetricsCatalog} lists them.");

            var  policy   = call.MetricsPolicy;
            var  asked    = Labels();
            bool narrowed = profile.Services.Count > 0 && !asked.ContainsKey(RuleView.ServiceLabel);
            if (asked.TryGetValue(RuleView.ServiceLabel, out string? named))
            {
                if (named.Split('|').FirstOrDefault(one => !FilterGuard.MaySee(profile, one)) is { } unseen)
                    throw Wrong("labels: " + ServiceScope.Refusal(profile, unseen, "rule", RuleView.ServiceLabel), RefusalKind.Scope);
                if (profile.Services.Count > 0) asked[RuleView.ServiceLabel] = AsStored(named.Split('|'));
            }
            else if (narrowed)
                asked[RuleView.ServiceLabel] = profile.Services.FirstOrDefault(static one => one.Contains('|')) is { } odd
                    ? throw Wrong($"labels: a rule cannot be held to the service {FilterGuard.Quote(odd)}: in a label '|' stands between two values.", RefusalKind.Scope)
                    : AsStored(profile.Services);

            var values = asked.ToDictionary(static one => one.Key, one => string.Join('|', one.Value.Split('|').Select(part => ValueOf(one.Key, part))));
            return new KeptRule { Asked = Validated(Request(labels: asked)), Rule = WithValues(Request(labels: values)), Narrowed = narrowed };

            string AsStored(IEnumerable<string> services) =>
                string.Join('|', services.SelectMany(service => metrics.SpellingsOf(service, metric)).Distinct(StringComparer.Ordinal));

            string ValueOf(string label, string text)
            {
                if (!MaskToken.TryParse(text, out ulong bits)) return text;
                if (!vault.TryResolve(bits, out var entry))
                    throw Wrong($"labels: {text} is not a token this server remembers. Run the call that produced it again.", RefusalKind.Masking);
                if (label == RuleView.ServiceLabel || !policy.TokenMayMeet(label, entry.Text, entry.IsNumber, profile.Services))
                    throw Wrong($"labels: {text} is a token for a hidden value, and {Clip(label)} shows its values as they are stored: compared with it, the token would find the value in the open.", RefusalKind.Masking);
                return entry.Text.Contains('|') ? throw Wrong(KeptQuery.NotExact.Error!) : entry.Text;
            }
        }

        Dictionary<string, string> Labels()
        {
            var labels = new Dictionary<string, string>(StringComparer.Ordinal);
            if (!call.Args.TryGetValue("labels", out var sent) || sent.ValueKind == JsonValueKind.Null) return labels;
            if (sent.ValueKind != JsonValueKind.Object) throw Wrong("labels: give an object of names and values, such as { \"http.route\": \"/pay\" }.");
            foreach (var one in sent.EnumerateObject())
                labels[one.Name] = one.Value.ValueKind switch
                {
                    JsonValueKind.String => one.Value.GetString()!,
                    JsonValueKind.Number => one.Value.GetRawText(),
                    _ => throw Wrong($"labels: the value of '{Clip(one.Name)}' is not a text. Several values stand as one text with '|' between them."),
                };
            return labels;
        }

        double? Quantile() =>
            call.Str("quantile") is not { } text ? null
            : double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double quantile) ? quantile
            : throw Wrong("quantile: a number above 0 and up to 1, such as 0.95.");

        void None(params ReadOnlySpan<string> others)
        {
            foreach (string other in others)
                if (call.Args.TryGetValue(other, out var sent) && sent.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
                    throw Wrong($"{other}: a rule over {signal} has none.");
        }
    }

    private static TimeSpan? Span(ToolCall call, string name)
    {
        if (call.Str(name) is not { } text) return null;
        return TryParseSpan(text, out var span) ? span
            : throw Wrong($"{name}: '{Clip(text)}' is not a length of time. Write it as 90s, 5m, 2h or 1d.");
    }

    internal static bool TryParseSpan(string text, out TimeSpan span)
    {
        span = default;
        double seconds = text[^1] switch { 's' => 1, 'm' => 60, 'h' => 3_600, 'd' => 86_400, _ => 0 };
        if (seconds == 0 || !int.TryParse(text.AsSpan(0, text.Length - 1), NumberStyles.None, CultureInfo.InvariantCulture, out int count) || count * seconds > 366 * 86_400) return false;
        span = TimeSpan.FromSeconds(count * seconds);
        return true;
    }

    private static string? UnseenIn(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => SavedQueryTools.Unseen(value.GetString()!, lines: true),
        JsonValueKind.Array  => value.EnumerateArray().Select(UnseenIn).FirstOrDefault(static one => one is not null),
        JsonValueKind.Object => value.EnumerateObject().Select(static one => SavedQueryTools.Unseen(one.Name) ?? UnseenIn(one.Value)).FirstOrDefault(static one => one is not null),
        _                    => null,
    };

    private static string Clip(string text) => text.Length <= 60 ? text : string.Concat(text.AsSpan(0, 60), "…");
}
