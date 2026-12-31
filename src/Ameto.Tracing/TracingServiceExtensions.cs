using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Ameto.Core;
using Ameto.Tracing.Ingestion;
using Ameto.Tracing.Storage;

namespace Ameto.Tracing;

public static class TracingServiceExtensions
{
    /// <summary>
    /// Registers all distributed-tracing services: ring buffer, drainer, storage engine,
    /// and the <see cref="ISpanIngester"/> / <see cref="ITraceProvider"/> singletons.
    /// </summary>
    public static IServiceCollection AddAmetoTracing(this IServiceCollection services, string dataDirectory)
    {
        // The span-name and service intern pools: one set per process, shared by the engine (which
        // resolves names into them and sheds the name pool at every flush) and the ingest side.
        services.AddSingleton(static _ => new SpanStringPools());
        // The process's one rewrite gate, shared with the metric engine (#125): see AddAmetoMetrics.
        services.TryAddSingleton<BackgroundRewriteGate>();
        services.AddSingleton(sp =>
            new TraceStorageEngine(
                Path.Combine(dataDirectory, "traces"),
                sp.GetRequiredService<ILogger<TraceStorageEngine>>(),
                TracesOptionsFrom(sp),
                sp.GetRequiredService<SpanStringPools>(),
                sp.GetRequiredService<BackgroundRewriteGate>()));

        // FIRST, SO IT STOPS LAST. Hosted services are stopped in reverse registration order, so
        // this one's StopAsync — the engine's teardown — runs after the drainer has handed over
        // its last batch and after the worker on the files has been asked to stop. Registered
        // anywhere later it would tear the engine down underneath the drainer that is still
        // feeding it, and the drainer's spans would be refused rather than stored.
        //
        // The container disposes the engine as well, under each of the six interfaces it is
        // registered as; those calls await the teardown this one started instead of returning
        // into a half-torn engine.
        services.AddHostedService<TraceStorageHostedService>();

        // THE CAPACITY FROM CONFIG. This was AddSingleton<SpanRingBuffer>() — the parameterless
        // constructor — so Traces:RingCapacity could not have reached the ring even had it existed.
        services.AddSingleton(static sp =>
        {
            var traces = TracesOptionsFrom(sp);
            var ring   = new SpanRingBuffer(traces.EffectiveRingCapacity, traces.EffectiveRingMaxBytes,
                                            sp.GetRequiredService<SpanStringPools>());
            // The effective trace budgets, once, from what the ring and the engine were BUILT with.
            // The engine is already constructed by now in the host (its hosted service is registered
            // first, above), so resolving it here changes no construction order.
            TraceDiagnostics.LogBudgets(sp.GetRequiredService<ILogger<TraceDiagnostics>>(),
                                        sp.GetRequiredService<TraceStorageEngine>(), ring);
            return ring;
        });
        // What GET /api/diagnostics reads: the engine's budgets and the ring's refusals by cause.
        services.AddSingleton(static sp => new TraceDiagnostics(sp.GetRequiredService<TraceStorageEngine>(),
                                                                sp.GetRequiredService<SpanRingBuffer>()));
        services.AddSingleton<SpanIngestionEndpoint>();
        services.AddSingleton<ISpanIngester>(sp => sp.GetRequiredService<SpanIngestionEndpoint>());
        // The raw sink the OTLP/HTTP parsers stream into — the same endpoint, the same ring.
        services.AddSingleton<ISpanSink>(sp => sp.GetRequiredService<SpanIngestionEndpoint>());
        services.AddSingleton<ITraceProvider>(sp => sp.GetRequiredService<TraceStorageEngine>());
        services.AddSingleton<ITraceStatsProvider>(sp => sp.GetRequiredService<TraceStorageEngine>());
        services.AddSingleton<IServiceGraphProvider>(sp => sp.GetRequiredService<TraceStorageEngine>());
        services.AddSingleton<ITraceSummaryProvider>(sp => sp.GetRequiredService<TraceStorageEngine>());
        services.AddSingleton<ITraceStoreStats>(sp => sp.GetRequiredService<TraceStorageEngine>());
        services.AddSingleton<IRetentionTarget>(sp => sp.GetRequiredService<TraceStorageEngine>());

        services.AddSingleton<SpanDrainer>();
        services.AddHostedService<SpanDrainerService>();
        services.AddHostedService<TraceFilesWorker>();

        return services;
    }

    /// <summary>
    /// The <c>Ameto:Traces</c> section, from the <see cref="ServerOptions"/> the host registers —
    /// read here rather than passed in, so the memory knobs reach the engine and the ring without
    /// widening <see cref="AddAmetoTracing"/>'s signature. A container without one (a test that
    /// registers tracing alone) gets the defaults, which are <see cref="MemoryBudgets"/>' shares.
    /// </summary>
    internal static TracesOptions TracesOptionsFrom(IServiceProvider sp) =>
        sp.GetService<ServerOptions>()?.Traces ?? new TracesOptions();
}

/// <summary>
/// The engine's teardown, on the host's schedule rather than the container's. Registered first so
/// it stops last; <c>StopAsync</c> is awaited by the host, which the container's disposal of a
/// singleton is not — and the trace engine's teardown ends in a segment build and an fsync.
/// </summary>
internal sealed class TraceStorageHostedService : IHostedService, IAsyncDisposable
{
    private readonly TraceStorageEngine _engine;

    public TraceStorageHostedService(TraceStorageEngine engine) => _engine = engine;

    public Task StartAsync(CancellationToken ct) => Task.CompletedTask;

    // Not async, here and in DisposeAsync: an await of the teardown that cannot be set up (out of memory) would end the stop
    // with that error while the teardown still runs, and the host would go on to stop the next service. The teardown's own
    // task is handed to the host instead (SharedTeardown).
    public Task StopAsync(CancellationToken ct) => _engine.DisposeAsync().AsTask();

    public ValueTask DisposeAsync() => _engine.DisposeAsync();
}

internal sealed class SpanDrainerService : IHostedService, IAsyncDisposable
{
    private readonly SpanDrainer _drainer;
    public SpanDrainerService(SpanDrainer d) => _drainer = d;
    public Task StartAsync(CancellationToken ct) => Task.CompletedTask;
    // Not async: see TraceStorageHostedService.
    public Task StopAsync(CancellationToken ct) => _drainer.DisposeAsync().AsTask();
    public ValueTask DisposeAsync() => _drainer.DisposeAsync();
}

/// <summary>
/// The work on the segment files that no caller waits for: they are found after a start, small ones are
/// merged, and what the file system refused — a file that did not open, a deletion — is asked for again.
///
/// <para>Found HERE, off the startup path: the server takes spans from its first second, and the traces on
/// the disk can be asked for as soon as their files are open.</para>
/// </summary>
internal sealed class TraceFilesWorker(TraceStorageEngine engine, ILogger<TraceFilesWorker> logger) : BackgroundService
{
    /// <summary>How often it is looked whether files are worth a merge: cheap, and most of the time none are.</summary>
    internal TimeSpan Round { get; init; } = TimeSpan.FromMinutes(1);

    /// <summary>The least pause before what was refused is asked for again, however soon it is due.</summary>
    internal TimeSpan Soonest { get; init; } = TimeSpan.FromSeconds(10);

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        await Do("finding the span segments", () => engine.LoadColdSegments(ct)).ConfigureAwait(false);
        while (!ct.IsCancellationRequested)
        {
            await Task.Delay(Pause(), ct).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            if (ct.IsCancellationRequested) return;
            // Each on its own: one that fails every time must not keep the other from its turn.
            await Do("asking again for files that were refused", () => engine.RetryColdSegments(ct)).ConfigureAwait(false);
            await Do("merging span segments", () => engine.CompactSmallSegments(ct)).ConfigureAwait(false);
        }
    }

    /// <summary>How long nothing is done from now: until something that was refused is due, and a round at most.</summary>
    internal TimeSpan Pause() =>
        engine.NextRetryIn is not { } due || due > Round ? Round : due < Soonest ? Soonest : due;

    private async Task Do(string what, Action work)
    {
        try { await Task.Run(work).ConfigureAwait(false); }
        catch (Exception ex) { logger.LogError(ex, "The work on the trace files failed at {What}. It goes on with the next round", what); }
    }
}
