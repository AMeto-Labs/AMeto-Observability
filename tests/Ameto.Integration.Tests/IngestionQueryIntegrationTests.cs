using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Ameto.Core;
using Ameto.Ingestion;
using Ameto.Server.Auth;
using Ameto.Storage;
using Ameto.Testing;

namespace Ameto.Integration.Tests;

/// <summary>
/// End-to-end integration tests using an in-memory server.
/// Ingests events via HTTP and queries them back — no external processes required.
/// </summary>
public sealed class IngestionQueryIntegrationTests
    : IClassFixture<AmetoWebAppFactory>
{
    private readonly AmetoWebAppFactory _factory;
    private readonly HttpClient         _client;

    public IngestionQueryIntegrationTests(AmetoWebAppFactory factory)
    {
        _factory = factory;
        _client  = factory.CreateClient();
    }

    // ── Stats endpoint ────────────────────────────────────────────────────────

    [Fact]
    public async Task Get_Stats_Returns200()
    {
        var response = await _client.GetAsync("/api/stats");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var json = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(json.TryGetProperty("hotTierCount", out _) ||
                    json.TryGetProperty("hotTierEvents", out _) ||
                    json.ValueKind == JsonValueKind.Object,
            "Stats response should be a JSON object");
    }

    // ── Events query without ingestion ────────────────────────────────────────

    [Fact]
    public async Task Get_Events_EmptyStore_StreamsNoEvents()
    {
        // GET /api/events is an SSE stream; against an empty store it emits only the
        // terminal "event: done" with no data events.
        var events = await TestHelpers.StreamEventsAsync(_client, "/api/events?count=10");
        Assert.Empty(events);
    }

    // ── Signals (alerts) CRUD ─────────────────────────────────────────────────

    [Fact]
    public async Task Signals_Create_And_List_Works()
    {
        var rule = new
        {
            name      = "TestSignal",
            filter    = "@l = 'Error'",
            threshold = 5,
            windowSeconds = 60,
            cooldownSeconds = 300,
            enabled   = true,
        };

        // Create
        var postResp = await _client.PostAsJsonAsync("/api/alerts", rule);
        Assert.True(postResp.IsSuccessStatusCode,
            $"POST /api/alerts failed: {postResp.StatusCode}");

        // List
        var getResp = await _client.GetAsync("/api/alerts");
        Assert.Equal(HttpStatusCode.OK, getResp.StatusCode);
        var signals = await getResp.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(JsonValueKind.Array, signals.ValueKind);
        Assert.True(signals.GetArrayLength() >= 1);
    }

    // ── Cluster nodes endpoint ────────────────────────────────────────────────

    [Fact]
    public async Task Get_Nodes_WhenClusterDisabled_FallsThroughToSpa()
    {
        // Replication/clustering is disabled in the test factory, so no node API is
        // mapped (the real endpoint is /api/replication/nodes, registered only when
        // Replication.Enabled = true). An unmapped GET path falls through to the SPA
        // fallback — index.html (text/html) — rather than returning cluster data. The
        // factory supplies a stub wwwroot so this asserts ROUTING, not whether someone
        // ran `npm run build` (see AmetoWebAppFactory).
        var response = await _client.GetAsync("/api/nodes");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/html", response.Content.Headers.ContentType?.MediaType);
    }
}

/// <summary>
/// Custom WebApplicationFactory that sets up an isolated temp data directory
/// and disables clustering so tests run standalone.
///
/// Authentication: the app protects most endpoints with JWT bearer + role
/// policies, and the ingest hot path with an API key checked against
/// <see cref="ApiKeyCache"/>. The factory satisfies both:
///   • the default authentication scheme is swapped for <see cref="TestAuthHandler"/>,
///     which authenticates every request as an admin (covers RequireAuthorization);
///   • a known API key (<see cref="TestApiKey"/>) is seeded into the auth store and
///     attached as the <c>X-Seq-ApiKey</c> header on every client (covers ingest).
/// </summary>
public class AmetoWebAppFactory : WebApplicationFactory<Program>
{
    /// <summary>API key seeded into the auth store and sent by every test client.</summary>
    public const string TestApiKey = "rdl_integration_test_key";

    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "Ameto-tests-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly Lock   _seedGate = new();
    private bool _apiKeySeeded;

    /// <summary>
    /// The Ameto:BasePath this host runs under. Empty — every path at the root — for every
    /// suite but the one that exists to exercise a prefix; see BasePathTests.
    /// </summary>
    protected virtual string ConfiguredBasePath => "";

    /// <summary>
    /// False leaves wwwroot empty, for the suite that checks the server copes with a UI that is
    /// not there yet. Everything else wants the stub.
    /// </summary>
    protected virtual bool SeedSpaStub => true;

    /// <summary>
    /// The search bounds this host runs under. Defaults for every suite but the one that needs
    /// a budget small enough to run out on purpose; see LiveTailTimeoutTests.
    /// </summary>
    protected virtual QueryOptions ConfiguredQuery => new();

    /// <summary>
    /// The live-tail pacing this host runs under. Defaults for every suite but the one that needs a
    /// parked tail to stay parked for longer than the test runs; see LiveTailRowWriterTests.
    /// </summary>
    protected virtual LiveTailOptions ConfiguredLiveTail => new();

    /// <summary>
    /// The ingest limits this host runs under. Defaults for every suite but the one that needs a
    /// body ceiling small enough to cross without posting megabytes through TestServer; see
    /// <see cref="OtlpHttpOversizedBodyStatusTests"/>.
    /// </summary>
    protected virtual IngestionOptions ConfiguredIngestion => new();

    /// <summary>
    /// The trace and metric knobs this host runs under. Defaults (the derived budgets) for every
    /// suite but the one that needs figures no derivation produces; see DiagnosticsBudgetTests.
    /// </summary>
    protected virtual TracesOptions  ConfiguredTraces  => new();

    /// <inheritdoc cref="ConfiguredTraces"/>
    protected virtual MetricsOptions ConfiguredMetrics => new();

    /// <summary>
    /// Whether this host writes the log files of an older format again. Defaults for every suite but
    /// the one that turns it off; see LogMigrationTurnedOffTests.
    /// </summary>
    protected virtual LogMigrationOptions ConfiguredLogMigration => new();

    /// <summary>
    /// False keeps the application's own JWT bearer scheme as the default, for the suites that test
    /// sign-in itself (see RealAuthWebAppFactory). Everything else authenticates as the test admin.
    /// </summary>
    protected virtual bool UseTestAuthentication => true;

    /// <summary>The per-run wwwroot, so a test can populate it after the host has started.</summary>
    public string WebRootPath { get; private set; } = "";

    /// <summary>The stub itself, so a test that starts without one can write the same bytes later.</summary>
    public const string SpaStubHtml =
        "<!doctype html><html><head><base href=\"/\"><title>Ameto test SPA stub</title>" +
        "</head><body><app-root></app-root></body></html>";

    protected override void ConfigureWebHost(Microsoft.AspNetCore.Hosting.IWebHostBuilder builder)
    {
        builder.UseSetting("Ameto:DataDirectory", _tempDir);
        builder.UseSetting("Ameto:HttpPort", "0");       // random port
        builder.UseSetting("Ameto:Cluster:Enabled", "false");
        builder.UseSetting("Ameto:BasePath", ConfiguredBasePath);

        // Stub web root. The SPA-fallback test asserts that an unmapped /api/* GET falls
        // through to index.html, but the real wwwroot is emitted by `npm run build` and
        // is gitignored — in a plain source checkout there is nothing to fall through TO,
        // so that test reported a missing optional build step as a routing failure. A
        // one-line stub makes the assertion about routing and nothing else, and keeps the
        // suite green without the Angular toolchain. Lives under the per-run temp dir, so
        // it is disposed with it and never touches the repo.
        string webRoot = Path.Combine(_tempDir, "wwwroot");
        Directory.CreateDirectory(webRoot);
        WebRootPath = webRoot;

        // Shaped like the real client/src/index.html — a <base> tag inside <head> — because
        // the server rewrites that tag as it serves the file. Against a stub without one, a
        // rewriter that quietly did nothing would look exactly like one that worked.
        if (SeedSpaStub)
            File.WriteAllText(Path.Combine(webRoot, "index.html"), SpaStubHtml);
        builder.UseSetting(Microsoft.AspNetCore.Hosting.WebHostDefaults.WebRootKey, webRoot);

        // Override the ServerOptions with test-specific settings
        builder.ConfigureServices(services =>
        {
            // Replace the IOptions<ServerOptions> with test settings
            var opts = new ServerOptions
            {
                NodeId        = NodeId.Local,
                DataDirectory = _tempDir,
                HttpPort      = 0,
                // Kept in step with the UseSetting above. The pipeline reads the prefix from
                // IConfiguration, not from here, so nothing today notices the difference — but a
                // future DI consumer of ServerOptions would read "" under PrefixedFactory and
                // pass for the wrong reason.
                BasePath      = ConfiguredBasePath,
                HotTier = new HotTierOptions
                {
                    MaxSizeBytes = 8 * 1024 * 1024, // 8 MB — small for tests
                    MaxAge       = TimeSpan.FromMinutes(60),
                },
                Retention = new RetentionConfig(),
                Query     = ConfiguredQuery,
                LiveTail  = ConfiguredLiveTail,
                Ingestion = ConfiguredIngestion,
                Traces    = ConfiguredTraces,
                Metrics   = ConfiguredMetrics,
                LogMigration = ConfiguredLogMigration,
            };

            services.AddSingleton(opts);
            services.AddSingleton<Microsoft.Extensions.Options.IOptions<ServerOptions>>(
                _ => Microsoft.Extensions.Options.Options.Create(opts));
        });

        // Swap the default authentication scheme for the test handler. This runs
        // after the app's own registration, so overriding the default
        // authenticate/challenge schemes here wins over the JWT bearer defaults.
        if (UseTestAuthentication)
        builder.ConfigureTestServices(services =>
        {
            services.AddAuthentication(options =>
            {
                options.DefaultAuthenticateScheme = TestAuthHandler.SchemeName;
                options.DefaultChallengeScheme    = TestAuthHandler.SchemeName;
                options.DefaultScheme             = TestAuthHandler.SchemeName;
            })
            .AddScheme<AuthenticationSchemeOptions, TestAuthHandler>(
                TestAuthHandler.SchemeName, static _ => { });
        });
    }

    /// <summary>Attaches the seeded API key to every client the factory hands out.</summary>
    protected override void ConfigureClient(HttpClient client)
    {
        base.ConfigureClient(client);
        EnsureApiKeySeeded();
        client.DefaultRequestHeaders.Add("X-Seq-ApiKey", TestApiKey);
    }

    /// <summary>
    /// A client of a host that has ANSWERED A REQUEST — for a test that starts a budget once it has
    /// one, so the budget times the test's own request and not the host (#115).
    ///
    /// <para><see cref="WebApplicationFactory{TEntryPoint}.CreateClient()"/> starts the host on a
    /// class's first call, but the host keeps work back for its first request: routing builds its
    /// table, with a request delegate for every endpoint, and the middleware chain runs for the first
    /// time. Measured on the development PC (Debug, each fact alone in its process): a live tail's
    /// headers took 150-1 060 ms as a fresh host's first request and 40-50 ms after one
    /// <c>/health</c>; on one pinned core, 660-780 ms against 100-170 ms. A 3 s budget started before
    /// that request ran out on a loaded two-core runner, and the tail answered 499 to a test that only
    /// asked whether it opens.</para>
    ///
    /// <para><c>/health</c> because it warms what every request shares and touches no engine: routing
    /// (its table, and every endpoint's request delegate, built on the first match) and the middleware
    /// chain; and it answers at the root under any base path. It does not warm what a tail's endpoint
    /// adds (#124 review N1): <c>/health</c> carries no authorization metadata, so only the default
    /// scheme authenticates it, while the log endpoints' <c>PolicyViewLogs</c> names the JwtBearer
    /// and ApiKey schemes. Those handlers, the policy and the tail's own handler still run cold inside
    /// the test's budget — within the 40-170 ms above.</para>
    ///
    /// <para>BOUNDED FROM THE TEST SIDE. Under TestServer a cancelled client token — the client's own
    /// timeout included — only cancels <c>RequestAborted</c>, and the client then waits for the app
    /// to finish; building the routes and answering <c>/health</c> never look at it. So a first request
    /// that hung the host would hang the class until CI's blame timeout instead of failing a fact.
    /// <c>WaitAsync</c> stops waiting whatever the app does, at a bound that is a hang guard, not a
    /// measure of how long a host takes to come up; the catch disposes the client, which cancels the
    /// request.</para>
    /// </summary>
    public async Task<HttpClient> CreateReadyClientAsync()
    {
        var client = CreateClient();
        try
        {
            using var health = await client.GetAsync("/health").WaitAsync(TimeSpan.FromSeconds(60));
            Assert.Equal(HttpStatusCode.OK, health.StatusCode);
            return client;
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Seeds <see cref="TestApiKey"/> into the DB-backed auth store once, then
    /// refreshes the in-memory cache so the ingest endpoint accepts it.
    /// </summary>
    private void EnsureApiKeySeeded()
    {
        if (_apiKeySeeded) return;
        lock (_seedGate)
        {
            if (_apiKeySeeded) return;

            var store = Services.GetRequiredService<AuthStore>();
            var cache = Services.GetRequiredService<ApiKeyCache>();
            if (!cache.Validate(TestApiKey, ApiKeyPermissions.All))
            {
                store.CreateApiKey(
                    name:        "integration-tests",
                    description: "Seeded by AmetoWebAppFactory",
                    permissions: ApiKeyPermissions.All,
                    createdBy:   "integration-tests",
                    manualKey:   TestApiKey);
                cache.Invalidate();
            }
            _apiKeySeeded = true;
        }
    }

    /// <summary>
    /// The engines that write under <see cref="_tempDir"/> while they are disposed (a final flush),
    /// for every host this factory started. Each one's DisposeAsync hands every caller the same
    /// teardown, so awaiting it waits for whichever chain is running it. They are captured when the
    /// host starts because the container is gone by the time <see cref="Dispose(bool)"/> needs them.
    /// </summary>
    private readonly List<IAsyncDisposable> _dataDirectoryWriters = [];

    /// <summary>
    /// Bound on the wait for those teardowns. Each engine gives up on its own waits after its 30 s
    /// shutdown budget, so only a hang reaches this. Past it, the delete is tried anyway, and fails
    /// the class if an engine still holds a file there.
    /// </summary>
    private static readonly TimeSpan TeardownPatience = TimeSpan.FromSeconds(60);

    protected override Microsoft.Extensions.Hosting.IHost CreateHost(Microsoft.Extensions.Hosting.IHostBuilder builder)
    {
        var host = base.CreateHost(builder);
        lock (_seedGate)
        {
            if (host.Services.GetService<StorageEngine>() is { } storage)
                _dataDirectoryWriters.Add(storage);
            if (host.Services.GetService<Ameto.Metrics.Storage.MetricStorageEngine>() is { } metrics)
                _dataDirectoryWriters.Add(metrics);
        }
        return host;
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (!disposing) return;

        // Wait for the engines' teardown before deleting their directory. Two chains dispose a
        // WebApplicationFactory host at once: this factory's chain, and app.Run()'s once
        // ApplicationStopping wakes it. The container's disposal returns immediately to whichever
        // chain arrives second. So base.Dispose can return while the OTHER chain is still inside
        // StorageEngine's final flush, and deleting the directory under that flush logged
        // "Segment flush failed ... DirectoryNotFoundException" (61 times in 12 full-suite runs).
        //
        // MetricStorageEngine is already torn down in its hosted service's StopAsync, which the
        // factory's own stop awaits. It is listed anyway, so that stays covered if that changes.
        // TraceStorageEngine is not listed: its Dispose is synchronous and returns at once to a
        // second caller, so there is nothing to wait on.
        WaitForDataDirectoryWriters();

        // Not a bare Directory.Delete under an empty catch, which is what left one Ameto-tests-*
        // directory in TEMP for every host this factory ever started (88 in one run of the suite).
        // The host's auth and alert stores open Ameto.db through Microsoft.Data.Sqlite's connection
        // pool, and the pool keeps the file open after the host is gone: right for a server, which
        // has one data directory until it exits, and for a test the one handle nothing closes. The
        // helper clears the pool, retries past a handle that is about to close, and fails the class
        // if the directory is still there.
        TestDataDirectory.Delete(_tempDir);
    }

    private void WaitForDataDirectoryWriters()
    {
        IAsyncDisposable[] writers;
        lock (_seedGate)
        {
            writers = [.. _dataDirectoryWriters];
            _dataDirectoryWriters.Clear();
        }
        if (writers.Length == 0) return;

        // Run on the pool rather than blocking the caller's synchronization context on a teardown
        // that might have to resume on it. That happens only if this call is the one that starts
        // the teardown.
        var teardown = Task.Run(async () =>
            await Task.WhenAll(writers.Select(static w => w.DisposeAsync().AsTask())).ConfigureAwait(false));
        try { teardown.Wait(TeardownPatience); }
        catch { /* a teardown that threw has still ended */ }
    }
}
