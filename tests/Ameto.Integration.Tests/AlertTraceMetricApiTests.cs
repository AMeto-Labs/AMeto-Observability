using System.Buffers;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MessagePack;
using Microsoft.Extensions.DependencyInjection;
using Ameto.Alerts;
using Ameto.Core;
using Ameto.Metrics;
using Ameto.Metrics.Storage;
using Ameto.Tracing;
using Ameto.Tracing.Storage;
using Ameto.Server.Auth;

namespace Ameto.Integration.Tests;

/// <summary>
/// The API of trace and metric rules: what a save refuses and where, what the preview reads and
/// says about it, and who sees a group's key. Every test names services and metrics of its own:
/// the host is shared by the class.
/// </summary>
public sealed class AlertTraceMetricApiTests : IClassFixture<AmetoWebAppFactory>
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(60);
    private readonly AmetoWebAppFactory _factory;
    private static long _nextId = 1_000;

    public AlertTraceMetricApiTests(AmetoWebAppFactory factory) => _factory = factory;

    private HttpClient As(string role = "admin", int? perm = null)
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Add(TestAuthHandler.RoleHeader, role);
        if (perm is { } p) client.DefaultRequestHeaders.Add(TestAuthHandler.PermHeader, p.ToString());
        return client;
    }

    private static async Task<(HttpStatusCode Status, JsonElement Body)> PostAsync(HttpClient client, string path, object body)
    {
        var resp = await client.PostAsJsonAsync(path, body);
        var text = await resp.Content.ReadAsStringAsync();
        return (resp.StatusCode, text.Length == 0 ? default : JsonDocument.Parse(text).RootElement.Clone());
    }

    /// <summary><paramref name="count"/> spans of a service, <paramref name="agoSeconds"/> old, in this host's own trace store.</summary>
    private async Task SeedSpans(
        string service, int count, string name = "GET /x", bool error = false, int durationMs = 5, string? route = null, int agoSeconds = 60)
    {
        var engine = _factory.Services.GetRequiredService<TraceStorageEngine>();
        await engine.ColdLoadCompleted.WaitAsync(Patience);
        byte[] attrs = route is null ? [] : Blob(("http.route", route));
        long start = (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - agoSeconds * 1_000L) * 1_000_000L;
        for (int i = 0; i < count; i++)
        {
            ulong id = (ulong)Interlocked.Increment(ref _nextId);
            Assert.True(engine.WriteSpan(new SpanIngestItem
            {
                TraceId = new TraceId(0, id), SpanId = new SpanId(id),
                StartTimeUnixNano = start - i * 1_000_000L, DurationNanos = durationMs * 1_000_000L,
                Name = name, ServiceName = service, Kind = SpanKind.Server,
                Status = error ? SpanStatusCode.Error : SpanStatusCode.Ok, AttributesBytes = attrs,
            }));
        }
    }

    private async Task SeedGauge(string metric, params (double Value, string Route, string Env)[] points)
    {
        var engine = _factory.Services.GetRequiredService<MetricStorageEngine>();
        await engine.ColdLoadCompleted.WaitAsync(Patience);
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * 1_000_000L;
        engine.Ingest(points.Select(p => new MetricIngestItem
        {
            Name = metric, Kind = MetricKind.Gauge, Unit = "ms",
            Labels = new LabelSet([new("service.name", "web"), new("route", p.Route), new("env", p.Env)]),
            TimestampUnixNano = now - 30_000_000_000L, ScalarValue = p.Value,
        }).ToArray());
    }

    private static byte[] Blob(params (string Key, string Value)[] attrs)
    {
        var buf = new ArrayBufferWriter<byte>();
        var w = new MessagePackWriter(buf);
        w.WriteMapHeader(attrs.Length);
        foreach (var (k, v) in attrs) { w.Write(k); w.Write(v); }
        w.Flush();
        return buf.WrittenSpan.ToArray();
    }

    // ── Refusals ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task A_trace_rule_is_refused_by_the_traces_pages_own_parser_and_names_the_part_at_fault()
    {
        var admin = As();

        async Task<string?> FieldOf(object rule)
        {
            var (status, body) = await PostAsync(admin, "/api/alerts/validate", rule);
            if (status == HttpStatusCode.OK) return null;
            Assert.Equal(HttpStatusCode.BadRequest, status);
            Assert.False(string.IsNullOrEmpty(body.GetProperty("error").GetString()));
            return body.GetProperty("field").GetString();
        }

        Assert.Equal("filter",  await FieldOf(new { source = "Trace", filter = "{ status = }", measure = new { kind = "count" } }));
        Assert.Equal("filter",  await FieldOf(new { source = "Trace", filter = "status = error", measure = new { kind = "count" } }));
        Assert.Equal("measure", await FieldOf(new { source = "Trace", measure = new { kind = "countOf" } }));   // a log rule's
        Assert.Equal("measure", await FieldOf(new { source = "Trace", measure = new { kind = "median" } }));
        Assert.Equal("measure", await FieldOf(new { source = "Trace", measure = new { kind = "p95", property = "duration" } }));
        Assert.Equal("groupBy", await FieldOf(new { source = "Trace", measure = new { kind = "count" }, groupBy = new[] { "duration" } }));
        Assert.Equal("groupBy", await FieldOf(new { source = "Trace", measure = new { kind = "count" }, groupBy = new[] { "service", "service.name" } }));
        Assert.Equal("groupBy", await FieldOf(new { source = "Trace", measure = new { kind = "count" }, groupBy = new[] { "a", "b", "c", "d", "e" } }));
        // A filter, keys or a split without a measure: a rule of the old kind would not read them.
        Assert.Equal("measure", await FieldOf(new { source = "Trace", filter = "{ status = error }" }));
        Assert.Equal("measure", await FieldOf(new { source = "Trace", perGroup = true, groupBy = new[] { "service" } }));
        // A trace rule's measure on a log rule, and the other way round.
        Assert.Equal("measure", await FieldOf(new { source = "Log", measure = new { kind = "p95" } }));
        Assert.Equal("measure", await FieldOf(new { source = "Log", measure = new { kind = "p95", property = "Elapsed" } }));
        Assert.Equal("measure", await FieldOf(new { source = "Log", measure = new { kind = "errorRate", property = "Elapsed" }, groupBy = new[] { "@service" } }));

        Assert.Null(await FieldOf(new { source = "Trace", service = "checkout", traceMetric = "P95Ms" }));   // the old kind
        Assert.Null(await FieldOf(new
        {
            source = "Trace", filter = "{ status = error && .http.route = \"/api/pay\" }", measure = new { kind = "errorRate" },
            groupBy = new[] { "service", ".http.route" }, perGroup = true,
        }));
    }

    [Fact]
    public async Task A_metric_rule_is_refused_for_an_aggregation_or_label_the_engine_does_not_have()
    {
        var admin = As();

        async Task<string?> FieldOf(object rule)
        {
            var (status, body) = await PostAsync(admin, "/api/alerts/validate", rule);
            if (status == HttpStatusCode.OK) return null;
            Assert.Equal(HttpStatusCode.BadRequest, status);
            return body.GetProperty("field").GetString();
        }

        Assert.Equal("aggregation", await FieldOf(new { source = "Metric", metric = "m", aggregation = "median" }));
        Assert.Equal("aggregation", await FieldOf(new { source = "Metric", metric = "m", aggregation = "3" }));
        Assert.Equal("quantile",    await FieldOf(new { source = "Metric", metric = "m", aggregation = "quantile" }));
        Assert.Equal("quantile",    await FieldOf(new { source = "Metric", metric = "m", aggregation = "quantile", quantile = 95.0 }));
        Assert.Equal("labels",      await FieldOf(new { source = "Metric", metric = "m", labels = new Dictionary<string, string> { [" "] = "x" } }));
        Assert.Equal("groupBy",     await FieldOf(new { source = "Metric", metric = "m", groupBy = new[] { "route", "" }, perGroup = true }));
        Assert.Equal("measure",     await FieldOf(new { source = "Metric", metric = "m", measure = new { kind = "avg" } }));

        Assert.Null(await FieldOf(new { source = "Metric", metric = "m", aggregation = "quantile", quantile = 0.95 }));
        Assert.Null(await FieldOf(new
        {
            source = "Metric", metric = "m", aggregation = "Rate", labels = new Dictionary<string, string> { ["env"] = "prod|staging" },
            groupBy = new[] { "route" }, perGroup = true,
        }));
    }

    /// <summary>
    /// A rule saved before this build with an aggregation the engine reads as <c>last</c> stays editable:
    /// a save that leaves its definition as it is is not held to the new check.
    /// </summary>
    [Fact]
    public async Task A_saved_metric_rule_with_an_unknown_aggregation_stays_editable()
    {
        var store = _factory.Services.GetRequiredService<AlertRuleStore>();
        store.Upsert(new AlertRule { Id = "odd-agg", Name = "odd", Source = AlertSource.Metric, Metric = "m", Aggregation = "median" });

        var admin = As();
        var resp = await admin.PutAsJsonAsync("/api/alerts/odd-agg", new
        {
            name = "odd, renamed", source = "Metric", metric = "m", aggregation = "median", enabled = false,
        });
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);

        var changed = await admin.PutAsJsonAsync("/api/alerts/odd-agg", new { name = "odd", source = "Metric", metric = "m2", aggregation = "median" });
        Assert.Equal(HttpStatusCode.BadRequest, changed.StatusCode);
    }

    [Fact]
    public async Task A_trace_rules_measure_keys_and_split_survive_the_api()
    {
        var admin = As();
        var (status, created) = await PostAsync(admin, "/api/alerts", new
        {
            name = "trace round trip", source = "Trace", filter = "{ status = error }", measure = new { kind = "p95" },
            groupBy = new[] { "service", ".http.route" }, perGroup = true, threshold = 500.0,
        });
        Assert.Equal(HttpStatusCode.Created, status);
        var back = await admin.GetFromJsonAsync<JsonElement>($"/api/alerts/{created.GetProperty("id").GetString()}");
        Assert.Equal("{ status = error }", back.GetProperty("filter").GetString());
        Assert.Equal("P95", back.GetProperty("measure").GetProperty("kind").GetString());
        Assert.Equal(new[] { "service", ".http.route" }, back.GetProperty("groupBy").EnumerateArray().Select(e => e.GetString()));
        Assert.True(back.GetProperty("perGroup").GetBoolean());
    }

    /// <summary>
    /// The editor says where a trace rule's numbers come from as soon as the rule parses, before
    /// its preview: the save check names the road a check reads it by, by the evaluator's own choice.
    /// </summary>
    [Fact]
    public async Task The_save_check_of_a_trace_rule_names_the_road_a_check_reads_it_by()
    {
        var admin = As();

        async Task<string?> RoadOf(object rule)
        {
            var (status, body) = await PostAsync(admin, "/api/alerts/validate", rule);
            Assert.Equal(HttpStatusCode.OK, status);
            var road = body.GetProperty("road");
            return road.ValueKind == JsonValueKind.Null ? null : road.GetString();
        }

        Assert.Equal("stats", await RoadOf(new { source = "Trace", measure = new { kind = "errorRate" } }));
        Assert.Equal("stats", await RoadOf(new
        {
            source = "Trace", filter = "{ service = \"checkout\" }", measure = new { kind = "p95" }, groupBy = new[] { "service" }, perGroup = true,
        }));
        Assert.Equal("spans", await RoadOf(new { source = "Trace", filter = "{ status = error }", measure = new { kind = "count" } }));
        Assert.Equal("spans", await RoadOf(new { source = "Trace", filter = "{ service = \"checkout\" }", measure = new { kind = "avg" } }));
        Assert.Equal("spans", await RoadOf(new { source = "Trace", measure = new { kind = "count" }, groupBy = new[] { ".http.route" }, perGroup = true }));
        // A rule of the old kind: its statistic decides, and only an average is read from spans.
        Assert.Equal("stats", await RoadOf(new { source = "Trace", service = "checkout", traceMetric = "P95Ms" }));
        Assert.Equal("stats", await RoadOf(new { source = "Trace", traceMetric = "SpanCount" }));
        Assert.Equal("spans", await RoadOf(new { source = "Trace", service = "checkout", traceMetric = "AvgDurationMs" }));
        // Any other rule has no road.
        Assert.Null(await RoadOf(new { source = "Log", filter = "@l = 'Error'" }));
        Assert.Null(await RoadOf(new { source = "Metric", metric = "m" }));
    }

    // ── Preview ───────────────────────────────────────────────────────────────

    [Fact]
    public async Task The_preview_of_a_trace_rule_says_which_road_it_read_and_its_groups()
    {
        await SeedSpans("pv-checkout", 4, name: "POST /pay", error: true, durationMs: 300, route: "/pay");
        await SeedSpans("pv-checkout", 6, name: "GET /cart", error: false, durationMs: 4, route: "/cart");

        var (status, spans) = await PostAsync(As(), "/api/alerts/preview", new
        {
            source = "Trace", filter = "{ service = \"pv-checkout\" && status = error }", measure = new { kind = "count" },
            groupBy = new[] { ".http.route" }, threshold = 3.0, windowSeconds = 600,
        });
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("spans", spans.GetProperty("road").GetString());
        Assert.InRange(spans.GetProperty("scanned").GetInt32(), 4, 10);   // the error spans, or every span of the service the scan met
        Assert.False(spans.TryGetProperty("spansRead", out _));
        Assert.Equal(4, spans.GetProperty("value").GetDouble());
        var group = Assert.Single(spans.GetProperty("groups").EnumerateArray());
        Assert.Equal("/pay", group.GetProperty("label").GetString());
        Assert.True(group.GetProperty("wouldFire").GetBoolean());

        var (_, stats) = await PostAsync(As(), "/api/alerts/preview", new
        {
            source = "Trace", filter = "{ service = \"pv-checkout\" }", measure = new { kind = "errorRate" },
            threshold = 30.0, windowSeconds = 600,
        });
        Assert.Equal("stats", stats.GetProperty("road").GetString());
        Assert.False(stats.TryGetProperty("scanned", out _));
        Assert.Equal(40, stats.GetProperty("value").GetDouble(), 9);
        Assert.True(stats.GetProperty("wouldFire").GetBoolean());
    }

    [Fact]
    public async Task The_preview_of_a_read_stopped_at_its_limit_says_by_how_many_spans_and_decides_only_a_floor()
    {
        await SeedSpans("pv-many", AlertEvaluator.MaxTraceSpans + 20, name: "GET /many", error: true);

        var (_, count) = await PostAsync(As(), "/api/alerts/preview", new
        {
            source = "Trace", filter = "{ service = \"pv-many\" && name = \"GET /many\" }", measure = new { kind = "count" },
            threshold = 5000.0, windowSeconds = 600,
        });
        Assert.Equal(AlertEvaluator.MaxTraceSpans, count.GetProperty("spansRead").GetInt32());
        Assert.True(count.GetProperty("partial").GetBoolean());
        Assert.Contains("newest 10,000 spans", count.GetProperty("partialReason").GetString());
        Assert.True(count.GetProperty("wouldFire").GetBoolean());

        var (_, rate) = await PostAsync(As(), "/api/alerts/preview", new
        {
            source = "Trace", filter = "{ service = \"pv-many\" && name = \"GET /many\" }", measure = new { kind = "errorRate" },
            threshold = 50.0, windowSeconds = 600,
        });
        Assert.Equal(JsonValueKind.Null, rate.GetProperty("value").ValueKind);   // the newest spans' rate is not the window's
        Assert.False(rate.GetProperty("wouldFire").GetBoolean());
    }

    [Fact]
    public async Task A_read_stopped_at_its_limit_shows_its_groups_and_its_history_as_a_check_acts_on_them()
    {
        // The newest 10-minute window: two routes, 12 000 spans of 600 ms — a read of it stops at its
        // newest 10 000, both routes among them. 20 minutes back: 100 spans of /a, 300 ms, read whole.
        await SeedSpans("pv-capped", 6_000, name: "GET /a", error: true, durationMs: 600, route: "/a");
        await SeedSpans("pv-capped", 6_000, name: "GET /b", error: true, durationMs: 600, route: "/b");
        await SeedSpans("pv-capped", 100, name: "GET /a", error: true, durationMs: 300, route: "/a", agoSeconds: 1_500);

        async Task<JsonElement> Preview(string kind, double threshold)
        {
            var (status, body) = await PostAsync(As(), "/api/alerts/preview", new
            {
                source = "Trace", filter = "{ service = \"pv-capped\" }", measure = new { kind },
                groupBy = new[] { ".http.route" }, perGroup = true, threshold, windowSeconds = 600, range = "1h",
            });
            Assert.Equal(HttpStatusCode.OK, status);
            Assert.Equal(AlertEvaluator.MaxTraceSpans, body.GetProperty("spansRead").GetInt32());
            Assert.Equal(2, body.GetProperty("groups").GetArrayLength());
            return body;
        }
        static JsonElement Newest(JsonElement p) => p.GetProperty("history").GetProperty("points").EnumerateArray().Last();
        static string[] Drawn(JsonElement p) =>
            p.GetProperty("history").GetProperty("groups").EnumerateArray().Select(g => g.GetProperty("label").GetString()!).ToArray();

        // The newest spans' p95 is no route's p95: no value and past nothing — now, and in the history,
        // which neither draws it nor makes a peak, a median or a threshold of it. The older window, read
        // whole, is a value: /a's p95 there (about 490 ms, where the newest spans' is about 975).
        var p95 = await Preview("p95", 1.0);
        Assert.Equal(JsonValueKind.Null, p95.GetProperty("value").ValueKind);
        Assert.All(p95.GetProperty("groups").EnumerateArray(), g =>
        {
            Assert.Equal(JsonValueKind.Null, g.GetProperty("value").ValueKind);
            Assert.False(g.GetProperty("wouldFire").GetBoolean());
        });
        Assert.Equal(0, p95.GetProperty("groupsPast").GetInt32());
        Assert.Equal(["/a"], Drawn(p95));
        Assert.Equal(JsonValueKind.Null, Newest(p95).GetProperty("value").ValueKind);
        Assert.Equal(JsonValueKind.Null, Assert.Single(Newest(p95).GetProperty("groups").EnumerateArray()).ValueKind);
        Assert.InRange(p95.GetProperty("history").GetProperty("peak").GetDouble(), 250, 500);
        Assert.Equal(1, p95.GetProperty("history").GetProperty("firings").GetInt32());   // the older window's /a; the newest decides nothing

        // A count's floor past "> 1000" proves the breach: each route's floor is shown, and past.
        var past = await Preview("count", 1000.0);
        Assert.All(past.GetProperty("groups").EnumerateArray(), g =>
        {
            Assert.InRange(g.GetProperty("value").GetDouble(), 4_000, 6_000);
            Assert.True(g.GetProperty("wouldFire").GetBoolean());
        });
        Assert.Equal(2, past.GetProperty("groupsPast").GetInt32());
        Assert.InRange(Newest(past).GetProperty("value").GetDouble(), 5_000, 6_000);
        Assert.All(Newest(past).GetProperty("groups").EnumerateArray(), v => Assert.InRange(v.GetDouble(), 4_000, 6_000));

        // Under "> 7000" a floor proves nothing — the 2 000 spans not read may hold the rest. The older
        // window's 100 are the history's peak; the floors near 6 000 are not drawn.
        var unproven = await Preview("count", 7000.0);
        Assert.Equal(JsonValueKind.Null, unproven.GetProperty("value").ValueKind);
        Assert.All(unproven.GetProperty("groups").EnumerateArray(), g => Assert.Equal(JsonValueKind.Null, g.GetProperty("value").ValueKind));
        Assert.Equal(0, unproven.GetProperty("groupsPast").GetInt32());
        Assert.Equal(["/a"], Drawn(unproven));
        Assert.Equal(JsonValueKind.Null, Newest(unproven).GetProperty("value").ValueKind);
        Assert.Equal(JsonValueKind.Null, Assert.Single(Newest(unproven).GetProperty("groups").EnumerateArray()).ValueKind);
        Assert.Equal(100, unproven.GetProperty("history").GetProperty("peak").GetDouble());
    }

    [Fact]
    public async Task The_preview_of_a_metric_rule_split_by_a_label_lists_its_groups_under_its_label_filter()
    {
        await SeedGauge("pv.latency", (10, "/a", "prod"), (90, "/b", "prod"), (200, "/c", "staging"));

        var (status, p) = await PostAsync(As(), "/api/alerts/preview", new
        {
            source = "Metric", metric = "pv.latency", aggregation = "max", labels = new Dictionary<string, string> { ["env"] = "prod" },
            groupBy = new[] { "route" }, perGroup = true, threshold = 50.0, windowSeconds = 600,
        });
        Assert.Equal(HttpStatusCode.OK, status);
        var groups = p.GetProperty("groups").EnumerateArray().ToDictionary(g => g.GetProperty("label").GetString()!, g => g.GetProperty("value").GetDouble());
        Assert.Equal((2, 90d, 10d), (groups.Count, groups["/b"], groups["/a"]));
        Assert.Equal(90, p.GetProperty("value").GetDouble());
        Assert.Equal(1, p.GetProperty("groupsPast").GetInt32());
        Assert.False(p.TryGetProperty("road", out _));
    }

    // ── Who sees a key ────────────────────────────────────────────────────────

    [Fact]
    public async Task A_trace_or_metric_groups_key_is_shown_only_to_a_user_who_may_view_its_source()
    {
        await SeedSpans("keyed-traces", 3, error: true, route: "/keyed");
        await SeedGauge("keyed.latency", (80, "/keyed-m", "prod"));
        var (s1, trace) = await PostAsync(As(), "/api/alerts", new
        {
            name = "keyed traces", source = "Trace", filter = "{ service = \"keyed-traces\" }", measure = new { kind = "count" },
            groupBy = new[] { ".http.route" }, perGroup = true, threshold = 1.0, windowSeconds = 600, cooldownSeconds = 1,
        });
        var (s2, metric) = await PostAsync(As(), "/api/alerts", new
        {
            name = "keyed metrics", source = "Metric", metric = "keyed.latency", aggregation = "max",
            groupBy = new[] { "route" }, perGroup = true, threshold = 50.0, windowSeconds = 600, cooldownSeconds = 1,
        });
        Assert.Equal((HttpStatusCode.Created, HttpStatusCode.Created), (s1, s2));
        string traceId = trace.GetProperty("id").GetString()!, metricId = metric.GetProperty("id").GetString()!;

        await _factory.Services.GetRequiredService<AlertEvaluator>().EvaluateOnceAsync();

        async Task<JsonElement> StateAs(int perm, string id) =>
            (await As("viewer", perm).GetFromJsonAsync<JsonElement>("/api/alerts/state"))
                .EnumerateArray().Single(s => s.GetProperty("ruleId").GetString() == id);

        Assert.Equal("/keyed", (await StateAs((int)ViewPermissions.Traces, traceId)).GetProperty("groups")[0].GetProperty("label").GetString());
        Assert.Equal("/keyed-m", (await StateAs((int)ViewPermissions.Metrics, metricId)).GetProperty("groups")[0].GetProperty("label").GetString());

        var traceHidden  = await StateAs((int)(ViewPermissions.Logs | ViewPermissions.Metrics), traceId);
        var metricHidden = await StateAs((int)(ViewPermissions.Logs | ViewPermissions.Traces), metricId);
        foreach (var hidden in new[] { traceHidden, metricHidden })
        {
            Assert.Equal(JsonValueKind.Null, hidden.GetProperty("groups").ValueKind);
            Assert.Equal(1, hidden.GetProperty("groupsFiring").GetInt32());
        }

        var history = await As("viewer", (int)ViewPermissions.Logs).GetFromJsonAsync<JsonElement>("/api/alerts/history");
        foreach (var id in new[] { traceId, metricId })
        {
            var entry = history.EnumerateArray().First(h => h.GetProperty("ruleId").GetString() == id);
            Assert.Equal("(a group)", entry.GetProperty("group").GetString());
        }
    }
}
