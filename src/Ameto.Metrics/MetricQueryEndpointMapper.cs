using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using System.Globalization;
using System.Text.Json.Serialization;
using Ameto.Core;

namespace Ameto.Metrics;

public static class MetricQueryEndpointMapper
{
    public static void MapMetricEndpoints(this WebApplication app)
    {
        // Every answer below is either written by MetricSeriesJson (the series) or serialized through
        // MetricJson.Web (everything else): source-generated metadata over the options ASP.NET Core's
        // JsonOptions used — see MetricJson for why never MetricJson.Default. MetricResponseShapeTests
        // pins every endpoint's bytes to what reflection over those options answered.

        // GET /api/metrics/names?prefix=
        app.MapGet("/api/metrics/names", (IMetricQuery query, string? prefix) =>
        {
            var names = query.GetMetricNames(string.IsNullOrEmpty(prefix) ? null : prefix);
            return Results.Json(names as List<string> ?? new List<string>(names), MetricJson.Web.ListString);
        }).RequireAuthorization(ViewPolicies.Metrics);

        // GET /api/metrics/catalog?search=
        app.MapGet("/api/metrics/catalog", (IMetricCatalog catalog, string? search) =>
        {
            var found   = catalog.GetCatalog(string.IsNullOrWhiteSpace(search) ? null : search);
            var entries = new List<MetricCatalogDto>(found.Count);
            foreach (var e in found)
                entries.Add(new MetricCatalogDto
                {
                    Name        = e.Name,
                    Type        = e.Kind.ToString(),
                    Unit        = e.Unit,
                    LabelKeys   = e.LabelKeys,
                    Cardinality = e.Cardinality,
                    LastSeenMs  = e.LastSeenMs,
                });
            return Results.Json(entries, MetricJson.Web.ListMetricCatalogDto);
        }).RequireAuthorization(ViewPolicies.Metrics);

        // GET /api/metrics/stats?from=&to=&bucket=
        // The Statistics page's Metrics band: the catalog by kind, the cold segments' bytes spread
        // over the window's buckets, the top metrics by bytes, the store's totals and the hot tier.
        // Everything comes from the catalogue the engine already keeps (IMetricStats) — no file is
        // opened, so a three-month window costs the same as a day's.
        //   from    — ISO-8601 lower bound (default: to − 24 h)
        //   to      — ISO-8601 upper bound (default: now)
        //   bucket  — bucket size in seconds (default: ~96 columns; widened past 2 000 columns)
        // A metric literally named "stats" is reached as /api/metrics/stats?… never: the literal
        // route wins, as it does for "catalog" and "names".
        app.MapGet("/api/metrics/stats", (IMetricStats stats, IMetricCatalog catalog, string? from, string? to, int? bucket) =>
        {
            var now = DateTimeOffset.UtcNow;
            if (!TryParseInstant(to,   out var toParsed))   return Results.BadRequest("'to' is not an ISO-8601 instant.");
            if (!TryParseInstant(from, out var fromParsed)) return Results.BadRequest("'from' is not an ISO-8601 instant.");
            var toUtc   = toParsed   ?? now;
            var fromUtc = fromParsed ?? QueryWindow.DayBefore(toUtc);
            if (fromUtc > toUtc) return Results.BadRequest("'from' is later than 'to'.");
            // The arithmetic below is in nanoseconds since 1970 in a long, which reaches 1677–2262:
            // a window is refused outside the years the store can hold rather than wrapped around.
            if (fromUtc < DateTimeOffset.UnixEpoch) return Results.BadRequest("'from' is before 1970.");
            if (toUtc > now.AddDays(1)) return Results.BadRequest("'to' is more than a day ahead.");

            var dto = MetricStoreStats.Build(stats.GetStoreSnapshot(), catalog.GetCatalog(), fromUtc, toUtc, bucket ?? 0, now);
            // After the read, before the answer, as every buffered metric endpoint asks (#95).
            if (MetricStoreGate.IsClosed(stats)) return MetricStoreGate.Closed;
            return Results.Json(dto, MetricJson.Web.MetricStatsDto);
        }).RequireAuthorization(ViewPolicies.Metrics);

        // GET /api/metrics/{name}/labels
        app.MapGet("/api/metrics/{name}/labels", (IMetricCatalog catalog, string name) =>
            Results.Json(catalog.GetLabelKeys(name), MetricJson.Web.IReadOnlyListString)
        ).RequireAuthorization(ViewPolicies.Metrics);

        // GET /api/metrics/{name}/labels/{key}/values
        app.MapGet("/api/metrics/{name}/labels/{key}/values", (IMetricCatalog catalog, string name, string key) =>
            Results.Json(catalog.GetLabelValues(name, key), MetricJson.Web.IReadOnlyListString)
        ).RequireAuthorization(ViewPolicies.Metrics);

        // POST /api/metrics/query  — server-side typed aggregation
        app.MapPost("/api/metrics/query", async (HttpContext ctx, IMetricAggregator agg) =>
        {
            MetricQueryDto? dto;
            try { dto = await ctx.Request.ReadFromJsonAsync(MetricJson.Web.MetricQueryDto, ctx.RequestAborted); }
            catch { return Results.BadRequest("Invalid JSON"); }

            if (dto is null || string.IsNullOrWhiteSpace(dto.Metric))
                return Results.BadRequest("'metric' is required");

            var series = await agg.QueryAsync(ToRequest(dto), ctx.RequestAborted);
            if (MetricStoreGate.IsClosed(agg)) return MetricStoreGate.Closed;
            return MetricSeriesJson.Array(series);
        }).RequireAuthorization(ViewPolicies.Metrics);

        // POST /api/metrics/expr  — binary metric expression (A op B)
        app.MapPost("/api/metrics/expr", async (HttpContext ctx, IMetricAggregator agg) =>
        {
            MetricExprDto? dto;
            try { dto = await ctx.Request.ReadFromJsonAsync(MetricJson.Web.MetricExprDto, ctx.RequestAborted); }
            catch { return Results.BadRequest("Invalid JSON"); }
            if (dto?.Left is null || dto.Right is null) return Results.BadRequest("'left' and 'right' are required");

            var req = new MetricExprRequest
            {
                Left  = ToRequest(dto.Left),
                Right = ToRequest(dto.Right),
                Op    = Enum.TryParse<MetricExprOp>(dto.Op, true, out var op) ? op : MetricExprOp.Div,
                Scale = dto.Scale is > 0 ? dto.Scale.Value : 1,
                Name  = dto.Name,
            };
            var series = await agg.EvalExprAsync(req, ctx.RequestAborted);
            if (MetricStoreGate.IsClosed(agg)) return MetricStoreGate.Closed;
            return MetricSeriesJson.Single(series);
        }).RequireAuthorization(ViewPolicies.Metrics);

        // GET /api/metrics/{name}/heatmap?from=&to=&step=&filters=k:v,k2:v2
        app.MapGet("/api/metrics/{name}/heatmap", async (HttpContext ctx, IMetricAggregator agg, string name) =>
        {
            var from = ParseDate(ctx.Request.Query["from"]);
            var to   = ParseDate(ctx.Request.Query["to"]);
            var step = ParseStep(ctx.Request.Query["step"]);
            var filters = ParseFilters(ctx.Request.Query["filters"]);

            var hm      = await agg.HeatmapAsync(name, from, to, step, filters, ctx.RequestAborted);
            if (MetricStoreGate.IsClosed(agg)) return MetricStoreGate.Closed;
            var columns = new HeatmapColumnDto[hm.Columns.Length];
            for (int i = 0; i < columns.Length; i++)
                columns[i] = new HeatmapColumnDto { Ts = hm.Columns[i].Ts, Counts = hm.Columns[i].Counts };
            return Results.Json(new HeatmapDto
            {
                Bounds  = hm.Bounds,
                Unit    = hm.Unit,
                Columns = columns,
            }, MetricJson.Web.HeatmapDto);
        }).RequireAuthorization(ViewPolicies.Metrics);

        // GET /api/metrics/{name}/exemplars?from=&to=&filters=k:v&limit=
        app.MapGet("/api/metrics/{name}/exemplars", (HttpContext ctx, IMetricExemplars store, string name) =>
        {
            var from    = ParseDate(ctx.Request.Query["from"]);
            var to      = ParseDate(ctx.Request.Query["to"]);
            var filters = ParseFilters(ctx.Request.Query["filters"]);
            int limit   = int.TryParse(ctx.Request.Query["limit"], out var l) ? Math.Clamp(l, 1, 1000) : 200;

            var found  = store.GetExemplars(name, from, to, filters, limit);
            var result = new List<ExemplarDto>(found.Count);
            foreach (var e in found)
                result.Add(new ExemplarDto
                {
                    Ts      = e.TimestampUnixNano,
                    Value   = e.Value,
                    TraceId = e.TraceId,
                    SpanId  = e.SpanId,
                    Labels  = LabelDictionary(e.Labels),
                });
            return Results.Json(result, MetricJson.Web.ListExemplarDto);
        }).RequireAuthorization(ViewPolicies.Metrics);

        // GET /api/metrics/{name}?from=&to=&step=  — raw series (no aggregation)
        app.MapGet("/api/metrics/{name}", (HttpContext ctx, IMetricQuery query, string name) =>
        {
            var from = ParseDate(ctx.Request.Query["from"]);
            var to   = ParseDate(ctx.Request.Query["to"]);
            var step = ParseStep(ctx.Request.Query["step"]);
            if (MetricStoreGate.IsClosed(query)) return MetricStoreGate.Closed;   // streamed: asked before it starts

            // Each series is written as storage produces it; none is held once written. The answer
            // carries ts / value / count / sum only, so the storage need build no bucket arrays.
            return MetricSeriesJson.Array(query.QueryAsync(name, from, to, step, null, MetricPointFields.NoBuckets, ctx.RequestAborted));
        }).RequireAuthorization(ViewPolicies.Metrics);
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    private static MetricQueryRequest ToRequest(MetricQueryDto dto) => new()
    {
        Metric      = dto.Metric,
        From        = ParseDate(dto.From),
        To          = ParseDate(dto.To),
        Step        = ParseStep(dto.Step),
        Aggregation = Enum.TryParse<MetricAggregation>(dto.Aggregation, true, out var a) ? a : MetricAggregation.None,
        Quantile    = dto.Quantile,
        GroupBy     = dto.GroupBy,
        Filters     = dto.Filters,
        TopK        = dto.Topk,
    };

    /// <summary>
    /// A label set as the DTO's dictionary, in the set's order — what <c>Pairs.ToDictionary</c>
    /// built, without the pair view and the LINQ iterator. A repeated key keeps the last value of its
    /// run and a null key is skipped, as <see cref="MetricSeriesJson.WriteLabels"/> writes them: a set
    /// stored before ingest collapsed repeated keys (#92) must not fail the answer — ToDictionary
    /// threw on it, a 500 for every exemplar of the metric.
    /// </summary>
    private static Dictionary<string, string> LabelDictionary(LabelSet labels)
    {
        var dict = new Dictionary<string, string>(labels.Count);
        for (int i = 0; i < labels.Count; i++)
            if (labels.KeyAt(i) is { } key) dict[key] = labels.ValueAt(i);
        return dict;
    }

    private static DateTimeOffset? ParseDate(string? s) =>
        DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var v) ? v : null;

    /// <summary>
    /// <see cref="ParseDate"/> that tells an absent bound from a malformed one: the stats endpoint
    /// answers 400 to the latter, where the others quietly fall back to their default window.
    /// </summary>
    private static bool TryParseInstant(string? s, out DateTimeOffset? value)
    {
        value = null;
        if (string.IsNullOrWhiteSpace(s)) return true;
        if (!DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var v)) return false;
        value = v;
        return true;
    }

    /// <summary>Accepts "15", "15s", "5m", "1h", or a TimeSpan string ("00:00:15").</summary>
    private static TimeSpan? ParseStep(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        s = s.Trim();
        if (int.TryParse(s, out var secs)) return TimeSpan.FromSeconds(secs);

        char suffix = s[^1];
        if ("smhd".IndexOf(suffix) >= 0 && double.TryParse(s[..^1], CultureInfo.InvariantCulture, out var n))
            return suffix switch
            {
                's' => TimeSpan.FromSeconds(n),
                'm' => TimeSpan.FromMinutes(n),
                'h' => TimeSpan.FromHours(n),
                'd' => TimeSpan.FromDays(n),
                _   => null,
            };

        return TimeSpan.TryParse(s, out var ts) ? ts : null;
    }

    private static Dictionary<string, string>? ParseFilters(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var dict = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var pair in raw.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = pair.IndexOf(':');
            if (eq <= 0) continue;
            dict[pair[..eq].Trim()] = pair[(eq + 1)..].Trim();
        }
        return dict.Count == 0 ? null : dict;
    }
}

// ── DTOs ────────────────────────────────────────────────────────────────────────

/// <summary>Request body for POST /api/metrics/query.</summary>
public sealed class MetricQueryDto
{
    public string                      Metric      { get; init; } = string.Empty;
    public string?                     From        { get; init; }
    public string?                     To          { get; init; }
    public string?                     Step        { get; init; }
    public string                      Aggregation { get; init; } = "none";
    public double?                     Quantile    { get; init; }
    public string[]?                   GroupBy     { get; init; }
    public Dictionary<string, string>? Filters     { get; init; }
    public int?                        Topk        { get; init; }
}

/// <summary>Request body for POST /api/metrics/expr.</summary>
public sealed class MetricExprDto
{
    public MetricQueryDto? Left  { get; init; }
    public MetricQueryDto? Right { get; init; }
    public string?         Op    { get; init; }
    public double?         Scale { get; init; }
    public string?         Name  { get; init; }
}

/// <summary>Catalog entry for the Explore UI.</summary>
public sealed class MetricCatalogDto
{
    public string   Name        { get; init; } = string.Empty;
    public string   Type        { get; init; } = string.Empty;
    public string   Unit        { get; init; } = string.Empty;
    public string[] LabelKeys   { get; init; } = [];
    public int      Cardinality { get; init; }
    public long     LastSeenMs  { get; init; }
}

/// <summary>JSON DTO for a metric time series.</summary>
public sealed class MetricSeriesDto
{
    public string                     Name   { get; init; } = string.Empty;
    public string                     Kind   { get; init; } = string.Empty;
    public string                     Unit   { get; init; } = string.Empty;
    public Dictionary<string, string> Labels { get; init; } = [];
    public List<MetricPointDto>       Points { get; init; } = [];
}

/// <summary>An exemplar: sampled measurement linked to a trace.</summary>
public sealed class ExemplarDto
{
    public long                       Ts      { get; init; }
    /// <summary><c>null</c> on the wire when NaN or ±Infinity (#92) — see <see cref="NonFiniteAsNullConverter"/>.</summary>
    [JsonConverter(typeof(NonFiniteAsNullConverter))]
    public double                     Value   { get; init; }
    public string                     TraceId { get; init; } = string.Empty;
    public string                     SpanId  { get; init; } = string.Empty;
    public Dictionary<string, string> Labels  { get; init; } = [];
}

/// <summary>A single data point in a metric time series.</summary>
public sealed class MetricPointDto
{
    public long   Ts    { get; init; }
    public double Value { get; init; }
    public long   Count { get; init; }
    public double Sum   { get; init; }
}

/// <summary>Histogram heatmap payload.</summary>
public sealed class HeatmapDto
{
    /// <summary>A non-finite bound (an exporter's <c>+Inf</c>) is <c>null</c> on the wire (#92).</summary>
    [JsonConverter(typeof(NonFiniteAsNullArrayConverter))]
    public double[]            Bounds  { get; init; } = [];
    public string              Unit    { get; init; } = string.Empty;
    public HeatmapColumnDto[]  Columns { get; init; } = [];
}

public sealed class HeatmapColumnDto
{
    public long     Ts     { get; init; }
    /// <summary>Deltas of integer counts, so finite; written like <see cref="HeatmapDto.Bounds"/> all the same.</summary>
    [JsonConverter(typeof(NonFiniteAsNullArrayConverter))]
    public double[] Counts { get; init; } = [];
}
