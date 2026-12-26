using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Ameto.Core;

namespace Ameto.Storage;

/// <summary>
/// Background service that periodically enforces the retention policy.
/// Runs every hour: deletes cold-tier segments whose events are all past their term, prunes the
/// metric and trace files, and then writes again the log files that hold events past a service's
/// own term beside events that stay (<see cref="StorageEngine.EnforceServiceTermsAsync(CancellationToken)"/>).
/// </summary>
public sealed class RetentionBackgroundService : BackgroundService
{
    private readonly StorageEngine                        _storage;
    private readonly RetentionStore                       _retentionStore;
    private readonly IEnumerable<IRetentionTarget>        _targets;
    private readonly ILogger<RetentionBackgroundService>  _logger;
    private readonly TimeSpan                             _firstRunAfter = TimeSpan.FromMinutes(1);
    private readonly TimeSpan                             _interval      = TimeSpan.FromHours(1);

    public RetentionBackgroundService(
        StorageEngine storage,
        RetentionStore retentionStore,
        IEnumerable<IRetentionTarget> targets,
        ILogger<RetentionBackgroundService> logger)
    {
        _storage        = storage;
        _retentionStore = retentionStore;
        _targets        = targets;
        _logger         = logger;
    }

    /// <summary>For tests: the same service on a clock of their own.</summary>
    internal RetentionBackgroundService(
        StorageEngine storage,
        RetentionStore retentionStore,
        IEnumerable<IRetentionTarget> targets,
        ILogger<RetentionBackgroundService> logger,
        TimeSpan firstRunAfter,
        TimeSpan interval)
        : this(storage, retentionStore, targets, logger)
    {
        _firstRunAfter = firstRunAfter;
        _interval      = interval;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Initial run shortly after startup
        await Task.Delay(_firstRunAfter, stoppingToken);

        while (!stoppingToken.IsCancellationRequested)
        {
            // Each step by itself: one that fails, every hour, does not take the steps after it
            // with it. A stop ends them all.
            try
            {
                try
                {
                    var result = await _storage.EnforceRetentionAsync(stoppingToken);
                    if (result.DeletedSegments > 0)
                        _logger.LogInformation(
                            "Retention run: deleted {Count} segments, freed {Bytes:N0} bytes",
                            result.DeletedSegments, result.FreedBytes);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogError(ex, "Retention enforcement failed");
                }

                var dto = _retentionStore.Get();
                foreach (var target in _targets)
                {
                    try
                    {
                        var days = target.RetentionKey switch
                        {
                            "metrics" => dto.MetricsDays,
                            "traces"  => dto.TracesDays,
                            _         => 30,
                        };
                        var pruned = await target.PruneAsync(RetentionMath.TtlOf(days), stoppingToken);
                        if (pruned > 0)
                            _logger.LogInformation(
                                "Retention run: pruned {Count} {Key} file(s)", pruned, target.RetentionKey);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        _logger.LogError(ex, "Retention enforcement of {Key} failed", target.RetentionKey);
                    }
                }

                // The rows of services with a term of their own, last: a file written again may
                // wait minutes for a merge to end, and nothing above should wait with it.
                try
                {
                    var rows = await _storage.EnforceServiceTermsAsync(stoppingToken);
                    if (rows.RewrittenFiles > 0 || rows.PutOff > 0)
                        _logger.LogInformation(
                            "Retention run: {Events} event(s) past their service's term removed from {Files} file(s), {Bytes:N0} bytes " +
                            "freed; {PutOff} file(s) left for the next run",
                            rows.RemovedEvents, rows.RewrittenFiles, rows.FreedBytes, rows.PutOff);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogError(ex, "Retention enforcement of the terms of services failed");
                }
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Retention enforcement failed");
            }

            await Task.Delay(_interval, stoppingToken);
        }
    }
}

/// <summary>
/// Keeps the storage limit (<see cref="StorageLimitStore"/>): once the boot catalog scan has
/// finished and a minute has passed, a pass an hour, and between passes a look a minute at what
/// costs nothing to ask — the catalog's sizes and the disk's free space — which starts a pass
/// as soon as the limit is passed. A limit that is off costs one read of a field a minute.
///
/// <para>It waits for the catalog as the engine's maintenance loop does: until the boot scan ends
/// the catalog is a partial view, and the oldest file of a partial view is not the oldest file.</para>
/// </summary>
public sealed class StorageLimitBackgroundService : BackgroundService
{
    private readonly StorageEngine                           _storage;
    private readonly StorageLimitStore                       _store;
    private readonly ILogger<StorageLimitBackgroundService>  _logger;

    /// <summary>Between looks, and before the first pass.</summary>
    internal TimeSpan Look = TimeSpan.FromMinutes(1);

    /// <summary>Between passes that nothing asked for.</summary>
    internal TimeSpan Interval = TimeSpan.FromHours(1);

    /// <summary>How many passes have run to their end (tests).</summary>
    internal int Passes => Volatile.Read(ref _passes);
    private int _passes;

    public StorageLimitBackgroundService(
        StorageEngine storage, StorageLimitStore store, ILogger<StorageLimitBackgroundService> logger)
    {
        _storage = storage;
        _store   = store;
        _logger  = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try { await _storage.CatalogLoaded.WaitAsync(stoppingToken); }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
        catch (Exception)
        {
            // A faulted scan has ended, and the engine says why; one its teardown stopped keeps the
            // merge gate shut, and a pass that cannot take the gate removes nothing.
        }

        // What the disk had not given back when the server stopped is still owed, or was given back since.
        var kept = _store.GetState();
        _storage.RestoreStorageLimitUnfreed(kept.UnfreedBytes, kept.UnfreedBase);

        long lastPass = 0;   // Environment.TickCount64 of the last pass that ran; 0 before the first
        while (!stoppingToken.IsCancellationRequested)
        {
            try { await Task.Delay(Look, stoppingToken); }
            catch (OperationCanceledException) { break; }

            try
            {
                var limit = _store.Get();
                if (!limit.Enabled)
                {
                    _storage.ForgetStorageLimitUnfreed();
                    continue;
                }

                // A limit that could not be kept is asked of again at every look, passed or not:
                // the page says so until a pass finds that it holds.
                long now = Environment.TickCount64;
                bool due = lastPass == 0 || now - lastPass >= (long)Interval.TotalMilliseconds;
                if (!due && _store.GetState().Unkept is null && !_storage.StorageLimitIsPassed(limit)) continue;

                // Put off (a merge held the files): nothing was found out, and the next look asks again.
                // By the limit as it is once the pass holds the files, not as it was when it began to wait.
                if (await _storage.EnforceStorageLimitAsync(_store.Get, stoppingToken) is not { } run) continue;
                lastPass = now == 0 ? 1 : now;
                _store.Apply(run);
                Interlocked.Increment(ref _passes);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                _logger.LogError(ex, "The storage limit pass failed");
            }
        }
    }
}

/// <summary>
/// Keeps <c>counts.db</c> whole: once the boot catalog scan has finished, after a minute's
/// settling, then every ten minutes, one backfill pass gives every cold segment its counts
/// summary — once per segment, ever, since the store is on disk — and clears the rows of segments
/// that have gone. A pass over a store that is up to date is one read of the fingerprints; the
/// first pass after an upgrade summarises the older segments at a quarter of one thread.
///
/// <para>It waits for the catalog for the reason the engine's maintenance loop does: until the
/// boot scan ends the catalog is a partial view, and a pass over it would leave most segments for
/// the next one (the engine also refuses to sweep against it). A scan that faults counts as ended,
/// as there it does.</para>
///
/// <para>Guarded like the engine's own loops (#137): a failed pass, or a log line that throws, costs
/// that pass, never the service, and never stops the host.</para>
/// </summary>
public sealed class CountsSummaryBackfillService : BackgroundService
{
    private readonly StorageEngine                         _storage;
    private readonly ILogger<CountsSummaryBackfillService> _logger;
    private readonly TimeSpan                              _firstPassDelay;
    private readonly TimeSpan                              _interval;

    public CountsSummaryBackfillService(StorageEngine storage, ILogger<CountsSummaryBackfillService> logger)
        : this(storage, logger, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(10)) { }

    /// <summary>For tests: the same service on a shorter clock.</summary>
    internal CountsSummaryBackfillService(StorageEngine storage, ILogger<CountsSummaryBackfillService> logger,
                                          TimeSpan firstPassDelay, TimeSpan interval)
    {
        _storage        = storage;
        _logger         = logger;
        _firstPassDelay = firstPassDelay;
        _interval       = interval;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try { await _storage.CatalogLoaded.WaitAsync(stoppingToken); }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
        catch (Exception)
        {
            // A faulted scan has ended; the engine says why, and sweeps nothing after it. So has a scan
            // the engine's own teardown stopped (it ends Canceled), when the engine is disposed before
            // this service is told to stop: its passes sweep nothing either, and write nothing once
            // that teardown has closed counts.db.
        }

        try { await Task.Delay(_firstPassDelay, stoppingToken); }
        catch (OperationCanceledException) { return; }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var r = await _storage.BackfillCountsOnceAsync(stoppingToken);
                // Every pass copies the sections of the segments flushed and merged since the last
                // one, so that alone is Debug; a scan, a failure or a stopped pass is worth reading.
                var level = r.Scanned > 0 || r.Failed > 0 || r.StoppedOnStoreFailure
                    ? Microsoft.Extensions.Logging.LogLevel.Information
                    : Microsoft.Extensions.Logging.LogLevel.Debug;
                if (r.Written > 0 || r.Swept > 0 || r.Failed > 0 || r.StoppedOnStoreFailure)
                    Say(level,
                        "Counts summaries: {Written} segment(s) summarised ({FromFiles} from their files, {Scanned} by a scan, {None} with none possible), {Swept} stale row(s) cleared, {Failed} not readable now{Stopped}; {Stored} of {Segments} segments have theirs",
                        r.Written, r.FromFileSections, r.Scanned, r.Unsummarisable, r.Swept, r.Failed,
                        r.StoppedOnStoreFailure ? ", pass stopped: the store cannot be read or written" : "",
                        r.AlreadyStored + r.Written, r.Segments);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                try { _logger.LogError(ex, "Counts summaries backfill pass failed"); }
                catch (Exception) { /* the line is lost; the service is not */ }
            }

            try { await Task.Delay(_interval, stoppingToken); }
            catch (OperationCanceledException) { break; }
        }
    }

    private void Say(Microsoft.Extensions.Logging.LogLevel level, string message, params object[] args)
    {
        try { _logger.Log(level, message, args); }
        catch (Exception) { /* the line is lost; the service is not */ }
    }
}

/// <summary>
/// DI extension for registering storage services.
/// </summary>
public static class StorageServiceExtensions
{
    /// <summary>How long the server's engine lets its despill wait for the index sink at startup (see <c>StorageEngine._indexSinkWait</c>).</summary>
    internal static readonly TimeSpan ServerIndexSinkWait = TimeSpan.FromSeconds(30);

    public static IServiceCollection AddAmetoStorage(this IServiceCollection services)
    {
        services.AddSingleton<RetentionStore>();
        services.AddSingleton<StorageLimitStore>();
        services.AddSingleton<ServiceTermsStore>();
        services.AddSingleton<LogDeletionStore>();
        // The server's engine: its despill waits (bounded) for the indexing layer to wire the index
        // sink, which happens only once the hosted services start — see StorageEngine._indexSinkWait.
        services.AddSingleton(static sp => new StorageEngine(
            sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<ServerOptions>>(),
            sp.GetRequiredService<RetentionStore>(),
            sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<StorageEngine>>(),
            MemoryBudgets.Current(),
            indexSinkWait: ServerIndexSinkWait)
        {
            ServiceTermsStore = sp.GetRequiredService<ServiceTermsStore>(),
            DeletionStore     = sp.GetRequiredService<LogDeletionStore>(),
            // The query layer's, when there is one: it reads the filter of a deletion a stopped server left unfinished.
            VeilCompiler      = sp.GetService<IEventVeilCompiler>(),
        });
        services.AddSingleton<ISegmentProvider>(sp => sp.GetRequiredService<StorageEngine>());
        services.AddSingleton<ISegmentManager>(sp => sp.GetRequiredService<StorageEngine>());
        // Expose the engine's shared intern pool so Ingestion can inject it directly
        services.AddSingleton(sp => sp.GetRequiredService<StorageEngine>().TemplatePool);
        services.AddHostedService<RetentionBackgroundService>();
        services.AddHostedService<StorageLimitBackgroundService>();
        services.AddHostedService<LogDeletionBackgroundService>();
        services.AddHostedService<CountsSummaryBackfillService>();
        services.AddHostedService<LogMigrationBackgroundService>();
        // Shared so the 30 s attribution line and /api/diagnostics measure the same interval
        // — a CPU percentage only exists between two reads of the process total.
        services.AddSingleton<ProcessCpuSampler>();
        services.AddHostedService<RamPressureService>();
        return services;
    }
}
