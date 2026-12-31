using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Ameto.Alerts;
using Ameto.Core;
using Ameto.Testing;
using Ameto.Tracing;
using Ameto.Tracing.Storage;

namespace Ameto.Integration.Tests;

/// <summary>
/// THE TRACE ENGINE'S HALF OF #95: it says when it cannot answer, and the two callers that turn an
/// answer into a statement — the alert evaluator and the read API — believe it.
///
/// <para>The engine answers every read with an EMPTY result once its teardown has shut the door,
/// and with its hot tier alone until the background cold scan has run. Both are right for a request
/// that arrives at those moments and wrong for anything that reports the answer as a fact. Nothing
/// here stops a host: the engine is closed by calling its teardown directly, which is exactly the
/// path #84's host-stop guard does not cover.</para>
/// </summary>
public sealed class TraceStoreUnavailableTests
{
    private const int Spans = 20;

    // ── The engine ────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Loading until the cold scan has run, Available after, Closed from the instant the teardown
    /// shuts the door — the same instant from which every read answers empty, asserted at that
    /// instant through the teardown's own seam.
    /// </summary>
    [Fact]
    public async Task The_engine_says_loading_then_available_then_closed_at_the_door()
    {
        using var dir = new TempDir();
        var engine = new TraceStorageEngine(dir.Path, NullLogger<TraceStorageEngine>.Instance);
        QueryAvailability? atDoor = null;
        int statsAtDoor = -1;
        try
        {
            Assert.Equal(QueryAvailability.Loading, engine.Availability);
            engine.LoadColdSegments();
            Assert.Equal(QueryAvailability.Available, engine.Availability);

            WriteSpans(engine);
            Assert.Single(await engine.GetAggregateStatsAsync(DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow));

            engine._onWritesClosedForTest = () =>
            {
                atDoor      = engine.Availability;
                statsAtDoor = engine.GetAggregateStatsAsync(DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow).Result.Count;
            };
            await engine.DisposeAsync();

            Assert.Equal(QueryAvailability.Closed, atDoor);
            Assert.Equal(0, statsAtDoor);   // the empty answer the flag exists to explain
            Assert.Equal(QueryAvailability.Closed, engine.Availability);
        }
        finally { await engine.DisposeAsync(); }
    }

    // ── The evaluator over the real engine ────────────────────────────────────────────────────

    /// <summary>
    /// THE ISSUE'S TEST, on the real engine: a trace rule fires; the engine is closed by its own
    /// teardown with no host stopping; the next tick leaves the rule Firing with nothing dispatched,
    /// and a "&lt;" rule over the same service does not fire. Before the engine said Closed, that
    /// tick read the teardown's empty answer as 0, resolved the first rule and fired the second.
    /// </summary>
    [Fact]
    public async Task A_firing_rule_survives_the_engine_closing_outside_a_host_stop()
    {
        using var dir = new TempDir();
        var engine = new TraceStorageEngine(Path.Combine(dir.Path, "traces"), NullLogger<TraceStorageEngine>.Instance);
        engine.LoadColdSegments();
        WriteSpans(engine);

        await using var rig = new EvaluatorRig(Path.Combine(dir.Path, "alerts"), engine);
        var above = rig.Rule("above", AlertComparator.GreaterThan, Spans - 1);
        var below = rig.Rule("below", AlertComparator.LessThan, 5);

        await rig.Evaluator.EvaluateOnceAsync();
        Assert.Equal(AlertState.Firing, rig.StateOf(above));
        Assert.Equal(AlertState.Ok,     rig.StateOf(below));
        Assert.Single(rig.Dispatched);

        await engine.DisposeAsync();   // closed; nothing is stopping
        await rig.Evaluator.EvaluateOnceAsync();

        Assert.Equal(AlertState.Firing, rig.StateOf(above));
        Assert.Equal(AlertState.Ok,     rig.StateOf(below));
        Assert.Single(rig.Dispatched);
        Assert.DoesNotContain(rig.Evaluator.GetHistory(), h => h.State == AlertState.Ok);
        Assert.Equal(AlertState.Firing, rig.PersistedStateOf(above));
    }

    /// <summary>
    /// THE NOT-YET-LOADED HALF, as a restart produces it: the final flush put every span on disk,
    /// so the restarted engine's hot tier is empty and its reads answer nothing until the cold scan
    /// runs. The rule was Firing before the restart and must still be Firing after the first tick —
    /// which lands 15 s after start, and on a large install the scan takes longer than that.
    /// </summary>
    [Fact]
    public async Task A_restart_does_not_resolve_a_firing_rule_before_the_cold_tier_has_loaded()
    {
        using var dir = new TempDir();
        string traces = Path.Combine(dir.Path, "traces"), alerts = Path.Combine(dir.Path, "alerts");

        var before = new TraceStorageEngine(traces, NullLogger<TraceStorageEngine>.Instance);
        before.LoadColdSegments();
        WriteSpans(before);
        await using (var rig = new EvaluatorRig(alerts, before))
        {
            rig.Rule("above", AlertComparator.GreaterThan, Spans - 1);
            await rig.Evaluator.EvaluateOnceAsync();
            Assert.Equal(AlertState.Firing, rig.StateOf("above"));
        }
        await before.DisposeAsync();   // the final flush: every span is now cold

        var after = new TraceStorageEngine(traces, NullLogger<TraceStorageEngine>.Instance);
        try
        {
            Assert.Empty(await after.GetAggregateStatsAsync(DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow));

            await using var rig = new EvaluatorRig(alerts, after);
            await rig.Evaluator.EvaluateOnceAsync();
            Assert.Equal(AlertState.Firing, rig.StateOf("above"));
            Assert.Empty(rig.Dispatched);

            after.LoadColdSegments();
            await rig.Evaluator.EvaluateOnceAsync();
            Assert.Equal(AlertState.Firing, rig.StateOf("above"));
            Assert.Equal(Spans, rig.Evaluator.GetStates().Single(s => s.RuleId == "above").LastValue);
            Assert.Empty(rig.Dispatched);   // still the same incident: no second notification
            Assert.DoesNotContain(rig.Evaluator.GetHistory(), h => h.State == AlertState.Ok);
        }
        finally { await after.DisposeAsync(); }
    }

    /// <summary>
    /// THE RESTART WHOSE DIRECTORY DOES NOT LIST (#94). The rule was Firing over 20 spans; the
    /// restarted engine finds no file, so its reads answer nothing of what is on disk — a load that
    /// ended short, not one still running. That ended Loading in Available, and the first tick read 0,
    /// resolved the "&gt;" rule and fired the "&lt;" one. The store is Degraded instead, and both rules
    /// are left as they were, tick after tick — until the directory lists: it is asked for again in the
    /// background, and the rules are checked again with no restart.
    /// </summary>
    [Fact]
    public async Task A_restart_whose_directory_does_not_list_leaves_the_trace_rules_alone_until_it_does()
    {
        using var dir = new TempDir();
        string traces = Path.Combine(dir.Path, "traces"), alerts = Path.Combine(dir.Path, "alerts");

        var before = new TraceStorageEngine(traces, NullLogger<TraceStorageEngine>.Instance);
        before.LoadColdSegments();
        WriteSpans(before);
        await using (var rig = new EvaluatorRig(alerts, before))
        {
            rig.Rule("above", AlertComparator.GreaterThan, Spans - 1);
            rig.Rule("below", AlertComparator.LessThan, 5);
            await rig.Evaluator.EvaluateOnceAsync();
            Assert.Equal(AlertState.Firing, rig.StateOf("above"));
            Assert.Equal(AlertState.Ok,     rig.StateOf("below"));
        }
        await before.DisposeAsync();   // the final flush: every span is now cold

        var clock = new ManualTimeProvider();
        var after = new TraceStorageEngine(traces, NullLogger<TraceStorageEngine>.Instance, options: null, pools: null, clock: clock);
        try
        {
            var list = after.StoreForTest.ListFiles;
            after.StoreForTest.ListFiles = static _ => throw new IOException("injected: the data directory would not list");
            after.LoadColdSegments();
            Assert.Equal(QueryAvailability.Degraded, after.Availability);
            Assert.Empty(await after.GetAggregateStatsAsync(DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow));

            await using var rig = new EvaluatorRig(alerts, after);
            await rig.Evaluator.EvaluateOnceAsync();
            await rig.Evaluator.EvaluateOnceAsync();

            Assert.Equal(AlertState.Firing, rig.StateOf("above"));
            Assert.Equal(AlertState.Ok,     rig.StateOf("below"));
            Assert.Empty(rig.Dispatched);
            Assert.Equal(AlertState.Firing, rig.PersistedStateOf("above"));

            after.StoreForTest.ListFiles = list;
            clock.Advance(TimeSpan.FromSeconds(10));
            after.RetryColdSegments();
            Assert.Equal(QueryAvailability.Available, after.Availability);
            await rig.Evaluator.EvaluateOnceAsync();

            Assert.Equal(AlertState.Firing, rig.StateOf("above"));
            Assert.Equal(Spans, rig.Evaluator.GetStates().Single(s => s.RuleId == "above").LastValue);
            Assert.Equal(AlertState.Ok, rig.StateOf("below"));
            Assert.Empty(rig.Dispatched);   // the incident it was, not a new one
        }
        finally { await after.DisposeAsync(); }
    }

    // ── The read API ──────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Every trace read the client makes answers 200 while the store is open and 503 — with a
    /// sentence, and before any stream opens — once it has closed, where it used to answer 200 with
    /// nothing (and the flame graph a 404, "trace not found"). The alert preview, which reads the
    /// same store, answers 503 instead of a 0 that "would not fire". The store is closed by its own
    /// teardown while the host keeps serving: the late request Kestrel really does deliver.
    /// </summary>
    [Fact]
    public async Task The_read_api_answers_503_once_the_store_has_closed_and_200_before()
    {
        using var factory = new AmetoWebAppFactory();
        var client = factory.CreateClient();
        var engine = factory.Services.GetRequiredService<TraceStorageEngine>();
        await engine.ColdLoadCompleted.WaitAsync(TimeSpan.FromSeconds(60));
        WriteSpans(engine);
        string id = new TraceId(0, 1).ToString();

        foreach (var req in Requests(id))
        {
            using var res = await SendAsync(client, req);
            Assert.True(res.StatusCode == HttpStatusCode.OK, $"{req.Method} {req.Url}: {(int)res.StatusCode} before the close");
        }

        await engine.DisposeAsync();   // the store closes; the host is not stopping
        Assert.Equal(QueryAvailability.Closed, engine.Availability);

        foreach (var req in Requests(id))
        {
            using var res = await SendAsync(client, req);
            string body = await res.Content.ReadAsStringAsync();
            Assert.True(res.StatusCode == HttpStatusCode.ServiceUnavailable,
                $"{req.Method} {req.Url}: {(int)res.StatusCode} after the close — {body}");
            Assert.Contains("\"error\":", body);
            Assert.Contains(req.Url.StartsWith("/api/alerts", StringComparison.Ordinal) ? "shut down" : "trace store has shut down", body);
            Assert.Null(res.Headers.RetryAfter);   // Closed is final: nothing to retry until a restart
        }
    }

    /// <summary>
    /// A DEGRADED TRACE STORE'S PREVIEW SAYS HOW IT ENDS (#183). A metric store stays degraded until a
    /// restart, and its 503 says so — a log store too, unless all it waits for is an interrupted merge's
    /// output; the trace store reads what its load could not again in the background, and its rules come
    /// back with no restart — a window that held a file it settled without reading it is read in part
    /// from then on, and said so, not "whole again" (#186). So does a directory that would not list, as
    /// here. The trace store's sentence used to be theirs, and sent the operator of a file an antivirus
    /// held for twenty seconds to restart a server that would have mended itself.
    /// No Retry-After: the retries are ten seconds to ten minutes apart, so no time can be promised.
    /// </summary>
    [Fact]
    public async Task A_degraded_trace_store_s_preview_says_its_rules_come_back_with_no_restart_and_promises_no_time()
    {
        using var factory = new FailedColdScanFactory();
        var client = factory.CreateClient();
        var engine = factory.Services.GetRequiredService<TraceStorageEngine>();
        await engine.ColdLoadCompleted.WaitAsync(TimeSpan.FromSeconds(60));
        Assert.Equal(QueryAvailability.Degraded, engine.Availability);

        using var res = await client.PostAsJsonAsync("/api/alerts/preview", new
        {
            name = "preview", source = "Trace", service = "checkout", traceMetric = "SpanCount",
            comparator = "GreaterThan", threshold = 1, windowSeconds = 3600,
        });
        string body = await res.Content.ReadAsStringAsync();

        Assert.True(res.StatusCode == HttpStatusCode.ServiceUnavailable, $"{(int)res.StatusCode} — {body}");
        string error = System.Text.Json.JsonDocument.Parse(body).RootElement.GetProperty("error").GetString()!;
        Assert.Equal(
            "The trace store could not load all of its data at startup, so the rule's value would be partial "
          + "and rules over it are not evaluated. What it could not read it tries again in the background, and its "
          + "rules are evaluated again once nothing is left to try, with no restart — a window that held a file it "
          + "settled as damaged or gone is read in part from then on, and said so (see "
          + "Ameto:Alerts:EvaluateOnDegradedStore).", error);
        Assert.Null(res.Headers.RetryAfter);
    }

    /// <summary>The host's trace store, made by the host's own factory, over a directory that does not list.</summary>
    private sealed class FailedColdScanFactory : AmetoWebAppFactory
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.ConfigureTestServices(static services =>
            {
                var made = services.Single(static s => s.ServiceType == typeof(TraceStorageEngine));
                services.Remove(made);
                services.AddSingleton(sp =>
                {
                    var engine = (TraceStorageEngine)made.ImplementationFactory!(sp);
                    engine.StoreForTest.ListFiles = static _ => throw new IOException("injected: the data directory would not list");
                    return engine;
                });
            });
        }
    }

    /// <summary>
    /// THE CLOSE BETWEEN THE ROUTE'S CHECK AND THE READ. Detail, flame graph and compare are gated
    /// on the route, then read the whole trace before writing a byte. The engine is closed at the
    /// door of that read — after the route said "open" — so the read is refused and answers empty.
    /// Asked only on the route, that empty went out as a trace: 200 <c>[]</c> for the detail, 404
    /// "trace not found" for the flame graph, 200 with two empty arrays for compare. Each asks again
    /// after its read and answers 503; so does the read of one span, whose empty is a 404.
    /// </summary>
    [Theory]
    [InlineData("/api/traces/{0}")]
    [InlineData("/api/traces/{0}/spans/0000000000000001/events")]
    [InlineData("/api/traces/{0}/flamegraph")]
    [InlineData("/api/traces/compare?a={0}&b={0}")]
    public async Task A_store_closing_after_the_route_check_is_refused_after_the_read(string route)
    {
        using var factory = new AmetoWebAppFactory();
        var client = factory.CreateClient();
        var engine = factory.Services.GetRequiredService<TraceStorageEngine>();
        await engine.ColdLoadCompleted.WaitAsync(TimeSpan.FromSeconds(60));
        WriteSpans(engine);

        engine._beforeTraceReadForTest = () =>
        {
            // Once: compare reads two traces, and the second read meets the same closed door.
            if (Interlocked.Exchange(ref engine._beforeTraceReadForTest, null) is null) return;
            engine.DisposeAsync().AsTask().GetAwaiter().GetResult();   // no reader is inside yet
        };

        using var res = await client.GetAsync(string.Format(route, new TraceId(0, 1).ToString()));
        string body = await res.Content.ReadAsStringAsync();

        Assert.Equal(QueryAvailability.Closed, engine.Availability);
        Assert.True(res.StatusCode == HttpStatusCode.ServiceUnavailable, $"{route}: {(int)res.StatusCode} — {body}");
        Assert.Contains("trace store has shut down", body);
    }

    private static IEnumerable<(string Method, string Url, object? Body)> Requests(string id) =>
    [
        ("GET",  "/api/traces/stats",                         null),
        ("GET",  "/api/traces",                               null),
        ("GET",  "/api/traces/latency",                       null),
        ("GET",  "/api/traces/service-graph",                 null),
        ("GET",  $"/api/traces/{id}",                         null),
        ("GET",  $"/api/traces/{id}/flamegraph",              null),
        ("GET",  $"/api/traces/{id}/spans/0000000000000001/events", null),
        ("GET",  $"/api/traces/compare?a={id}&b={id}",        null),
        ("GET",  "/api/traces/stream",                        null),
        ("GET",  "/api/traces/query/stream?ql=%7B%20duration%20%3E%200s%20%7D", null),
        ("POST", "/api/traces/query",                         new { query = "{ duration > 0s }" }),
        ("POST", "/api/alerts/preview", new
        {
            name = "preview", source = "Trace", service = "checkout", traceMetric = "SpanCount",
            comparator = "GreaterThan", threshold = 1, windowSeconds = 3600,
        }),
    ];

    /// <summary>Headers only for the streams: the status line is the whole question, and a stream never ends on its own.</summary>
    private static Task<HttpResponseMessage> SendAsync(HttpClient client, (string Method, string Url, object? Body) req) =>
        req.Method == "POST"
            ? client.PostAsJsonAsync(req.Url, req.Body)
            : client.GetAsync(req.Url, HttpCompletionOption.ResponseHeadersRead);

    // ── Helpers ───────────────────────────────────────────────────────────────────────────────

    /// <summary><see cref="Spans"/> spans of "checkout" in the last 20 s; the first is trace 0…01.</summary>
    private static void WriteSpans(TraceStorageEngine engine)
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * 1_000_000L;
        for (int i = 0; i < Spans; i++)
            Assert.True(engine.WriteSpan(new SpanIngestItem
            {
                TraceId           = new TraceId(0, (ulong)i + 1),
                SpanId            = new SpanId((ulong)i + 1),
                StartTimeUnixNano = now - (i + 1) * 1_000_000_000L,
                DurationNanos     = 1_000_000,
                Name              = "GET /orders",
                ServiceName       = "checkout",
                Kind              = SpanKind.Server,
            }));
    }

    /// <summary>An evaluator over <paramref name="traces"/> with no host and no lifetime; dispatches are counted, not sent.</summary>
    private sealed class EvaluatorRig : IAsyncDisposable
    {
        private readonly string _dir;
        private readonly AlertRuleStore _store;
        public AlertEvaluator Evaluator { get; }
        public ConcurrentQueue<AlertFiredEvent> Dispatched { get; } = new();

        public EvaluatorRig(string dir, ITraceStatsProvider traces)
        {
            _dir = dir;
            Directory.CreateDirectory(dir);
            _store = new AlertRuleStore(dir, new NoopProtector(), NullLogger<AlertRuleStore>.Instance);
            Evaluator = new AlertEvaluator(
                _store,
                new AlertDispatcher(NullLogger<AlertDispatcher>.Instance),
                new AlertPersistence(dir, NullLogger<AlertPersistence>.Instance),
                AlertHeaderCountTests.ThrowingProxy.For<IQueryExecutor>(),
                null!,
                AlertHeaderCountTests.ThrowingProxy.For<Ameto.Metrics.IMetricAggregator>(),
                traces,
                NullLogger<AlertEvaluator>.Instance);
            Evaluator._onDispatchForTest = Dispatched.Enqueue;
        }

        public string Rule(string id, AlertComparator cmp, double threshold)
        {
            _store.Upsert(new AlertRule
            {
                Id = id, Name = id, Source = AlertSource.Trace, Service = "checkout",
                TraceMetric = TraceMetricKind.SpanCount, Comparator = cmp, Threshold = threshold,
                Window = TimeSpan.FromHours(1), For = TimeSpan.Zero, Cooldown = TimeSpan.Zero,
            });
            return id;
        }

        public AlertState StateOf(string id) => Evaluator.GetStates().Single(s => s.RuleId == id).State;

        public AlertState PersistedStateOf(string id) =>
            new AlertPersistence(_dir, NullLogger<AlertPersistence>.Instance).LoadStates().Single(s => s.RuleId == id).State;

        public ValueTask DisposeAsync() => Evaluator.DisposeAsync();
    }

    private sealed class TempDir : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "Ameto-tracestore-" + Guid.NewGuid().ToString("N"));
        public TempDir() => Directory.CreateDirectory(Path);
        public void Dispose() => TestDataDirectory.Delete(Path);   // clears the pool the alert stores' connections to Ameto.db are parked in
    }

    private sealed class NoopProtector : ISecretProtector
    {
        public string Protect(string? plaintext) => plaintext ?? "";
        public string Unprotect(string? value)   => value ?? "";
        public bool   IsProtected(string? value) => false;
    }
}
