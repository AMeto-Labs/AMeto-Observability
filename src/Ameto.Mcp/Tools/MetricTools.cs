using System.Text;
using Ameto.Core;
using Ameto.Mcp.Masking;
using Ameto.Metrics;
using Microsoft.Extensions.DependencyInjection;

namespace Ameto.Mcp.Tools;

/// <summary>
/// The tool about metrics: <c>metrics_catalog</c>, their names and the labels of one. It reads through the interfaces of the
/// metrics engine, and gives no value of any.
/// </summary>
internal sealed class MetricTools(IServiceProvider services)
{
    /// <summary>The most series of one metric its labels are read off.</summary>
    private const int MaxSeries = 5_000;

    private const int ValuesShown = 20, NamesShown = 300;

    private readonly IMetricCatalog? _catalog = services.GetService<IMetricCatalog>();
    private readonly IMetricQuery?   _query   = services.GetService<IMetricQuery>();

    /// <summary>False when the server keeps no metrics.</summary>
    public bool Enabled => _catalog is not null && _query is not null;

    public QueryAvailability Availability => _query?.Availability ?? QueryAvailability.Closed;

    /// <summary>Whether there is a metric of that name with a series of a service the profile sees.</summary>
    public bool Sees(McpProfile profile, string metric) =>
        _catalog is not null && (profile.Services.Count == 0
            ? _catalog.GetLabelKeys(metric).Count > 0 || _catalog.GetCatalog(metric).Any(one => one.Name.Equals(metric, StringComparison.OrdinalIgnoreCase))
            : _catalog.GetLabelValues(metric, RuleView.ServiceLabel).Any(profile.SeesService));

    /// <summary>
    /// A service as the series of a metric spell it. A profile's services are the same in any case, and labels are compared
    /// letter for letter: a rule in the profile's letters would read nothing. One the metric has no series of stays as it is given.
    /// </summary>
    public IEnumerable<string> SpellingsOf(string service, string metric)
    {
        var stored = _catalog!.GetLabelValues(metric, RuleView.ServiceLabel).Where(one => one.Equals(service, StringComparison.OrdinalIgnoreCase)).ToList();
        return stored.Count > 0 ? stored : [service];
    }

    public Task<ToolResult> RunAsync(ToolCall call, CancellationToken ct) =>
        call.Str("metric") is { } metric ? OneAsync(metric, call, ct) : Task.FromResult(List(call));

    private ToolResult List(ToolCall call)
    {
        string? search  = call.Str("search");
        var     metrics = _catalog!.GetCatalog(search).Where(one => call.Profile.Services.Count == 0 || Sees(call.Profile, one.Name))
                                   .OrderBy(static one => one.Name, StringComparer.Ordinal).ToList();
        if (metrics.Count == 0) return new ToolResult { Text = search is null ? "There are no metrics." : "No metric has that in its name." };

        var stats = new MaskStats();
        var sb    = new StringBuilder();
        int shown = 0;
        foreach (var one in metrics)
        {
            if (shown == NamesShown || shown > 0 && sb.Length > call.BudgetChars) break;
            sb.Append(FilterMask.Text(one.Name, call.MetricsPolicy, stats)).Append("  ").Append(one.Kind.ToString().ToLowerInvariant());
            if (one.Unit.Length > 0) sb.Append(", ").Append(EventTable.OneLine(one.Unit, 40));
            sb.Append('\n');
            shown++;
        }
        string head = metrics.Count == 1 ? "1 metric\n" : $"{metrics.Count} metrics\n";
        if (shown < metrics.Count) head += $"note: the first {shown} by name. Narrow them with 'search'.\n";
        return new ToolResult
        {
            Text = head + "\n" + sb + $"\nAsk for one by its name ({BuiltInTools.MetricsCatalog} with 'metric') to see its labels.\n",
            Events = shown, Stats = stats, Status = shown < metrics.Count ? ToolResult.Trimmed : ToolResult.Ok,
        };
    }

    /// <summary>
    /// The labels of one metric, read off its series and not out of the catalog, which keeps the values of every service
    /// together and would tell a limited profile of the others'.
    /// </summary>
    private async Task<ToolResult> OneAsync(string metric, ToolCall call, CancellationToken ct)
    {
        var profile = call.Profile;
        var policy  = call.MetricsPolicy;
        if (!Sees(profile, metric))
            return ToolResult.Refused(RefusalKind.Input,
                $"There is no metric of that name{(profile.Services.Count > 0 ? " from the services this profile reads" : "")}. {BuiltInTools.MetricsCatalog} without 'metric' lists them.");

        var values = new SortedDictionary<string, HashSet<string>>(StringComparer.Ordinal);
        MetricSeries? first = null;
        int  read  = 0;
        bool whole = true;
        await foreach (var series in _query!.GetLatestAsync(metric, null, ct).ConfigureAwait(false))
        {
            var labels = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var (label, value) in series.Labels) labels[label] = value;   // the last of a repeated one, as a filter reads it
            if (profile.Services.Count > 0 && !profile.SeesService(labels.GetValueOrDefault(RuleView.ServiceLabel))) continue;
            if (read == MaxSeries) { whole = false; break; }
            read++;
            first ??= series;
            foreach (var (label, value) in labels)
            {
                if (!values.TryGetValue(label, out var all)) values[label] = all = new HashSet<string>(StringComparer.Ordinal);
                all.Add(value);
            }
        }
        if (first is null) return new ToolResult { Text = "The metric has no series now." };

        var stats = new MaskStats();
        var sb    = new StringBuilder();
        sb.Append(FilterMask.Text(first.Name, policy, stats)).Append("  ").Append(first.Kind.ToString().ToLowerInvariant());
        if (first.Unit.Length > 0) sb.Append(", ").Append(EventTable.OneLine(first.Unit, 40));
        sb.Append(" · ").Append(read).Append(" series").Append('\n');
        if (!whole) sb.Append("note: only the first ").Append(MaxSeries).Append(" series were read: a label may have more values.\n");
        sb.Append("aggregation: ").Append(first.Kind switch
        {
            MetricKind.Counter   => "it is a counter, which only grows: rate (per second) or increase (over the window)",
            MetricKind.Histogram => "it is a histogram: quantile with a 'quantile' such as 0.95, rate or increase of its count",
            _                    => "it is a gauge: last, avg, min, max or sum",
        }).Append("\n\nlabels\n");

        foreach (var (label, all) in values)
        {
            int start = sb.Length;
            sb.Append("  ").Append(EventTable.OneLine(label, 100)).Append(": ");
            // In the order of what is shown, and with no say of a hidden value in which of them are: either would tell how they compare.
            var few = label != RuleView.ServiceLabel && policy.HidesField(label, profile.Services)
                ? all.OrderBy(static value => value.GetHashCode(StringComparison.Ordinal)) : all.Order(StringComparer.Ordinal);
            var some = few.Take(ValuesShown)
                              .Select(value => EventTable.Cell(RuleView.LabelValue(label, value, policy, stats, profile.Services) ?? ""))
                              .Distinct().Order(StringComparer.Ordinal).ToList();
            sb.AppendJoin(", ", some);
            if (all.Count > ValuesShown) sb.Append(" … ").Append(all.Count).Append(" values in all");
            sb.Append('\n');
            if (sb.Length <= call.BudgetChars) continue;
            sb.Length = start;
            sb.Append("note: the labels after this one are left out: the answer reached its size budget.\n");
            whole = false;
            break;
        }
        return new ToolResult { Text = sb.ToString(), Events = values.Count, Stats = stats, Status = whole ? ToolResult.Ok : ToolResult.Trimmed };
    }
}
