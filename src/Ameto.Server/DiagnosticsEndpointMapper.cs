using System.Diagnostics;
using System.Runtime;
using Ameto.Core;
using Ameto.Server.Auth;
using Ameto.Storage;

namespace Ameto.Server;

/// <summary>
/// Maps diagnostics (vital signs) endpoints:
///   GET /api/diagnostics — current server health snapshot (manager)
/// </summary>
public static class DiagnosticsEndpointMapper
{
    /// <summary>
    /// How long one data-directory walk is reused. The dashboard polls every 10 s; on-disk
    /// sizes move on the flush cadence (minutes), so four or five polls per walk costs nothing
    /// an operator can see and takes the walk off the per-request path.
    /// </summary>
    internal static readonly DataDirectoryStatsCache DirCache = new(TimeSpan.FromSeconds(45));

    /// <summary>
    /// Process start time never changes, and reading it through a <see cref="Process"/>
    /// instance does not come free on Windows. Formatted once.
    /// </summary>
    private static readonly string StartedAtIso =
        Process.GetCurrentProcess().StartTime.ToUniversalTime().ToString("O");

    public static void MapDiagnosticsEndpoints(this WebApplication app)
    {
        app.MapGet("/api/diagnostics", (
            StorageEngine storage, ServerOptions options, ProcessCpuSampler cpu,
            Ameto.Ingestion.IngestionEndpoint ingest,
            Ameto.Indexing.IndexingWiring indexing,
            HttpContext http) =>
        {
            // Metrics and tracing can each be switched off (Ameto:Metrics:Enabled,
            // Ameto:Tracing:Enabled), and then nothing registers these: looked up rather than
            // injected, so a disabled signal reports nulls instead of failing the endpoint.
            var metrics = http.RequestServices.GetService<Ameto.Metrics.Storage.MetricStorageEngine>();
            var traces  = http.RequestServices.GetService<Ameto.Tracing.TraceDiagnostics>();

            // Disk space for the data directory drive
            long diskFreeBytes  = 0;
            long diskTotalBytes = 0;
            try
            {
                var drive = new DriveInfo(Path.GetFullPath(options.DataDirectory));
                diskFreeBytes  = drive.AvailableFreeSpace;
                diskTotalBytes = drive.TotalSize;
            }
            catch { /* ignore if drive info unavailable */ }

            var segs = storage.GetSegments(null, null);

            // Catalog totals in one pass. LINQ's Sum would walk the list twice and allocate an
            // iterator plus a delegate per call on an endpoint polled every 10 s.
            long totalEvents     = 0;
            long logsSegmentBytes = 0;
            for (int i = 0; i < segs.Count; i++)
            {
                var s = segs[i];
                totalEvents      += s.EventCount;
                logsSegmentBytes += s.CompressedBytes;
            }

            // ── Storage: on-disk size of the whole data directory, broken down by signal.
            // One cached walk (see DataDirectoryStatsCache); the segments directory is not
            // walked at all because CompressedBytes IS the .seg file length.
            var  dataRoot     = Path.GetFullPath(options.DataDirectory);
            var  dir          = DirCache.Get(dataRoot);
            // Quarantined segments are logs storage the catalog no longer lists; they stay on disk
            // until an operator removes them, so leaving them out would put the total under `du`.
            // So are the segments of an older format, until retention removes them.
            long logsBytes    = logsSegmentBytes + dir.LogBytesOutsideTheCatalog;
            long metricsBytes = dir.MetricsBytes;
            long tracesBytes  = dir.TracesBytes;
            long dbBytes      = dir.DatabaseBytes;
            long otherBytes   = dir.OtherBytes;
            long dataTotal    = logsBytes + metricsBytes + tracesBytes + dbBytes + otherBytes;

            // Memory attribution: split process RSS into its real consumers so
            // we can stop guessing what holds the working set.
            //   gcHeap      — live managed objects on the GC heap
            //   gcCommitted — address space the GC has committed (≥ heap; the
            //                 part Server GC notoriously keeps reserved)
            //   hotTier     — native (off-heap) NativeMemory chunks
            // Whatever remains of workingSet after these is runtime + mapped
            // code pages (R2R images, ICU, etc.).
            var gcInfo          = GC.GetGCMemoryInfo();
            long hotTierBytes   = storage.HotTierAllocatedBytes;
            var  migration      = storage.OldFormatMigration;

            return Results.Ok(new
            {
                // Disk
                diskFreeBytes,
                diskTotalBytes,

                // System RAM
                systemRamPercent  = RamPressureService.GetSystemRamPercent(),
                ramTargetPercent  = options.RamTargetPercent,
                // Ameto:Limits:MemoryMB as applied, which systemRamPercent is then a share of; null
                // without one. Its CPU twin is processorCount below.
                memoryLimitBytes  = ProcessLimits.MemoryBytes > 0 ? ProcessLimits.MemoryBytes : (long?)null,

                // Process. Deliberately not via a Process instance: on Windows each of those
                // reads snapshots EVERY process on the machine (NtQuerySystemInformation), and
                // proc.Threads.Count did so to build a ProcessThread object per thread — the
                // single largest allocation in this endpoint. processThreads now reports the
                // thread-pool thread count, which is the number that actually moves with
                // contention and slow I/O; dedicated threads (drainer, flushers, GC) are not
                // in it, so the figure is smaller than it used to be for the same load.
                processWorkingSetBytes = ProcessMemoryInfo.WorkingSetBytes,
                processPrivateBytes    = ProcessMemoryInfo.PrivateBytes,
                processThreads         = ThreadPool.ThreadCount,
                processStartedAt       = StartedAtIso,

                // CPU. The percentage is the last closed 30-second interval, sampled by
                // RamPressureService — this endpoint deliberately does not sample, because a
                // second reader would shorten that interval and make both figures jitter.
                // -1 means no interval has closed yet (first ~30 s after start).
                // processCpuSeconds is the monotonic total, for callers that would rather
                // difference it across their own polls.
                processCpuPercent      = cpu.LastPercent < 0 ? -1 : Math.Round(cpu.LastPercent, 1),
                processCpuSeconds      = Math.Round(ProcessCpuSampler.TotalProcessorTime.TotalSeconds, 1),
                processorCount         = cpu.Cores,

                // Memory breakdown
                gcMode                 = GCSettings.IsServerGC ? "Server" : "Workstation",
                gcLatencyMode          = GCSettings.LatencyMode.ToString(),
                gcHeapBytes            = gcInfo.HeapSizeBytes,
                gcCommittedBytes       = gcInfo.TotalCommittedBytes,
                gcFragmentedBytes      = gcInfo.FragmentedBytes,
                managedTotalAllocated  = GC.GetTotalAllocatedBytes(),
                gen0Collections        = GC.CollectionCount(0),
                gen1Collections        = GC.CollectionCount(1),
                gen2Collections        = GC.CollectionCount(2),
                // How long the GC has had every thread stopped since the process started, in ms —
                // what the collections counted above cost, which until #141's follow-up showed
                // nowhere but a GC trace. Cumulative: difference it across polls. The MEM line
                // RamPressureService writes every 30 s carries the same counter as gc_pause, in whole
                // milliseconds where this keeps a tenth (like processCpuSeconds).
                gcPauseTotalMs         = Math.Round(GC.GetTotalPauseDuration().TotalMilliseconds, 1),
                hotTierNativeBytes     = hotTierBytes,

                // Storage
                segmentCount         = segs.Count,
                totalEventCount      = totalEvents,
                totalCompressedBytes = logsSegmentBytes,

                // On-disk data directory (whole folder, per-signal breakdown)
                dataDirectory        = dataRoot,
                dataTotalBytes       = dataTotal,
                logsStorageBytes     = logsBytes,
                metricsStorageBytes  = metricsBytes,
                tracesStorageBytes   = tracesBytes,
                databaseStorageBytes = dbBytes,
                otherStorageBytes    = otherBytes,
                // Already inside logsStorageBytes; broken out because it is the one part of it
                // that retention will never free — an operator has to inspect or remove it.
                logsQuarantinedBytes = dir.QuarantinedSegmentBytes,
                // Inside logsStorageBytes too: logs written before an upgrade changed the segment
                // format, not served until they are written again in this build's format (below);
                // retention frees what is not, as each file's period passes.
                logsOldFormatBytes   = dir.OldFormatSegmentBytes,
                // And the copies kept of the old files that were written again, for a return to the
                // release that wrote them: gone after Ameto:LogMigration:KeepOldFilesDays.
                logsMigratedCopyBytes = dir.MigratedCopyBytes,

                // ── The older-format log files, written again in the background ──
                // "off" (Ameto:LogMigration:Enabled), "idle" (nothing waits), "waiting" — files wait
                // for what logsMigrationWaitsFor names — or "working". The counters are since the
                // process started; the files and bytes are what the last pass found.
                logsMigrationState         = migration.State,
                logsMigrationWaitsFor      = migration.WaitsFor,
                logsMigrationWaitingFiles  = migration.WaitingFiles,
                logsMigrationWaitingBytes  = migration.WaitingBytes,
                logsMigrationLeftFiles     = migration.LeftFiles,
                logsMigratedFiles          = migration.MigratedFiles,
                logsMigratedEvents         = migration.MigratedEvents,
                logsMigrationLeftOutEvents = migration.LeftOutEvents,

                // Segment counts per signal. Logs come from the engine rather than the
                // directory walk so this figure and the one on the Stats page cannot
                // disagree; metrics/traces are counted by extension in the same walk
                // that already measured their size.
                logsSegmentCount     = segs.Count,
                metricsSegmentCount  = dir.MetricsSegments,
                tracesSegmentCount   = dir.TracesSegments,

                // ── Stores: whether each one's reads are whole (#94) ───────────
                // "loading" in the first seconds after a start, "available" after it; "degraded"
                // when the startup scan left data on disk unread — the store answers from what it
                // has, and alert rules over it are not evaluated, until a restart; for traces until
                // the background retries have read or settled what the scan could not (#183), and for
                // logs until maintenance decides an interrupted merge's output — commits it whole, sets
                // it aside torn, or finds it gone — when that is all the store waits for; "closed" once it
                // has shut down. The HTTP APIs answer a degraded store normally (a part is not an
                // empty), so this is where the state shows. Null when the signal is disabled.
                logsAvailability     = AvailabilityName(storage.Availability),
                metricsAvailability  = metrics is null ? null : AvailabilityName(metrics.Availability),
                tracesAvailability   = traces  is null ? null : AvailabilityName(traces.Availability),

                // ── Ingest (logs) ──────────────────────────────────────────────
                // A request writes its events into the store itself and is answered once they are
                // in a WAL; there is no ring between them any more. What can still go wrong is
                // counted by cause, because each is a different problem: a payload over the
                // per-event limit is a misconfigured client; a batch that found no room within
                // Ingestion.BackPressureWait is a flush that is behind with nowhere left to spill;
                // a WAL append that failed is a volume refusing writes.
                ingestAcceptedTotal      = ingest.AcceptedTotal,
                ingestDroppedOversized   = ingest.DroppedOversized,
                // Events given up on for lack of room (or at shutdown, or after writes that kept
                // failing). A request that wrote none of its batch was answered 503 and its client
                // retries; one that wrote part of it reported the rest as dropped.
                ingestNotWritten         = storage.IngestNotWritten,
                // A client's events its request gave up on because the client went away (cancelled) mid-write.
                ingestNotWrittenCancelled = storage.IngestNotWrittenCancelled,
                // Writes that threw (out of memory in the tier) and wrote nothing: each was waited
                // out and tried again; the log says why.
                ingestWriteFaults        = storage.IngestWriteFaults,
                // Batches that had to wait for room at all — a full tier between swaps, or a spill
                // file rotating. Every swap makes the batches writing at that moment wait for it,
                // so this climbs with ordinary traffic; it says the flush is behind only when it
                // climbs together with logsSpilling or ingestNotWritten.
                ingestRoomWaits          = storage.IngestRoomWaits,
                ingestRefusedTooLarge    = storage.IngestRefusedTooLarge,
                // Events stored with a message template or an exception cut to its limit, a mark at
                // the end of the cut text (Ingestion.MaxEventMessageBytes, MaxEventExceptionBytes).
                ingestTruncated          = storage.IngestTruncated,
                ingestWalAppendFailures  = storage.IngestWalAppendFailures,
                // The spill (HotTier.SpillEnabled): events taken while every flush slot was busy,
                // into WAL files of their own, written into segments as slots come free. Pending
                // files are that backlog on disk — a block counts until it is in segments, the one
                // being despilled included, so 0 is what a rollback waits for; spilled events are
                // not searchable until then.
                logsSpilling             = storage.IsSpilling,
                logsSpillFilesPending    = storage.SpillFilesPending,
                logsSpillFilesOpened     = storage.SpillFilesOpened,
                logsSpilledEvents        = storage.SpilledEvents,
                logsDespilledEvents      = storage.DespilledEvents,
                // Request bodies parked between requests by IngestBufferPool: CLEF, OTLP/HTTP,
                // OTLP/gRPC and the gzip inflate target all read into it, so on a busy server
                // this is the largest managed thing the ingest path holds. Bounded by
                // MemoryBudgets.IngestBufferBytes and emptied by a pressure trim; until it was
                // reported here, no figure attributed those megabytes to anything.
                ingestBufferPooledBytes  = IngestBufferPool.PooledBytes,
                ingestBufferBudgetBytes  = IngestBufferPool.MaxPooledTotalBytes,

                // ── Index build ────────────────────────────────────────────────
                // Rows whose exception column is not a readable exception map, as the index
                // builders met them: written, but without their exception type and the text of
                // their message in the index, so @x.type filters and free-text search miss them.
                // has(@x) still finds the ones whose payload opens as a map or a non-empty
                // string; one cut off before that is no exception to a scan either. Non-zero
                // means a producer writes maps the index cannot read. Counted at a row's flush
                // and again at each merge that indexes its page anew, since the process started.
                indexMalformedExceptionPayloads = indexing.Counters.MalformedExceptionPayloads,
                // The two places an index is bounded and says less than it might: pages with
                // more entries than their filters are sized for (an event of megabytes, as a
                // rule), and groups whose rows bring more property names than a list holds.
                // Nothing is lost and nothing is logged; a search reads such pages and groups
                // more often than it need, and a count that grows says the events are coming.
                indexOverfullPages              = indexing.Counters.OverfullPages,
                indexGroupsWithCutLists         = indexing.Counters.GroupsWithCutLists,

                // ── Metrics: the EFFECTIVE budgets ─────────────────────────────
                // What the engine enforces after the explicit-value, floor and budget rules — the
                // figures config.yml tells an operator tuning HotTierBytes or ExemplarsPerMetric on
                // a small host to read here. Null when metrics are disabled.
                metricsHotTierBudgetBytes       = metrics?.HotTierBudgetBytes,
                metricsMinFlushBytes            = metrics?.MinFlushBytes,
                metricsWalInitialBytes          = metrics?.WalInitialBytes,
                metricsExemplarsPerMetric       = metrics?.ExemplarsPerMetric,
                metricsMaxExemplarMetrics       = metrics?.MaxExemplarMetrics,
                // What one chunk of a metric rewrite may hold (#125): a share of its own, held in
                // turn with the merge of trace files.
                metricsRewriteBudgetBytes       = metrics?.RewriteBudgetBytes,
                // Exemplars dropped because MaxExemplarMetrics names already own a ring. A hint,
                // never data — this counter is the only place the refusal shows.
                metricsExemplarMetricsRefused   = metrics?.ExemplarMetricsRefused,
                // The metric label intern pool (#88): its fill, its cap, how many of its epochs
                // filled up and how many times it was reset. A full pool drops nothing — each new
                // label then costs its own string until the next reset (at most one an hour) — so
                // resets climbing hour after hour say the LIVE label set outgrows the pool.
                metricsLabelPoolStrings         = metrics is null ? (int?)null : Ameto.Metrics.MetricLabelInterner.Shared.Strings.ClaimedCount,
                metricsLabelPoolMaxStrings      = metrics is null ? (int?)null : Ameto.Metrics.MetricLabelInterner.Shared.Strings.MaxPoolSize,
                metricsLabelPoolSaturations     = metrics is null ? (int?)null : Ameto.Metrics.MetricLabelInterner.Shared.Saturations,
                metricsLabelPoolResets          = metrics is null ? (int?)null : Ameto.Metrics.MetricLabelInterner.Shared.Resets,

                // ── Traces: the EFFECTIVE budgets, and the ring's back-pressure ─
                // Refusals by cause, because they are different problems: RefusedForBytes is a
                // burst heavier than RingMaxBytes, RefusedNoSlot a drainer that fell behind,
                // RefusedNoArena a payload mix the 64 KiB chunks pack badly (32–64 KB spans take a
                // chunk each), and RefusedHeldUp a store that cannot write. Null when tracing is disabled.
                tracesHotTierBudgetBytes        = traces?.HotTierBudgetBytes,
                tracesRingCapacity              = traces?.RingCapacity,
                tracesRingMaxBytes              = traces?.RingMaxBytes,
                tracesRingBytesInFlight         = traces?.RingBytesInFlight,
                tracesRingRefusedForBytes       = traces?.RingRefusedForBytes,
                tracesRingRefusedNoSlot         = traces?.RingRefusedNoSlot,
                tracesRingRefusedNoArena        = traces?.RingRefusedNoArena,
                tracesRingRefusedHeldUp         = traces?.RingRefusedHeldUp,
                // A full intern pool drops nothing — each span then keeps its own string — so
                // these are memory, not loss: a service.name per pod, or span names carrying ids.
                tracesUnpooledSpanNames         = traces?.UnpooledSpanNames,
                tracesUnpooledServiceNames      = traces?.UnpooledServiceNames,
                tracesInternPoolSaturations     = traces?.InternPoolSaturations,
            });
        }).RequireAuthorization(AuthServiceExtensions.PolicyManager);
    }

    /// <summary>A store's state as the API spells it — a constant per state, so a poll formats nothing.</summary>
    private static string AvailabilityName(QueryAvailability availability) => availability switch
    {
        QueryAvailability.Available => "available",
        QueryAvailability.Loading   => "loading",
        QueryAvailability.Degraded  => "degraded",
        QueryAvailability.Closed    => "closed",
        _                           => availability.ToString().ToLowerInvariant(),
    };
}
