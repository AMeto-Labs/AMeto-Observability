using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Ameto.Core;
using Ameto.Tracing.Ingestion;
using Ameto.Tracing.Storage;

namespace Ameto.Tracing;

/// <summary>
/// Whether segments written before the trace-id index existed are brought into it, and how fast.
///
/// <para>OPTIONAL BY DESIGN, because the work is real. Indexing an existing segment means reading
/// and inflating its whole trace index — 38% of the file, and precisely the read this feature
/// removes from the query path. Paid once per segment it buys every later lookup of every trace in
/// it; paid for a thousand segments back to back on a 512 MB box it competes with ingest for the
/// disk and the thread pool. So the operator chooses, and the default chooses caution.</para>
///
/// <para>Nothing about this changes correctness. A segment that is not backfilled is simply not
/// covered, and an uncovered segment is read exactly the way it was read before the index
/// existed — see <c>TraceManifest</c>'s coverage rule. Turning it off later is
/// <c>ClearCoverage</c> plus deleting the <c>.tix</c> files; no trace data is touched either
/// way.</para>
/// </summary>
public enum TraceIndexBackfillMode
{
    /// <summary>Leave existing segments alone. New segments are still indexed as they are written.</summary>
    Off,

    /// <summary>One segment at a time with a pause between — the default. Finishes a week of hourly
    /// segments in a few minutes without ever being the reason a query is slow.</summary>
    Idle,

    /// <summary>As fast as segments can be read. For an operator who wants the fast path NOW and
    /// has the headroom to pay for it in one go.</summary>
    Eager,
}

/// <summary>The mode, boxed once so the container can hold it — DI has no home for a bare enum.</summary>
internal sealed record TraceIndexOptions(TraceIndexBackfillMode Backfill)
{
    /// <summary>How the index worker paces itself. Not configuration: the production values, which a test shrinks.</summary>
    internal TraceWorkerPacing Pacing { get; init; } = TraceWorkerPacing.Default;
}

/// <summary>
/// The pauses of <see cref="TraceIndexBackfillWorker"/>. Fixed in production; a record so that a test
/// can run the real worker in milliseconds instead of asserting on a copy of its loop.
/// </summary>
/// <param name="StartDelay">Before the first tick: gives the cold scan a head start; it is the thing that produces the work.</param>
/// <param name="IdlePause">Between segments. Long enough that the disk is somebody else's most of the time.</param>
/// <param name="EagerPause">Between segments when the operator asked for speed — still a yield, not a spin.</param>
/// <param name="Quiet">When there is nothing to do. Segments only appear here after a restart.</param>
/// <param name="DeferredMin">The shortest sleep while a segment startup could not open waits for its retry.</param>
/// <param name="DeferredMax">The longest such sleep: the engine's backoff reaches ten minutes, and a tick in between costs one lock.</param>
internal sealed record TraceWorkerPacing(
    TimeSpan StartDelay, TimeSpan IdlePause, TimeSpan EagerPause, TimeSpan Quiet, TimeSpan DeferredMin, TimeSpan DeferredMax)
{
    public static readonly TraceWorkerPacing Default = new(
        StartDelay:  TimeSpan.FromSeconds(20),
        IdlePause:   TimeSpan.FromSeconds(5),
        EagerPause:  TimeSpan.FromMilliseconds(100),
        Quiet:       TimeSpan.FromMinutes(5),
        DeferredMin: TimeSpan.FromSeconds(10),
        DeferredMax: TimeSpan.FromMinutes(5));
}

public static class TracingServiceExtensions
{
    /// <summary>
    /// Registers all distributed-tracing services: ring buffer, drainer, storage engine,
    /// and the <see cref="ISpanIngester"/> / <see cref="ITraceProvider"/> singletons.
    /// </summary>
    /// <param name="backfill">
    /// What to do about segments that predate the trace-id index. See
    /// <see cref="TraceIndexBackfillMode"/>; <see cref="TraceIndexBackfillMode.Idle"/> by default.
    /// </param>
    public static IServiceCollection AddAmetoTracing(
        this IServiceCollection services,
        string dataDirectory,
        TraceIndexBackfillMode backfill = TraceIndexBackfillMode.Idle,
        bool writeSegmentFormatV4 = false,
        bool indexEnabled = true)
    {
        services.AddSingleton(new TraceIndexOptions(backfill));
        // The span-name and service intern pools: one set per process, shared by the engine (which
        // resolves names into them and sheds the name pool at every flush) and the ingest side.
        services.AddSingleton(static _ => new SpanStringPools());
        // The process's one rewrite gate, shared with the metric engine (#125): see AddAmetoMetrics.
        services.TryAddSingleton<BackgroundRewriteGate>();
        services.AddSingleton(sp =>
            new TraceStorageEngine(
                Path.Combine(dataDirectory, "traces"),
                sp.GetRequiredService<ILogger<TraceStorageEngine>>(),
                writeSegmentFormatV4,
                indexEnabled,
                TracesOptionsFrom(sp),
                sp.GetRequiredService<SpanStringPools>(),
                sp.GetRequiredService<BackgroundRewriteGate>()));

        // FIRST, SO IT STOPS LAST. Hosted services are stopped in reverse registration order, so
        // this one's StopAsync — the engine's teardown — runs after the drainer has handed over
        // its last batch and after both background workers have been asked to stop. Registered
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
        services.AddHostedService<TraceCompactionWorker>();
        services.AddHostedService<TraceIndexBackfillWorker>();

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
/// Brings segments written before the trace-id index into it, one at a time, in the background.
///
/// <para>Every decision here is about NOT being noticed. It starts only after the cold scan has
/// run, because there is nothing to backfill until segments are known; it does one segment per
/// tick and sleeps between them; and when there is nothing left it goes quiet for minutes rather
/// than spinning — new segments are indexed by the flush that writes them, so the index work that
/// appears here is a segment adopted from an older install.</para>
///
/// <para>Its tick also carries four repairs that are not index work and run whatever the mode is: the
/// retry of a segment the cold scan could not open (held by an antivirus or a backup agent, on a volume
/// that was remounting), the delete of a file a merge or retention let go of that another program held,
/// the adoption of a segment the catalog refused to name, and the rebuild of a <c>.stats</c> sidecar a
/// window read found missing, damaged or an older release's. A file waiting for its retry or its delete
/// and a sidecar waiting for its rebuild are what wake it sooner than Quiet (<see cref="IdleWait"/>).</para>
///
/// <para>It cannot fail anything. A segment it cannot index stays uncovered and queryable; the
/// engine's own backfill step swallows and records that. The worker itself only paces.</para>
/// </summary>
internal sealed class TraceIndexBackfillWorker(
    TraceStorageEngine engine,
    TraceIndexOptions options,
    ILogger<TraceIndexBackfillWorker> logger) : BackgroundService
{
    private readonly TraceIndexBackfillMode mode = options.Backfill;
    private readonly TraceWorkerPacing      pace = options.Pacing;
    private int _ticks;

    /// <summary>Test hook: how many ticks have run to the end of their work.</summary>
    internal int TicksForTest => Volatile.Read(ref _ticks);

    /// <summary>Test seam: run first in every tick's index step, inside its catch — a step that throws. Null in production.</summary>
    internal Action? _indexStepForTest;

    /// <summary>Test seam: run first in every tick's retry step, inside its catch — a step that throws. Null in production.</summary>
    internal Action? _retryStepForTest;

    /// <summary>Test hook: what a tick that did nothing would sleep now.</summary>
    internal TimeSpan IdleWaitForTest => IdleWait(engine.ColdLoadCompleted.IsCompleted);

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        // OFF STOPS THE BACKFILL, NOT THE MERGING, and returning here stopped both. Every flush
        // opens a per-segment run whatever the mode — the engine has never heard of this setting —
        // so with the worker gone nothing ever consolidated them and the run count grew until
        // retention, holding a bloom and a sparse map each. That is exactly the memory the
        // compactor exists to bound, left unbounded by a setting whose documentation says it only
        // affects existing segments.
        if (mode == TraceIndexBackfillMode.Off)
            logger.LogInformation(
                "Trace-id index backfill is off — segments written before the index stay on the "
              + "scanning path. New segments are still indexed as they are flushed, and their runs "
              + "are still merged");

        var pause = mode == TraceIndexBackfillMode.Eager ? pace.EagerPause : pace.IdlePause;
        try { await Task.Delay(pace.StartDelay, ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { return; }

        bool announced = false;
        while (!ct.IsCancellationRequested)
        {
            bool moreDue, deletesDue, indexed, rebuilt;
            try
            {
                // In this order — left to right is how a tuple's elements are evaluated: a segment
                // that joins on the retry can be adopted and indexed in the same tick.
                (moreDue, deletesDue, indexed, rebuilt) = await Task.Run(
                    () => (RetryStep(), DeleteStep(), IndexStep(ct), RebuildStep(ct)), ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { return; }

            // Said of the INDEX's work only — a tick that only rebuilt a sidecar says so itself — and
            // in the words of what ran: with Off only the runs' merging can, and "backfill running
            // (Off)" was a contradiction in the log.
            if (indexed && !announced)
            {
                var (covered, total) = engine.IndexCoverage;
                if (mode == TraceIndexBackfillMode.Off)
                    logger.LogInformation(
                        "Trace-id index runs merging (backfill off): {Covered} of {Total} cold segments "
                      + "covered", covered, total);
                else
                    logger.LogInformation(
                        "Trace-id index backfill running ({Mode}): {Covered} of {Total} cold segments "
                      + "covered so far", mode, covered, total);
                announced = true;
            }
            else if (!indexed && announced)
            {
                var (covered, total) = engine.IndexCoverage;
                if (mode == TraceIndexBackfillMode.Off)
                    logger.LogInformation(
                        "Trace-id index idle (backfill off): {Covered} of {Total} cold segments covered",
                        covered, total);
                else
                    logger.LogInformation(
                        "Trace-id index backfill idle: {Covered} of {Total} cold segments covered",
                        covered, total);
                announced = false;
            }
            Interlocked.Increment(ref _ticks);

            // The announcement above is about the index; the pause is about any work left due: a retry
            // pass its budget stopped, deletes past a pass's limit, the index's next segment, the sidecar
            // queued behind the one just rebuilt.
            if (moreDue || deletesDue || indexed || rebuilt)
            {
                try { await Task.Delay(pause, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }
            }
            else if (!await IdleAsync(ct).ConfigureAwait(false)) return;
        }
    }

    /// <summary>
    /// A SEGMENT STARTUP COULD NOT OPEN — held by an antivirus or a backup agent when the cold scan's
    /// retries ran out — is retried here, on its own backoff, rather than left until a restart; its
    /// window reads as unreadable until then. Not an index operation either, so outside the mode gate,
    /// and first: a segment that joins this tick can be adopted and indexed in the same one. True when
    /// a pass its budget stopped has more due and a file answered it: the next tick comes round after
    /// the short pause, not the floor — three thousand files back from a volume are read in passes a
    /// pause apart. A pass whose budget only failures spent says false, and the floor stands. In a try of its
    /// own, as the other steps are: one that throws on every tick must not starve the rest.
    /// </summary>
    private bool RetryStep()
    {
        try
        {
            _retryStepForTest?.Invoke();
            return engine.RetryDeferredColdSegments().MoreDue;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Retry pass over the segments startup could not open failed");
            return false;
        }
    }

    /// <summary>
    /// A FILE A MERGE OR RETENTION LET GO OF whose delete another program refused is deleted again here,
    /// on its own pause (<see cref="TraceStorageEngine.RetryRetiredDeletes"/>). Not an index operation, so
    /// outside the mode gate, and in a try of its own, as the other steps are. True when the pass stopped at
    /// its limit with more due.
    /// </summary>
    private bool DeleteStep()
    {
        try { return engine.RetryRetiredDeletes(); }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Retry pass over the trace files a merge or retention let go of failed");
            return false;
        }
    }

    /// <summary>
    /// Backfill first, merging second. Backfill is what makes lookups fast and merging only makes them
    /// cheap to keep fast — so an install still migrating spends its pauses on coverage, and starts
    /// consolidating once there is nothing left to cover. True when either did something.
    ///
    /// <para>BOTH, NOT EITHER. The <c>||</c> short-circuited, so while a single uncovered segment
    /// remained — and BackfillNextSegment returns true even for a segment it FAILED on — the merge
    /// never ran at all. On an install with two thousand segments to migrate that is hours with every
    /// per-segment run open and none consolidated, which is the 10x memory the compactor is there to
    /// prevent, at its worst exactly when the backfill is adding to it.</para>
    /// </summary>
    private bool IndexStep(CancellationToken ct)
    {
        try
        {
            _indexStepForTest?.Invoke();

            // ADOPTION IS NOT AN INDEX OPERATION, and it lived inside BackfillNextSegment, which is
            // behind the mode gate. So `Off` — an option documented as changing nothing but speed —
            // silently switched off the repair for a segment stuck at SegmentId 0, which is the whole
            // reason _unnamedSegments exists. Outside the gate, and first, so a segment adopted this
            // tick can be indexed in the same one.
            engine.AdoptUnnamedSegments();

            bool backfilled = mode != TraceIndexBackfillMode.Off && engine.BackfillNextSegment(ct);
            bool merged     = engine.CompactIndexOnce(ct);
            return backfilled || merged;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            // The engine already swallows per-segment faults; anything reaching here is the
            // worker's own problem and must not end the service — nor take the tick's sidecar
            // rebuild with it, which is why that has a step of its own.
            logger.LogWarning(ex, "Trace-id index backfill pass failed");
            return false;
        }
    }

    /// <summary>
    /// A <c>.stats</c> sidecar a window read found missing, damaged or an older release's, rebuilt from
    /// its segment's spans. Not an index operation either, so outside the mode gate — with Off a
    /// missing sidecar would stay missing for the run — and in a try of its own: a retry or an index
    /// step that throws on every tick would otherwise starve it for the process's life.
    /// </summary>
    private bool RebuildStep(CancellationToken ct)
    {
        try { return engine.RebuildNextStatsSidecar(ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Span statistics sidecar rebuild pass failed");
            return false;
        }
    }

    /// <summary>
    /// Sleeps while there is nothing to do, for as long as nothing is what is coming
    /// (<see cref="IdleWait"/>); false when the host is stopping. Two things end the sleep early:
    /// <list type="bullet">
    /// <item>A window read that queues a sidecar rebuild, due now or not
    /// (<see cref="TraceStorageEngine.WaitForStatsRebuildAsync"/>): the wait was reckoned from the queue as
    /// it was, and the tick that follows reckons it again (<see cref="IdleWait"/>). That work comes from a
    /// query, not from a restart, and a read meanwhile answers "unreadable" for it.</item>
    /// <item>While the cold scan is still running, its end: it can defer a segment at any moment, due for
    /// its first retry ten seconds after the scan ends. The worker used to sleep Quiet whenever nothing was deferred
    /// YET: on a data directory whose scan outlasted the start delay, a file deferred a second after the
    /// first tick waited five minutes for a retry documented as coming within ten seconds.</item>
    /// </list>
    /// </summary>
    private async Task<bool> IdleAsync(CancellationToken ct)
    {
        try
        {
            // Asked ONCE, for the wait and the wake both: a load that ended between two askings would
            // pick the wait of a scan still running and the wake of one that has ended — Quiet, through
            // a retry due in ten seconds.
            bool loaded = engine.ColdLoadCompleted.IsCompleted;
            var  wait   = IdleWait(loaded);
            if (!loaded)
            {
                // The load's end, a queued rebuild or the wait, whichever is first; the rebuild's wait
                // is cancelled with the linked token, so a load that ends first leaves no waiter behind.
                using var wake = CancellationTokenSource.CreateLinkedTokenSource(ct);
                await Task.WhenAny(engine.ColdLoadCompleted, engine.WaitForStatsRebuildAsync(wait, wake.Token)).ConfigureAwait(false);
                await wake.CancelAsync().ConfigureAwait(false);
                return !ct.IsCancellationRequested;
            }

            await engine.WaitForStatsRebuildAsync(wait, ct).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) { return false; }
    }

    /// <summary>
    /// How long a tick that did nothing sleeps — the earliest of:
    /// <list type="bullet">
    /// <item>Quiet: new index work only comes from a restart.</item>
    /// <item>Once the cold scan has ended (<paramref name="loaded"/>), the earliest segment it could not
    /// open coming due for its retry, or file let go of for its delete (<see cref="IdleFor"/>). While it
    /// runs, its end wakes the worker instead (<see cref="IdleAsync"/>).</item>
    /// <item>The next queued sidecar rebuild coming due — a held rename's wait, the whole queue's pause
    /// after a machine fault, and past it the failed segment's own (<see cref="TraceStorageEngine.NextStatsRebuildIn"/>) —
    /// never sooner than the eager pause: a rebuild due now that the engine would not take (its
    /// teardown begun) is not a spin.</item>
    /// </list>
    /// </summary>
    private TimeSpan IdleWait(bool loaded)
    {
        var wait = loaded ? IdleFor(Earliest(engine.NextDeferredRetryIn(), engine.NextRetiredDeleteIn()), pace) : pace.Quiet;
        if (engine.NextStatsRebuildIn() is not { } due) return wait;
        if (due < pace.EagerPause) due = pace.EagerPause;
        return due < wait ? due : wait;
    }

    /// <summary>The earlier of two waits, either of which may be none.</summary>
    private static TimeSpan? Earliest(TimeSpan? a, TimeSpan? b) =>
        a is { } x && b is { } y ? (x < y ? x : y) : a ?? b;

    /// <summary>
    /// The idle sleep for the segments the cold scan could not open, once it has ended: until the
    /// earliest is due — <paramref name="due"/> — clamped to [<see cref="TraceWorkerPacing.DeferredMin"/>,
    /// <see cref="TraceWorkerPacing.DeferredMax"/>], rather than every ten seconds for ever, for a file
    /// that never reads (permissions): the engine's backoff decides how often a file is opened; this
    /// only decides when to ask. Quiet when nothing is deferred. The floor holds even for a file already
    /// due — most often one a pass left behind after a run of failures with one cause, where waiting is
    /// the point. A pass its budget stopped brings the worker back after its pause instead, without
    /// asking this.
    /// </summary>
    internal static TimeSpan IdleFor(TimeSpan? due, TraceWorkerPacing pace) =>
        due is { } d
            ? TimeSpan.FromTicks(Math.Clamp(d.Ticks, pace.DeferredMin.Ticks, pace.DeferredMax.Ticks))
            : pace.Quiet;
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

internal sealed class TraceCompactionWorker(TraceStorageEngine engine, ILogger<TraceCompactionWorker> logger)
    : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromHours(1);

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        // Cold-segment discovery lives here, OFF the startup path: the server
        // accepts ingest from second zero and cold trace data becomes queryable
        // as soon as this completes.
        try
        {
            await Task.Run(engine.LoadColdSegments, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "TraceCompactionWorker: cold-segment load failed");
        }

        // First compaction shortly after load (drains any accumulated backlog of
        // small segments in bounded passes), then hourly.
        await Task.Delay(TimeSpan.FromMinutes(1), ct).ConfigureAwait(false);

        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Run(engine.CompactSmallSegments, ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "TraceCompactionWorker: unexpected error");
            }

            await Task.Delay(Interval, ct).ConfigureAwait(false);
        }
    }
}
