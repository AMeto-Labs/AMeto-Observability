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

    /// <summary>
    /// <paramref name="count"/> spans of a service, <paramref name="agoSeconds"/> old, in this host's own trace store — or
    /// <paramref name="host"/>'s. Each starts a millisecond before the last, on the clock's millisecond less
    /// <paramref name="offsetNanos"/>: two seeds at one age share every instant they meet at unless one is moved off it.
    /// </summary>
    private async Task SeedSpans(
        string service, int count, string name = "GET /x", bool error = false, int durationMs = 5, string? route = null, int agoSeconds = 60,
        AmetoWebAppFactory? host = null, long offsetNanos = 0)
    {
        var engine = (host ?? _factory).Services.GetRequiredService<TraceStorageEngine>();
        await engine.ColdLoadCompleted.WaitAsync(Patience);
        byte[] attrs = route is null ? [] : Blob(("http.route", route));
        long start = (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - agoSeconds * 1_000L) * 1_000_000L - offsetNanos;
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
        Assert.Equal("filter",  await FieldOf(new { source = "Trace", filter = "{ status = eror }", measure = new { kind = "count" } }));   // was saved, and read as unset
        // A string the filter ends inside — right after an escaping backslash too, which threw past
        // the end of the text and answered 500 — is the parser's refusal, as any other.
        Assert.Equal("filter",  await FieldOf(new { source = "Trace", filter = "{ .a = \"x\\", measure = new { kind = "count" } }));
        Assert.Equal("filter",  await FieldOf(new { source = "Trace", filter = "{ .a = \"x }", measure = new { kind = "count" } }));
        var (saved, savedBody) = await PostAsync(admin, "/api/alerts", new
        {
            name = "unclosed", source = "Trace", filter = "{ .a = \"x\\", measure = new { kind = "count" },
        });
        Assert.Equal(HttpStatusCode.BadRequest, saved);
        Assert.Contains("is not closed", savedBody.GetProperty("error").GetString());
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
        Assert.Equal("metric",      await FieldOf(new { source = "Metric", aggregation = "max" }));
        Assert.Equal("metric",      await FieldOf(new { source = "Metric", metric = "  ", aggregation = "max" }));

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

    /// <summary>
    /// A metric rule saved before a save named its metric — a rule that reads nothing — can still
    /// be turned off and renamed; a definition that changes names one.
    /// </summary>
    [Fact]
    public async Task A_saved_metric_rule_with_no_metric_stays_editable_and_a_changed_one_names_it()
    {
        var store = _factory.Services.GetRequiredService<AlertRuleStore>();
        store.Upsert(new AlertRule { Id = "no-metric", Name = "none", Source = AlertSource.Metric, Aggregation = "max" });

        var admin = As();
        var resp = await admin.PutAsJsonAsync("/api/alerts/no-metric", new
        {
            name = "none, renamed", source = "Metric", aggregation = "max", enabled = false,
        });
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);

        var changed = await admin.PutAsJsonAsync("/api/alerts/no-metric", new { name = "none", source = "Metric", aggregation = "avg" });
        Assert.Equal(HttpStatusCode.BadRequest, changed.StatusCode);
        Assert.Equal("metric", (await changed.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("field").GetString());
    }

    /// <summary>
    /// A metric rule saved before the save trimmed its metric's name is compared by the name trimmed:
    /// a blank one is no metric, as an absent one is, and one with spaces around it is that metric —
    /// so a toggle of either changes nothing of the definition and is not held to it, here an
    /// aggregation the editor no longer offers. So is a name in another case: the engine finds a
    /// metric in any case, and the rule's groups take it for the same definition.
    /// </summary>
    [Fact]
    public async Task A_saved_metric_rule_whose_metric_has_spaces_around_it_stays_editable()
    {
        var store = _factory.Services.GetRequiredService<AlertRuleStore>();
        store.Upsert(new AlertRule { Id = "blank-metric",  Name = "blank",  Source = AlertSource.Metric, Metric = " ", Aggregation = "max" });
        store.Upsert(new AlertRule { Id = "spaced-metric", Name = "spaced", Source = AlertSource.Metric, Metric = " http_latency ", Aggregation = "median" });
        store.Upsert(new AlertRule { Id = "cased-metric",  Name = "cased",  Source = AlertSource.Metric, Metric = "HTTP_Latency",   Aggregation = "median" });

        var admin = As();
        var blank = await admin.PutAsJsonAsync("/api/alerts/blank-metric", new
        {
            name = "blank", source = "Metric", metric = " ", aggregation = "max", enabled = false,
        });
        Assert.Equal(HttpStatusCode.OK, blank.StatusCode);
        var spaced = await admin.PutAsJsonAsync("/api/alerts/spaced-metric", new
        {
            name = "spaced", source = "Metric", metric = " http_latency ", aggregation = "median", enabled = false,
        });
        Assert.Equal(HttpStatusCode.OK, spaced.StatusCode);
        var cased = await admin.PutAsJsonAsync("/api/alerts/cased-metric", new
        {
            name = "cased", source = "Metric", metric = "http_latency", aggregation = "median", enabled = false,
        });
        Assert.Equal(HttpStatusCode.OK, cased.StatusCode);
    }

    /// <summary>
    /// A metric rule is stored as the evaluator reads it and the editor offers it: the aggregation
    /// in lower case — "Quantile" from the API came back to the editor as no choice at all, and a
    /// save of it from the rule list lost its quantile — and the metric's name without spaces around it.
    /// </summary>
    [Fact]
    public async Task A_metric_rules_aggregation_is_stored_in_lower_case_and_its_metric_trimmed()
    {
        var admin = As();
        var (status, created) = await PostAsync(admin, "/api/alerts", new
        {
            name = "case", source = "Metric", metric = " http_latency ", aggregation = "Quantile", quantile = 0.9, threshold = 1.0,
        });
        Assert.Equal(HttpStatusCode.Created, status);
        var back = await admin.GetFromJsonAsync<JsonElement>($"/api/alerts/{created.GetProperty("id").GetString()}");
        Assert.Equal("quantile",     back.GetProperty("aggregation").GetString());
        Assert.Equal(0.9,            back.GetProperty("quantile").GetDouble());
        Assert.Equal("http_latency", back.GetProperty("metric").GetString());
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
    /// A page left open over the upgrade, or a script, puts a rule back whole with the text its filter had
    /// before strings had escapes (#214): it means the rule as it read it, so the rule keeps what it asks —
    /// the first time and after it, once another page has changed the filter, and in the checks the page
    /// makes as one types. A client that knows the escapes means what the text says now.
    /// </summary>
    [Theory]
    [InlineData(@"{ name =~ ""/\d+"" }",    @"{ name =~ `/\d+` }",    false)]   // refused now
    [InlineData(@"{ .dir = ""C:\new"" }",   @"{ .dir = `C:\new` }",   true)]    // another text now, without a word
    [InlineData(@"{ name =~ ""a\\.b"" }",  @"{ name =~ `a\\.b` }",  true)]
    public async Task A_rule_sent_with_the_text_its_filter_had_before_strings_had_escapes_keeps_what_it_asks(string before, string now, bool readsNow)
    {
        var admin = As();
        var store = _factory.Services.GetRequiredService<AlertRuleStore>();
        string id = "before-" + Guid.NewGuid().ToString("N")[..8];
        store.Upsert(new AlertRule
        {
            Id = id, Name = id, Enabled = false, Source = AlertSource.Trace, Filter = now, FilterBeforeEscapes = before,
            Measure = new AlertMeasure { Kind = AlertMeasureKind.Count },
        });
        object Rule(string filter, bool enabled = false, bool? stringEscapes = null, string source = "Trace") => new
        {
            id, name = id, enabled, source, filter, stringEscapes = stringEscapes ?? false, measure = source == "Trace" ? new { kind = "count" } : null,
        };
        async Task<HttpStatusCode> Put(object rule)
        {
            var answer = await admin.PutAsJsonAsync($"/api/alerts/{id}", rule);
            if (answer.StatusCode == HttpStatusCode.OK)
            {
                var body = await answer.Content.ReadFromJsonAsync<JsonElement>();
                Assert.Equal(store.GetById(id)!.Filter, body.GetProperty("filter").GetString());
                Assert.False(body.TryGetProperty("filterBeforeEscapes", out _));
            }
            return answer.StatusCode;
        }
        (string?, string?, bool) Stored() => (store.GetById(id)!.Filter, store.GetById(id)!.FilterBeforeEscapes, store.GetById(id)!.Enabled);

        Assert.Equal(HttpStatusCode.OK, (await PostAsync(admin, "/api/alerts/validate", Rule(before))).Status);
        Assert.Equal(HttpStatusCode.OK, (await PostAsync(admin, "/api/alerts/preview", Rule(before))).Status);
        Assert.Equal(HttpStatusCode.OK, await Put(Rule(before, enabled: true)));
        Assert.Equal((now, before, true), Stored());
        Assert.Equal(HttpStatusCode.OK, await Put(Rule(before)));
        Assert.Equal((now, before, false), Stored());

        Assert.Equal(HttpStatusCode.OK, await Put(Rule("{ status = error }", stringEscapes: true)));
        Assert.Equal(("{ status = error }", before, false), Stored());
        Assert.Equal(HttpStatusCode.OK, await Put(Rule(before)));
        Assert.Equal((now, before, false), Stored());

        // Typed by one that knows the escapes, the text is what it says: refused, or the rule's filter from then on.
        var expected = readsNow ? HttpStatusCode.OK : HttpStatusCode.BadRequest;
        Assert.Equal(expected, (await PostAsync(admin, "/api/alerts/validate", Rule(before, stringEscapes: true))).Status);
        Assert.Equal(expected, (await PostAsync(admin, "/api/alerts/preview", Rule(before, stringEscapes: true))).Status);
        Assert.Equal(expected, await Put(Rule(before, stringEscapes: true)));
        Assert.Equal(readsNow ? (before, null, false) : (now, before, false), Stored());
        if (readsNow)
        {
            Assert.Equal(HttpStatusCode.OK, await Put(Rule(before)));
            Assert.Equal((before, null, false), Stored());
        }
        store.Delete(id);
    }

    /// <summary>The same text as a log rule's filter is the log query it spells: backslashes have always been that language's own.</summary>
    [Fact]
    public async Task A_log_rules_filter_is_not_taken_for_the_text_a_trace_filter_had()
    {
        var store = _factory.Services.GetRequiredService<AlertRuleStore>();
        store.Upsert(new AlertRule
        {
            Id = "turned-to-logs", Name = "turned", Enabled = false, Source = AlertSource.Trace, Measure = new AlertMeasure { Kind = AlertMeasureKind.Count },
            Filter = @"Path = `C:\new`", FilterBeforeEscapes = @"Path = 'C:\new'",
        });
        var answer = await As().PutAsJsonAsync("/api/alerts/turned-to-logs", new { name = "turned", enabled = false, source = "Log", filter = @"Path = 'C:\new'" });
        Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
        Assert.Equal(@"Path = 'C:\new'", store.GetById("turned-to-logs")!.Filter);
        store.Delete("turned-to-logs");
    }

    /// <summary>
    /// The editor says where a trace rule's numbers come from as soon as the rule parses, before
    /// its preview: the save check names the road a check reads it by, by the evaluator's own choice —
    /// its spans, or, for a rule the statistics can answer, the statistics or its spans, by what the
    /// statistics can vouch for and how many spans the window holds.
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

        Assert.Equal("statsOrSpans", await RoadOf(new { source = "Trace", measure = new { kind = "errorRate" } }));
        Assert.Equal("statsOrSpans", await RoadOf(new
        {
            source = "Trace", filter = "{ service = \"checkout\" }", measure = new { kind = "p95" }, groupBy = new[] { "service" }, perGroup = true,
        }));
        Assert.Equal("spans", await RoadOf(new { source = "Trace", filter = "{ status = error }", measure = new { kind = "count" } }));
        Assert.Equal("spans", await RoadOf(new { source = "Trace", filter = "{ service = \"checkout\" }", measure = new { kind = "avg" } }));
        Assert.Equal("spans", await RoadOf(new { source = "Trace", measure = new { kind = "count" }, groupBy = new[] { ".http.route" }, perGroup = true }));
        // A rule of the old kind: as a TraceQL rule the statistics can answer, but for an average, which only spans answer.
        Assert.Equal("statsOrSpans", await RoadOf(new { source = "Trace", service = "checkout", traceMetric = "P95Ms" }));
        Assert.Equal("statsOrSpans", await RoadOf(new { source = "Trace", traceMetric = "SpanCount" }));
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

        // A rule the statistics can answer: they vouch for the window — its spans are all in memory, each
        // counted by its own start — so no span is read.
        var (_, whole) = await PostAsync(As(), "/api/alerts/preview", new
        {
            source = "Trace", filter = "{ service = \"pv-checkout\" }", measure = new { kind = "errorRate" },
            threshold = 30.0, windowSeconds = 600,
        });
        Assert.Equal("stats", whole.GetProperty("road").GetString());
        Assert.False(whole.TryGetProperty("scanned", out _));
        Assert.False(whole.TryGetProperty("partial", out _));
        Assert.False(whole.TryGetProperty("outsideAtMost", out _));
        Assert.Equal(40, whole.GetProperty("value").GetDouble(), 9);
        Assert.True(whole.GetProperty("wouldFire").GetBoolean());
    }

    /// <summary>
    /// A PATTERN PAST ITS CLOCK ON THE WINDOW'S SPANS IS A 400 ON `filter`, in words that name the pattern —
    /// the filter's fault, said as a filter that does not parse is. It was a 500 with an empty body, and the
    /// editor could not say why. With a history check the window is read first, so the answer is the same.
    /// </summary>
    [Fact]
    public async Task The_preview_of_a_trace_rule_whose_pattern_runs_past_its_clock_is_a_400_on_its_filter()
    {
        const string Slow = @"(\w{0,99}){10}x";
        await SeedSpans("pv-slow", 1, name: new string('a', 2_000));

        foreach (var range in new string?[] { null, "1h" })
        {
            var (status, body) = await PostAsync(As(), "/api/alerts/preview", new
            {
                source = "Trace", filter = "{ service = \"pv-slow\" && name =~ `" + Slow + "` }",
                measure = new { kind = "count" }, threshold = 1.0, windowSeconds = 600, range,
            });
            Assert.Equal(HttpStatusCode.BadRequest, status);
            Assert.Equal("filter", body.GetProperty("field").GetString());
            Assert.StartsWith($"The regular expression \"{Slow}\" ran longer than 250 ms on one value",
                              body.GetProperty("error").GetString());
        }
    }

    /// <summary>
    /// A POINT OF THE HISTORY WHOSE SPANS RUN THE PATTERN PAST ITS CLOCK ends the replay there, on a 200
    /// whose window read whole — not a 500 for the whole answer. An older point keeps the newer points read
    /// and says where it stopped, in `partialReason` and in the pattern's words; it used to be an `error`
    /// that threw them away (#205 review, round 2). The newest point cannot meet it here: the preview reads
    /// that window first and answers 400 (the test above).
    /// </summary>
    [Fact]
    public async Task A_history_point_whose_pattern_runs_past_its_clock_ends_the_replay_in_its_words()
    {
        const string Slow = @"(\w{0,99}){10}x";
        await SeedSpans("pv-slow-history", 1, name: new string('a', 2_000), agoSeconds: 1_800);

        var (status, body) = await PostAsync(As(), "/api/alerts/preview", new
        {
            source = "Trace", filter = "{ service = \"pv-slow-history\" && name =~ `" + Slow + "` }",
            measure = new { kind = "count" }, threshold = 1.0, windowSeconds = 600, range = "1h",
        });
        Assert.Equal(HttpStatusCode.OK, status);
        var history = body.GetProperty("history");
        Assert.True(!history.TryGetProperty("error", out var error) || error.ValueKind == JsonValueKind.Null, history.ToString());
        Assert.True(history.GetProperty("partial").GetBoolean());
        Assert.StartsWith(AlertEvaluator.FilterFailed + $"The regular expression \"{Slow}\" ran longer than 250 ms on one value",
                          history.GetProperty("partialReason").GetString());
        // The newer points, kept: a window of 10 min each, the span 30 min back.
        int points = history.GetProperty("points").GetArrayLength();
        Assert.InRange(points, 2, 3);
        Assert.Equal(points * 600L, history.GetProperty("coveredSeconds").GetInt64());
    }

    /// <summary>
    /// The preview of a rule the statistics can answer, read from statistics that could not place every
    /// span they counted, says how many (`outsideAtMost`) and has a value — and a verdict — only where the
    /// threshold lies outside what those spans allow. It is no partial read: nothing was left unread. Its
    /// history says it too. The host's statistics are made unable to vouch for any window
    /// (<see cref="DoubtingTraceStats"/>), and its span reads to run out of time at once, so that the
    /// statistics are the reading.
    /// </summary>
    [Fact]
    public async Task The_preview_of_statistics_that_cannot_place_every_span_says_how_many_and_decides_only_outside_them()
    {
        using var host = new DoubtingStatsFactory();
        var client = host.CreateClient();
        client.DefaultRequestHeaders.Add(TestAuthHandler.RoleHeader, "admin");
        await SeedSpans("pv-outside", 10, host: host);
        host.Services.GetRequiredService<AlertEvaluator>().RuleEvaluationBudget = TimeSpan.Zero;

        async Task<JsonElement> Preview(double threshold, string? range = null)
        {
            var (status, body) = await PostAsync(client, "/api/alerts/preview", new
            {
                source = "Trace", filter = "{ service = \"pv-outside\" }", measure = new { kind = "count" },
                threshold, windowSeconds = 600, range,
            });
            Assert.Equal(HttpStatusCode.OK, status);
            Assert.Equal("stats", body.GetProperty("road").GetString());
            Assert.Equal(DoubtingStatsFactory.Outside, body.GetProperty("outsideAtMost").GetInt64());
            Assert.False(body.TryGetProperty("partial", out _));
            Assert.False(body.TryGetProperty("unreadData", out _));
            return body;
        }

        // Ten spans counted, up to three of them outside the window: 7 to 10.
        var past = await Preview(5);
        Assert.Equal(10, past.GetProperty("value").GetDouble());
        Assert.True(past.GetProperty("wouldFire").GetBoolean());
        var within = await Preview(9, range: "1h");
        Assert.Equal(JsonValueKind.Null, within.GetProperty("value").ValueKind);
        Assert.False(within.GetProperty("wouldFire").GetBoolean());
        Assert.Equal("up to 3 of the spans counted may have started outside the window",
            within.GetProperty("history").GetProperty("partialReason").GetString());
    }

    /// <summary>The host with trace statistics that cannot vouch for any window: up to <see cref="Outside"/> of each service's spans may have started outside it.</summary>
    private sealed class DoubtingStatsFactory : AmetoWebAppFactory
    {
        public const uint Outside = 3;

        protected override void ConfigureWebHost(Microsoft.AspNetCore.Hosting.IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            Microsoft.AspNetCore.TestHost.WebHostBuilderExtensions.ConfigureTestServices(builder, services =>
            {
                Microsoft.Extensions.DependencyInjection.Extensions.ServiceCollectionDescriptorExtensions.RemoveAll<ITraceStatsProvider>(services);
                services.AddSingleton<ITraceStatsProvider>(sp => new DoubtingTraceStats(sp.GetRequiredService<TraceStorageEngine>(), Outside));
            });
        }
    }

    [Fact]
    public async Task The_preview_of_a_read_stopped_at_its_limit_says_by_how_many_spans_and_decides_by_them()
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

        // A rule the statistics can answer takes their figures past the limit: every span of the
        // window, read as a whole — no floor, no sample — and the preview says which road it took.
        var (_, busy) = await PostAsync(As(), "/api/alerts/preview", new
        {
            source = "Trace", filter = "{ service = \"pv-many\" }", measure = new { kind = "count" },
            threshold = 10_010.0, windowSeconds = 600,
        });
        Assert.Equal("stats", busy.GetProperty("road").GetString());
        Assert.Equal(AlertEvaluator.MaxTraceSpans + 20, busy.GetProperty("value").GetDouble());
        Assert.True(busy.GetProperty("wouldFire").GetBoolean());
        Assert.False(busy.TryGetProperty("partial", out _));
        Assert.False(busy.TryGetProperty("spansRead", out _));
        Assert.False(busy.TryGetProperty("scanned", out _));

        var (_, rate) = await PostAsync(As(), "/api/alerts/preview", new
        {
            source = "Trace", filter = "{ service = \"pv-many\" && name = \"GET /many\" }", measure = new { kind = "errorRate" },
            threshold = 50.0, windowSeconds = 600,
        });
        // The error rate of the newest 10 000 spans: a value, and a verdict on it — said how it was read.
        Assert.Equal(100, rate.GetProperty("value").GetDouble());
        Assert.True(rate.GetProperty("wouldFire").GetBoolean());
        Assert.Equal(AlertEvaluator.MaxTraceSpans, rate.GetProperty("spansRead").GetInt32());
        // How much of the window they cover: from the first span not read, 70 s before the seeding, to now.
        Assert.InRange(rate.GetProperty("spansCoverSeconds").GetDouble(), 70, 600);
        Assert.False(rate.TryGetProperty("spansShorterThanThreshold", out _));   // an error rate is no duration

        // None of them can have run 10 minutes: their p95 short of that is no verdict, and the answer
        // says why. Past 1 ms it is one, as any sample's p95.
        var (_, slow) = await PostAsync(As(), "/api/alerts/preview", new
        {
            source = "Trace", filter = "{ service = \"pv-many\" && name = \"GET /many\" }", measure = new { kind = "p95" },
            threshold = 600_000.0, windowSeconds = 600,
        });
        Assert.True(slow.GetProperty("spansShorterThanThreshold").GetBoolean());
        Assert.Equal(JsonValueKind.Null, slow.GetProperty("value").ValueKind);
        Assert.False(slow.GetProperty("wouldFire").GetBoolean());
        var (_, quick) = await PostAsync(As(), "/api/alerts/preview", new
        {
            source = "Trace", filter = "{ service = \"pv-many\" && name = \"GET /many\" }", measure = new { kind = "p95" },
            threshold = 1.0, windowSeconds = 600,
        });
        Assert.False(quick.TryGetProperty("spansShorterThanThreshold", out _));
        Assert.True(quick.GetProperty("wouldFire").GetBoolean());

        // A floor of 10 000 proves nothing about "at least 20 000": no value, and no verdict.
        var (_, unproven) = await PostAsync(As(), "/api/alerts/preview", new
        {
            source = "Trace", filter = "{ service = \"pv-many\" && name = \"GET /many\" }", measure = new { kind = "count" },
            threshold = 20_000.0, windowSeconds = 600,
        });
        Assert.Equal(JsonValueKind.Null, unproven.GetProperty("value").ValueKind);
        Assert.False(unproven.GetProperty("wouldFire").GetBoolean());
    }

    [Fact]
    public async Task A_read_stopped_at_its_limit_shows_its_groups_and_its_history_as_a_check_acts_on_them()
    {
        // The newest 10-minute window: two routes, 12 000 spans of 600 ms — a read of it stops at its
        // newest 10 000, both routes among them. 20 minutes back: 100 spans of /a, 300 ms, read whole.
        // /b starts half a millisecond off /a's milliseconds. A read hands its last instant over whole,
        // and the two seeds read one clock: on the same milliseconds, the newest 10 000 would be 10 001
        // whenever the clock moved an odd number of milliseconds between them.
        await SeedSpans("pv-capped", 6_000, name: "GET /a", error: true, durationMs: 600, route: "/a");
        await SeedSpans("pv-capped", 6_000, name: "GET /b", error: true, durationMs: 600, route: "/b", offsetNanos: 500_000);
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

        // The newest spans' p95 is each route's p95 over them (about 975 ms): a value, past "> 1 ms" —
        // now, and at the history's newest point, which draws both routes. The older window, read
        // whole, has /a's p95 there (about 490 ms). Each route fired once: /a at the older window,
        // /b at the newest — /a, absent from the empty window between, was not yet gone.
        var p95 = await Preview("p95", 1.0);
        Assert.InRange(p95.GetProperty("value").GetDouble(), 500, 1_000);
        Assert.All(p95.GetProperty("groups").EnumerateArray(), g =>
        {
            Assert.InRange(g.GetProperty("value").GetDouble(), 500, 1_000);
            Assert.True(g.GetProperty("wouldFire").GetBoolean());
        });
        Assert.Equal(2, p95.GetProperty("groupsPast").GetInt32());
        Assert.Equal(["/a", "/b"], Drawn(p95).Order().ToArray());
        Assert.InRange(Newest(p95).GetProperty("value").GetDouble(), 500, 1_000);
        Assert.All(Newest(p95).GetProperty("groups").EnumerateArray(), v => Assert.InRange(v.GetDouble(), 500, 1_000));
        Assert.InRange(p95.GetProperty("history").GetProperty("peak").GetDouble(), 500, 1_000);
        var older = p95.GetProperty("history").GetProperty("points").EnumerateArray()
            .Single(p => p.GetProperty("value").ValueKind == JsonValueKind.Number && p.GetProperty("value").GetDouble() < 500);
        Assert.InRange(older.GetProperty("value").GetDouble(), 250, 500);
        Assert.Equal(2, p95.GetProperty("history").GetProperty("firings").GetInt32());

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

    /// <summary>
    /// The words of a filter's fault that failed a rule's check (#208) give the length of a value the filter
    /// met: the state shows them to a user who may view the rule's source, and to anyone else that the checks
    /// fail, and since when — with or without groups to withhold as well, and the rest of the state as it is.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_words_of_a_filters_fault_are_shown_only_to_a_user_who_may_view_the_source(bool split)
    {
        string service = split ? "slow-split" : "slow-whole";
        await SeedSpans(service, 50);
        var (status, created) = await PostAsync(As(), "/api/alerts", new
        {
            name = service, source = "Trace", filter = $"{{ service = \"{service}\" && name =~ \"GET.*\" }}", measure = new { kind = "count" },
            groupBy = split ? new[] { "service" } : null, perGroup = split, threshold = 1.0, windowSeconds = 600, cooldownSeconds = 1,
        });
        Assert.Equal(HttpStatusCode.Created, status);
        string id = created.GetProperty("id").GetString()!;

        // Held to the end: a check of the host's own meanwhile meets the same.
        using var budget = new MatchBudgetForTest(TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(10));
        await _factory.Services.GetRequiredService<AlertEvaluator>().EvaluateOnceAsync();

        async Task<JsonElement> StateAs(string role, ViewPermissions perm) =>
            (await As(role, (int)perm).GetFromJsonAsync<JsonElement>("/api/alerts/state"))
                .EnumerateArray().Single(s => s.GetProperty("ruleId").GetString() == id);

        var shown = (await StateAs("viewer", ViewPermissions.Traces)).GetProperty("skipped");
        Assert.Equal("failed", shown.GetProperty("reason").GetString());
        Assert.StartsWith(
            "The regular expressions of this query ran longer than 100 ms in all, over 11 matches, and the query was stopped; "
          + "the slowest match, 10 ms, was \"GET.*\" on a value of 6 characters.",
            shown.GetProperty("error").GetString());

        var state  = await StateAs("manager", ViewPermissions.Logs | ViewPermissions.Metrics);
        var hidden = state.GetProperty("skipped");
        Assert.Equal("failed", hidden.GetProperty("reason").GetString());
        Assert.Equal(shown.GetProperty("since").GetDateTimeOffset(), hidden.GetProperty("since").GetDateTimeOffset());
        Assert.Equal(JsonValueKind.Null, hidden.GetProperty("error").ValueKind);
        Assert.Equal("Ok", state.GetProperty("state").GetString());
        Assert.Equal(JsonValueKind.Null, state.GetProperty("error").ValueKind);
        Assert.DoesNotContain("GET.*", state.GetRawText());
    }
}
