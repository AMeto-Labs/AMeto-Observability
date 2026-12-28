using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Ameto.Core;
using Ameto.Metrics;
using Ameto.Metrics.Storage;
using Ameto.Tracing;

namespace Ameto.Integration.Tests;

/// <summary>
/// THE DIAGNOSTICS THE DOCS PROMISE (PR #84 review, #7). config.yml says the effective Metrics
/// budgets "are printed at startup and in GET /api/diagnostics", and CONFIGURATION.md says
/// /api/diagnostics "counts the refusals" of <c>MaxExemplarMetrics</c>; neither existed, and nor
/// did any trace budget or any of the span ring's refusal counters. An operator tuning
/// <c>HotTierBytes</c> or <c>RingMaxBytes</c> on the 512 MB stand, as those comments instruct, had
/// nothing to read.
///
/// <para>The host is built with figures no derivation produces (a 12 345 678-byte metric tier, a
/// one-chunk ring, one exemplar ring), so a field that reported a fresh derivation instead of what
/// the engines enforce would be caught; and the counters are made to MOVE, through the routes that
/// move them in production: an OTLP span heavier than the ring budget, and a second metric name
/// asking for an exemplar ring past the cap.</para>
/// </summary>
public sealed class DiagnosticsBudgetTests : IClassFixture<DiagnosticsBudgetTests.Factory>
{
    /// <summary>A metric tier no derivation produces.</summary>
    public const long MetricHotTierBytes = 12_345_678;

    /// <summary>One arena chunk: a 100 KB span is refused for bytes whatever slots are free.</summary>
    public const long RingMaxBytes = 64 * 1024;

    /// <summary>A rewrite chunk budget no derivation produces (#125).</summary>
    public const long RewriteBudgetBytes = 7_654_321;

    public sealed class Factory : AmetoWebAppFactory
    {
        protected override MetricsOptions ConfiguredMetrics =>
            new() { HotTierBytes = MetricHotTierBytes, MaxExemplarMetrics = 1, RewriteBudgetBytes = RewriteBudgetBytes };

        protected override TracesOptions ConfiguredTraces => new() { RingMaxBytes = RingMaxBytes };
    }

    private readonly Factory    _factory;
    private readonly HttpClient _client;

    public DiagnosticsBudgetTests(Factory factory)
    {
        _factory = factory;
        _client  = factory.CreateClient();
    }

    private async Task<JsonElement> Diagnostics() =>
        await _client.GetFromJsonAsync<JsonElement>("/api/diagnostics");

    private static long Long(JsonElement json, string name) => json.GetProperty(name).GetInt64();

    /// <summary>
    /// WHERE A STORE'S STATE SHOWS (#94): the HTTP APIs answer a degraded store like any other, so
    /// diagnostics is where an operator reads it — "available" for each store once its startup scan
    /// has ended clean. (A degraded one reads "degraded": MetricStoreUnavailableTests.)
    /// </summary>
    [Fact]
    public async Task Diagnostics_reports_each_store_available_once_its_startup_scan_has_ended()
    {
        var wait = TimeSpan.FromSeconds(60);
        await _factory.Services.GetRequiredService<Ameto.Storage.StorageEngine>().CatalogLoaded.WaitAsync(wait);
        await _factory.Services.GetRequiredService<MetricStorageEngine>().ColdLoadCompleted.WaitAsync(wait);
        await _factory.Services.GetRequiredService<Ameto.Tracing.Storage.TraceStorageEngine>().ColdLoadCompleted.WaitAsync(wait);

        var json = await Diagnostics();

        Assert.Equal("available", json.GetProperty("logsAvailability").GetString());
        Assert.Equal("available", json.GetProperty("metricsAvailability").GetString());
        Assert.Equal("available", json.GetProperty("tracesAvailability").GetString());
    }

    [Fact]
    public async Task Diagnostics_reports_the_effective_metric_and_trace_budgets()
    {
        var json    = await Diagnostics();
        var metrics = _factory.Services.GetRequiredService<MetricStorageEngine>();
        var traces  = _factory.Services.GetRequiredService<TraceDiagnostics>();

        // Metrics: the explicit tier wins; the unset bars derive from IT, not from the host.
        Assert.Equal(MetricHotTierBytes,      Long(json, "metricsHotTierBudgetBytes"));
        Assert.Equal(MetricHotTierBytes / 10, Long(json, "metricsMinFlushBytes"));      // a tenth of the tier
        Assert.Equal(8L * 1024 * 1024,        Long(json, "metricsWalInitialBytes"));    // the tier, capped at 8 MB
        Assert.Equal(metrics.ExemplarsPerMetric, json.GetProperty("metricsExemplarsPerMetric").GetInt32());
        Assert.True(metrics.ExemplarsPerMetric > 0);
        Assert.Equal(1, json.GetProperty("metricsMaxExemplarMetrics").GetInt32());
        Assert.Equal(RewriteBudgetBytes,      Long(json, "metricsRewriteBudgetBytes"));

        // Traces: what the engine and the ring were built with.
        Assert.Equal(RingMaxBytes,                      Long(json, "tracesRingMaxBytes"));
        Assert.Equal(TracesOptions.DefaultRingCapacity, json.GetProperty("tracesRingCapacity").GetInt32());
        Assert.Equal(traces.HotTierBudgetBytes,         Long(json, "tracesHotTierBudgetBytes"));
        Assert.True(traces.HotTierBudgetBytes > 0);

        foreach (string counter in new[]
                 {
                     "metricsExemplarMetricsRefused", "tracesRingBytesInFlight",
                     "tracesRingRefusedForBytes", "tracesRingRefusedNoSlot", "tracesRingRefusedNoArena", "tracesRingRefusedHeldUp",
                     "tracesUnpooledSpanNames", "tracesUnpooledServiceNames", "tracesInternPoolSaturations",
                     "metricsLabelPoolStrings", "metricsLabelPoolSaturations", "metricsLabelPoolResets",
                 })
            Assert.True(Long(json, counter) >= 0, counter);

        // The metric label pool (#88): the process-wide one the OTLP parsers intern into.
        Assert.Equal(MetricLabelInterner.DefaultMaxStrings, json.GetProperty("metricsLabelPoolMaxStrings").GetInt32());
        Assert.True(Long(json, "metricsLabelPoolStrings") <= MetricLabelInterner.DefaultMaxStrings);

        // Additive: the fields the client reads are all still there.
        foreach (string existing in new[] { "diskFreeBytes", "processWorkingSetBytes", "segmentCount",
                                            "metricsStorageBytes", "tracesStorageBytes", "tracesSegmentCount" })
            Assert.True(json.TryGetProperty(existing, out _), existing);
    }

    /// <summary>
    /// THE GC'S PAUSE TIME, WHERE AN OPERATOR CAN SEE IT (#141 follow-up): the milliseconds every thread
    /// has stood still for collections since the process started — what the collection shapes the server
    /// asks for by hand cost, which showed nowhere but a GC trace. Cumulative, so a dashboard differences
    /// it across polls; the MEM line <c>RamPressureService</c> writes every 30 s carries the same figure.
    /// The host runs in this process, so the field can be checked against the runtime's own counter:
    /// never ahead of a reading taken after the reply, and never negative.
    /// </summary>
    [Fact]
    public async Task Diagnostics_reports_the_GC_pause_total()
    {
        var json = await Diagnostics();

        double pauseMs = json.GetProperty("gcPauseTotalMs").GetDouble();
        Assert.True(pauseMs >= 0, $"gcPauseTotalMs = {pauseMs}");
        Assert.True(pauseMs <= GC.GetTotalPauseDuration().TotalMilliseconds + 0.05,     // rounded to a tenth
                    $"gcPauseTotalMs = {pauseMs} is ahead of the process's own {GC.GetTotalPauseDuration().TotalMilliseconds}");

        // Beside the GC fields it belongs with.
        foreach (string gc in new[] { "gen0Collections", "gen1Collections", "gen2Collections", "gcHeapBytes", "gcCommittedBytes" })
            Assert.True(json.TryGetProperty(gc, out _), gc);
    }

    /// <summary>
    /// ONE GATE FOR BOTH BACKGROUND REWRITES (#125). A metric rewrite chunk and a trace compaction
    /// pass spend the same share of the heap by taking turns; that holds only if the composition gives
    /// both engines the SAME gate — two would let them run side by side, twice the share.
    /// </summary>
    [Fact]
    public void The_metric_and_trace_engines_take_their_turns_through_one_gate()
    {
        var gate = _factory.Services.GetRequiredService<BackgroundRewriteGate>();
        Assert.Same(gate, _factory.Services.GetRequiredService<MetricStorageEngine>().RewriteGateForTest);
        Assert.Same(gate, _factory.Services.GetRequiredService<Ameto.Tracing.Storage.TraceStorageEngine>().RewriteGateForTest);
    }

    [Fact]
    public async Task A_refused_span_and_a_refused_exemplar_move_their_counters()
    {
        var before = await Diagnostics();

        // A span heavier than the whole ring budget: refused for BYTES — not for a slot, not for arena.
        string heavy = new('x', 100_000);
        string body  =
            "{\"resourceSpans\":[{\"resource\":{\"attributes\":[{\"key\":\"service.name\",\"value\":{\"stringValue\":\"diag-svc\"}}]},"
          + "\"scopeSpans\":[{\"spans\":[{\"traceId\":\"0af7651916cd43dd8448eb211c80319c\",\"spanId\":\"b7ad6b7169203331\","
          + "\"name\":\"heavy\",\"kind\":2,\"startTimeUnixNano\":\"1727000000000000000\",\"endTimeUnixNano\":\"1727000000001000000\","
          + "\"attributes\":[{\"key\":\"db.statement\",\"value\":{\"stringValue\":\"" + heavy + "\"}}]}]}]}]}";
        var content = new ByteArrayContent(Encoding.UTF8.GetBytes(body));
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        var response = await _client.PostAsync("/otlp/v1/traces", content);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var reply = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(1, reply.GetProperty("dropped").GetInt32());

        // Two metric names asking for an exemplar ring under a one-ring cap: the second is refused.
        // Nothing else in this class ingests exemplars, so the first takes the only ring.
        var metrics = _factory.Services.GetRequiredService<MetricStorageEngine>();
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * 1_000_000L;
        metrics.Ingest([WithExemplar("diag.exemplar.first", now), WithExemplar("diag.exemplar.second", now)]);

        var after = await Diagnostics();
        Assert.Equal(Long(before, "tracesRingRefusedForBytes") + 1, Long(after, "tracesRingRefusedForBytes"));
        Assert.Equal(Long(before, "tracesRingRefusedNoSlot"),       Long(after, "tracesRingRefusedNoSlot"));
        Assert.Equal(Long(before, "tracesRingRefusedNoArena"),      Long(after, "tracesRingRefusedNoArena"));
        Assert.Equal(Long(before, "metricsExemplarMetricsRefused") + 1, Long(after, "metricsExemplarMetricsRefused"));
    }

    /// <summary>While the trace store takes nothing a batch is to be sent again later, whatever room there is in the ring, and it is counted by that cause.</summary>
    [Fact]
    public async Task A_batch_that_comes_while_the_trace_store_takes_nothing_is_to_be_sent_again()
    {
        var ring   = _factory.Services.GetRequiredService<Ameto.Tracing.Ingestion.SpanRingBuffer>();
        var before = await Diagnostics();
        ring.IsHeldUp = true;
        try
        {
            using var refused = await Send();
            Assert.Equal(HttpStatusCode.ServiceUnavailable, refused.StatusCode);
            Assert.Equal(TimeSpan.FromSeconds(1), refused.Headers.RetryAfter?.Delta);
        }
        finally { ring.IsHeldUp = false; }
        var after = await Diagnostics();
        Assert.Equal(Long(before, "tracesRingRefusedHeldUp") + 1, Long(after, "tracesRingRefusedHeldUp"));

        using var taken = await Send();
        Assert.Equal("{\"ingested\":1,\"dropped\":0}", await taken.Content.ReadAsStringAsync());

        Task<HttpResponseMessage> Send() => _client.PostAsync("/otlp/v1/traces", new StringContent(
            "{\"resourceSpans\":[{\"scopeSpans\":[{\"spans\":[{\"traceId\":\"0af7651916cd43dd8448eb211c80319d\",\"spanId\":\"b7ad6b7169203332\","
          + "\"name\":\"later\",\"kind\":2,\"startTimeUnixNano\":\"1727000000000000000\",\"endTimeUnixNano\":\"1727000000001000000\"}]}]}]}",
            Encoding.UTF8, "application/json"));
    }

    private static MetricIngestItem WithExemplar(string name, long nano) => new()
    {
        Name              = name,
        Kind              = MetricKind.Gauge,
        Unit              = "ms",
        Labels            = LabelSet.Empty,
        TimestampUnixNano = nano,
        ScalarValue       = 1,
        Exemplars         =
        [
            new MetricExemplar
            {
                TimestampUnixNano = nano,
                Value             = 1,
                TraceId           = "0af7651916cd43dd8448eb211c80319c",
                SpanId            = "b7ad6b7169203331",
            },
        ],
    };
}
