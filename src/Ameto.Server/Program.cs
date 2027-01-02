using Ameto.Alerts;
using Ameto.Replication;
using Ameto.Core;
using Ameto.Indexing;
using Ameto.Ingestion;
using Ameto.Mcp;
using Ameto.Metrics;
using Ameto.Otel;
using Ameto.Query;
using Ameto.Server;
using Ameto.Server.Auth;
using Ameto.Server.Updates;
using Ameto.Storage;
using Ameto.Tracing;

var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args            = args,
    // Use the DLL's directory as content root so wwwroot is found regardless
    // of the working directory the process is started from.
    ContentRootPath = AppContext.BaseDirectory,
});

// ── Windows Service hosting ───────────────────────────────────────────────────
// No-op unless the process is actually launched by the Windows SCM
// (WindowsServiceHelpers.IsWindowsService() returns true). On Linux, in the
// Docker image, and when run from a console this does nothing, so the container
// and systemd paths are unaffected. Without it, a service registered by the
// Windows installer never signals SERVICE_RUNNING and the SCM aborts it with
// "Error 1053: the service did not respond to the start request in a timely
// fashion". It also routes host logs to the Windows Event Log when running as a
// service (no console is attached).
builder.Services.AddWindowsService(static options => options.ServiceName = "Ameto");
// ── Configuration sources ────────────────────────────────────────────────────
// We use a single, app-specific config file instead of appsettings*.json.
builder.Configuration.Sources.Clear();
builder.Configuration
    .AddYamlFile(
        ConfigFile.Locate(AppContext.BaseDirectory, Environment.ProcessPath),
        optional: false,
        reloadOnChange: true)
    .AddEnvironmentVariables()
    .AddCommandLine(args);

// ── Logging (hardcoded; previously in appsettings.json) ───────────────────────────────────
builder.Logging.SetMinimumLevel(Microsoft.Extensions.Logging.LogLevel.Information);
builder.Logging.AddFilter("Microsoft.AspNetCore",       Microsoft.Extensions.Logging.LogLevel.Error);
builder.Logging.AddFilter("Microsoft.Hosting.Lifetime", Microsoft.Extensions.Logging.LogLevel.None);
if (OperatingSystem.IsWindows()) EventLogSink.Guard(builder.Logging);

// ── Host filtering: allow any host (previously "AllowedHosts": "*") ──────────────
builder.Services.Configure<Microsoft.AspNetCore.HostFiltering.HostFilteringOptions>(o =>
{
    o.AllowedHosts        = new[] { "*" };
    o.AllowEmptyHosts     = true;
    o.IncludeFailureMessage = false;
});
// ── Configuration ─────────────────────────────────────────────────────────────
var AmetoSection = builder.Configuration.GetSection("Ameto");

// Auto-bind the entire Ameto section to ServerOptions; class defaults are the fallback.
var serverOptions = AmetoSection.Get<ServerOptions>() ?? new ServerOptions();

// Parsed here rather than at the point of use: a malformed prefix should stop the server with
// one clear line, not half-configure a pipeline that then serves the UI from the wrong place.
var basePath = UrlBasePath.Parse(serverOptions.BasePath);

// Where people open this server, for the links in its notifications. What is not an address is named
// at startup, and there are no links then.
var publicUrl = PublicAddress.Read(serverOptions.PublicUrl);

// ── Processors and memory (Ameto:Limits) ──────────────────────────────────────
// ABOVE EVERY REGISTRATION: the budgets and the widths of the whole server are read once, many of
// them into static fields, so a limit applied after the first of them is a limit that one never saw.
// Logged as soon as there is a logger, right after the application is built.
var limits = ProcessLimits.Apply(serverOptions.Limits, UpdateChecker.IsContainer());

// ── File log ──────────────────────────────────────────────────────────────────
// Needed because the Windows Event Log provider that AddWindowsService installs
// applies its own Warning minimum: as a service, every Information diagnostic
// (the periodic MEM attribution line, flush/merge progress, the flush budgets
// logged at startup) otherwise had no sink at all. See FileLoggerProvider.
if (serverOptions.Logging.FileEnabled)
{
    var fileLevel = Enum.TryParse<Microsoft.Extensions.Logging.LogLevel>(
        serverOptions.Logging.FileMinimumLevel, ignoreCase: true, out var lvl)
        ? lvl
        : Microsoft.Extensions.Logging.LogLevel.Information;

    // Registered as a factory, NOT handed over as an instance (AddProvider(new …)): the container
    // disposes the singletons it creates and never the instances it is given, and LoggerFactory
    // disposes only providers added to it directly. The instance was therefore never disposed,
    // and every host left its drain parked in GetConsumingEnumerable on a pool thread — thirty of
    // them in one integration-test dump, starving the pool the shutdown path runs on — with the
    // log file still open under a data directory the test fixture then failed to delete.
    //
    // Late shutdown lines are kept: the provider is created with the logger factory, before
    // anything that logs, and the container disposes in reverse creation order, so everything
    // that logs while being disposed is gone before this is — and Dispose drains the queue.
    string fileLogDir    = Path.Combine(serverOptions.DataDirectory, "logs");
    int    fileRetainDays = serverOptions.Logging.FileRetainDays;
    builder.Services.AddSingleton<Microsoft.Extensions.Logging.ILoggerProvider>(
        _ => new FileLoggerProvider(fileLogDir, fileLevel, fileRetainDays));
}



//// Enable reflection-based JSON for minimal-API model binding.
//// Without this, RequestDelegateGenerator fails with "no metadata for type"
//// because the default HttpJsonOptions has an empty TypeInfoResolverChain in .NET 10.
//builder.Services.ConfigureHttpJsonOptions(o =>
//    o.SerializerOptions.TypeInfoResolverChain.Insert(0,
//        new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver()));

builder.Services.AddSingleton(serverOptions);
builder.Services.AddSingleton(serverOptions.HotTier);
builder.Services.AddSingleton<Microsoft.Extensions.Options.IOptions<ServerOptions>>(
    _ => Microsoft.Extensions.Options.Options.Create(serverOptions));

// Reversible encryption for secrets Ameto must present back to a third party: alert-channel
// credentials (bot tokens, SMTP passwords, webhook auth headers) and the OAuth providers'
// refresh tokens (see ProviderAccessCheck). Unconditional, since sign-in needs it with alerts off.
builder.Services.AddSingleton<Ameto.Core.ISecretProtector>(sp =>
    Ameto.Core.SecretProtectorFactory.Create(
        serverOptions.DataDirectory,
        builder.Configuration["Ameto:MasterKey"],
        path => sp.GetRequiredService<ILogger<Ameto.Core.AesGcmSecretProtector>>().LogWarning(
            "Secret protector: generated a new master key at {Path}. For production keep it off the data volume: set AMETO__MasterKey to what "
          + "that file holds (with a new value the stored secrets cannot be read), and once the server has started with it, take the file away.",
            path)));

// ── Auth services (SQLite) ──────────────────────────────────────────────────────
var authOptions = builder.Configuration.GetSection("Ameto:Auth").Get<Ameto.Server.Auth.AuthOptions>() ?? new Ameto.Server.Auth.AuthOptions();
builder.Services.AddAmetoAuth(serverOptions.DataDirectory, authOptions);

// ── Rate limiting: throttle credential-guessing on the login endpoint ─────────
// Fixed window per client IP: brute-forcing the local admin account is otherwise
// unbounded. Other endpoints are unaffected (ingest is API-key gated).
builder.Services.AddRateLimiter(o =>
{
    o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    o.AddPolicy("auth-login", ctx =>
        System.Threading.RateLimiting.RateLimitPartition.GetFixedWindowLimiter(
            partitionKey: ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            factory: _ => new System.Threading.RateLimiting.FixedWindowRateLimiterOptions
            {
                PermitLimit = 10,
                Window      = TimeSpan.FromMinutes(1),
                QueueLimit  = 0,
            }));
});

// ── Core services ─────────────────────────────────────────────────────────────
builder.Services
    .AddAmetoStorage()
    .AddAmetoIndexing()
    .AddAmetoIngestion()
    .AddAmetoQuery()
    // What the OTLP receivers share — HTTP and gRPC alike: the bound on gzip bodies held
    // inflated at once (OtlpInflateGate). Their mappers require it.
    .AddOtlpReceivers();

// Short-TTL cache for GET /api/events/counts header-scan responses.
builder.Services.AddSingleton<LogVolumeCountsCache>();

// The preview a deletion of log events by a filter is confirmed against (see LogDeletionEndpointMapper).
builder.Services.AddSingleton<LogDeletionPreviews>();

// Per-search time budget and concurrency limit (see QueryGuard).
builder.Services.AddSingleton<QueryGuard>();

// Live tails wait on this instead of polling; LiveTailWiring hooks it to the write path.
builder.Services.AddSingleton<LiveEventSignal>();
builder.Services.AddHostedService<LiveTailWiring>();

// ── Software-update check (Settings → Updates) ────────────────────────────────
// Singleton holds the latest-release snapshot for the endpoints; the hosted
// service polls GitHub hourly (no-op when Ameto:Updates:Enabled is false).
builder.Services.AddSingleton<WatchtowerUpdater>();
builder.Services.AddSingleton<UpdateChecker>();
builder.Services.AddHostedService(static sp => sp.GetRequiredService<UpdateChecker>());

// ── Optional signal subsystems (toggle via env for benchmarking / logs-only mode) ──
//   Ameto__Metrics__Enabled / Ameto__Tracing__Enabled / Ameto__Alerts__Enabled
bool enableTracing = builder.Configuration.GetValue("Ameto:Tracing:Enabled", true);
bool enableMetrics = builder.Configuration.GetValue("Ameto:Metrics:Enabled", true);
bool enableAlerts  = builder.Configuration.GetValue("Ameto:Alerts:Enabled",  true);
// The AI endpoint (/mcp) and its settings API. Off: neither is mapped and the MCP SDK is never set up.
bool enableMcp     = builder.Configuration.GetValue("Ameto:Mcp:Enabled",     true);

// The alert evaluator consumes IMetricAggregator + ITraceStatsProvider, so it can
// only run when both subsystems are present. Disable it otherwise to avoid a DI failure.
if (enableAlerts && (!enableMetrics || !enableTracing))
    enableAlerts = false;

// The alert rules store and evaluator are registered BELOW tracing, metrics and replication —
// see the block after AddAmetoReplication for why the position is the point.

// Distributed tracing
if (enableTracing)
{
    builder.Services.AddAmetoTracing(serverOptions.DataDirectory);
    // The spans of a query the AI endpoint runs; /api/query makes its own (QueryEndpointMapper.SpansOf).
    builder.Services.AddSingleton<Ameto.Query.ISpanSource>(
        static sp => new Ameto.Server.TraceSpanSource(sp.GetRequiredService<Ameto.Tracing.ITraceProvider>()));
}

// Metrics
if (enableMetrics)
    builder.Services.AddAmetoMetrics(serverOptions.DataDirectory);

var repOpts = builder.Configuration.GetSection("Ameto:Replication").Get<ReplicationOptions>() ?? new ReplicationOptions();
builder.Services.AddAmetoReplication(repOpts);

// Alert rules store + evaluator.
//
// LAST OF THE SUBSYSTEMS, SO IT STOPS FIRST. Hosted services stop in reverse registration order,
// and the trace and metric engines answer EMPTY once their teardown has closed them — the right
// answer for a late HTTP query, and a value of 0 to the evaluator, which resolves every firing
// "> threshold" rule (an Ok notification, an Ok state persisted) for an incident still burning.
// Registered beside the enable flags, where it used to be, the evaluator stopped after both engines
// and ticked through their teardowns — the trace one waits up to 30 s for a compaction. Nothing
// else depends on the position: DI resolves a singleton wherever it was registered.
// AlertShutdownTests pins the order; the evaluator also refuses to act once the host is stopping.
if (enableAlerts)
{
    // Serialise alert channels by runtime type so their (masked) fields reach the client.
    builder.Services.ConfigureHttpJsonOptions(o =>
        o.SerializerOptions.Converters.Add(new Ameto.Server.AlertChannelResponseConverter()));

    // Channel secrets are encrypted with the ISecretProtector registered above, beside auth.
    // Read beside Ameto:Alerts:Enabled, the one other alert setting: see AlertEvaluatorOptions.
    builder.Services.AddAmetoAlerts(serverOptions.DataDirectory, new Ameto.Alerts.AlertEvaluatorOptions
    {
        EvaluateOnDegradedStore = builder.Configuration.GetValue("Ameto:Alerts:EvaluateOnDegradedStore", false),
    }, publicUrl);
    // A rule's read of the log store takes a search slot like any search (QueryGuard), so the
    // checks queue with the Logs page rather than beside it.
    builder.Services.AddSingleton<Ameto.Alerts.IAlertSearchGate, QueryGuardAlertGate>();
}

// ── AI endpoint (Model Context Protocol) ──────────────────────────────────────
// Read-only log tools for AI assistants, behind profile keys, with the masking rules applied to
// every answer. Its searches take the same slots and the same time budget as everyone else's
// (QueryGuard), so an assistant queues with the Logs page rather than beside it.
if (enableMcp)
{
    builder.Services.AddAmetoMcp(serverOptions.DataDirectory);
    builder.Services.AddSingleton<ISearchGate, QueryGuardSearchGate>();
}

// ── Kestrel ───────────────────────────────────────────────────────────────────
// Listeners are configured explicitly rather than through UseUrls, because UseUrls has no
// per-endpoint control over the HTTP version and the OTLP/gRPC listener needs HTTP/2 while the
// main port must keep HTTP/1.1. Mixing the two APIs is ambiguous — the coded endpoints win and
// the URLs are silently ignored — so both branches moved together.
bool useTls = !string.IsNullOrEmpty(serverOptions.SslCertPath);
HotReloadCertificate? certReloader = null;
if (useTls)
{
    // Hot-reloadable certificate: Kestrel invokes the selector on every TLS handshake, so
    // replacing the .pfx file on disk causes new connections to use the new cert without
    // restarting the process.
    certReloader = new HotReloadCertificate(
        serverOptions.SslCertPath, serverOptions.SslCertPassword,
        LoggerFactory.Create(b => b.AddConsole()).CreateLogger<HotReloadCertificate>());
    builder.Services.AddSingleton(certReloader);
}

builder.WebHost.ConfigureKestrel(k =>
{
    if (useTls)
        k.ConfigureHttpsDefaults(h => h.ServerCertificateSelector = (_, _) => certReloader!.Current);

    // The everything port: UI, /api, SSE, the OTLP/HTTP receivers. Left on the framework
    // default (Http1AndHttp2), which under TLS negotiates h2 by ALPN and in plaintext is
    // HTTP/1.1 — exactly what a browser needs.
    k.ListenAnyIP(serverOptions.HttpPort, l => { if (useTls) l.UseHttps(); });

    // OTLP/gRPC, off unless a port is configured. It is a SEPARATE listener because without
    // TLS there is no ALPN, so a plaintext endpoint that accepts HTTP/2 accepts nothing else —
    // put that on the main port and the UI, /api, the live tail and the health check all stop
    // answering. Under TLS one port could serve both, but keeping the shape identical either
    // way means the documented address does not change when someone turns TLS on.
    if (serverOptions.OtlpGrpcPort > 0)
        k.ListenAnyIP(serverOptions.OtlpGrpcPort, l =>
        {
            l.Protocols = Microsoft.AspNetCore.Server.Kestrel.Core.HttpProtocols.Http2;
            if (useTls) l.UseHttps();
        });
});
var app = builder.Build();

// Here and not in the startup banner: a start that fails under a limit has to have said which.
{
    var logger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Ameto");
    logger.LogInformation("Limits: {Limits}", limits.Summary);
    foreach (string warning in limits.Warnings)
        logger.LogWarning("{Warning}", warning);
    var removed = RemovedSettings.StillIn(AmetoSection);
    if (removed.Count > 0)
        logger.LogWarning(
            "The configuration has settings of earlier releases that nothing reads any more: {Settings}. They have no effect and can be taken out.",
            string.Join(", ", removed));
}

// ── Middleware ─────────────────────────────────────────────────────────────────
// THE RECEIVERS' GATE, first and frame-free (round-6 review R6-H2): a receiver goes on only once every async frame
// above it has suspended on it, or a frame of theirs that ran out of memory answered 500 while the receiver ran on
// in an HttpContext Kestrel had reused for the next request — see IngestFramesGate. On every POST, because a
// receiver's path is known only below UsePathBase; one small object each. Every middleware below is synchronous up
// to the next one for a receiver's request, which is what the gate rests on: keep it so.
app.Use(static (ctx, next) => HttpMethods.IsPost(ctx.Request.Method) ? IngestFramesGate.Run(ctx, next) : next(ctx));

// PORT ISOLATION for the OTLP/gRPC listener. A second Kestrel endpoint does not scope routing:
// without this, port 4317 served the entire application — the Angular UI through the SPA
// fallback, /api/auth/login, the whole query surface, replication — to anything that speaks
// HTTP/2 with prior knowledge. That port is conventionally opened to a telemetry network the UI
// port is not. The check runs both ways, so the ingest port carries only ingest and the Export
// methods are unreachable anywhere else.
if (serverOptions.OtlpGrpcPort > 0)
{
    // Frame-free (round-6 review R6-H2): it awaits nothing, so it adds no frame above a receiver.
    app.Use((ctx, next) =>
    {
        bool onGrpcPort = ctx.Connection.LocalPort == serverOptions.OtlpGrpcPort;
        // A plain prefix, NOT StartsWithSegments: a gRPC method path is one long segment —
        // "/opentelemetry.proto.collector.logs.v1.LogsService/Export" — so segment matching
        // never fired, which silently inverted this check and let the Export methods answer on
        // the main port while refusing them on their own.
        bool isGrpcRoute = ctx.Request.Path.HasValue
                        && ctx.Request.Path.Value!.StartsWith("/opentelemetry.proto.collector", StringComparison.Ordinal);
        if (onGrpcPort != isGrpcRoute)
        {
            ctx.Response.StatusCode = StatusCodes.Status404NotFound;
            return Task.CompletedTask;
        }
        return next(ctx);
    });
}

// Reverse-proxy support (opt-in): when TLS terminates on nginx/traefik, Kestrel
// sees plain http and OAuth redirect URIs would be built with the wrong scheme.
// The config flag is the trust gate. The headers are taken from the configured proxies when
// given, otherwise from any source (legacy behaviour) — warned about at startup.
//
// A list none of whose entries can be used trusts NOBODY: the middleware is left out, because
// handed two empty lists it would trust every source. The entries are named at startup.
var trustedProxies = TrustedProxies.Read(AmetoSection.GetSection("KnownProxies"));
if (serverOptions.TrustForwardedHeaders && (trustedProxies.HasUsableEntry || trustedProxies.TrustsAnySource))
{
    var fwd = new Microsoft.AspNetCore.Builder.ForwardedHeadersOptions
    {
        ForwardedHeaders = Microsoft.AspNetCore.HttpOverrides.ForwardedHeaders.XForwardedProto
                         | Microsoft.AspNetCore.HttpOverrides.ForwardedHeaders.XForwardedHost
                         | Microsoft.AspNetCore.HttpOverrides.ForwardedHeaders.XForwardedFor,
    };
    fwd.KnownIPNetworks.Clear();
    fwd.KnownProxies.Clear();
    foreach (var address in trustedProxies.Addresses)
        fwd.KnownProxies.Add(address);
    foreach (var network in trustedProxies.Networks)
        fwd.KnownIPNetworks.Add(network);
    app.UseForwardedHeaders(fwd);
}
// ── Deployment prefix ─────────────────────────────────────────────────────────
// Everything below sees the path with the prefix already stripped, so not one route has to
// know about it. Below UseForwardedHeaders so a proxy-corrected scheme and host are already
// in place; above everything else for the reasons in the next paragraph.
//
// The explicit UseRouting() is load-bearing and must stay directly under UsePathBase. Without
// it, WebApplication inserts its own at the very front of the pipeline — ahead of UsePathBase —
// and matching then happens against the UN-stripped path. Nothing errors: "/ameto/api/events"
// simply matches the SPA catch-all below instead, so every prefixed API call returns 200
// text/html, and because the selected endpoint is the fallback it carries no metadata, which
// silently drops .RequireAuthorization() and the login brute-force limiter with it. Measured,
// not assumed. Unconditional, so both deployment shapes run the same pipeline.
if (!basePath.IsRoot) app.UsePathBase(basePath.PathBase);
app.UseRouting();

// Auth runs for the whole application EXCEPT the telemetry receivers. On an ingest POST the
// JwtBearer handler had nothing to do and still did it: an ActivatorUtilities-built handler
// instance, InitializeAsync, a logger from the factory (which takes a lock), the
// OnMessageReceived event, and finally NoResult — a couple of KB and a few microseconds per
// request, ahead of the endpoint's own ApiKeyCache check, which is the check that actually
// decides. At 100k events/s in 1000-event batches that is the whole auth stack running 100
// times a second for no result.
//
// The endpoint's API-key check is untouched and still rejects: the bypass skips the JWT
// middleware, not authorisation. The predicate is deliberately exact — a path that is NOT an
// ingest route but slipped through would reach an endpoint carrying authorization metadata,
// and ASP.NET Core throws rather than serving it.
//
// GET /api/events is the SSE search and shares its path with the CLEF ingest POST, so the
// method is part of the match.
app.UseWhen(static ctx => !IngestRoutes.IsIngestRequest(ctx), static branch =>
{
    branch.UseRateLimiter();
    branch.UseAuthentication();
    // An event stream outlives a revoked session by hours unless something cuts it: a live tail
    // authenticates once, at connect. Registered here, after authentication has named its session,
    // and aborted by AuthRevocations when that session ends, its user is blocked or a right the
    // token carries is taken from them. The tail by its address as well: it streams whatever the
    // client says it accepts, and it is the one that has no end of its own.
    branch.Use(static async (ctx, next) =>
    {
        if (ctx.User.Identity?.IsAuthenticated != true
            || (!ctx.Request.Headers.Accept.ToString().Contains("text/event-stream", StringComparison.OrdinalIgnoreCase)
                && !ctx.Request.Path.Equals("/api/events/live", StringComparison.OrdinalIgnoreCase)))
        {
            await next(ctx);
            return;
        }
        using var tracked = ctx.RequestServices.GetRequiredService<Ameto.Server.Auth.AuthRevocations>().TrackStream(ctx);
        await next(ctx);
    });
    branch.UseAuthorization();
});
// The SPA entry document is the one file whose bytes depend on configuration, so it does not
// come from the static-file middleware — see SpaIndex. This also replaces UseDefaultFiles,
// whose only job here was mapping "/" to it.
var spaIndex = new SpaIndex(app.Environment, basePath,
                            app.Services.GetRequiredService<ILoggerFactory>().CreateLogger<SpaIndex>());
// Frame-free for everything but the entry document (round-6 review R6-H2): no frame above a receiver.
app.Use((ctx, next) =>
{
    var path = ctx.Request.Path;
    bool isEntryDocument = !path.HasValue || path == "/" ||
                           path.Equals("/index.html", StringComparison.OrdinalIgnoreCase);
    return isEntryDocument && (HttpMethods.IsGet(ctx.Request.Method) || HttpMethods.IsHead(ctx.Request.Method))
        ? EntryDocumentOrNextAsync(ctx, next)
        : next(ctx);
});
async Task EntryDocumentOrNextAsync(HttpContext ctx, RequestDelegate next)
{
    if (await spaIndex.TryWriteAsync(ctx)) return;
    await next(ctx);
}
app.UseStaticFiles();

// /mcp answers 503 while the section is switched off in Settings, or the secret of its tokens
// cannot be read. Frame-free unless it refuses.
if (enableMcp) app.UseAmetoMcpSwitch();

// ── Endpoints ─────────────────────────────────────────────────────────────────
app.MapAuthEndpoints();
app.MapAuthSessionEndpoints();
app.MapSearchHistoryEndpoints();
app.MapAmetoEndpoints();
app.MapQueryEndpoints();
app.MapEventGroupsEndpoints();
app.MapEventExportEndpoints();
app.MapSavedQueryEndpoints();
app.MapAiQueryEndpoints();
if (enableAlerts)
    app.MapAlertEndpoints();
app.MapRetentionEndpoints();
app.MapLogDeletionEndpoints();
app.MapStorageLimitEndpoints();
app.MapDiagnosticsEndpoints();
app.MapUpdateEndpoints();
app.MapReplicationEndpoints();
if (enableMcp)
{
    app.MapAmetoMcp();
    app.MapMcpAdminEndpoints();
}
app.MapOtlpEndpoints(enableTracing, enableMetrics, basePath.PathBase);
// Only when a port is configured. Kestrel endpoints do not scope routing — every route on this
// WebApplication answers on every listener — so mapping these unconditionally put the Export
// methods on the main port as well, where a plain HTTP/1.1 POST reached them. The middleware
// above is the other half: it keeps the gRPC port to the gRPC methods and the gRPC methods to
// the gRPC port, which is what the two comments here used to merely assert.
if (serverOptions.OtlpGrpcPort > 0)
    app.MapOtlpGrpcEndpoints(enableTracing, enableMetrics);
if (enableMetrics)
    app.MapMetricEndpoints();
if (enableTracing)
    app.MapTraceEndpoints();

// SPA fallback — Angular handles client-side routing.
//
// Both halves of this are copied from MapFallbackToFile, which is what it replaces:
//   * "{*path:nonfile}" — a request for a missing ASSET should 404, not be answered with an HTML
//     page the browser was told to parse as a script.
//   * GET/HEAD only — the helper attached this metadata, a bare MapFallback does not, and without
//     it every unmatched POST answers 200 text/html instead of 405. That reads as success to a
//     sender: an OTLP exporter pointed at the spec paths /v1/logs and friends (this server maps
//     them under /otlp/, so they are unmatched) would report delivery and drop the batch.
app.MapFallback("{*path:nonfile}", async (HttpContext ctx) =>
{
    if (!await spaIndex.TryWriteAsync(ctx)) ctx.Response.StatusCode = StatusCodes.Status404NotFound;
}).WithMetadata(new HttpMethodMetadata(["GET", "HEAD"]));

// ── The first account ─────────────────────────────────────────────────────────
// Made here, and not by whoever first asks for the store: that is the sign-in page, so an operator
// who looked for admin's password in the log of a server just installed found nothing there.
// A failure is not the end of the start: what the server takes in does not need the accounts, and
// the next request that does makes the store again.
try { app.Services.GetRequiredService<Ameto.Server.Auth.AuthStore>(); }
catch (Exception ex)
{
    app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Ameto")
       .LogError(ex, "The accounts could not be read at startup. Signing in tries again.");
}

// ── Startup banner ────────────────────────────────────────────────────────────
app.Lifetime.ApplicationStarted.Register(() =>
{
    var logger    = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Ameto");
    var addresses = app.Services.GetRequiredService<Microsoft.AspNetCore.Hosting.Server.IServer>()
                       .Features.Get<Microsoft.AspNetCore.Hosting.Server.Features.IServerAddressesFeature>()
                       ?.Addresses;
    logger.LogInformation("Ameto version: {Version}", UpdateChecker.CurrentVersion);
    logger.LogInformation("Content root: {ContentRoot}", app.Environment.ContentRootPath);
    if (!basePath.IsRoot)
        logger.LogInformation(
            "Base path: {BasePath} — the UI and every endpoint also answer under this prefix. " +
            "Paths at the root keep working, so health checks and existing senders are unaffected.",
            basePath.PathBase);
    if (publicUrl is null && !string.IsNullOrWhiteSpace(serverOptions.PublicUrl))
        logger.LogWarning(
            "Ameto:PublicUrl is not an address that a link can begin with, and it is ignored{Setting}. " +
            "Write it as a browser shows it, as in https://logs.example.com. Notifications have no links.",
            serverOptions.PublicUrl.Contains('@') ? "" : $": \"{serverOptions.PublicUrl}\"");   // a password may stand before the @
    if (repOpts.Enabled && string.IsNullOrEmpty(repOpts.Secret))
        logger.LogWarning(
            "Replication is enabled but Ameto:Replication:Secret is not set — peer endpoints " +
            "reject all requests (fail-closed). Set the same secret on every node to replicate.");
    if (serverOptions.TrustForwardedHeaders && trustedProxies.TrustsAnySource)
        logger.LogWarning(
            "TrustForwardedHeaders is on with no Ameto:KnownProxies — any client can spoof its " +
            "scheme/host/IP. List your reverse-proxy IP(s) in Ameto:KnownProxies to restrict trust.");
    if (serverOptions.TrustForwardedHeaders && trustedProxies.HasUsableEntry)
        logger.LogInformation("X-Forwarded-* headers are taken from Ameto:KnownProxies: {Entries}",
            string.Join(", ", trustedProxies.Addresses.Select(static a => a.ToString()).Concat(trustedProxies.Networks.Select(static n => n.ToString()))));
    if (serverOptions.TrustForwardedHeaders && trustedProxies.WithoutZone.Count > 0)
        logger.LogWarning(
            "Ameto:KnownProxies has link-local addresses without a zone, and no source matches them: {Entries}. " +
            "Write the zone as well, as in fe80::1%3.",
            string.Join(", ", trustedProxies.WithoutZone));
    if (serverOptions.TrustForwardedHeaders && trustedProxies.Rejected.Count > 0)
        logger.LogWarning(
            "Ameto:KnownProxies has entries that are neither an IP address nor a network such as " +
            "172.18.0.0/16, and they are ignored: {Entries}. {Consequence}",
            string.Join(", ", trustedProxies.Rejected.Select(static entry => $"\"{entry}\"")),
            trustedProxies.HasUsableEntry
                ? "X-Forwarded-* headers are taken from the other entries only."
                : "No entry is left, so X-Forwarded-* headers are ignored from every source.");
    if (authOptions.Microsoft is { IsMisconfigured: true })
        logger.LogError(
            "Microsoft sign-in is configured but DISABLED: Ameto:Auth:Microsoft:TenantId is unset or " +
            "tenant-agnostic ('common'/'organizations'/'consumers'). Any Entra tenant could then assert " +
            "any email address, and the allowlist is keyed on that address. Set your tenant id, or set " +
            "Ameto:Auth:Microsoft:AllowMultiTenant to true to accept the risk.");
    logger.LogInformation("Listening on: {Urls}",
        addresses is { Count: > 0 } ? string.Join(", ", addresses) : "(none)");
});

app.Run();

// Make the implicit Program class accessible to integration tests
public partial class Program { }

/// <summary>
/// The telemetry receiver paths, and nothing else. Used to keep the authentication /
/// authorization / rate-limiter stack off the ingest hot path, where it produces no result the
/// endpoint then uses — each receiver validates its own API key through
/// <c>ApiKeyCache</c>.
///
/// <para>Matching is by WHOLE path plus method. Substring or prefix matching here would hand a
/// customer's own route the same bypass; an exact list cannot. The deployment prefix
/// (<c>Ameto:BasePath</c>) is already stripped by <c>UsePathBase</c>, which runs above this.</para>
/// </summary>
internal static class IngestRoutes
{
    /// <summary>
    /// Internal so a test can hold this list against the routes the application actually maps.
    /// It is hand-maintained and it has a sibling (<c>AmetoIngestEndpoints</c>) that is also
    /// hand-maintained; adding a spelling to one and not the other is exactly what happened once
    /// already, and drift in either direction here is silent — a receiver that stops matching
    /// quietly puts the whole auth stack back on the ingest hot path, and a path that matches but
    /// is NOT a receiver reaches an endpoint carrying authorization metadata, which ASP.NET Core
    /// answers with a 500 rather than serving.
    /// </summary>
    internal static readonly string[] Paths =
    [
        "/api/events",
        "/otlp/v1/logs", "/otlp/v1/traces", "/otlp/v1/metrics",
        "/v1/logs",      "/v1/traces",      "/v1/metrics",
    ];

    /// <summary>The single segment every OTLP/gRPC Export method path begins with.</summary>
    internal const string GrpcPrefix = "/opentelemetry.proto.collector";

    public static bool IsIngestRequest(HttpContext ctx)
    {
        // Every receiver is a POST. GET /api/events is the SSE search and must keep its user
        // authentication; so must every other read route that happens to share a path.
        if (!HttpMethods.IsPost(ctx.Request.Method)) return false;

        string? path = ctx.Request.Path.Value;
        if (string.IsNullOrEmpty(path)) return false;

        // A gRPC method path is one long segment ("/opentelemetry.proto.collector.logs.v1.
        // LogsService/Export"), so this prefix cannot overlap a segment-shaped route.
        if (path.StartsWith(GrpcPrefix, StringComparison.OrdinalIgnoreCase)) return true;

        foreach (string candidate in Paths)
            if (path.Equals(candidate, StringComparison.OrdinalIgnoreCase))
                return true;

        return false;
    }
}
