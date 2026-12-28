using K4os.Compression.LZ4;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using MessagePack;
using Microsoft.Extensions.Logging;
using Ameto.Core;

namespace Ameto.Tracing.Storage;

/// <summary>
/// Coordinates hot-tier span storage and cold-tier flush.
///
/// Hot tier: an in-memory list of <see cref="SpanRecord"/> objects with a
/// <c>TraceId → List&lt;int&gt;</c> inverted index for fast trace assembly.
///
/// Cold tier: flushed as <c>.trc</c> files by <see cref="SpanWriter"/>
/// when the hot segment reaches its size/time threshold.
/// </summary>
public sealed partial class TraceStorageEngine : ITraceProvider, ITraceStatsProvider, IServiceGraphProvider, ITraceSummaryProvider, ITraceStoreStats, IRetentionTarget, IAsyncDisposable, IDisposable
{
    // ── Hot tier ─────────────────────────────────────────────────────────────
    // _hotSpans is SWAPPED at flush start (the snapshot goes to the writer, a fresh list
    // takes its place), so it is not readonly; _traceIdx is cleared and refilled in place.
    private          List<SpanRecord>                          _hotSpans  = new();
    private readonly Dictionary<TraceId, List<int>>            _traceIdx  = new();
    private readonly ReaderWriterLockSlim                      _lock      = new();
    // The start-time bounds of _hotSpans, block by block (#94) — replaced wherever _hotSpans is,
    // and travelling with it into _flushingStarts. See SpanStartIndex. Under _lock.
    private          SpanStartIndex                            _hotStarts;
    private          SpanStartIndex?                           _flushingStarts;

    // ── In-flight flush ──────────────────────────────────────────────────────
    // The segment build (sort + LZ4-HC + four indexes + three sidecars) used to run
    // UNDER the exclusive lock on the drainer's thread: ingest and every query stalled
    // for its full duration — at the stand's 100k spans/s the 65k ring gave <0.7s of
    // headroom, so each 50k-span flush overflowed it. Now the flush snapshots the tier
    // under the lock (fast), builds the segment off it, and re-acquires only to publish
    // and commit the WAL (see SpanWriteAheadLog.BeginFlush for the crash story).
    private bool _flushInProgress;                                      // under _lock(write)
    private Task? _flushTask;                                           // under _lock(write)
    // Readers' view of the snapshot while it is being written: without it the spans
    // would be invisible for the build's duration (they left _hotSpans, their segment
    // is not registered yet). GetTraceAsync/SearchSpansAsync scan it; their span-id
    // dedupe absorbs the publish overlap. The aggregate paths (stats/volume/list)
    // accept the window's skew, as they already do for WAL-replay duplicates.
    private volatile List<SpanRecord>? _flushingSpans;
    // Path of a segment that is on disk under its final name but not yet registered — the
    // cold scan must not adopt it while _flushingSpans still holds the same spans.
    private volatile string? _publishingSegmentPath;

    // ── Shutdown gate ────────────────────────────────────────────────────────
    //
    // Ported from Ameto.Storage.StorageEngine, which closed this exact shape first. Before it
    // there were three `_disposed` reads in three and a half thousand lines, and every one of the
    // following was true at once: the engine is registered under six singleton interfaces, so the
    // container disposes it six times and callers 2-6 returned on the exchange WHILE caller 1 was
    // still inside a multi-hundred-millisecond flush; compaction, retention, the index backfill
    // and the index merge checked nothing, so they could unlink .trc files and reopen index runs
    // after the teardown had freed the lock they take; and SpanWriteAheadLog.Append answered a
    // post-dispose append with `return;` while the very next line still put the span in the hot
    // tier — durable nowhere and queryable at once.

    /// <summary>
    /// 0 = live, 1 = disposed. The exchange that elects ONE teardown; the other five callers
    /// wait for it (<see cref="_teardown"/>) rather than returning into a half-torn engine.
    /// </summary>
    private int _disposed;

    /// <summary>
    /// The one teardown. Waited for by every later disposer — the container
    /// holds this instance under six interfaces and a hosted service disposes it as well.
    /// </summary>
    private readonly SharedTeardown _teardown = new();

    /// <summary>
    /// 1 once <see cref="DisposeCoreAsync"/> has shut the door: <see cref="WriteSpan"/> refuses,
    /// no NEW heavy phase starts, and no NEW reader enters. Set with a full fence, because the
    /// other half of every one of those handshakes is a lock-free read.
    ///
    /// <para>It gates reads as well as writes on purpose. Kestrel outlives the hosted services —
    /// the metrics engine learned this the same way — so a trace query really does arrive after
    /// the teardown, and the honest answer is an empty page, not an
    /// <see cref="ObjectDisposedException"/> out of the middle of a response.</para>
    /// </summary>
    private int _writesClosed;

    /// <summary>
    /// Phases that hold something the teardown frees: a flush publishing a segment, a compaction
    /// rewriting the catalog and unlinking its sources, a retention pass, the index backfill, an
    /// index merge, the cold scan. Raised only by a phase that passed the close check, so once
    /// <see cref="_writesClosed"/> is set it can only fall.
    /// </summary>
    private int _heavyPhases;

    /// <summary>Installed by the teardown; completed by the decrement that takes <see cref="_heavyPhases"/> to zero.</summary>
    private TaskCompletionSource? _heavyPhasesDrained;

    /// <summary>
    /// Callers inside the engine's lock-taking surface: the six read paths AND the write path.
    /// Writers count here too because <c>_lock.Dispose()</c> is what the count protects, and a
    /// span arriving one instruction before it is exactly as fatal as a query.
    /// </summary>
    private int _activeReaders;

    /// <summary>Installed by the teardown; completed by the release that takes <see cref="_activeReaders"/> to zero.</summary>
    private TaskCompletionSource? _readersDrained;

    /// <summary>
    /// Shared by both waits. Running out of it leaves the lock, the index and the log ALLOCATED,
    /// with an Error naming what is still running — freeing them under a wedged compaction is the
    /// use-after-free this gate exists to prevent, and a hung shutdown is not an improvement on it.
    /// </summary>
    internal TimeSpan _shutdownWaitBudget = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Test seam: when set, the shutdown budget is spent when THIS is cancelled rather than
    /// <see cref="_shutdownWaitBudget"/> after the teardown begins. The budget is one span of time
    /// the final flush and both waits share, so on a clock a slow final flush decides how much of it
    /// the heavy-phase wait gets — a test that means to judge the wait cannot let a disk's fsync
    /// latency decide that. Never set in production.
    /// </summary>
    internal CancellationTokenSource? _shutdownBudgetForTest;

    /// <summary>Test seam: the teardown is about to wait for running heavy phases. Only fires when there is one.</summary>
    internal Action? _onWaitingForHeavyPhases;

    /// <summary>Test seam: the teardown is about to wait for open readers. Only fires when there is one.</summary>
    internal Action? _onWaitingForReaders;

    /// <summary>
    /// Test seam: the teardown has just shut the door, so from here every read answers empty — the
    /// moment at which a consumer still running (the alert evaluator) would read "no spans".
    /// </summary>
    internal Action? _onWritesClosedForTest;

    /// <summary>
    /// Test seam: <see cref="GetTraceAsync"/> is about to try the door — the window between an
    /// endpoint's own availability check and the read, where a closing engine turns a trace into
    /// "not found". Null in production.
    /// </summary>
    internal Action? _beforeTraceReadForTest;

    /// <summary>Test hook: heavy phases in flight (see <see cref="_heavyPhases"/>).</summary>
    internal int HeavyPhasesInFlight => Volatile.Read(ref _heavyPhases);

    /// <summary>Test hook: callers inside the engine (see <see cref="_activeReaders"/>).</summary>
    internal int ActiveReadersForTest => Volatile.Read(ref _activeReaders);

    /// <summary>Test hook: true once the teardown has shut the write path.</summary>
    internal bool WritesClosedForTest => Volatile.Read(ref _writesClosed) != 0;

    /// <summary>
    /// Whether a read issued now gets a TRUE answer (#95) — the question every read path's
    /// <see cref="TryEnterEngine"/> already asks, put where a caller that ACTS on the answer can ask
    /// it too. A closed engine answers every read with an empty result, which is the right answer
    /// for a request arriving late and the wrong one for the alert evaluator, which reads it as 0.
    ///
    /// <para><see cref="QueryAvailability.Closed"/> from the instant the teardown shuts the door
    /// (<see cref="_writesClosed"/>) — the same instant from which <see cref="TryEnterEngine"/>
    /// refuses. Not earlier: the final flush runs BEFORE that, with every read still whole.</para>
    ///
    /// <para><see cref="QueryAvailability.Loading"/> until the background cold scan
    /// (<see cref="LoadColdSegments"/>) has published what it found — reads before that see the hot
    /// tier and nothing on disk. The answer is published before this flips, so a caller that saw
    /// Available and then reads cannot miss it. A scan that fails still ends the state: the
    /// segments it could not reach stay missing for the life of the process either way, and
    /// holding "loading" for ever would only stop every trace alert from ever being evaluated.</para>
    ///
    /// <para><see cref="QueryAvailability.Degraded"/> instead of Available while that scan's answer is
    /// short (#94; see <see cref="_coldScanShort"/>): for the rest of the process when it failed as a
    /// whole, and while a segment it could not open waits for the retry that reads it — or for the
    /// retries that settle it as something no retry reads.</para>
    ///
    /// <para>At most three volatile reads, no lock, no allocation — cheap enough to ask on every request.</para>
    /// </summary>
    public QueryAvailability Availability =>
        Volatile.Read(ref _writesClosed) != 0  ? QueryAvailability.Closed
      : !_coldLoaded.Task.IsCompleted          ? QueryAvailability.Loading
      : Volatile.Read(ref _coldScanShort) != 0 ? QueryAvailability.Degraded
      :                                          QueryAvailability.Available;

    /// <summary>
    /// 1 while the startup cold scan's answer is short of what is on disk (#94) — what
    /// <see cref="Availability"/> reads, so one volatile int. Republished under
    /// <see cref="_deferredGate"/> from its two reasons (<see cref="PublishColdScanShortLocked"/>):
    /// <list type="bullet">
    /// <item>the scan failed as a whole (<see cref="_coldScanFailed"/>) — until a restart: nothing
    /// rescans, and no retry of one file makes up for it;</item>
    /// <item>a segment it could not open for a reason that is not its bytes is waiting for a retry
    /// (<see cref="_deferredCold"/>) — until the retry that reads it has PUBLISHED it
    /// (<see cref="RetryDeferredColdSegments()"/>), so a caller that sees Available and then reads
    /// finds it; until a retry finds it in a newer format, or two retries at least ten seconds apart
    /// agree that it is damaged and unchanged, or gone (<see cref="MeetDeferredLook"/>) — one look
    /// settles neither; or until retention has passed the window it claims
    /// (<see cref="ExpireDeferredBelow"/>). A file held by an antivirus for twenty seconds used to keep
    /// every trace alert rule silent until a manual restart; the reads it made unreadable came back by
    /// themselves, the rules did not.</item>
    /// </list>
    /// Not raised by a segment of a NEWER format, or one damaged at startup, nor by a deferred segment
    /// settled as damaged or gone. Reads report each as unreadable all the same (<see cref="_unreadable"/>,
    /// <see cref="_coldTierIncomplete"/>, <see cref="_vanished"/>), but the load has reached what the disk
    /// holds: no restart of this build reads a newer segment; one damaged at startup is deleted or kept
    /// unread by every start; one gone is not there for a restart to find — save a link whose target is
    /// gone, which the next start finds and defers, and two looks settle again unless its target is back
    /// (#194 round 2). A damaged file a retry settled
    /// is the one a restart may yet read — if whatever was writing it went on after two looks agreed —
    /// and its window is reported unreadable until then by every read that has a word for it: the trace
    /// list, the span search, the window statistics, a trace read by its id whose time it reaches into —
    /// and so by the trace alert rules, which read the search and the statistics and read such a window in
    /// part. The volume and the aggregates (<see cref="GetTraceVolumeAsync"/>,
    /// <see cref="GetAggregateStatsAsync"/>) have none, and answer that window without the file. Held Degraded until a
    /// restart, a file moved aside — an antivirus's quarantine, or the operator's own cure for a file
    /// that will not read — silenced every trace alert rule for the life of the process over a window
    /// reported unreadable anyway, and outlived even that window: retention forgets its range, nothing
    /// forgot the flag (#183 review 2).
    /// </summary>
    private int _coldScanShort;

    /// <summary>The cold scan failed as a whole. Under <see cref="_deferredGate"/>; see <see cref="_coldScanShort"/>.</summary>
    private bool _coldScanFailed;

    /// <summary>Completed when the background cold scan has ended, however it ended. See <see cref="Availability"/>.</summary>
    private readonly TaskCompletionSource _coldLoaded = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// Completes once <see cref="LoadColdSegments"/> has ended: what the index worker waits for rather
    /// than sleeping through a scan that may yet defer a segment (<c>TraceIndexBackfillWorker</c>), and
    /// what a test awaits.
    /// </summary>
    internal Task ColdLoadCompleted => _coldLoaded.Task;

    /// <summary>
    /// Test hook: true once the teardown has actually freed the lock, the index and the log.
    /// FALSE is the interesting value — it is how a test sees "left frozen" rather than
    /// inferring it from a file handle the OS may or may not have released yet.
    /// </summary>
    internal bool ResourcesFreedForTest { get; private set; }

    /// <summary>Test hook: bytes the span WAL currently holds. A refused span must not move it.</summary>
    internal long WalWrittenBytesForTest => _wal.WrittenBytes;

    /// <summary>
    /// Test seam: called on the compaction thread with the heavy-phase slot ALREADY claimed and
    /// before any merging starts. Blocking in it is the wedged compaction the shutdown budget
    /// exists for — the one heavy phase this engine cannot reach through a flush seam, because
    /// nothing in the teardown joins it.
    /// </summary>
    internal Action? _inCompactionRunForTest;

    /// <summary>
    /// Test seam: called on the compaction thread just before a pass reads a segment in full. A throw
    /// from it is that read's failure — the way to give a pass a fault no file on disk can produce on
    /// demand (running out of memory).
    /// </summary>
    internal Action<SpanSegmentInfo>? _beforeCompactionReadForTest;

    /// <summary>
    /// Claims a heavy-phase slot, or refuses because the teardown has begun. The re-check after
    /// the increment is not belt-and-braces: the teardown samples the counter AFTER setting the
    /// flag, so a phase that incremented on the other side of that store would run unwatched.
    /// </summary>
    private bool TryBeginHeavyPhase()
    {
        if (Volatile.Read(ref _writesClosed) != 0) return false;
        Interlocked.Increment(ref _heavyPhases);
        if (Volatile.Read(ref _writesClosed) == 0) return true;
        EndHeavyPhase();
        return false;
    }

    /// <summary>Releases a heavy-phase slot and wakes the teardown if it was the last one.</summary>
    private void EndHeavyPhase()
    {
        if (Interlocked.Decrement(ref _heavyPhases) == 0)
            Volatile.Read(ref _heavyPhasesDrained)?.TrySetResult();
    }

    /// <summary>Enters the engine as a reader or a writer, or refuses because the teardown has begun.</summary>
    private bool TryEnterEngine()
    {
        if (Volatile.Read(ref _writesClosed) != 0) return false;
        Interlocked.Increment(ref _activeReaders);
        if (Volatile.Read(ref _writesClosed) == 0) return true;
        ExitEngine();
        return false;
    }

    /// <summary>Leaves the engine and wakes the teardown if it was the last caller inside.</summary>
    private void ExitEngine()
    {
        if (Interlocked.Decrement(ref _activeReaders) == 0)
            Volatile.Read(ref _readersDrained)?.TrySetResult();
    }

    // ── Cold tier ─────────────────────────────────────────────────────────────
    private readonly string                                    _dataDir;
    // Immutable snapshot, swapped under _lock's WRITE lock on every mutation
    // (flush/compaction/retention/self-heal). Readers grab the field once and
    // iterate without locks — a concurrent swap can never fault them, and a
    // deleted file surfaces as a per-segment skip, not a request failure.
    //
    // INVARIANT: sorted by MaxStartNano DESCENDING. Every writer goes through
    // SortedByMaxStartDesc (or preserves order, as a filter does); readers take the field as it
    // is. Two of them — the trace-list walk and the span search — need that order to name the
    // segment they stopped BEFORE, and both used to clone the whole array and re-sort it on
    // every call: O(n log n) over every segment on the box, per page, of every stream, where the
    // SSE loop now runs pages back to back. The field is only ever REPLACED, never mutated, so
    // sorting it once at the swap is the same work done once instead of once per reader.
    private volatile SpanSegmentInfo[]                         _coldSegments = [];

    // The time ranges of segments that vanished from disk behind the engine's back. Removing such
    // a segment from the snapshot is what makes the fault undiscoverable by every later request —
    // this is where the fault goes instead, so a window overlapping one is still told. Bounded in
    // size and pruned by retention; see VanishedRegionLog for both bounds and for the compaction
    // race it deliberately does NOT record.
    private readonly VanishedRegionLog                         _vanished = new();

    // The time ranges of segments that are ON disk and NOT in the snapshot because this process
    // cannot read them: a newer format, damage with no header left, a file held open when the cold
    // scan gave up on it. A window overlapping one is told; one clear of them all is whole. See
    // UnreadableRegionLog, and _coldTierIncomplete for the files with no range that nothing will
    // read (a held file with no range is here as every window, until a retry reads it).
    private readonly UnreadableRegionLog                       _unreadable = new();

    /// <summary>
    /// Segment identity, and the record of what a trace-id index may answer for. Loaded once in
    /// the constructor and never replaced; an unreadable or absent manifest loads as an empty
    /// catalog, which is why nothing below has to handle its failure — see
    /// <see cref="TraceManifest.Load"/>.
    /// </summary>
    private readonly TraceManifest                             _manifest;

    /// <summary>
    /// The open trace-id index runs. Answers "which segment holds this trace"; whether that answer
    /// may be believed as a NEGATIVE is decided in <see cref="GetTraceAsync"/>, against the
    /// manifest's coverage set — see the store's docstring for why the two are kept apart.
    /// </summary>
    private readonly TraceIndexStore                            _index;

    /// <summary>Test hook: how many segments the catalog names, and how many the index vouches for.</summary>
    internal (int Segments, int Covered) CatalogCountsForTest => (_manifest.Segments.Count, _manifest.CoveredCount);

    /// <summary>Test hook: open index runs and the memory they hold.</summary>
    internal (int Runs, long RetainedBytes) IndexStatsForTest => _index.Stats;

    /// <summary>
    /// Test seam: called with the path of an index run the instant after it is written and
    /// renamed, BEFORE anything tries to open it. That instant is the sharing violation an
    /// antivirus produces on Windows, and it is the only way to reach the failed-open branch
    /// without waiting for one.
    /// </summary>
    internal Action<string>? _afterIndexRunWrittenForTest;

    /// <summary>
    /// Test seam: runs between the coverage snapshot and the index lookup, which is the window a
    /// writer has to move through to make a stale snapshot dangerous. Null in production.
    /// </summary>
    internal Action? _betweenCoverageAndLookupForTest;

    /// <summary>Test seam: publish the next segment(s) with no index run, so a test can build the
    /// mixed covered/uncovered state a still-migrating install is in.</summary>
    internal bool SuppressIndexRunsForTest;

    /// <summary>
    /// Test seam: called inside <c>CompleteFlush</c> at the instant the catalog knows a segment and
    /// <c>_coldSegments</c> does not. Index compaction takes no engine lock, so it really can run
    /// there; reaching that window any other way is a matter of luck.
    /// </summary>
    internal Action? _inCatalogNotYetInSnapshotForTest;

    /// <summary>
    /// Test seam: called inside <c>CompleteFlush</c> just before the segment is registered in the
    /// catalog, in a compaction pass just before the merged segment is, and wherever the cold load or a
    /// retry of a deferred segment adopts files the catalog has not named. Throwing from it is the
    /// manifest write that fails there (a File.Move over the live manifest meeting an antivirus's
    /// sharing violation, on Windows): the segment is published with id 0 and queued for adoption —
    /// the one way a segment reaches <see cref="AdoptUnnamedSegments"/> without a restart, and on
    /// every OS.
    /// </summary>
    internal Action? _beforeCatalogRegistrationForTest;

    /// <summary>
    /// Test seam: called inside <c>CompleteFlush</c> after the catalog step and before the segment is
    /// published to <c>_coldSegments</c> — where the index worker's adoption can land while a segment
    /// whose registration failed is on disk and not yet in the snapshot. Null in production.
    /// </summary>
    internal Action? _beforeFlushPublishForTest;

    /// <summary>Test hook: every segment the manifest currently vouches for.</summary>
    internal IReadOnlyCollection<ulong> CoveredSegmentIdsForTest =>
        _manifest.Segments.Keys.Where(_manifest.IsCovered).ToList();

    /// <summary>Test hook: every segment named by SOME open run — coverage's counterpart.</summary>
    internal IReadOnlyCollection<ulong> IndexRunCoverageForTest =>
        _manifest.Runs.SelectMany(r => r.CoveredSegments).Distinct().ToList();

    /// <summary>Test hook: entries across every run — what a merge drops is only visible here.</summary>
    internal int IndexEntryCountForTest
    {
        get { int n = 0; foreach (var r in _manifest.Runs) n += r.EntryCount; return n; }
    }

    /// <summary>
    /// The rollback, exercised: withdraw every claim of coverage and close every run. Costs speed
    /// and nothing else — no span is rewritten, no <c>.trc</c> is opened, and the next lookup is
    /// the scan this engine did before the index existed.
    /// </summary>
    internal void DisableTraceIndexForTest() => DisableTraceIndex();

    /// <summary>
    /// The rollback, reachable by an operator: <c>Ameto:Traces:IndexEnabled=false</c> and a
    /// restart. Withdraws every claim of coverage and closes every run, in one generation.
    ///
    /// <para>The <c>.tix</c> files stay on disk. They name nothing while the switch is off, and the
    /// startup sweep leaves the per-segment ones alone because a segment could adopt them again —
    /// so turning the switch back on costs a re-backfill and no data.</para>
    /// </summary>
    private void DisableTraceIndex()
    {
        // THE READERS FIRST, AND THE MANIFEST WRITE MUST NOT BE ABLE TO STOP THE SERVER.
        //
        // This is called from the constructor, and TraceStorageEngine is resolved by three hosted
        // services — so a throw here does not fail one request, it fails the HOST. ClearCoverage
        // ends in a File.Move over the live traces.manifest, which is exactly where an antivirus
        // or backup agent on Windows gives a sharing violation; every OTHER manifest mutation in
        // this engine is wrapped for that reason and this one was not. An operator reaching for
        // the emergency switch because trace lookups look short would have gone from a degraded
        // server to one that will not boot.
        //
        // Closing the runs first is what makes the failure harmless rather than merely survivable:
        // the read path is gated on _index.HasRuns, so with nothing open the index takes no part
        // in any decision even if the coverage set stays on disk. The claim is then withdrawn
        // again at the next start, and the next one, until the write lands.
        var paths = _manifest.Runs.Select(r => r.FilePath).ToList();
        _index.Remove(paths);
        try
        {
            _manifest.ClearCoverage();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex,
                "The trace-id index is off and its runs are closed, but the coverage claim could "
              + "not be cleared from the catalog. Nothing uses it — the index takes no part in a "
              + "lookup with no runs open — and the next start will try again");
        }
    }

    /// <summary>
    /// Counts what the last trace lookup actually did, so a test can prove the index SAVED the
    /// work rather than merely returned the right answer. A correct-but-still-scanning index is
    /// the failure this whole branch exists to avoid, and it is invisible from the result.
    /// </summary>
    internal int SegmentsOpenedByLastTraceLookup;
    internal int SegmentsSkippedByLastTraceLookup;

    /// <summary>Test hook: cold segments currently registered.</summary>
    internal int ColdSegmentCountForTest => _coldSegments.Length;

    /// <summary>
    /// Part of the cold tier is missing and THERE IS NO WINDOW TO NARROW IT TO, so every read has to
    /// say so. Raised by a cold scan that failed as a whole (the files it did not reach are unknown),
    /// and by a segment this build will never read — a newer format, damage — whose window nothing
    /// can name: neither its file name nor a header this build can read says what it holds
    /// (<see cref="UnreadableRegionLog.TryClaimedRange"/>). A file that DOES name its window — every
    /// file this engine writes — goes to <see cref="_unreadable"/> instead, and only a window
    /// overlapping it is told; so does a file held at startup that names none, as every window, by
    /// its path, for the retry that reads it to take back. One that no retry reads stays there: settled
    /// as gone, or as damaged with no header to read either, it is every window until a restart — the
    /// flag's answer, by its path, without the flag.
    ///
    /// <para>The alternative was measured and is the failure this endpoint exists to prevent: a
    /// .trc held open by an antivirus or a backup agent during load left segments=0, rows=0 and
    /// Unreadable=FALSE — a positive claim that the window was read out, for the life of the
    /// process, over a file sitting on the disk. The same lock met on a REQUEST reports Capped, so
    /// one fault was loud at one door and silent at the other.</para>
    ///
    /// <para>WHICH READS SAY SO, precisely: the trace LIST, the span SEARCH and the window
    /// STATISTICS (<c>GetWindowStatsAsync</c>), which are the three that have somewhere to put it.
    /// A trace read by id says it too (<see cref="TraceReadReport"/>, Д5). <c>GetTraceVolumeAsync</c> and
    /// <c>GetAggregateStatsAsync</c> return plain data with no channel for a fault — the same gap those
    /// two have for a vanished region, and not one this flag introduced. Naming it here because an
    /// earlier version of this comment claimed every read reports it, which was not true.</para>
    ///
    /// <para>Process-wide and never cleared: a failed scan is not repeated, and no retry of this
    /// build reads a newer format or a damaged file. A restart — on a build that reads the format,
    /// or after the file is moved aside — is the recovery, and that is what the log lines say.</para>
    /// </summary>
    private volatile bool _coldTierIncomplete;

    internal bool ColdTierIncompleteForTest => _coldTierIncomplete;

    /// <summary>Test hook: what a read over <c>[fromNano, toNano]</c> is told by <see cref="_unreadable"/>.</summary>
    internal bool ColdRangeUnreadableForTest(long fromNano, long toNano) => _unreadable.Overlaps(fromNano, toNano);

    /// <summary>Test hook: how many files the engine holds an unreadable range for.</summary>
    internal int UnreadableFileCountForTest => _unreadable.Count;

    /// <summary>Test hook: how many times <see cref="_unreadable"/> has rebuilt the ranges reads see.</summary>
    internal int UnreadablePublishesForTest => _unreadable.PublishesForTest;

    /// <summary>Test hook: how many vanished-segment ranges the engine currently remembers.</summary>
    internal int VanishedRegionCountForTest => _vanished.CountForTest;

    /// <summary>Retention's own call, reachable from a test: the wall clock cannot be moved, so
    /// proving a record is forgettable means handing Forget a cutoff past it.</summary>
    internal int ForgetVanishedForTest(long cutoffNano) => _vanished.Forget(cutoffNano);

    /// <summary>
    /// The record <c>RemoveColdSegment</c> makes AFTER it has published the snapshot without the
    /// segment, reachable from a test on its own: what a read over that snapshot meets when it runs
    /// between the two.
    /// </summary>
    internal void RecordVanishedForTest(long minNano, long maxNano) => _vanished.Record(minNano, maxNano);

    /// <summary>
    /// Test hook: does what a reader does when it opens a segment its own snapshot names and finds
    /// no file there. Compaction and retention both publish their snapshot change BEFORE unlinking
    /// anything, so a reader holding a slightly older snapshot meets missing files as a matter of
    /// routine — and a test that waits for that race to happen by luck is a test that usually does
    /// not run. This reproduces it exactly, from the reader's side.
    /// </summary>
    /// <returns>True when the engine judged it a genuine loss rather than a handover.</returns>
    internal bool MeetMissingSegmentFileForTest(SpanSegmentInfo seg) => RemoveColdSegment(seg);

    /// <summary>The classifier's own verdict — a test needs the three-way answer, not the removal.</summary>
    internal ColdReadFault MeetMissingSegmentFileVerdictForTest(SpanSegmentInfo seg) => MeetMissingSegmentFile(seg);

    /// <summary>
    /// Test hook: called by both cold walks once per segment, IMMEDIATELY BEFORE that segment is
    /// opened and while the walk is already committed to its own snapshot.
    ///
    /// <para>That instant is the compaction handover race, and it is the only place a test can
    /// stand in it. Both walks snapshot <c>_coldSegments</c> once and then iterate, so a segment
    /// retired and unlinked between the snapshot and the open is met by a reader holding a list
    /// nobody maintains any more — routine on any install that compacts, and the shape that had
    /// 1 in 60 racing requests reporting a data loss on a healthy server. Waiting for it to happen
    /// by luck is a test that usually does not run.</para>
    /// </summary>
    internal Action<SpanSegmentInfo>? _beforeColdSegmentRead;

    /// <summary>
    /// Test hook: the registered cold segments, IN SNAPSHOT ORDER — which is the invariant two
    /// read paths depend on and neither re-establishes, so a test has to be able to see it. Also
    /// how a test reaches a segment's file, to delete or corrupt it behind the engine's back:
    /// not an exotic fault but the ordinary shape of compaction, whose sources are unlinked while
    /// older snapshots still name them.
    /// </summary>
    internal SpanSegmentInfo[] ColdSegmentsForTest => _coldSegments;

    /// <summary>
    /// Test hook: called on the flush thread with the tier already detached, just before the
    /// segment build. Blocking in it holds the engine in the exact window the off-lock flush
    /// opened — spans in neither tier — which is the only way to assert that readers still
    /// see them.
    /// </summary>
    internal Action? _beforeSegmentWrite;

    /// <summary>
    /// Test hook: called at the top of <see cref="GetTraceListAsync"/>, BLOCKING, with the
    /// caller's cancellation token — before any await, so it runs synchronously on whatever
    /// thread invoked the fetch.
    ///
    /// <para>That is deliberately the real shape of this path: <c>SpanReader</c> contains no
    /// await tokens at all, the <c>.tracesum</c> sidecar read is a blocking FileStream plus LZ4
    /// plus parse, and the async iterators hand back synchronously-completed ValueTasks. A slow
    /// page fetch therefore does not YIELD, it OCCUPIES — which is exactly what made the SSE
    /// keepalive inert, and what a test cannot reproduce with <c>Task.Delay</c>.</para>
    /// </summary>
    internal Action<CancellationToken>? _beforeTraceListScan;

    /// <summary>Test hook: joins the in-flight background flush, if any.</summary>
    internal void WaitForFlushForTest()
    {
        Task? t;
        _lock.EnterReadLock();
        try { t = _flushTask; }
        finally { _lock.ExitReadLock(); }
        try { t?.Wait(); } catch { /* CompleteFlush logged it */ }
    }
    private readonly ILogger<TraceStorageEngine>               _logger;

    /// <summary>The .trc format this engine writes — see the constructor parameter.</summary>
    private readonly ushort                                    _segmentVersion;
    private readonly bool                                      _indexEnabled;

    /// <summary>
    /// Spans before a flush is forced, WHATEVER THEY WEIGH — the count half of
    /// <c>max(spanCount ≥ this, hotBytes ≥ budget)</c>. The byte half is
    /// <see cref="_hotTierBudgetBytes"/>, and on a host with room for its cap the two meet at the
    /// ordinary eight-attribute span: 27 MB is 50 000 of them (see
    /// <see cref="MemoryBudgets.TraceHotTierCapBytes"/>). The count stays as a ceiling of its own
    /// because some of what a span costs is not in its bytes — a trace-index entry, a list slot —
    /// and a flood of attribute-less spans must not buy a tier of millions of them.
    /// </summary>
    private const int HotFlushThreshold    = 50_000;

    // ── Memory budgets (TS#3) ────────────────────────────────────────────────
    //
    // A SPAN COUNT IS THE WRONG UNIT, and the comments below this block said so for most of the
    // engine's life: the same 50 000-span tier was 27 MB of ordinary spans and 250-500 MB of
    // spans carrying a SQL statement or a stack, and a 512 MB stand got exactly the caps a 64 GB
    // box got. The tier now flushes on bytes as well as on a count, and compaction plans and
    // loads against bytes; the budgets come from TracesOptions, which defaults them to
    // MemoryBudgets' trace shares — min(the old constant, a share of the managed-heap limit).

    /// <summary>
    /// What one span costs the hot tier beyond its attribute blob: the <see cref="SpanRecord"/>,
    /// its slot in <c>_hotSpans</c>, its share of <c>_traceIdx</c>, and the blob array's own
    /// header. <c>TraceHotTierProbe</c> measures an attribute-less span at 140 B retained and an
    /// eight-attribute one (375-byte blob) at 532 B, so 160 + the blob length prices the ordinary
    /// span at 535 B — within 1 % of what it weighs — and 27 MB at 50 467 of them, just past the
    /// count cap, so a large host still flushes on the count.
    ///
    /// <para>THE NAME AND THE SERVICE ARE NOT CHARGED, deliberately, although the plan sketched
    /// <c>nameLen + serviceLen + attrLen</c>. Both are shared strings in the tier — the service
    /// by construction, one per resource block, and both through the intern pools — so charging
    /// them per span would count one string fifty thousand times; and a length-only sum would
    /// have missed the ~140 B a span costs with no bytes at all, which is a quarter of the
    /// ordinary span. A name or service the pool could NOT share — a full pool keeps the span's own
    /// string — is charged at its object size (<see cref="SpanStringPools.UnpooledStringBytes"/>),
    /// because then it really is one string per span.</para>
    /// </summary>
    internal const int HotSpanOverheadBytes = 160;

    /// <summary>A span's weight in the hot tier's byte budget. See <see cref="HotSpanOverheadBytes"/>.</summary>
    internal static long HotSpanBytes(int attributeBytes) => HotSpanOverheadBytes + (long)attributeBytes;

    /// <summary>
    /// What a span weighs once a compaction pass has read it back out of a segment, beyond its
    /// blob — calibrated so the ordinary span (375-byte blob) is 608 B, which is what
    /// <see cref="MemoryBudgets.TraceMergeCapBytes"/> was: 73 MB over the 120 000 spans a pass
    /// always held, and what <c>TraceCompactionMemoryProbe</c> still measures (607 B/span retained,
    /// Release, at this commit; one cold run of it read 661). Keeping the cap's own calibration is
    /// also what makes a host with room for the cap plan EXACTLY the pairs it planned in spans —
    /// see <see cref="EstimatedSegmentBytes"/>.
    /// </summary>
    internal const int ReadBackSpanOverheadBytes = 233;

    /// <summary>A span's weight in a compaction pass. See <see cref="ReadBackSpanOverheadBytes"/>.</summary>
    internal static long ReadBackSpanBytes(int attributeBytes) => ReadBackSpanOverheadBytes + (long)attributeBytes;

    /// <summary>The read-back weight of a run of spans — what a segment of exactly these would cost a pass.</summary>
    internal static long ReadBackBytesOf(ReadOnlySpan<SpanRecord> spans)
    {
        long bytes = (long)spans.Length * ReadBackSpanOverheadBytes;
        foreach (var s in spans) bytes += s.AttributesBytes.Length;
        return bytes;
    }

    /// <summary>
    /// The spans a pass held when it was capped in spans, and the figure the merge cap is 73 MB
    /// of. A segment of unknown weight is priced at <c>cap / this</c> per span.
    /// </summary>
    private const int SpansPerPassAtCap = 120_000;

    /// <summary>
    /// A segment's read-back weight: MEASURED when this process wrote it or a pass has read it,
    /// else the larger of two floors — its span count priced at the merge cap's own per-span
    /// figure (<c>SpanCount × 73 MB / 120 000</c>, which makes the byte planner, on a host whose
    /// budget is the cap, admit and pair EXACTLY the segments the 60 000 / 120 000-span planner
    /// did — <c>CompactionThresholdTests</c>), and its file's length on disk, which no read-back
    /// can be lighter than. The file floor catches heavy spans that compress poorly; heavy spans
    /// that compress WELL still slip under both, and the loader weighs them (see
    /// <c>CompactOnePass</c>) — once.
    /// </summary>
    internal static long EstimatedSegmentBytes(SpanSegmentInfo s) =>
        s.WeightBytes > 0
            ? s.WeightBytes
            : Math.Max((long)s.SpanCount * MemoryBudgets.TraceMergeCapBytes / SpansPerPassAtCap, s.FileBytes);

    /// <summary>
    /// The byte half of the flush trigger — <see cref="TracesOptions.HotTierMaxBytes"/>, by default
    /// <see cref="MemoryBudgets.TraceHotTierBytes"/>: 27 MB on a large host, ~20 MB on the 512 MB
    /// stand (5 % of its 384 MB heap limit).
    /// </summary>
    private readonly long _hotTierBudgetBytes;

    /// <summary>
    /// One compaction pass's working set — <see cref="TracesOptions.MergeBudgetBytes"/>, by default
    /// <see cref="MemoryBudgets.TraceMergeBytes"/>: 73 MB on a large host, ~24 MB on the stand.
    /// The candidate threshold is half of it (<see cref="CompactionThresholdBytesFor"/>).
    /// </summary>
    private readonly long _mergeBudgetBytes;

    /// <summary>
    /// The span-name and service intern pools (TI#5): the tier keeps one shared string per distinct
    /// name and service instead of one per span. See <see cref="SpanStringPools"/>.
    /// </summary>
    private readonly SpanStringPools _pools;

    /// <summary>
    /// The segment writer's largest scratch arrays, kept here between flushes rather than in the
    /// slot of whichever thread-pool thread returned them last (#90) — see <see cref="SpanWriteScratch"/>.
    /// </summary>
    private readonly SpanWriteScratch _writeScratch = new();

    /// <summary>Test hook: the writer scratch this engine's flushes and merges rent from.</summary>
    internal SpanWriteScratch WriteScratchForTest => _writeScratch;

    /// <summary>Test hook: the intern pools this engine resolves names and services through.</summary>
    internal SpanStringPools PoolsForTest => _pools;

    /// <summary>Test hook: the live tier's records, copied under the read lock.</summary>
    internal List<SpanRecord> HotSpansForTest
    {
        get { _lock.EnterReadLock(); try { return [.. _hotSpans]; } finally { _lock.ExitReadLock(); } }
    }

    /// <summary>Bytes the live tier holds, by <see cref="HotSpanBytes"/>. Under the write lock.</summary>
    private long _hotBytes;

    /// <summary>
    /// What the detached snapshot held when it left the tier, so a failed flush that puts the
    /// snapshot back puts its bytes back with it. Under the write lock.
    /// </summary>
    private long _flushingBytes;

    /// <summary>Test hook: the live tier's bytes by <see cref="HotSpanBytes"/>.</summary>
    internal long HotBytesForTest { get { _lock.EnterReadLock(); try { return _hotBytes; } finally { _lock.ExitReadLock(); } } }

    /// <summary>The byte half of the flush trigger this engine was built with — see <see cref="TraceDiagnostics"/>.</summary>
    internal long HotTierBudgetBytes => _hotTierBudgetBytes;

    /// <summary>One compaction pass's byte budget this engine was built with — see <see cref="TraceDiagnostics"/>.</summary>
    internal long MergeBudgetBytes => _mergeBudgetBytes;

    /// <summary>
    /// The entry cap of one trace-index merge, from the same budget as a compaction pass: the two
    /// are background chores on one heap. 2 000 000 at the cap; see <see cref="TraceIndexCompactor.MaxEntriesPerMergeFor"/>.
    /// </summary>
    internal int IndexMergeMaxEntries =>
        _indexMergeMaxEntriesForTest ?? TraceIndexCompactor.MaxEntriesPerMergeFor(_mergeBudgetBytes);

    /// <summary>
    /// Test seam: an index-merge entry cap in place of the budget's. A cap a unit test can reach
    /// with real runs — the smallest budget's is 459 649 entries — so a test can see the merge
    /// plan by THIS figure rather than the constant (review F2).
    /// </summary>
    internal int? _indexMergeMaxEntriesForTest;

    /// <summary>Test hook: the byte half of the flush trigger this engine was built with.</summary>
    internal long HotTierBudgetBytesForTest => _hotTierBudgetBytes;

    /// <summary>Test hook: one compaction pass's byte budget this engine was built with.</summary>
    internal long MergeBudgetBytesForTest => _mergeBudgetBytes;

    /// <summary>
    /// A cold segment weighing less than this is a compaction candidate: HALF the pass budget, so
    /// the two largest candidates always fit one pass together — see the history below, told in
    /// the spans it was once written in. On a host with room for the cap that is 36.5 MB =
    /// 60 000 ordinary spans, the old threshold exactly.
    ///
    /// <para><b>ON A HOST WHOSE PASS BUDGET IS SMALL, A FULL FLUSH IS NOT A CANDIDATE, AND THAT IS
    /// THE BUDGET SPEAKING.</b> The 512 MB stand's pass budget is 6 % of a 384 MB heap limit,
    /// 24 MB, and its tier budget 5 %, 20 MB — a pass there can afford 1.2 tiers read back, not
    /// the two a pair of full flushes needs. So the stand merges its small segments (the timed
    /// flushes of a quiet hour) and leaves full ones as they are: one ~20 MB segment per tier,
    /// which is one pass's worth either way. Shrinking the tier to half a pass would let full
    /// flushes pair up, produce the same number of segments at rest, and pay a second rewrite of
    /// every span to get there.</para>
    /// </summary>
    internal static long CompactionThresholdBytesFor(long mergeBudgetBytes) => mergeBudgetBytes / 2;

    /// <summary>
    /// Whether a materialising pass (<see cref="SelectCompactionBatch"/>) will never take
    /// <paramref name="s"/> on its weight: at or past <paramref name="thresholdBytes"/>
    /// (<see cref="CompactionThresholdBytesFor"/>). One rule, asked by the planner for every segment
    /// and by <see cref="FlushLevelFor"/> for a flush about to be written, so the two cannot drift apart.
    /// </summary>
    internal static bool SettledForMaterialising(SpanSegmentInfo s, long thresholdBytes) =>
        EstimatedSegmentBytes(s) >= thresholdBytes;

    /// <summary>
    /// The LZ4 level a flush of <paramref name="spanCount"/> spans in <paramref name="traceCount"/>
    /// traces, weighing <paramref name="weightBytes"/> read back (<see cref="ReadBackBytesOf"/>), is
    /// written at. <see cref="SpanWriter.FlushLevel"/> when the compaction planner will take the
    /// segment: its cheaper compression is paid only until the merge rewrites the file at
    /// <see cref="SpanWriter.MergeLevel"/>. <see cref="SpanWriter.MergeLevel"/> when it will not,
    /// because then the flush's file IS the final file and would keep the cheaper level until
    /// retention. "Will not" is the planner's own candidate test, asked here with the weight the
    /// flush is about to publish: a streaming pass (<see cref="SelectStreamingBatch"/>) refuses a
    /// segment whose block and output-side state reach half of what a pass may spend on them, a
    /// materialising pass (<see cref="SelectCompactionBatch"/>) one at or past
    /// <see cref="CompactionThresholdBytesFor"/>. Rows are priced as the traces, which is what the
    /// <c>.tracesum</c> the flush writes will hold (a long trace takes two) and what the planner reads
    /// off that sidecar later. On the 512 MB stand (24 MB pass budget) this is what tells a full flush
    /// of short traces, which settles on its own, from one the hourly merge will fold. The rules are
    /// the planner's own functions (<see cref="SettledForStreaming"/>, <see cref="SettledForMaterialising"/>),
    /// not a copy of them.
    ///
    /// <para>ONE CASE IT CANNOT SEE: a restart before the merge. The weight is not persisted, so after a
    /// restart the planner prices this segment by its span count and its file
    /// (<see cref="EstimatedSegmentBytes"/>) rather than by what it weighed — and for spans lighter
    /// than the ordinary one that price is the heavier. On the stand a full flush of 100-byte-attribute
    /// spans settles at up to ~5.6 spans a trace by its weight but at up to ~9.5 by its count, so a flush in
    /// between, written here at the flush level, settles if the process restarts within the hour or
    /// two before its first merge, and keeps the flush level until retention. Accepted: a restart
    /// inside that window, on a flush in that band, against paying the merge level on every one.</para>
    /// </summary>
    internal static LZ4Level FlushLevelFor(int spanCount, int traceCount, long weightBytes, long mergeBudgetBytes, bool streaming)
    {
        var asSegment = new SpanSegmentInfo { SpanCount = spanCount, FormatVersion = SpanWriter.DefaultVersion }
            .WithWeight(weightBytes);
        bool settles = streaming
            ? SettledForStreaming(StreamedBlockBytes(asSegment), StreamedStateBytes(asSegment, traceCount),
                                  StreamedAvailableBytes(mergeBudgetBytes))
            : SettledForMaterialising(asSegment, CompactionThresholdBytesFor(mergeBudgetBytes));
        return settles ? SpanWriter.MergeLevel : SpanWriter.FlushLevel;
    }

    // ── THE THRESHOLD AND THE PASS CAP, AS THEY WERE WRITTEN — in spans. Kept because the byte budgets above
    // inherit every constraint these taught, and CompactionThresholdTests still speaks in them: on a host whose
    // pass budget is the cap, 36.5 MB and 73 MB ARE 60 000 and 120 000 ordinary spans (EstimatedSegmentBytes). ──
    // THE HISTORY OF THE THRESHOLD, in the unit it was written in. A cold segment smaller than
    // 60 000 spans was a compaction candidate.
    //
    // <para>IT HAS TO BE ABOVE <see cref="HotFlushThreshold"/>, AND FOR MOST OF THIS ENGINE'S LIFE
    // IT WAS BELOW IT. At 10 000 against a flush that writes 50 000, the segment an ordinary flush
    // produces was never a candidate: never a seed, never in a batch, never merged with anything
    // until retention deleted it. Segment count therefore grew with ingest and never fell, and
    // since a trace lookup consults every cold segment, that count is the multiplier on the cost
    // of opening any trace. On a quiet install <see cref="MaxHotAge"/> alone put a floor of
    // twenty-four new segments a day under it.</para>
    //
    // <para>PEAK MEMORY DOES NOT MOVE WITH THIS NUMBER — but only because raising it exposed that
    // the cap was in the wrong place, and the cap was moved. <see cref="MaxSpansPerPass"/> was
    // enforced by the LOADER, which stopped once it had ALREADY read that many spans and so
    // overshot by whatever the last segment held: at most 10 000 before, at most 50 000 after.
    // <see cref="SelectCompactionBatch"/> now applies it while it plans, so a batch of four
    // fifty-thousand-span segments holds exactly the two hundred thousand a batch of twenty
    // ten-thousand-span ones did.</para>
    //
    // <para>That cap is also the real ceiling on how much this buys: four ordinary segments become
    // one, and the result — a hundred and fifty to two hundred thousand spans — is above this
    // threshold and stops merging. So it is roughly a fourfold cut in segment count, not more.
    // Going further means a merge that streams instead of materialising every span, which is a
    // change to a crash-safety-critical path and belongs in its own piece of work.</para>
    //   [CompactionThreshold was 60 000 spans.]

    private const int MaxSegmentsPerPass   = 20;       // merge at most N oldest small segments per run

    // Hard cap on spans loaded into memory per merge pass — the whole memory story of compaction,
    // since <c>CompactOnePass</c> materialises every span it merges.
    //
    // <para>EXACTLY TWO FULL-SIZE CANDIDATES, and the equality is the point rather than a round
    // number. Below it the largest tier cannot merge at all — two 59 999-span segments would not
    // fit and would sit there forever — and above it the pass just costs more for no extra
    // progress, because a third candidate of that size cannot be admitted either way. So the cap
    // is DERIVED from <see cref="CompactionThreshold"/> and moves with it.</para>
    //
    // <para>LOWERED FROM 200 000, because raising the threshold changed how often this is reached
    // even though it did not change the number. <c>SpanSearchBoundTests</c> measures an ordinary
    // eight-attribute OTel span at about 1 749 bytes live: 200 000 is roughly 350 MB, and on the
    // 512 MB deployment this branch exists to keep alive that is most of the process. It used to
    // be unreachable in practice for the worst possible reason — a 50 000-span flush was not a
    // candidate, so nothing an install produced at volume ever merged. Fixing that made the peak
    // routine. 120 000 is about 210 MB, and the price is that ordinary segments merge two at a
    // time instead of four: a twofold cut in segment count per pass instead of fourfold, which is
    // a cost the trace-id index has largely stopped charging for.</para>
    //
    // <para>A SPAN COUNT IS THE WRONG UNIT and this only makes it a smaller wrong unit — the same
    // 120 000 is 24 MB of bare spans or 210 MB of attribute-heavy ones. The real fix is a byte
    // budget, or a merge that streams instead of materialising, and both are changes to a
    // crash-safety-critical path that belong in their own piece of work.</para> [The byte
    // budget is the budgets block above (TS#3); the streaming merge is still its own work.]
    //   [MaxSpansPerPass was 2 x CompactionThreshold = 120 000 spans.]

    // ── Flush policy ──────────────────────────────────────────────────────────
    // Durability belongs to the WAL, not to the segment writer, so a timed flush no
    // longer has to run just to avoid losing spans. A .trc costs a sort, LZ4-HC over the
    // blocks and the trace index, four index structures and a .stats sidecar — that is a
    // price worth paying for a real batch and pure waste for five spans. Below the
    // minimum the hot tier simply keeps accumulating; the hard age bound still lands a
    // trickle on disk so it becomes eligible for compaction and retention. A minimum in
    // spans alone was not enough: 500 spans is five seconds of a modest install, so the
    // periodic check also waits for the tier to be _hotFlushAge old — see FlushIfDue.
    private const int MinSegmentSpans = 500;
    private static readonly TimeSpan MaxHotAge = TimeSpan.FromHours(1);

    /// <summary>When the oldest span currently in the hot tier arrived. Null = tier empty.</summary>
    private DateTime? _hotSince;

    /// <summary>
    /// Write-ahead log for the hot tier. Every span lands here before it is visible in
    /// memory, so an unflushed tier survives a crash without a segment per 30 seconds.
    /// </summary>
    private readonly SpanWriteAheadLog _wal;

    /// <param name="writeSegmentFormatV4">
    /// Whether flushes and merges write the v4 segment format, which omits the per-segment trace
    /// index and is ~40% smaller. Reading v4 is unconditional; WRITING it is a one-way door,
    /// because a binary older than this one deletes segments whose version it does not know.
    /// See <c>SpanWriter.DefaultVersion</c>.
    /// </param>
    /// <param name="indexEnabled">
    /// Whether the trace-id index may answer at all. False withdraws every coverage claim at
    /// startup and stops new ones being made — the operator-reachable rollback. See
    /// <c>TracesOptions.IndexEnabled</c>.
    /// </param>
    /// <param name="options">
    /// The memory knobs — <see cref="TracesOptions.HotTierMaxBytes"/> and
    /// <see cref="TracesOptions.MergeBudgetBytes"/>. Null, or unset knobs, take
    /// <see cref="MemoryBudgets"/>' trace shares of THIS process's limits, read once here.
    /// </param>
    public TraceStorageEngine(string dataDir, ILogger<TraceStorageEngine> logger,
                              bool writeSegmentFormatV4 = false, bool indexEnabled = true,
                              TracesOptions? options = null)
        : this(dataDir, logger, writeSegmentFormatV4, indexEnabled, options, pools: null)
    {
    }

    /// <param name="pools">
    /// The span-name and service intern pools, shared with the ingest ring when the container
    /// builds both. Null: the engine keeps its own.
    /// </param>
    /// <param name="rewriteGate">
    /// The turn a compaction pass takes with the metric engine's rewrite chunks (#125): the two are
    /// bounded by the same share of the heap, and taking turns is what keeps them inside it. The
    /// process's one instance, from DI. Null: the engine's own, shared with nothing.
    /// </param>
    internal TraceStorageEngine(string dataDir, ILogger<TraceStorageEngine> logger,
                                bool writeSegmentFormatV4, bool indexEnabled,
                                TracesOptions? options, SpanStringPools? pools,
                                BackgroundRewriteGate? rewriteGate = null)
    {
        _hotStarts   = new SpanStartIndex(_hotSpans);
        _rewriteGate = rewriteGate ?? new BackgroundRewriteGate();
        _pools = pools ?? new SpanStringPools();
        options ??= new TracesOptions();
        var budgets = MemoryBudgets.Current();
        _hotTierBudgetBytes = options.HotTierMaxBytesFor(budgets);
        _mergeBudgetBytes   = options.MergeBudgetBytesFor(budgets);
        _streamingCompaction = options.StreamingCompaction;
        _compactionMinAge    = options.EffectiveCompactionMinAge;
        _hotFlushAge         = options.EffectiveHotTierFlushAge;

        _segmentVersion = writeSegmentFormatV4 ? SpanWriter.NewestVersion : SpanWriter.DefaultVersion;
        _indexEnabled   = indexEnabled;
        _dataDir = dataDir;
        _logger  = logger;
        Directory.CreateDirectory(dataDir);

        // Before anything else touches the directory: the catalog is what names the segments the
        // sweep and the WAL replay are about to work over. It cannot fail — every damaged form
        // loads as an empty catalog, and an empty catalog is exactly how this engine behaved
        // before there was one.
        _manifest = TraceManifest.Load(dataDir, logger);
        _index    = new TraceIndexStore(logger);

        // Open whatever runs the catalog names. A run that will not open is withdrawn from the
        // coverage set right here rather than left standing: the claim "the index answers for this
        // segment" must not outlive the discovery that it cannot.
        if (_indexEnabled)
        {
            _manifest.DropRuns(_index.Sync(_manifest));
        }
        else
        {
            // The operator's rollback. Nothing is opened, every claim goes, and the engine reads
            // exactly the way it did before the index existed — which is the property the whole
            // coverage rule exists to keep true.
            DisableTraceIndex();
            _logger.LogWarning(
                "The trace-id index is DISABLED by configuration: every coverage claim has been "
              + "withdrawn and trace lookups scan the cold segments. Set Ameto:Traces:IndexEnabled "
              + "to true and restart to bring it back");
        }

        // Residue of flushes that died mid-write, plus segments whose RENAME did not
        // survive a power loss. Handled in the constructor for the same reason the metric
        // engine sweeps there — no writer can be live yet, so nothing is touched out from
        // under one (the background cold scan must never delete, it can race a flush).
        RecoverOrSweepTempFiles(dataDir);

        // Cold-segment discovery is deliberately NOT done here: the constructor
        // runs before Kestrel binds, and scanning thousands of .trc files would
        // delay ingest availability. TraceCompactionWorker calls
        // LoadColdSegments() in the background right after startup.

        // The WAL, by contrast, must be open and replayed before the first span is
        // accepted, or a restart would interleave recovered and live spans. Replay is a
        // sequential walk of one mmap'd file bounded by the flush thresholds, so it costs
        // milliseconds even at the 50k ceiling.
        _walPath = Path.Combine(dataDir, "spans.wal");
        // A v1 log whose upgrade cannot complete opens as v1 rather than throwing out of here —
        // a throw from this constructor fails the host (see SpanWriteAheadLog.Open).
        _wal = SpanWriteAheadLog.Open(_walPath, logger: logger);
        RecoverFromWal();
    }

    /// <summary>
    /// Startup pass over <c>spans-*.tmp</c>: a COMPLETE <c>.trc.tmp</c> is renamed into
    /// place (with its sidecars); everything else is deleted.
    ///
    /// <para>The recovery half exists because a rename is not durable on its own. The
    /// writer fsyncs each file before renaming, but on Linux the directory entry itself
    /// needs an fsync of the parent directory, which .NET cannot issue portably — so a
    /// power loss just after a flush can leave a fully written, fsynced segment back under
    /// its temp name. Deleting it there would destroy the whole flush, and the WAL cannot
    /// always save it: the commit that dropped those spans from the log may well have
    /// persisted. Parsing the file is the test — a footer that reads means every byte
    /// landed. If instead the commit did NOT persist, the log replays the same spans and
    /// the read paths' span-id dedupe covers the overlap; duplicates beat loss.</para>
    /// </summary>
    private void RecoverOrSweepTempFiles(string dataDir)
    {
        foreach (var tmp in Directory.EnumerateFiles(dataDir, "spans-*.trc.tmp"))
        {
            string final = tmp[..^".tmp".Length];                 // …/spans-….trc
            string baseP = final[..^".trc".Length];

            bool complete = false;
            if (!File.Exists(final))
            {
                try { SpanReader.ReadSegmentInfo(tmp); complete = true; }
                catch { /* torn or half-written — nothing to recover */ }
            }

            if (complete)
            {
                try
                {
                    // Sidecars first, the .trc last: the same order the writer publishes in,
                    // so a crash here still leaves a segment whose sidecars are complete.
                    foreach (var ext in new[] { ".stats", ".svcgraph", ".tracesum" })
                    {
                        string sTmp = baseP + ext + ".tmp";
                        if (File.Exists(sTmp) && !File.Exists(baseP + ext))
                            File.Move(sTmp, baseP + ext);
                    }
                    File.Move(tmp, final);
                    _logger.LogWarning(
                        "Recovered span segment {File}: it was complete on disk but its rename did not survive the last stop",
                        final);
                    continue;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Could not recover span segment {File} — removing the temp copy", final);
                }
            }

            try { File.Delete(tmp); } catch { /* locked/AV-scanned — retried next start */ }
        }

        // Whatever is left is residue: sidecar temps of a flush that never produced a
        // recoverable segment, and .trc temps the loop above could not rename.
        foreach (var tmp in Directory.EnumerateFiles(dataDir, "spans-*.tmp"))
            try { File.Delete(tmp); } catch { /* retried next start */ }

        // MERGED INDEX RUNS ARE NOT NAMED "spans-…", so the sweep above never saw them. A
        // per-segment run is spans-….tix and its temp spans-….tix.tmp, both caught by the pattern;
        // index compaction writes tix-L{level}-{guid}.tix, which is not. A crash between that
        // rename and the manifest write leaves a file nothing names and nothing deletes — harmless
        // to correctness, because TraceIndexStore only ever opens runs the manifest names, and a
        // slow disk leak all the same.
        //
        // Deleted against the manifest rather than by age: the catalog is loaded by now, so "is
        // this run named?" is a question with an answer, and the alternative — a heuristic on
        // write time — would eventually delete a live run on a machine whose clock moved.
        var namedRuns = new HashSet<string>(
            _manifest.Runs.Select(static r => Path.GetFullPath(r.FilePath)), StringComparer.OrdinalIgnoreCase);
        int orphans = 0;
        foreach (var run in Directory.EnumerateFiles(dataDir, "tix-L*.tix")
                                     .Concat(Directory.EnumerateFiles(dataDir, "tix-L*.tix.tmp")))
        {
            if (namedRuns.Contains(Path.GetFullPath(run))) continue;
            try { File.Delete(run); orphans++; } catch { /* retried next start */ }
        }
        if (orphans > 0)
            _logger.LogInformation("Swept {Count} orphaned trace-index run(s) no manifest names", orphans);
    }

    /// <summary>
    /// Rebuilds the hot tier from the log left behind by an unclean shutdown. Recovered
    /// spans are NOT re-appended to the log — they are already in it, and the log keeps
    /// writing after the last valid entry.
    /// </summary>
    /// <summary>
    /// Test seam: asked as the start replays the WAL; an exception it returns is thrown there, as a replay that cannot
    /// read the log throws. An <see cref="AsyncLocal{T}"/>, so it reaches only the engines its test constructs. Null in
    /// production.
    /// </summary>
    internal static readonly AsyncLocal<Func<Exception>?> ReplayFailsForTest = new();

    private void RecoverFromWal()
    {
        List<SpanIngestItem> recovered;
        try
        {
            if (ReplayFailsForTest.Value?.Invoke() is { } failure) throw failure;
            recovered = _wal.ReadAll();
        }
        catch (Exception ex)
        {
            // The start fails (round-6 review R6-M3's span twin), as the open's failed walk does. It went on "with an
            // empty hot tier", and its next flush (SpanWriteAheadLog.BeginFlush, then the commit) reclaimed every span
            // the replay had not read. The log is closed as it is, and the next start replays it.
            try { _logger.LogCritical(ex, "Span WAL replay failed — the trace engine does not start; the WAL is kept for the next start to replay"); }
            catch (Exception) { /* the throw below says it */ }
            try { _wal.Dispose(); }
            catch (Exception) { /* the process is ending its start; the handle goes with it */ }
            throw new IOException("The span WAL could not be replayed; it is kept for the next start (see the inner exception)", ex);
        }

        if (recovered.Count == 0) return;

        _lock.EnterWriteLock();
        try
        {
            for (int i = 0; i < recovered.Count; i++)
                AddToHotTierLocked(recovered[i]);

            // Date the tier by the data, not by this restart. Leaving _hotSince at "now"
            // restarts the MaxHotAge clock on every start, so a crash-restart loop could
            // keep spans out of a segment indefinitely. Clamped to now because the start
            // time is the client's to report, and a skewed clock must not push the tier
            // into the future — an implausibly old one merely flushes a little early.
            DateTime oldest = DateTime.UtcNow;
            for (int i = 0; i < recovered.Count; i++)
            {
                long nano = recovered[i].StartTimeUnixNano;
                if (nano <= 0) continue;
                var at = DateTimeOffset.FromUnixTimeMilliseconds(nano / 1_000_000L).UtcDateTime;
                if (at < oldest) oldest = at;
            }
            _hotSince = oldest;
        }
        finally { _lock.ExitWriteLock(); }

        _logger.LogInformation("Recovered {Count} span(s) from the write-ahead log", recovered.Count);
    }

    // ── Ingestion (called by SpanDrainer) ─────────────────────────────────────

    /// <summary>
    /// Takes one span into the log and the hot tier. Returns false when the teardown has closed
    /// the write path — the caller keeps the span, exactly as it keeps one the ring refused.
    /// A batch of one: <see cref="WriteSpans"/> is the path, this is its single-span spelling.
    /// </summary>
    internal bool WriteSpan(SpanIngestItem item) =>
        WriteSpans(new ReadOnlySpan<SpanIngestItem>(in item)) == 1;

    /// <summary>
    /// The most spans taken under ONE hold of the engine's write lock (and of the log's append
    /// lock inside it). See <see cref="WriteSpans"/> for why a drained batch is split at all.
    /// </summary>
    internal const int MaxSpansPerWriteHold = 128;

    /// <summary>Test/probe seam: <see cref="MaxSpansPerWriteHold"/>, overridable so a probe can price the cap.</summary>
    internal int _maxSpansPerWriteHold = MaxSpansPerWriteHold;

    /// <summary>
    /// Test seam: called after each write-lock hold of <see cref="WriteSpans"/> is RELEASED, with
    /// the number of spans the call has taken so far. A reader can run from inside it — which is
    /// the property the cap exists for.
    /// </summary>
    internal Action<int>? _afterWriteHoldForTest;

    /// <summary>
    /// Takes a drained batch into the log and the hot tier: ONE engine write lock and ONE log
    /// append lock per <see cref="MaxSpansPerWriteHold"/> spans, instead of both locks — four
    /// interlocked round trips and a point at which a reader could interleave — per span.
    /// Returns how many spans were taken: all of them, or 0 when the teardown has closed the
    /// write path (the gate is checked once, above both halves, so a batch is never split
    /// across the close). A log failure part-way throws AFTER the spans already logged have
    /// joined the hot tier, so the log and the tier still hold exactly the same spans.
    ///
    /// <para>WHY THE BATCH IS SPLIT. A write-lock hold is a wait for every reader:
    /// <c>ReaderWriterLockSlim</c> lets a waiting writer block new readers, so a point lookup
    /// that arrives behind the drainer waits out the whole hold. The drainer hands over up to
    /// 512 spans; one hold for all of them is ~150 µs on the eight-attribute shape, 128 of them
    /// ~40 µs. <c>TraceAggregateLockProbe</c> prices both against a concurrent reader: the cap
    /// keeps nearly all of the amortisation (the locks are paid once per 128 spans instead of
    /// once per span) and gives the reader a quarter of the worst-case wait. A cap alone is not
    /// enough, though: holds back to back leave a sleeping reader no gap to wake into, so between
    /// two holds <see cref="LetQueuedWaitersIn"/> hands the lock to any reader or writer already queued.</para>
    ///
    /// <para>WHAT ONE HOLD STILL GUARANTEES. The log's generation stamps are taken inside the
    /// same engine hold as the hot-tier insert, and a flush's <c>BeginFlush</c> can only run
    /// under that lock too — so no flush can open between a span's append and its insert, and
    /// the stamp is still exactly what decides whether the span is replayed. The flush trigger
    /// moves to the end of each hold, so a tier can pass <see cref="HotFlushThreshold"/> by at
    /// most one hold's worth of spans before the flush starts.</para>
    ///
    /// <para>REFUSED BEFORE THE APPEND, AND THAT IS THE FIX FROM THE SHUTDOWN GATE. The log used
    /// to answer a post-dispose append with <c>return;</c>, silently, while the very next line
    /// still added the span to the hot tier: unrecoverable and queryable at the same instant.
    /// One gate above both halves is the only arrangement in which the two cannot disagree.</para>
    /// </summary>
    internal int WriteSpans(ReadOnlySpan<SpanIngestItem> items)
    {
        var batch = new ItemSpanBatch(items);
        int taken = 0;
        try     { WriteBatch(ref batch, ref taken); return taken; }
        finally { batch.Dispose(); }
    }

    /// <summary>
    /// THE DRAINER'S DOOR (TI#3): a batch taken out of the raw span ring, its payload still in the
    /// ring's arena. Everything <see cref="WriteSpans"/> says holds, and one thing more — nothing the
    /// tier keeps points into the arena: <see cref="ISpanBatch.AttributesForTier"/> copies the blob
    /// out and the name and service become pool strings, all BEFORE the drainer releases the batch.
    /// That is what keeps the lock-free aggregate passes (which walk captured
    /// <see cref="SpanRecord"/>s long after the lock is gone) clear of the arena's reuse.
    /// </summary>
    internal int WriteRaw<TBatch>(ref TBatch batch) where TBatch : ISpanBatch, allows ref struct
    {
        int taken = 0;
        WriteBatch(ref batch, ref taken);
        return taken;
    }

    /// <summary>
    /// <see cref="WriteRaw{TBatch}(ref TBatch)"/> for a caller that must know how far the write got when
    /// it THROWS: <paramref name="taken"/> counts the spans that are in the log and the tier, advanced as
    /// each appended span is inserted into the tier, and is current when an exception leaves. The
    /// drainer reads it to release the spans the engine took and keep the rest for another pass (#138);
    /// the return value of the other overload is lost to a throw. A span the log took and the tier did
    /// not — an insert that ran out of memory — is behind the count, and the retry appends it to the
    /// log a second time: the tier holds it once, the log twice until the next flush commits it.
    /// </summary>
    internal void WriteRaw<TBatch>(ref TBatch batch, ref int taken) where TBatch : ISpanBatch, allows ref struct
        => WriteBatch(ref batch, ref taken);

    /// <summary>
    /// The one write core. Per hold: the tier's strings and blob copies are resolved OUTSIDE the
    /// lock (an intern lookup and a copy per span have no business in a hold every reader waits
    /// out), then the log and the tier take them under ONE hold, exactly as before.
    /// <paramref name="takenSoFar"/> mirrors the count of spans taken after every hold, so a caller
    /// reads it even when this throws.
    /// </summary>
    private void WriteBatch<TBatch>(ref TBatch batch, ref int takenSoFar) where TBatch : ISpanBatch, allows ref struct
    {
        int count = batch.Count;
        if (count == 0) return;
        if (!TryEnterEngine()) return;
        int taken = 0;

        // A hold is at most 4 096 spans whatever a probe sets (the production cap is 128), so the
        // per-hold scratch is bounded by a literal the convention scan can read.
        int perHold = Math.Clamp(_maxSpansPerWriteHold, 1, 4_096);
        int scratch = Math.Min(perHold, count);
        string[] names    = System.Buffers.ArrayPool<string>.Shared.Rent(Math.Min(scratch, 4_096));
        string[] services = System.Buffers.ArrayPool<string>.Shared.Rent(Math.Min(scratch, 4_096));
        var      blobs    = System.Buffers.ArrayPool<ReadOnlyMemory<byte>>.Shared.Rent(Math.Min(scratch, 4_096));
        bool[]   pooled   = System.Buffers.ArrayPool<bool>.Shared.Rent(Math.Min(2 * scratch, 8_192));
        Exception? flushStartFault = null;
        try
        {
            while (taken < count)
            {
                int n        = Math.Min(perHold, count - taken);
                int appended = 0;

                for (int j = 0; j < n; j++)
                {
                    names[j]    = batch.Name(taken + j, _pools, out pooled[2 * j]);
                    services[j] = batch.Service(taken + j, _pools, out pooled[2 * j + 1]);
                    blobs[j]    = batch.AttributesForTier(taken + j);
                }

                _lock.EnterWriteLock();
                try
                {
                    // The log's append lock, taken WITHOUT waiting while the engine lock is held:
                    // the one holder that keeps it for long is CommitFlush's persistence barrier
                    // (a drive flush, up to milliseconds), and waiting for it in here would hold
                    // every reader of the hot tier behind that fsync. So on a busy log the engine
                    // lock is let go, the wait happens outside it, and the hold starts over.
                    // Nothing was taken yet, so starting over changes nothing.
                    SpanWriteAheadLog.AppendScope scope;
                    while (!_wal.TryEnterAppendScope(out scope))
                    {
                        _lock.ExitWriteLock();
                        try { _wal.WaitUntilAppendable(); }
                        finally { _lock.EnterWriteLock(); }
                    }

                    // Write-ahead: every span is in the log before it is queryable. If the log
                    // fails part-way, the spans it did take still join the tier — the finally —
                    // and the ones it did not stay out of both.
                    // THE LOG TAKES THE BYTES AS THEY ARRIVED: the ring's UTF-8 name and service go
                    // straight to the UTF-8 append overload, with no string in between (the
                    // item adapter transcodes its strings once, into scratch, for the tests).
                    try
                    {
                        for (; appended < n; appended++)
                        {
                            int i = taken + appended;
                            var h = batch.Header(i);
                            scope.Append(h.TraceId, h.SpanId, h.ParentSpanId, h.StartTimeUnixNano, h.DurationNanos,
                                         h.Kind, h.Status, h.HttpStatusCode,
                                         batch.NameUtf8(i), batch.ServiceUtf8(i), batch.Attributes(i));
                        }
                    }
                    finally
                    {
                        scope.Dispose();
                        // ONE STORE PER SPAN. The insert allocates (a SpanRecord, the tier list's and the
                        // trace index's growth), and one that ran out of memory at span j must leave the
                        // caller counting [0, j): mirrored once at the end of the hold, the whole hold came
                        // back and the tier held [0, j) twice (#138 review).
                        for (int j = 0; j < appended; j++)
                        {
                            AddToHotTierLocked(batch.Header(taken + j), names[j], pooled[2 * j],
                                               services[j], pooled[2 * j + 1], blobs[j]);
                            takenSoFar = taken + j + 1;   // in the log and the tier: what the caller keeps if the next line is the last thing it hears
                        }
                        taken += appended;
                    }

                    // max(spanCount ≥ N, hotBytes ≥ budget): whichever the tier reaches first. The
                    // count bounds what a span costs beyond its bytes; the bytes bound what a
                    // span carrying a SQL statement or a stack would otherwise make of 50 000.
                    //
                    // BEST-EFFORT, AS FAR AS THIS BATCH IS CONCERNED. This hold's spans are already
                    // in the log and in the tier; a flush that cannot START changes nothing about
                    // them (TryStartFlushLocked leaves the tier and the log as they were), and the
                    // next hold or due check retries it. Letting the throw out of here ended the
                    // batch after this hold, and the drainer then released the rest of what it had
                    // drained — 384 of every 512 spans, already acknowledged to the exporter, gone.
                    if (_hotSpans.Count >= HotFlushThreshold || _hotBytes >= _hotTierBudgetBytes)
                    {
                        try     { TryStartFlushLocked(); }
                        catch (Exception ex) { flushStartFault = ex; }   // logged off the lock, below
                    }
                    _insideWriteHoldForTest?.Invoke(taken);
                }
                finally
                {
                    _lock.ExitWriteLock();
                }
                _betweenWriteHoldsForTest?.Invoke(taken);
                LetQueuedWaitersIn();
                if (flushStartFault is not null)
                {
                    NoteFlushStartFailure(flushStartFault);
                    flushStartFault = null;
                }
                _afterWriteHoldForTest?.Invoke(taken);
            }
        }
        finally
        {
            Array.Clear(names, 0, scratch);    // the pool must not keep a tier's strings alive
            Array.Clear(services, 0, scratch);
            Array.Clear(blobs, 0, scratch);
            System.Buffers.ArrayPool<string>.Shared.Return(names);
            System.Buffers.ArrayPool<string>.Shared.Return(services);
            System.Buffers.ArrayPool<ReadOnlyMemory<byte>>.Shared.Return(blobs);
            System.Buffers.ArrayPool<bool>.Shared.Return(pooled);
            ExitEngine();
        }
    }

    // ── A FLUSH THAT CANNOT START IS SAID, AT MOST ONCE A MINUTE ─────────────────
    //
    // The write path swallows it (see WriteBatch) because the batch must go on; the operator must
    // still hear it, and under load every hold past the threshold retries — ten thousand warnings a
    // second would bury the one line that matters. The ingest endpoint's pool warning is the model.

    /// <summary>The shortest gap between two "could not start a flush" warnings.</summary>
    internal static readonly TimeSpan FlushStartWarningInterval = TimeSpan.FromMinutes(1);

    private long _nextFlushStartWarningAt = long.MinValue;   // Environment.TickCount64, ms
    private long _flushStartFailuresSinceWarning;
    private long _flushStartFailures;

    /// <summary>Test hook: flush starts the write path caught and carried on past, since the engine was built.</summary>
    internal long FlushStartFailuresForTest => Interlocked.Read(ref _flushStartFailures);

    private void NoteFlushStartFailure(Exception ex)
    {
        Interlocked.Increment(ref _flushStartFailures);
        Interlocked.Increment(ref _flushStartFailuresSinceWarning);
        long now  = Environment.TickCount64;
        long next = Volatile.Read(ref _nextFlushStartWarningAt);
        if (now < next) return;
        long step = (long)FlushStartWarningInterval.TotalMilliseconds;
        if (Interlocked.CompareExchange(ref _nextFlushStartWarningAt, now + step, next) != next) return;

        LogFlushStartFailed(_logger, ex, Interlocked.Exchange(ref _flushStartFailuresSinceWarning, 0));
    }

    [LoggerMessage(Level = Microsoft.Extensions.Logging.LogLevel.Error,
        Message = "Could not start a hot-tier flush ({Failures} failed start(s) since the last warning) — the spans "
                + "stay in the hot tier and in spans.wal, the batch carries on, and the next write hold or due check retries")]
    private static partial void LogFlushStartFailed(ILogger logger, Exception ex, long failures);

    /// <summary>
    /// One span into a held log scope, from an ingest ITEM: the log takes UTF-8 and the item
    /// carries strings, so the name and service are transcoded here, into the stack (or a pooled
    /// buffer for a pathological name). The production path no longer comes through here — the
    /// drainer hands the ring's UTF-8 straight to the log (<see cref="WriteRaw"/>) — and it stays
    /// for the WAL tests' single-span helper, which appends an item the way the engine once did.
    /// </summary>
    internal static void AppendTranscoded(in SpanWriteAheadLog.AppendScope scope, SpanIngestItem item)
    {
        string name    = item.Name        ?? string.Empty;
        string service = item.ServiceName ?? string.Empty;

        // UTF-8 never needs more than 3 bytes per UTF-16 unit (a surrogate pair is 4 for 2).
        int maxBytes = (name.Length + service.Length) * 3;
        byte[]? rented = null;
        Span<byte> buf = maxBytes <= 1024
            ? stackalloc byte[1024]
            : (rented = System.Buffers.ArrayPool<byte>.Shared.Rent((name.Length + service.Length) * 3));
        try
        {
            int n = System.Text.Encoding.UTF8.GetBytes(name, buf);
            int s = System.Text.Encoding.UTF8.GetBytes(service, buf[n..]);
            scope.Append(item.TraceId, item.SpanId, item.ParentSpanId, item.StartTimeUnixNano, item.DurationNanos,
                         item.Kind, item.Status, item.HttpStatusCode,
                         buf[..n], buf.Slice(n, s), item.AttributesBytes);
        }
        finally
        {
            if (rented is not null) System.Buffers.ArrayPool<byte>.Shared.Return(rented);
        }
    }

    /// <summary>
    /// The longest <see cref="WriteSpans"/> waits, after a hold, for readers or a writer that queued
    /// up behind it to get in — 100 µs, about one hold. See <see cref="LetQueuedWaitersIn"/>.
    /// </summary>
    internal static readonly long ReaderHandoffTicks = System.Diagnostics.Stopwatch.Frequency / 10_000;

    /// <summary>Test seam: <see cref="ReaderHandoffTicks"/>, so a test can make the hand-off wait as long as its reader needs.</summary>
    internal long _readerHandoffTicks = ReaderHandoffTicks;

    /// <summary>
    /// Called between two write holds: if readers are queued on the engine lock, spins — never
    /// sleeps — until one of them is in, or until <see cref="ReaderHandoffTicks"/> has passed.
    ///
    /// <para>WITHOUT IT A READER STARVES FOR AS LONG AS THE DRAINER IS BUSY, and that was measured,
    /// not assumed: <c>TraceAggregateLockProbe</c> completed ONE point lookup in 29 ms of batched
    /// ingest, against 881 with a hold per span. <c>ReaderWriterLockSlim</c> wakes the queued
    /// readers when a writer exits, but a woken reader needs microseconds to run and the drainer
    /// re-enters within nanoseconds — the lock has no fairness to stop it barging. A hold per span
    /// hid this because the gaps between holds were as frequent as the holds, and a SPINNING reader
    /// caught one; holds of 128 back to back leave no gap a sleeping reader can reach. Under
    /// sustained overload, which is when the drainer never parks, the trace UI would stop answering.
    /// </para>
    ///
    /// <para>ONE READER IN IS ENOUGH. The next <c>EnterWriteLock</c> then waits for it — and for every
    /// reader the same wake-up let in — while blocking NEW readers, which is the lock's ordinary
    /// writer preference. So readers and the drainer alternate in groups, and a reader waits for at
    /// most one hold instead of for the whole backlog. Bounded, because a queued reader may have been
    /// cancelled or descheduled, and the drainer must not idle for a reader that is not coming.</para>
    ///
    /// <para>A QUEUED WRITER IS BARGED THE SAME WAY, and is let in the same way. The engine's other
    /// writers are the flush publishing a segment and the compaction and retention passes swapping
    /// the cold set. <c>ReaderWriterLockSlim</c> wakes one of them when the drainer exits, and the
    /// drainer's next <c>EnterWriteLock</c> can take the lock before the woken thread does (measured:
    /// 5 of 5 warm runs, <c>A_writer_queued_behind_a_hold_gets_in_before_the_next_one</c>), so a flush
    /// publish — and the WAL commit and tier release behind it — waited for ingest to go quiet. The
    /// spin ends when the waiting-writer count falls below what it was: the woken writer has left its
    /// wait, and with the drainer outside the lock nothing stands between it and the lock.</para>
    /// </summary>
    private void LetQueuedWaitersIn()
    {
        int writersQueued = _lock.WaitingWriteCount;
        if (writersQueued == 0 && _lock.WaitingReadCount == 0) return;
        _handoffWaitingForTest?.Invoke();
        long deadline = System.Diagnostics.Stopwatch.GetTimestamp() + _readerHandoffTicks;
        var  spin     = new SpinWait();
        while ((writersQueued > 0 && _lock.WaitingWriteCount >= writersQueued)          // none of them in yet
            || (_lock.WaitingReadCount > 0 && _lock.CurrentReadCount == 0))              // no reader in yet
        {
            if (System.Diagnostics.Stopwatch.GetTimestamp() >= deadline) return;
            spin.SpinOnce(sleep1Threshold: -1);   // never Sleep(1): a millisecond is ten holds
        }
    }

    /// <summary>Test hook: the engine lock itself, so a test can queue a reader on it at an exact point.</summary>
    internal ReaderWriterLockSlim LockForTest => _lock;

    /// <summary>Test seam: called INSIDE each write hold of <see cref="WriteSpans"/>, after the spans joined the tier.</summary>
    internal Action<int>? _insideWriteHoldForTest;

    /// <summary>
    /// Test seam: called between two write holds of <see cref="WriteSpans"/> — the lock just released,
    /// the hand-off (<see cref="LetQueuedWaitersIn"/>) not yet decided — with the spans taken so far.
    /// A test queues a writer here, behind a holder it controls, so whether the next hold waits for
    /// it is decided by the hand-off and not by which thread the scheduler runs first.
    /// </summary>
    internal Action<int>? _betweenWriteHoldsForTest;

    /// <summary>Test seam: <see cref="LetQueuedWaitersIn"/> found a reader or a writer queued and is about to wait for it.</summary>
    internal Action? _handoffWaitingForTest;

    /// <summary>
    /// Test hook: the live log. Lets a test hold the log and the hot tier side by side — the pair
    /// the write path must keep equal — and reach the log's own seams.
    /// </summary>
    internal SpanWriteAheadLog WalForTest => _wal;

    /// <summary>
    /// Materialises a span into the hot tier and its trace index — the ONE insert, shared by live
    /// ingest (either door: the ring's raw batches and the item adapter) and WAL replay. Replay
    /// must not append to the log it is reading from, so it comes in here directly.
    ///
    /// <para><paramref name="attributes"/> is memory the tier keeps for the tier's whole life —
    /// the item's own array, or a copy taken out of the ring's arena. Never a view of the arena:
    /// the lock-free aggregate passes read these records after the lock is gone, and an arena
    /// chunk is reused the instant its last span is drained.</para>
    /// </summary>
    private void AddToHotTierLocked(
        in SpanHeader h, string name, bool namePooled, string service, bool servicePooled,
        ReadOnlyMemory<byte> attributes)
    {
        var record = new SpanRecord
        {
            TraceId           = h.TraceId,
            SpanId            = h.SpanId,
            ParentSpanId      = h.ParentSpanId,
            StartTimeUnixNano = h.StartTimeUnixNano,
            DurationNanos     = h.DurationNanos,
            // ONE STRING PER DISTINCT NAME AND SERVICE IN THE TIER (TI#5), the pool's shared
            // instance rather than the fresh copy every span arrives with. A full pool hands the
            // span's own string back and the span is kept all the same; the budget then charges it.
            Name              = name,
            ServiceName       = service,
            Kind              = h.Kind,
            Status            = h.Status,
            HttpStatusCode    = h.HttpStatusCode,  // promoted — no attrs deserialization

            // THE BLOB, NOT A DICTIONARY, AND THAT IS WHAT THIS LOCK HOLD IS. The mapper already
            // produced these bytes; inflating them here into a Dictionary plus a string per key
            // and a box per value cost 3.5 µs and 1 496 B per span — 68 % of the CPU and 91 % of
            // the allocation of a WriteSpan — inside the engine's EXCLUSIVE write lock, to
            // reproduce a map nothing on the ingest path ever reads. SpanRecord.Attributes decodes
            // it on demand at the four sites that do (TraceQL, GetAttr on ROOT spans, the trace
            // detail DTO), and the flush hands the same bytes to SpanWriter untouched.
            AttributesBytes   = attributes,
        };

        int offset = _hotSpans.Count;
        _hotStarts.Append(h.StartTimeUnixNano);   // first: see SpanStartIndex.Append for the order
        _hotSpans.Add(record);
        _hotBytes += HotSpanBytes(attributes.Length)
                   + (namePooled    ? 0 : SpanStringPools.UnpooledStringBytes(name))
                   + (servicePooled ? 0 : SpanStringPools.UnpooledStringBytes(service));

        if (!_traceIdx.TryGetValue(h.TraceId, out var offsets))
        {
            offsets = new List<int>(4);
            _traceIdx[h.TraceId] = offsets;
        }
        offsets.Add(offset);

        _hotSince ??= DateTime.UtcNow;
    }

    /// <summary>A replayed item, through the one insert: interned exactly as live ingest is.</summary>
    private void AddToHotTierLocked(SpanIngestItem item)
    {
        string name    = _pools.Name(item.Name ?? string.Empty, out bool namePooled);
        string service = _pools.Service(item.ServiceName ?? string.Empty, out bool servicePooled);
        AddToHotTierLocked(HeaderOf(item), name, namePooled, service, servicePooled, item.AttributesBytes ?? []);
    }

    /// <summary>An item's fixed fields as a <see cref="SpanHeader"/> — the lengths and arena fields are the ring's and stay 0.</summary>
    internal static SpanHeader HeaderOf(SpanIngestItem item) => new()
    {
        TraceId           = item.TraceId,
        SpanId            = item.SpanId,
        ParentSpanId      = item.ParentSpanId,
        StartTimeUnixNano = item.StartTimeUnixNano,
        DurationNanos     = item.DurationNanos,
        Kind              = item.Kind,
        Status            = item.Status,
        HttpStatusCode    = item.HttpStatusCode,
    };

    // ── Query ─────────────────────────────────────────────────────────────────

    /// <summary>
    /// The read paths are wrapped rather than gated in place, so the count is raised for the
    /// whole ENUMERATION and not merely for the call that returns the iterator. A trace detail
    /// is read lazily out of cold segments; a reader counted only at the first MoveNext would
    /// leave the teardown free to dispose the lock between two of them.
    /// </summary>
    public IAsyncEnumerable<SpanRecord> GetTraceAsync(TraceId traceId, CancellationToken ct = default) =>
        GetTraceAsync(traceId, new TraceReadReport(), int.MaxValue, ct);

    /// <summary>
    /// <see cref="ITraceProvider.GetTraceAsync(TraceId, TraceReadReport, int, CancellationToken)"/> — the same wrapping,
    /// and what the read could not give said in <paramref name="report"/>. A file it could not read is said only when
    /// it held spans of the trace or may have: one the trace-id index clears is not opened, and its state is nothing
    /// to this trace.
    /// </summary>
    public IAsyncEnumerable<SpanRecord> GetTraceAsync(
        TraceId traceId, TraceReadReport report, int maxSpans, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(report);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxSpans, 1);
        return GetTraceIterator(traceId, report, maxSpans, ct);
    }

    private async IAsyncEnumerable<SpanRecord> GetTraceIterator(
        TraceId traceId, TraceReadReport report, int maxSpans,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        _beforeTraceReadForTest?.Invoke();
        if (!TryEnterEngine())
        {
            // Shut down: an empty trace, not an ObjectDisposedException — and not a trace of no spans either.
            report.Missed(TraceReadGaps.Retry);
            yield break;
        }
        try
        {
            await foreach (var s in GetTraceCoreAsync(traceId, report, maxSpans, ct).ConfigureAwait(false))
                yield return s;
        }
        finally { ExitEngine(); }
    }

    private async IAsyncEnumerable<SpanRecord> GetTraceCoreAsync(
        TraceId traceId, TraceReadReport report, int maxSpans,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
    {
        // WHAT THE STORE CANNOT READ, taken before the snapshot of the segments is: see UnreadableRegionLog.Capture.
        // Whether any of it concerns this trace is known at the end, with the trace's times.
        var unreadable = _unreadable.Capture();
        if (!_coldLoaded.Task.IsCompleted) report.Missed(TraceReadGaps.Retry);   // cold segments are still coming in

        // A span can legitimately reach a reader twice. The WAL replays spans into the hot
        // tier that a segment written just before the crash may already hold, and a crash
        // between a compaction's merge write and its source deletion leaves the same spans
        // in two cold files. Span id identifies a span within a trace in the OTel model, so
        // a second copy is one span reported twice and the waterfall must show it once.
        // Empty ids are never folded together: a producer that omits the field would
        // otherwise collapse every such span into one, which is data loss, not de-duplication.
        var seen = new HashSet<ulong>();

        // Hot tier AND the snapshot of an in-flight flush, gathered in ONE lock hold. Read
        // separately, the pair has a hole: a flush that publishes (or fails and restores)
        // between the two reads can leave the spans in neither view, and the trace comes
        // back empty or half-built.
        _lock.EnterReadLock();
        List<SpanRecord>? hotResults = null;
        try
        {
            if (_traceIdx.TryGetValue(traceId, out var offsets))
            {
                hotResults = new List<SpanRecord>(offsets.Count);
                foreach (var o in offsets)
                    hotResults.Add(_hotSpans[o]);
            }
            if (_flushingSpans is { } flushing)
                foreach (var r in flushing)
                    if (r.TraceId.Equals(traceId))
                        (hotResults ??= new List<SpanRecord>()).Add(r);
        }
        finally
        {
            _lock.ExitReadLock();
        }

        // Cold tier — scan the snapshot in parallel (bounded): a by-id lookup has
        // no time bounds, so every segment must be consulted, and doing that
        // sequentially took whole seconds once small segments piled up. A file
        // that compaction/retention deleted mid-flight is skipped (and healed out
        // of the snapshot) instead of failing the whole request.
        var segs = _coldSegments;
        List<SpanRecord>? cold = null;

        // ── THE INDEX, AND THE ONE RULE FOR BELIEVING IT ──────────────────────────
        //
        // A segment is skipped only when BOTH hold: the catalog says the index covers it, and no
        // open run named this trace in it. Either half alone is not enough, and the reason is the
        // whole design. A run that names nothing proves nothing about a segment nobody indexed —
        // that is the silent under-report this engine has spent every review round closing — while
        // coverage without a lookup is just a flag.
        //
        // Everything else is a hint. A hit hands over the span offsets, which lets the walk skip
        // ReadTraceOffsets — the read-and-inflate of the segment's whole trace index, 38% of the
        // file, and the entire reason this branch exists. The hint is still verified: the walk
        // checks each span's FULL trace id, so a hit on the truncated key that turns out to be a
        // collision yields nothing rather than another trace's spans.
        // COVERAGE IS SAMPLED ON BOTH SIDES OF THE LOOKUP, AND IT TAKES BOTH.
        //
        // BEFORE, because every writer publishes run-then-claim: a segment covered at that instant
        // is guaranteed to have had an open run a moment later. Sampling only afterwards admits the
        // state the write order rules out — the backfill's MarkCovered flips a segment false→true
        // after the lookup, and its spans are skipped on the strength of a run the lookup never
        // saw.
        //
        // AFTER, because the previous version of this comment claimed "coverage shrinking between
        // the two is harmless — a segment is merely read", and that is false for both writers that
        // shrink it. PruneAsync and CompactOnePass both withdraw coverage FIRST and close the
        // readers second, so the safe state is "uncovered, run still open" — and a stale snapshot
        // lands in the opposite one. Take a trace living in segments 5 and 6, each with its own
        // run: the request samples coverage, is preempted, and compaction runs to completion —
        // merged run opened, 5 and 6 out of the catalog with their runs, old readers closed. The
        // lookup then sees only the merged run, whose entries carry the MERGED segment id, so
        // there are no hits for 5 or 6 and nothing lands in Unanswerable either. The stale snapshot
        // still says "covered", both segments are skipped, and the merged segment is not in this
        // request's snapshot. HTTP 200, no spans, no exception, no log line.
        //
        // AND NOW THE PROOF COMES OUT OF THE LOOKUP ITSELF, WHICH RETIRES THE ARGUMENT ABOVE.
        //
        // Requiring coverage at both ends stopped the loss, and it stopped it with a timing
        // argument: a segment covered before AND after must have had an open run in between. True,
        // but it is reasoning about what could have happened between two samples, and the thing it
        // was reasoning around is that a skip was inferred from the mere ABSENCE of a hit —
        // Unanswerable speaks only for a run that was ASKED and failed, so a run already gone from
        // the store looked exactly like a healthy one that had cleared the segment.
        //
        // TraceIndexAnswer.AnsweredFor is the fact that replaces the argument: the segments some
        // run was acquired for, read, and gave a verdict on, collected in the same instant as the
        // hits. A run that vanished before the lookup is not in it, so its segments cannot be
        // skipped, whatever any coverage sample says. The second manifest sample is gone with the
        // argument it supported; coveredAtLookup stays as the MANIFEST half of the rule, because
        // the store's word alone was never the whole rule — see the two-part statement above.
        bool useIndex = _index.HasRuns;
        var  coveredAtLookup = useIndex ? _manifest.CoverageSnapshot() : null;
        _betweenCoverageAndLookupForTest?.Invoke();
        var  answer = useIndex ? _index.Lookup(traceId) : default;
        int  opened = 0, skipped = 0;

        // Segments of THIS request's snapshot it could not read, each with its verdict. Compaction
        // unlinks its sources, so a file already gone is the signal that the snapshot has been
        // overtaken — see the recovery pass after the scan, which settles what each is to the caller.
        List<(SpanSegmentInfo Segment, ColdReadFault Fault)>? faults = null;
        var coldGate = new Lock();

        if (segs.Length > 0)
        {
            cold = new List<SpanRecord>();
            var limited = maxSpans == int.MaxValue ? null : cold;
            using var gate = new SemaphoreSlim(Math.Clamp(ProcessLimits.ProcessorCount / 2, 2, 8));
            var tasks = new Task<List<SpanRecord>?>[segs.Length];
            for (int i = 0; i < segs.Length; i++)
            {
                var seg = segs[i];

                List<uint>? known = null;
                if (useIndex && seg.SegmentId != 0
                    && coveredAtLookup!.Contains(seg.SegmentId)
                    // AND A RUN ACTUALLY ANSWERED FOR IT, in this lookup, not according to any
                    // sample taken beside it. A run that had already left the store is absent from
                    // this set, so its segments are read.
                    && answer.AnsweredFor?.Contains(seg.SegmentId) == true
                    // A run that could not be read has proved nothing about the segments it covers,
                    // so for this request they are not covered at all.
                    && answer.Unanswerable?.Contains(seg.SegmentId) != true)
                {
                    foreach (var h in answer.Hits)
                        if (h.SegmentId == seg.SegmentId) (known ??= new List<uint>()).AddRange(h.Offsets);

                    if (known is null)
                    {
                        skipped++;
                        tasks[i] = Task.FromResult<List<SpanRecord>?>(null);
                        continue;
                    }
                }
                opened++;

                tasks[i] = Task.Run(async () =>
                {
                    await gate.WaitAsync(ct).ConfigureAwait(false);
                    try
                    {
                        _traceSegmentOpeningForTest?.Invoke(seg);
                        List<SpanRecord>? found = null;
                        var walk = SpanReader.ReadTraceAsync(seg.FilePath, traceId, known, maxSpans, report, ct);
                        await foreach (var r in walk.ConfigureAwait(false))
                            (found ??= new List<SpanRecord>()).Add(r);
                        if (limited is null || found is null) return found;

                        // UNDER A LIMIT the parts are put together here, before the next file is let in, and
                        // cut to the limit each time: a trace in twenty files would otherwise be held as
                        // twenty times the limit.
                        lock (coldGate)
                        {
                            limited.AddRange(found);
                            if (limited.Count > maxSpans) KeepEarliest(limited, maxSpans, report);
                        }
                        return null;
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex)
                    {
                        // Classified through the same door as the other cold walks, so a directory
                        // fault cannot heal a segment out of the snapshot here either.
                        //
                        // ANY FAILED READ COUNTS AS AN OVERTAKEN SNAPSHOT, not only a missing file.
                        // On Windows a source that compaction has unlinked keeps its directory
                        // entry in delete-pending while another process holds it open with
                        // FILE_SHARE_DELETE — an antivirus or backup agent, the same class of
                        // interference TraceIndexStore.Add and CompleteFlush already document —
                        // and opening that name gives UnauthorizedAccessException, not
                        // FileNotFoundException. Landing here without setting the flag left the
                        // recovery pass switched off and the segment that now holds those spans
                        // unread, which is the exact loss this pass exists to prevent.
                        //
                        // A false positive is nearly free: the pass only looks at segments that
                        // were not in this request's snapshot, so with no replacement to find it
                        // costs one set comparison.
                        var fault = MeetTraceReadFault(seg, ex);
                        lock (coldGate) (faults ??= []).Add((seg, fault));
                        return null;
                    }
                    finally { gate.Release(); }
                }, ct);
            }

            foreach (var t in tasks)
                if (await t.ConfigureAwait(false) is { } part)
                    cold.AddRange(part);
        }

        // ── THE SNAPSHOT THAT WAS OVERTAKEN ──────────────────────────────────────
        //
        // A VANISHED SEGMENT MAY HAVE BEEN REPLACED RATHER THAN DELETED, and until this the
        // difference was invisible. This walk takes one snapshot of _coldSegments and keeps it for
        // the whole request; compaction publishes the merged segment and unlinks its sources, so a
        // request that started first reads paths that no longer exist and never hears about the
        // file that now holds those spans. Every source contributes nothing, the replacement is not
        // in the list, and the trace comes back short — HTTP 200, no exception, no log line. Older
        // than the trace-id index and reproducible without it; the note above the scan called it
        // "skipped (and healed out of the snapshot)", which described the bookkeeping and not the
        // answer.
        //
        // Retention looks identical from here and needs no repair: its segments are deleted, not
        // replaced, so nothing new appears and this pass finds nothing to do.
        //
        // BOUNDED BY CONSTRUCTION rather than by a retry count. It runs only when a file actually
        // vanished, and it reads only segments that were NOT in the original snapshot — which can
        // only be what flushes and compactions published during this one request, a handful at
        // worst. A second overtaking during the recovery pass is left alone deliberately: the loss
        // it could cause is one more compaction deep and the next request answers in full, whereas
        // looping here would put an unbounded amount of work behind an event the caller cannot see.
        if (faults is not null)
        {
            var now = _coldSegments;
            var scanned = new HashSet<string>(segs.Length, StringComparer.Ordinal);
            foreach (var s in segs) scanned.Add(s.FilePath);

            List<SpanSegmentInfo>? appeared = null;
            foreach (var s in now)
                if (!scanned.Contains(s.FilePath)) (appeared ??= new List<SpanSegmentInfo>()).Add(s);

            foreach (var (segment, fault) in faults) report.Missed(GapOf(segment, fault, now));

            if (appeared is not null)
            {
                _logger.LogDebug(
                    "Trace lookup: {Gone} segment(s) of the snapshot were replaced mid-request; "
                  + "consulting the {New} segment(s) that appeared since", faults.Count, appeared.Count);

                // THE SAME RULE AS THE MAIN PASS, ON A FRESH ANSWER. The first version of this
                // skipped nothing, on the reasoning that "skipping is what got us here" — which
                // conflated two different skips. What lost the trace was skipping on a STALE
                // snapshot; skipping on an answer taken right here, from runs read right here, is
                // exactly as sound as the decision thirty lines up and rests on the same two
                // halves. Without it every appeared segment that does NOT hold the trace was read
                // end to end — for v4 a walk over every block of the file — to learn what one
                // bloom probe already knew.
                //
                // AND THE GUARD IS ON THE ANSWER, NOT ON THE SEGMENT ID. `default(TraceIndexAnswer)`
                // has a null Hits, and a non-zero SegmentId says nothing about whether any run is
                // open: ids are handed out unconditionally by the flush and the compaction, while
                // runs are not written at all when the index is switched off. So on an engine
                // started with Ameto:Traces:IndexEnabled=false — the documented operator rollback,
                // whose whole promise is that it costs speed and nothing else — a compaction
                // completing inside a request reached this loop with `late.Hits` null and threw a
                // NullReferenceException out of GetTraceAsync, past a try that starts below it,
                // into the pipeline as a 500. A repair written to stop a silently short answer
                // turned it into a crash in exactly the configuration reached by someone already
                // worried about short answers.
                bool useLate = _index.HasRuns;
                var  coveredLate = useLate ? _manifest.CoverageSnapshot() : null;
                var  late = useLate ? _index.Lookup(traceId) : default;

                foreach (var s in appeared)
                {
                    List<uint>? known = null;
                    if (useLate && s.SegmentId != 0
                        && coveredLate!.Contains(s.SegmentId)
                        && late.AnsweredFor?.Contains(s.SegmentId) == true
                        && late.Unanswerable?.Contains(s.SegmentId) != true)
                    {
                        foreach (var h in late.Hits)
                            if (h.SegmentId == s.SegmentId) (known ??= new List<uint>()).AddRange(h.Offsets);

                        if (known is null) { skipped++; continue; }
                    }

                    opened++;
                    try
                    {
                        _traceSegmentOpeningForTest?.Invoke(s);
                        var walk = SpanReader.ReadTraceAsync(s.FilePath, traceId, known, maxSpans, report, ct);
                        await foreach (var r in walk.ConfigureAwait(false))
                            (cold ??= new List<SpanRecord>()).Add(r);
                        if (cold?.Count > maxSpans) KeepEarliest(cold, maxSpans, report);
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex)
                    {
                        // The second overtaking the note above leaves alone — left alone, and said: there is no
                        // third pass, and the next read finds what replaced this file too.
                        report.Missed(IsPermanentFault(MeetTraceReadFault(s, ex)) ? TraceReadGaps.Unreadable : TraceReadGaps.Retry);
                    }
                }
            }
        }

        SegmentsOpenedByLastTraceLookup  = opened;
        SegmentsSkippedByLastTraceLookup = skipped;

        // ── ONE ORDERED SEQUENCE, ACROSS BOTH TIERS ───────────────────────────────
        //
        // ITraceProvider.GetTraceAsync promises spans "ordered by StartTimeUnixNano", and this
        // method used to sort each tier and then CONCATENATE them: every hot span, then every
        // cold one. The hot tier holds the NEWEST spans by construction, so any trace straddling
        // the two came back inverted — measured through GET /api/traces/{id} on a seven-span
        // trace with five flushed and two still hot: hot(+20 ms), hot(+21 ms), then cold(+1),
        // (+3), (+5), (+12), (+14). The waterfall renders what it is handed, so the root arrived
        // last and the trace drew upside down.
        //
        // Sorting the union is not a new cost: the cold fan-out already buffers every matching
        // span before the first of them is yielded, and the hot list is rooted for the whole
        // call, so the peak was always one trace either way. What it does change is WHEN the
        // first span is handed over — after the cold reads rather than before them. That is the
        // price of the contract; a caller that wanted the hot spans early would have to be
        // willing to sort, and both callers here (the detail view and the flamegraph) collect
        // everything before drawing anything.
        //
        // WHICH COPY SURVIVES, decided where it can actually be decided. This comment used to say
        // that "OrderBy is a STABLE sort and the hot spans are added first, so the HOT copy is the
        // one that survives the dedupe below" — and the dedupe runs AFTER the sort, so what
        // actually survived was the EARLIER-STARTING copy, whichever tier it came from. Measured
        // through the endpoint: a cold copy of span S at +1 ms and a hot copy of the same id at
        // +30 ms returned the COLD one. Stability orders EQUAL keys; it says nothing about two
        // records with different start times, which is exactly the pair a re-written span is.
        //
        // The hot copy is the one to keep. Both duplicate sources — the flush handover and a WAL
        // replay putting back spans a segment already holds — put the ENGINE'S MOST RECENT view of
        // the span in the hot tier, so the cold copy is the stale one by construction.
        //
        // So the dedupe runs FIRST, over the concatenation in tier order, and the sort runs on the
        // survivors. That also makes the sort cheaper by whatever the duplicates were.
        var ordered = hotResults;
        if (cold is { Count: > 0 })
        {
            if (ordered is null) ordered = cold;
            else                 ordered.AddRange(cold);
        }
        if (ordered is null)
        {
            // Nothing found: the trace may be in whatever the store cannot read, wherever that is.
            if (LossOverlaps(unreadable, long.MinValue, long.MaxValue)) report.Missed(TraceReadGaps.Unreadable);
            yield break;
        }

        // In place, front-to-back, which is hot-then-cold: List.RemoveAll visits in index order,
        // so the first copy of each span id is the one `seen` admits. `ordered` is always a list
        // this method built (hotResults or cold), never a caller's.
        ordered.RemoveAll(r => !r.SpanId.IsEmpty && !seen.Add(r.SpanId.RawValue));

        // SORTED IN PLACE, because OrderBy cannot. Enumerating an OrderedEnumerable copies the
        // whole list into a Buffer<T>, builds a long[] of keys and an int[] index map, and hands
        // back an iterator — three throwaway arrays per request, and past about ten thousand spans
        // the key array alone clears the 85 KB LOH threshold. That is the exact allocation shape
        // the rest of this branch exists to remove; leaving it on the detail-view path while
        // rewriting the list path for it would be answering the measurement selectively.
        //
        // The list is a list this method built (hotResults or cold, never a caller's), so it can
        // be reordered. Stability is not lost either: the RemoveAll above already left one record
        // per span id, and two records with different start times were never equal keys.
        ordered.Sort(static (a, b) => a.StartTimeUnixNano.CompareTo(b.StartTimeUnixNano));
        if (ordered.Count > maxSpans)
        {
            ordered.RemoveRange(maxSpans, ordered.Count - maxSpans);
            report.Missed(TraceReadGaps.Limit);
        }

        // WHAT THE STORE KNOWS IT CANNOT READ, WHERE THIS TRACE WAS. A file lost on an earlier request, or one
        // startup left out, is in no snapshot, so nothing above could meet it. It concerns this trace when its
        // range of starts reaches into the trace's own time: from its first start to its last END, because a file
        // holding only later spans of it holds its root too — a root is exported last, and starts first.
        long first = ordered[0].StartTimeUnixNano, last = first;
        foreach (var r in ordered) last = Math.Max(last, EndOf(r));
        if (LossOverlaps(unreadable, first, last)) report.Missed(TraceReadGaps.Unreadable);

        foreach (var r in ordered)
            yield return r;
    }

    /// <summary>
    /// Test seam: a read by id is opening a cold segment — what it throws, the open threw. As
    /// <see cref="_scanSegmentOpeningForTest"/> is for the span scan.
    /// </summary>
    internal Action<SpanSegmentInfo>? _traceSegmentOpeningForTest;

    /// <summary>When a span ended; its start when its duration is negative or runs past the last nanosecond there is.</summary>
    internal static long EndOf(SpanRecord s) => EndOf(s.StartTimeUnixNano, s.DurationNanos);

    internal static long EndOf(long start, long duration) =>
        duration > 0 && start <= long.MaxValue - duration ? start + duration : start;

    /// <summary>
    /// Whether data the store cannot read — left out at startup (<paramref name="unreadable"/>, as it was when the
    /// read began), or lost since — reaches into <c>[fromNano, toNano]</c>. The lost ranges are asked as they are
    /// NOW: a reader that finds a file gone records its range before it takes the segment out of the snapshot, so what
    /// this read's snapshot lacks is recorded.
    /// </summary>
    private bool LossOverlaps(UnreadableRegionLog.Captured unreadable, long fromNano, long toNano) =>
        _coldTierIncomplete || unreadable.Overlaps(fromNano, toNano) || _vanished.Overlaps(fromNano, toNano);

    /// <summary>The verdict on a segment a read by id could not read, logged.</summary>
    private ColdReadFault MeetTraceReadFault(SpanSegmentInfo seg, Exception ex)
    {
        if (ex is FileNotFoundException) return MeetMissingSegmentFile(seg);
        if (ex is DirectoryNotFoundException)
        {
            _logger.LogWarning(ex,
                "Trace lookup: could not reach segment {File} — the data directory is not " +
                "there; the segment stays in the snapshot", seg.FilePath);
            return ColdReadFault.Transient;
        }
        return ClassifyReadFailure(ex, "Trace lookup", seg.FilePath);
    }

    /// <summary>
    /// What a segment the first pass could not read leaves its caller without, once the segments that appeared
    /// since are read too. <paramref name="now"/> is the snapshot those were taken from.
    /// <list type="bullet">
    ///   <item>Damaged or gone: its spans, for good.</item>
    ///   <item>Handed over — merged, or expired: nothing. What replaced it is in <paramref name="now"/>.</item>
    ///   <item>Refused for the moment: its spans, until the next read — unless it is no longer listed. Then the
    ///   refusal was a handover seen from the other side (a file being deleted refuses to open on Windows), and
    ///   its replacement has been read.</item>
    /// </list>
    /// </summary>
    private static TraceReadGaps GapOf(SpanSegmentInfo segment, ColdReadFault fault, SpanSegmentInfo[] now) =>
        IsPermanentFault(fault)                                                 ? TraceReadGaps.Unreadable
      : fault == ColdReadFault.Transient && IsListed(segment, now)              ? TraceReadGaps.Retry
      :                                                                          TraceReadGaps.None;

    /// <summary>Whether a snapshot still lists the segment's file — by its path: a listed segment may be described anew.</summary>
    private static bool IsListed(SpanSegmentInfo segment, SpanSegmentInfo[] now)
    {
        foreach (var s in now)
            if (string.Equals(s.FilePath, segment.FilePath, StringComparison.Ordinal)) return true;
        return false;
    }

    /// <summary>
    /// Cuts <paramref name="spans"/> to the <paramref name="max"/> earliest, one copy of each, and says so when any
    /// is left out. Copies go first: a trace a crash left in two files must not count twice against its limit.
    /// </summary>
    private static void KeepEarliest(List<SpanRecord> spans, int max, TraceReadReport report)
    {
        var ids = new HashSet<ulong>(spans.Count);
        spans.RemoveAll(s => !s.SpanId.IsEmpty && !ids.Add(s.SpanId.RawValue));
        if (spans.Count <= max) return;
        // By start, then by id: the files' parts arrive in any order, and the cut must not depend on it.
        spans.Sort(static (a, b) =>
        {
            int byStart = a.StartTimeUnixNano.CompareTo(b.StartTimeUnixNano);
            return byStart != 0 ? byStart : a.SpanId.RawValue.CompareTo(b.SpanId.RawValue);
        });
        spans.RemoveRange(max, spans.Count - max);
        report.Missed(TraceReadGaps.Limit);
    }

    /// <summary>
    /// The one way a new <see cref="_coldSegments"/> array is built: sorted by MaxStartNano
    /// DESCENDING, which every reader then relies on and none of them re-establishes. Filtering
    /// an already-sorted array preserves the order, so removals (self-heal, retention,
    /// compaction's drop list) do not need this.
    /// </summary>
    private static SpanSegmentInfo[] SortedByMaxStartDesc(List<SpanSegmentInfo> segs)
    {
        var arr = segs.ToArray();
        Array.Sort(arr, static (a, b) => b.MaxStartNano.CompareTo(a.MaxStartNano));
        return arr;
    }

    /// <summary>
    /// Drops a segment whose file no longer exists from the snapshot — and remembers the range it
    /// covered IF, and only if, the file was gone for a reason the engine did not choose.
    ///
    /// <para>THE REMOVAL IS WHAT COSTS THE FAULT ITS SECOND SIGHTING. Once this segment is out of
    /// <c>_coldSegments</c>, no later read can open it, fail on it, or report the hole it leaves;
    /// the request that got here is the only one that will ever know. That is why the range goes
    /// into <see cref="_vanished"/>, and why the removal still happens — a segment left in the
    /// snapshot to keep re-announcing itself would fail every page of every stream for ever.</para>
    ///
    /// <para>TELLING A LOSS FROM A HANDOVER, which is the whole judgement in this method and the
    /// case that decides whether the record is useful or noise. Compaction writes its merged
    /// output, SWAPS THE SNAPSHOT, and only then unlinks its sources; retention removes and then
    /// deletes in the same order. So a source's absence from the CURRENT snapshot is the engine's
    /// own signed statement that it retired the file on purpose and that the data is either in the
    /// replacement or deliberately expired. A reader tripping over such a file has raced a healthy
    /// server, and on an install that compacts every hour that race is the common case: recording
    /// it would have this server reporting truncation over its own compaction window for ever —
    /// the same false statement as the silent <c>done</c>, told the other way round.</para>
    ///
    /// <para>A segment that is STILL LISTED when its file turns out to be missing is the other
    /// story entirely. Nothing in the engine retired it, so nothing wrote a replacement: the file
    /// was removed by something outside — an operator clearing space, a half-restored backup, a
    /// volume that dropped writes — and the spans it held are not anywhere. That is the case worth
    /// a permanent record, and it is the case this test admits.</para>
    ///
    /// <para>The presence test and the removal are ONE operation under the write lock, so two
    /// readers meeting the same dead file cannot both conclude they were first.</para>
    ///
    /// <para>THE VERDICT IS RETURNED, not just acted on, and that is what the callers were missing.
    /// This method decided the question correctly for the MEMORY and then told nobody, so each
    /// caller set its own per-request fault bit unconditionally: a request that raced a healthy
    /// compaction recorded nothing (<c>regions=0</c>, right) and still reported a data loss
    /// (<c>Unreadable=true</c>, wrong). Measured over 60 concurrent list/compaction races on an
    /// undamaged server, 1 request came back that way — about 1.7% of requests overlapping a
    /// compaction pass, each one a red "deleted or damaged" banner and a frozen list.</para>
    /// </summary>
    /// <returns>
    /// TRUE when this was a genuine LOSS — the segment was still listed, so nothing in the engine
    /// retired it and the range has been recorded. FALSE when it was a HANDOVER: compaction or
    /// retention had already replaced or expired the file, the data is in the replacement or
    /// deliberately gone, and the only thing the caller may conclude is that IT did not read those
    /// rows — which is a floor, not a fault.
    /// </returns>
    private bool RemoveColdSegment(SpanSegmentInfo seg)
    {
        bool wasListed;
        _lock.EnterWriteLock();
        try
        {
            var next  = Array.FindAll(_coldSegments, s => !ReferenceEquals(s, seg));
            wasListed = next.Length != _coldSegments.Length;
            if (wasListed)
            {
                // RECORDED FIRST. A read that takes the snapshot without the segment, or meets its file gone and finds
                // it unlisted, asks these for the loss — and would take a trace with a part missing for a whole one.
                _vanished.Record(seg.MinStartNano, seg.MaxStartNano);
                _vanished.RecordPath(seg.FilePath);
                _coldSegments = next;
            }
        }
        finally { _lock.ExitWriteLock(); }

        if (!wasListed)
        {
            // Already retired by compaction or retention (or by another reader that met the same
            // fault first and recorded it). Debug, not Warning: on a compacting server this is
            // ordinary, and a warning per race trains operators to ignore the level that carries
            // the real one.
            _logger.LogDebug(
                "Cold span segment {File} was already retired before a reader met its missing file — " +
                "compaction or retention handover, not a loss", seg.FilePath);
            return false;
        }

        _logger.LogWarning(
            "Cold span segment {File} vanished from disk — removed from the segment list; reads " +
            "over [{MinNano}, {MaxNano}] will report truncation until retention passes that range",
            seg.FilePath, seg.MinStartNano, seg.MaxStartNano);
        return true;
    }

    /// <summary>
    /// WHAT A COLD WALK IS ALLOWED TO CONCLUDE ABOUT A SEGMENT IT COULD NOT READ. Three of the
    /// engine's walks meet these faults and each used to classify them slightly differently; the
    /// verdicts are named here so they cannot drift apart again.
    /// </summary>
    internal enum ColdReadFault
    {
        /// <summary>
        /// Compaction or retention had already retired the file. NOTHING IS LOST — the rows are in
        /// the replacement, or were expired on purpose — but this walk was holding the older
        /// snapshot and did not read them, so it owes the caller a floor and nothing else.
        /// </summary>
        Handover,

        /// <summary>
        /// The file is gone and the engine did not retire it: an operator clearing space, a
        /// half-restored backup, a volume that dropped writes. The spans are not anywhere, the
        /// range is now in <see cref="_vanished"/>, and this is the one verdict that is permanent.
        /// </summary>
        Lost,

        /// <summary>
        /// The read could not REACH the file this time — the data directory itself was not there.
        /// Says nothing whatever about whether the data exists, so it records no range and drops
        /// no segment: the next request tries again and, when the mount is back, succeeds.
        /// </summary>
        Transient,

        /// <summary>
        /// The file is present and will not parse. It stays in the snapshot deliberately (removing
        /// a file that still exists is compaction's and retention's decision, never a read's), so
        /// it fails again on every page — which is what keeps the window from ever being reported
        /// as read out.
        /// </summary>
        Corrupt,
    }

    /// <summary>
    /// Classifies a cold segment whose FILE turned out to be missing, and performs the snapshot
    /// heal when that is the right answer.
    ///
    /// <para>A DIRECTORY THAT IS MISSING IS NOT THE SAME EVIDENCE AS A FILE THAT IS MISSING WHILE
    /// ITS DIRECTORY IS INTACT, and collapsing the two is what made a mount blip permanent. The
    /// engine unlinks its own files, so a gone file inside a live directory has exactly two
    /// stories and <see cref="RemoveColdSegment"/> tells them apart. A gone DIRECTORY has neither
    /// story behind it: no engine path removes the data directory, so its absence is the mount, not
    /// the data. Measured on an engine rooted at a junction — 100 rows over 2 segments healthy,
    /// then the junction deleted for ONE request and immediately re-created with every .trc still
    /// present: rows=0, Unreadable=true, segs=0, regions=2, and it stayed that way, because
    /// LoadColdSegments runs once at startup and nothing rescans. A bind-mount, SMB or iSCSI blip
    /// cost the whole cold tier for the life of the process and claimed a data loss that had not
    /// happened.</para>
    /// </summary>
    internal ColdReadFault MeetMissingSegmentFile(SpanSegmentInfo seg)
    {
        // Probed rather than assumed, because this runs on the path that has just failed: if the
        // directory is not there, the file's absence is not evidence about the file at all.
        try
        {
            if (!Directory.Exists(_dataDir))
            {
                _logger.LogWarning(
                    "Cold span segment {File} could not be reached — the data directory {Dir} is not " +
                    "there. Treated as a transient fault: the segment stays in the snapshot and the " +
                    "next request retries it", seg.FilePath, _dataDir);
                return ColdReadFault.Transient;
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not probe the data directory {Dir} — treating {File} as transient",
                _dataDir, seg.FilePath);
            return ColdReadFault.Transient;
        }

        // THE DIRECTORY IS THERE, BUT IS ANYTHING? A volume that has re-attached and not populated
        // yet answers Exists with a yes over an empty stub — a container restarted before its
        // volume binds, an NFS or SMB mount landing on the mountpoint underneath, a fresh disk in
        // the slot. Every listed segment is then "missing" at once, and classifying them Lost
        // drops the whole cold tier and writes a permanent claim that survives the data coming
        // back. Losing every segment in one instant is not how deletion behaves; it is how a mount
        // behaves. Erring to Transient here cannot hide anything either: the segments STAY in the
        // snapshot, so a directory that really is empty for ever keeps faulting and keeps
        // reporting, which is "ask me again", never "it is gone".
        // TWO SEGMENTS GONE AT ONCE AND NO SEGMENT FILE LEFT ANYWHERE — restored, after removing it
        // proved far worse than keeping it.
        //
        // I took it out on the reasoning that over-reporting a loss is the recoverable direction.
        // That reasoning does not hold HERE, and the measurement is what settles it: nothing
        // rescans the data directory (LoadColdSegments runs once, at startup), and retention ages
        // out the recorded REGION, not the removal from the snapshot. So a mount that flickers for
        // a tenth of a second — long enough for one request to trip over it — costs every segment
        // that request touched, permanently, and the only recovery is a process restart. Measured
        // against the previous commit: with the guard, rows=20 and a whole cold tier once the files
        // came back; without it, rows=0 Unreadable=True segs=0 across every later request and two
        // PruneAsync passes. On a forty-segment install one blip also blows straight through the
        // thirty-two-region cap, and coalescing then calls about four fifths of healthy time
        // unreadable — a banner that is always on is a banner nobody reads.
        //
        // So this errs rarely and the alternative errs constantly. What it costs is named rather
        // than hidden: a genuine wholesale delete is reported as truncation (Capped, "ask me
        // again") instead of loss, until a restart finds the files really gone. That is a worse
        // SENTENCE for a rare event; the removal was a worse OUTCOME for a common one.
        //
        // WHAT SEPARATES THE TWO CASES IS THE WAL, NOT A SEGMENT COUNT. The first version asked
        // for two or more listed segments, on the reasoning that losing everything at once is not
        // how deletion behaves — but with ONE cold segment "everything at once" and "that file was
        // deleted" are the same observation, so the guard simply did not apply. Measured on a
        // single-segment install, which is what a quiet stand plus the hourly CompactSmallSegments
        // converges to: a 0.1s mount blip gave rows=0 Unreadable=True permanently, and after one
        // retention pass rows=0 Unreadable=FALSE regions=0 over twenty rows still on the disk —
        // the exact silent under-report this branch is named for, reachable by a flickering mount.
        //
        // spans.wal answers the question the count was standing in for. It is opened at
        // construction and removed only by an explicit reset, so this process holding a handle to
        // it means the file is in the directory; if the directory no longer has it, the directory
        // is not the one we opened. Nothing ordinary — retention, compaction, an operator deleting
        // a segment — can take it away. And erring here is still the recoverable direction: the
        // segments STAY in the snapshot, so a directory that really is empty keeps faulting and
        // keeps reporting, which is "ask me again", never "it is gone".
        if (NoSegmentFilesLeft(_dataDir) && !WalFileStillThere())
        {
            _logger.LogWarning(
                "Neither a segment file nor the engine's own spans.wal is left under {Dir} while " +
                "{Count} cold segment(s) are still listed — treating {File} as an unpopulated " +
                "volume rather than a deletion; the snapshot is kept and the next request retries",
                _dataDir, _coldSegments.Length, seg.FilePath);
            return ColdReadFault.Transient;
        }

        if (RemoveColdSegment(seg)) return ColdReadFault.Lost;

        // NOT LISTED — which usually means the engine retired it itself, and a compaction handover
        // is a healthy server's own work rather than a loss. But two readers can meet the same
        // genuinely deleted file, and RemoveColdSegment is atomic, so exactly one of them wins the
        // removal and the loser lands here. The memory settles which case this is.
        //
        // BY PATH, NOT BY TIME RANGE. The first version asked whether the segment's span OVERLAPPED
        // a recorded loss — and cold segments overlap in time by design, as comments throughout this
        // file say, so it could not tell the file somebody just lost from a different file in the
        // same hour. Measured: after one real loss, the very next ordinary handover in that band
        // came back Lost instead of Handover, and a completely healthy server showed a red
        // deleted-or-damaged banner for the whole retention TTL.
        if (_vanished.WasLost(seg.FilePath)) return ColdReadFault.Lost;

        return ColdReadFault.Handover;
    }

    /// <summary>
    /// The engine's own write-ahead log, inside the data directory. It is opened OpenOrCreate at
    /// construction and removed only by an explicit reset, so while this process is alive the file
    /// IS THERE — which makes its absence evidence about the directory rather than about any
    /// segment. See <see cref="MeetMissingSegmentFile"/>.
    /// </summary>
    private readonly string _walPath;

    /// <summary>
    /// Time the whole load may spend waiting on busy files, TOTAL. Per-file retries looked cheap
    /// and are not: at six hundred milliseconds each, forty segments inside a backup window parks
    /// startup for twenty-four seconds with the cold tier unavailable throughout.
    /// </summary>
    private static readonly TimeSpan LoadRetryBudget = TimeSpan.FromSeconds(2);
    private long _loadRetryUsedTicks;

    /// <summary>
    /// The segment with its file's length on disk — the floor <see cref="EstimatedSegmentBytes"/>
    /// prices an unweighed segment by. A stat that fails (the file just went) leaves it 0, which is
    /// the count estimate alone, as before.
    /// </summary>
    private static SpanSegmentInfo WithFileLength(SpanSegmentInfo info)
    {
        try { return info.WithFileBytes(new FileInfo(info.FilePath).Length); }
        catch (IOException)                 { return info; }
        catch (UnauthorizedAccessException) { return info; }
    }

    /// <summary>
    /// More chances for a segment whose file was busy rather than broken: its info, or null with the
    /// failure of the LAST attempt — which the caller classifies the way it classified the first
    /// (#119 review). It used to swallow every failure and answer null, and the caller raised the
    /// short-tier flags for whatever the null hid: a file gone by the retry, or one whose bytes the
    /// reader now refused. A failure no wait can change — gone, or content — ends the retries at
    /// once. With the load's retry budget spent there is no attempt, and the last failure is
    /// <paramref name="first"/>.
    /// </summary>
    private (SpanSegmentInfo? Info, Exception LastFailure) RetryReadSegmentInfo(string file, Exception first)
    {
        Exception last = first;
        for (int attempt = 1; attempt <= 3; attempt++)
        {
            if (_loadRetryUsedTicks >= LoadRetryBudget.Ticks) break;
            var waited = TimeSpan.FromMilliseconds(100 * attempt);
            _loadRetryUsedTicks += waited.Ticks;
            Thread.Sleep(waited);
            try
            {
                var info = ReadColdSegmentInfo(file);
                _logger.LogWarning(
                    "Cold segment {File} was busy at startup and read on attempt {Attempt}", file, attempt + 1);
                return (info, last);
            }
            catch (Exception ex)
            {
                last = ex;
                if (ex is FileNotFoundException or NewerSpanFormatException || FileBounds.DescribesContent(ex))
                    break;   // gone is gone; damage is damage; the future stays the future
            }
        }
        return (null, last);
    }

    /// <summary>
    /// Whether the log this engine opened is still in the data directory, asked only once the listing has
    /// found no segment file at all (<see cref="MeetMissingSegmentFile"/>). There only when the file system
    /// says so: a look that FAILS answers false, and the guard then keeps the snapshot and asks again — the
    /// recoverable answer, as for a data directory that cannot be probed (above). With every segment file
    /// already reported gone, a log that cannot be looked at is no evidence that this is the directory the
    /// engine opened; answering true removed the segment and recorded a loss over a blip. (Its doc once said
    /// a probe failure answers true, "the same direction as NoSegmentFilesLeft" — but true is the road to
    /// the loss claim here, and File.Exists, which never throws, had in fact answered false; #138 item 7.)
    /// </summary>
    private bool WalFileStillThere() => FileLook.Of(_walPath) == FilePresence.There;

    /// <summary>
    /// Whether the directory holds no segment file at all. Probe failures answer FALSE — an I/O
    /// error is not evidence of absence, and answering TRUE would turn an unreadable mount into
    /// "keep retrying for ever" over data that may really be gone.
    /// </summary>
    private static bool NoSegmentFilesLeft(string dir)
    {
        try
        {
            // Disposed: FileSystemEnumerator holds a native find handle that only the finaliser
            // would release, on a path that runs once per faulted segment per page — exactly the
            // sick-storage moment when handles are scarce.
            using var it = Directory.EnumerateFiles(dir, "*.trc").GetEnumerator();
            return !it.MoveNext();
        }
        catch { return false; }
    }

    /// <summary>
    /// WHAT THE EXCEPTION ACTUALLY SAYS, rather than "anything I did not name is corruption".
    ///
    /// <para>Both cold walks used to end their catch chain by calling everything left
    /// <see cref="ColdReadFault.Corrupt"/>, which <see cref="IsPermanentFault"/> treats as
    /// permanent — so a red "deleted or damaged" claim, for the life of the record, was the answer
    /// to: a Windows sharing violation while an antivirus or a File.Move holds the .trc open; an
    /// <c>IOException "The specified network name is no longer available"</c> from an SMB or iSCSI
    /// blip, which is how a mount blip presents AT THE FILE LEVEL and therefore never reaches the
    /// directory probe; handle exhaustion under GetTraceAsync's eight-way fan-out; and an
    /// <c>UnauthorizedAccessException</c> while a container volume remounts. Before the fault bit
    /// existed all of these were reported as truncation, which is what they are.</para>
    ///
    /// <para>Corruption is a claim about CONTENT, so only the exceptions that describe content
    /// earn it. Note the in-repo trigger for getting this wrong: SpanReader's own MaxBlockBytes
    /// throws <see cref="InvalidDataException"/> on a segment holding a block over 64 MB — a file
    /// this engine could have written — so that one really is about the file, and really is
    /// permanent until someone rewrites it.</para>
    ///
    /// <para>WHAT COMES NEXT IS THE CALLER'S TO SAY (#194 round 3). A request leaves the segment in its
    /// snapshot, and the next request reads it again; the startup scan (<paramref name="byTheScan"/>) holds it
    /// in no snapshot — it tries the file again at once and defers what those tries leave unread
    /// (<see cref="ScanColdSegments"/>). The scan said a request's words, and since #194 round 2 it says them
    /// at every start of a link whose target is gone.</para>
    /// </summary>
    private ColdReadFault ClassifyReadFailure(Exception ex, string what, string filePath, bool byTheScan = false)
    {
        bool content = FileBounds.DescribesContent(ex);

        if (content)
        {
            _logger.LogWarning(ex, "{What}: segment {File} will not parse — treated as damaged", what, filePath);
            return ColdReadFault.Corrupt;
        }

        if (byTheScan)
            _logger.LogWarning(ex,
                "{What}: segment {File} could not be read right now — treated as transient: the startup scan " +
                "tries it again at once, and a file those tries leave unread — not found gone, damaged or in a " +
                "newer format — is deferred and tried again in the background", what, filePath);
        else
            _logger.LogWarning(ex,
                "{What}: segment {File} could not be read right now — treated as transient, the segment " +
                "stays in the snapshot and the next request retries it", what, filePath);
        return ColdReadFault.Transient;
    }

    /// <summary>
    /// True when this verdict means rows are MISSING AND NOTHING WILL BRING THEM BACK — the only
    /// two that may raise a page's <c>Unreadable</c> bit and the red banner behind it. A handover
    /// is a healthy server's own compaction; a transient fault is answered by the next request.
    /// Both of those are floors: "ask me again", not "it is gone".
    /// </summary>
    private static bool IsPermanentFault(ColdReadFault fault) =>
        fault is ColdReadFault.Lost or ColdReadFault.Corrupt;

    public async IAsyncEnumerable<SpanRecord> SearchSpansAsync(
        DateTimeOffset?   from             = null,
        DateTimeOffset?   to               = null,
        string?           serviceName      = null,
        string?           spanName         = null,
        SpanStatusCode?   status           = null,
        long?             minDurationNanos = null,
        long?             maxDurationNanos = null,
        short?            httpStatusCode   = null,
        int               limit            = 200,
        IReadOnlyList<AttrHint>? attrHints = null,
        bool              rootOnly         = false,
        SpanScanFloor?    scanFloor        = null,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
    {
        if (!TryEnterEngine()) yield break;
        try
        {
            await foreach (var s in SearchSpansCoreAsync(from, to, serviceName, spanName, status,
                                                         minDurationNanos, maxDurationNanos,
                                                         httpStatusCode, limit, attrHints,
                                                         rootOnly, scanFloor, ct).ConfigureAwait(false))
                yield return s;
        }
        finally { ExitEngine(); }
    }

    /// <summary>
    /// How many spans a span search hands over between two looks at its caller's token, over the hot
    /// tier and over a segment's matches. A TraceQL caller asks at every span it matches; this is for
    /// the spans it only collects, and for a caller that does not ask.
    /// </summary>
    internal const int CancelStride = 256;

    private async IAsyncEnumerable<SpanRecord> SearchSpansCoreAsync(
        DateTimeOffset?   from,
        DateTimeOffset?   to,
        string?           serviceName,
        string?           spanName,
        SpanStatusCode?   status,
        long?             minDurationNanos,
        long?             maxDurationNanos,
        short?            httpStatusCode,
        int               limit,
        IReadOnlyList<AttrHint>? attrHints,
        bool              rootOnly,
        SpanScanFloor?    scanFloor,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        long fromNano = from.HasValue ? from.Value.ToUnixTimeMilliseconds() * 1_000_000L : long.MinValue;
        long toNano   = to.HasValue   ? to.Value.ToUnixTimeMilliseconds()   * 1_000_000L : long.MaxValue;

        // A SEGMENT THIS WINDOW LOST ON SOME EARLIER REQUEST. The catch below removes a vanished
        // file from the snapshot, so this scan will not find it, will not fail on it, and would
        // report a window it read out in full — for every request after the one that discovered
        // the fault. Asserted HERE, at the top, because this method leaves through half a dozen
        // `yield break`s and the statement is true on all of them. Bit only, no floor: see
        // SpanScanFloor.MetUnreadableRegion.
        // A segment this window lost on an earlier request, OR a segment startup could not load at
        // all. The second is told by the window its file claims (_unreadable), or — when nothing
        // names one — for every window there is, which is the honest reading of "part of the cold
        // tier is not here" (_coldTierIncomplete). Asked BEFORE the snapshot below is taken: a
        // deferred segment is published first and its range removed after, so a read that finds no
        // range here finds the segment there.
        if (_coldTierIncomplete || _unreadable.Overlaps(fromNano, toNano) || _vanished.Overlaps(fromNano, toNano))
            scanFloor?.MetUnreadableRegion();

        int yielded = 0;

        // Same duplicate sources as GetTraceAsync, but results here cross traces, so the
        // identity is the pair. Every Add below sits on a path that yields, so this stays
        // bounded by `limit` — recording spans that were merely READ would put the match
        // count back into memory through this set after the segment buffer stopped doing it.
        var seen = new HashSet<(TraceId Trace, ulong Span)>();

        // Offers one span of a cold segment to a bounded top-K heap. `present` is the identity of
        // what is IN that heap right now. (The hot tier has its own walk with the same rules —
        // AdmitHot, beside SelectHotMatches.)
        //
        // A DUPLICATE MUST NOT COST A SLOT. The dedupe check used to happen on the way in
        // (against `seen`) while the recording happened on the way out, so two copies of one
        // (TraceId, SpanId) arriving inside a single tier or segment both entered the heap —
        // neither was in `seen` yet — and together evicted a distinct older span to make room.
        // The second copy was then discarded at the drain, and the tier yielded fewer than
        // `limit` DISTINCT spans although more existed. Both duplicate sources are ordinary:
        // the unflushed spans are the hot tier AND the in-flight flush snapshot, and a segment
        // can hold spans a WAL replay put back.
        //
        // `present` is bounded by the heap it mirrors (at most `limit`), never by what was read
        // — that is the unbounded growth 3fc5472 removed and it must not come back through here.
        //
        // RETURNS TRUE WHEN IT DROPPED A MATCH, which is the one thing a caller paging behind
        // this scan has to be told. A tier that evicted has decided nothing about anything below
        // the oldest span still in its heap, and a pager that is not told treats "the newest
        // `limit`" as "all of them".
        bool Admit(PriorityQueue<SpanRecord, long> top, HashSet<(TraceId Trace, ulong Span)> present, SpanRecord r)
        {
            var  id         = (r.TraceId, r.SpanId.RawValue);
            bool identified = !r.SpanId.IsEmpty;

            if (identified)
            {
                // Skipped while `seen` is empty — the same answer, one hash and one bucket lookup
                // cheaper.
                if (seen.Count > 0 && seen.Contains(id)) return false;   // yielded by an earlier tier or segment
                if (!present.Add(id))  return false;   // a second copy of something already in the heap
            }

            if (top.Count < limit) { top.Enqueue(r, r.StartTimeUnixNano); return false; }

            if (!top.TryPeek(out _, out long oldestKept) || r.StartTimeUnixNano <= oldestKept)
            {
                // Too old to make the cut — take the identity back out, or `present` would
                // outgrow the heap and start rejecting spans that are not in it.
                if (identified) present.Remove(id);
                return true;
            }

            var evicted = top.EnqueueDequeue(r, r.StartTimeUnixNano);
            if (!evicted.SpanId.IsEmpty) present.Remove((evicted.TraceId, evicted.SpanId.RawValue));
            return true;
        }

        // Hot tier plus any in-flight flush snapshot, newest first: the newest `limit` matches,
        // taken by a walk that runs AFTER the read lock and stops as soon as nothing it has not
        // read could still make the cut (#94). See SelectHotMatches.
        var candidates = SelectHotMatches(
            new SpanMatch(fromNano, toNano, serviceName, spanName, status, httpStatusCode,
                          minDurationNanos, maxDurationNanos, rootOnly),
            limit, out bool hotEvicted);

        // Every candidate is about to be recorded below: one allocation for all of them, not a
        // doubling per power of two — whose last step, at the 2 000 spans a TraceQL stream page
        // asks for, is an 87 KB array on the large-object heap.
        seen.EnsureCapacity(candidates.Count);

        // The cold list, walked BY INDEX because the floor below has to name the segment the walk
        // stopped BEFORE — which `OrderByDescending` in a foreach cannot say. Sorted by
        // MaxStartNano descending, so nothing in segments [i..] starts above
        // ordered[i].MaxStartNano: that is the whole basis of the floor.
        //
        // Taken AS IT IS. The order is an invariant of the field (see _coldSegments), maintained
        // where the array is built, so this no longer clones every segment on the box and re-sorts
        // it on every page of every stream.
        var ordered = _coldSegments;
        _searchSnapshotTakenForTest?.Invoke(ct);

        bool Relevant(SpanSegmentInfo s) =>
            s.MaxStartNano >= fromNano && s.MinStartNano <= toNano &&
            (serviceName is null || s.Services.Length == 0 ||
             Array.Exists(s.Services, x => x.Equals(serviceName, StringComparison.OrdinalIgnoreCase)));

        // The highest start time a segment the walk never opened could still hold inside the
        // window. Segments out of range, or without the requested service, are DECIDED rather
        // than skipped — they provably hold nothing this call would have returned.
        long UnvisitedCeiling(int fromIndex)
        {
            for (int j = fromIndex; j < ordered.Length; j++)
                if (Relevant(ordered[j])) return Math.Min(ordered[j].MaxStartNano, toNano);
            return long.MinValue;
        }

        // The tier held more matches than a page can carry, so everything below the oldest one
        // it kept is undecided — including spans the cold walk will never be reached to read.
        if (hotEvicted && candidates.Count > 0)
            scanFloor?.StoppedAbove(candidates[^1].StartTimeUnixNano);

        foreach (var r in candidates)
        {
            if (!r.SpanId.IsEmpty && !seen.Add((r.TraceId, r.SpanId.RawValue))) continue;
            if (yielded >= limit)
            {
                // Stopped ON this span: everything strictly above it was handed over, it was not.
                scanFloor?.StoppedAbove(r.StartTimeUnixNano);
                scanFloor?.StoppedAbove(UnvisitedCeiling(0));
                yield break;
            }
            yielded++;
            // The caller's token, every CancelStride spans handed over: the tier is in memory and
            // asks nothing else, and a caller that matches each span slowly may take minutes over it.
            if (yielded % CancelStride == 0) ct.ThrowIfCancellationRequested();
            yield return r;
        }

        if (yielded >= limit)
        {
            // The page filled exactly at the end of the tier — every cold segment is unread.
            scanFloor?.StoppedAbove(UnvisitedCeiling(0));
            yield break;
        }

        // Cold tier — segment-level service pre-filter, then block-level skip inside SpanReader
        for (int i = 0; i < ordered.Length; i++)
        {
            var seg = ordered[i];
            if (!Relevant(seg)) continue;

            ct.ThrowIfCancellationRequested();

            // Manual enumeration so a segment deleted/corrupted mid-scan skips the
            // segment (yield inside try-catch is not allowed by the language).
            // A segment's file is written oldest-first, so streaming it under a global span
            // cap kept the OLD side of whichever segment the cap landed in and dropped its
            // new side — the caller then sorted and truncated an already old-shifted pool,
            // and its "newest page" quietly was not.
            //
            // Fixed by ordering, but the first version of that fix buffered EVERY match in
            // the segment before yielding any — and a month-wide query on a busy service
            // matches far more than a page. A SpanRecord carries two strings and, whenever
            // the query touches an attribute (`.db.system = "mssql"`), a decoded attribute
            // dictionary: on the order of a kilobyte each. Several hundred thousand matches
            // is therefore several hundred megabytes, and a 512 MB server died on exactly
            // that shape of query.
            //
            // Only the newest `limit` of this segment can ever be yielded, so that is all
            // this keeps: a min-heap on start time, evicting its oldest once full. Memory
            // is O(limit) again — the ordering the fix was for, without the buffer it cost.
            _beforeColdSegmentRead?.Invoke(seg);

            var top      = new PriorityQueue<SpanRecord, long>();
            var present  = new HashSet<(TraceId Trace, ulong Span)>();
            bool evicted = false;
            ColdReadFault? segFault = null;
            await using var e = SpanReader.SearchAsync(
                seg.FilePath, fromNano, toNano,
                serviceName, spanName, status, httpStatusCode,
                minDurationNanos, maxDurationNanos, attrHints, rootOnly, ct).GetAsyncEnumerator(ct);
            while (true)
            {
                SpanRecord r;
                try
                {
                    if (!await e.MoveNextAsync().ConfigureAwait(false)) break;
                    r = e.Current;
                }
                catch (OperationCanceledException) { throw; }
                catch (FileNotFoundException)
                {
                    segFault = MeetMissingSegmentFile(seg);
                    break;
                }
                catch (DirectoryNotFoundException)
                {
                    // THE ASYMMETRY, CLOSED. This walk caught only FileNotFoundException, so a
                    // directory-level fault fell through to the generic catch below and reported
                    // itself as an unreadable segment — the same event the trace list was calling
                    // a permanent loss, described by the sibling walk as a corrupt file. Neither
                    // was right, and the two streams disagreed about one blip.
                    _logger.LogWarning(
                        "Span search: could not reach segment {File} — the data directory is not there. " +
                        "The segment stays in the snapshot for the next request", seg.FilePath);
                    segFault = ColdReadFault.Transient;
                    break;
                }
                catch (Exception ex)
                {
                    segFault = ClassifyReadFailure(ex, "Span search", seg.FilePath);
                    break;
                }
                // `seen` is still ADDED to at the yield below, never here: a span that loses its
                // place in the heap is never returned, and recording it would grow `seen` with
                // the match count rather than with the result — the same unbounded growth in the
                // other structure. Duplicates within THIS segment are held off by `present`,
                // which is bounded by the heap; see Admit.
                evicted |= Admit(top, present, r);
            }

            // The heap drains oldest-first; the caller wants newest-first.
            var segMatches = new List<SpanRecord>(top.Count);
            while (top.TryDequeue(out var kept, out _)) segMatches.Add(kept);
            segMatches.Reverse();

            // A file that vanished or would not parse was abandoned part-read, so nothing in it
            // was decided. Reported as truncation rather than swallowed: results missing because
            // a segment is corrupt are still results missing — and reported as a FAULT rather
            // than as a floor, because a vanished segment is removed from the snapshot by the
            // catch above and no later page can rediscover it. See TraceListPage.Unreadable.
            //
            // The FAULT half is now conditional, for the reason spelled out on the trace list's
            // copy of this decision: a handover and a mount blip stopped this scan without losing
            // anything, so they name a height and nothing more. StoppedAboveUnreadable sets both
            // at once, which is exactly why it may not be the unconditional call.
            if (segFault is { } fault)
            {
                long ceiling = Math.Min(seg.MaxStartNano, toNano);
                if (IsPermanentFault(fault)) scanFloor?.StoppedAboveUnreadable(ceiling);
                else                         scanFloor?.StoppedAbove(ceiling, SpanScanStop.Fault);
            }
            else if (evicted && segMatches.Count > 0)
                scanFloor?.StoppedAbove(segMatches[^1].StartTimeUnixNano);

            foreach (var r in segMatches)
            {
                if (!r.SpanId.IsEmpty && !seen.Add((r.TraceId, r.SpanId.RawValue))) continue;
                if (yielded >= limit)
                {
                    scanFloor?.StoppedAbove(r.StartTimeUnixNano);
                    scanFloor?.StoppedAbove(UnvisitedCeiling(i + 1));
                    yield break;
                }
                yielded++;
                // As over the hot tier: the segment's token check above is made before it is read,
                // not while its matches are handed over.
                if (yielded % CancelStride == 0) ct.ThrowIfCancellationRequested();
                yield return r;
            }

            if (yielded >= limit)
            {
                scanFloor?.StoppedAbove(UnvisitedCeiling(i + 1));
                yield break;
            }
        }
    }

    // ── Flush ─────────────────────────────────────────────────────────────────

    /// <summary>
    /// SYNCHRONOUSLY flushes the in-memory hot tier to a cold segment — waits out any
    /// in-flight background flush first, then runs the write on the calling thread.
    /// No-op when empty. Used on shutdown and by tests; the periodic path is
    /// <see cref="FlushIfDue"/>.
    /// </summary>
    internal void FlushHotTier()
    {
        // A heavy phase for its whole duration — it publishes a segment and commits the log,
        // which is precisely what the teardown must not free the lock underneath. Refused once
        // shutdown has begun: the teardown has already taken the final flush, and a second one
        // arriving from the drainer's own disposal (DI decides which of the two runs first) would
        // be racing it for the same tier.
        if (!TryBeginHeavyPhase()) return;
        try { FlushHotTierCore(); }
        finally { EndHeavyPhase(); }
    }

    private void FlushHotTierCore()
    {
        while (true)
        {
            Task? inflight;
            List<SpanRecord>?     snapshot   = null;
            TaskCompletionSource? inlineDone = null;
            int                   traces     = 0;
            _lock.EnterWriteLock();
            try
            {
                inflight = _flushTask;
                if (!_flushInProgress)
                {
                    if (_hotSpans.Count == 0) return;
                    // Publish the INLINE flush as the in-flight one as well. Without a task
                    // to wait on, a second caller (the drainer's dispose overlapping the
                    // engine's) saw _flushInProgress with _flushTask still null and spun the
                    // write lock flat out for the whole multi-second build.
                    // BUILT BEFORE THE SNAPSHOT IS TAKEN: allocated after it, a throw here left
                    // _flushInProgress set with no task to wait on and nothing to complete it —
                    // this very loop then spun on it for ever. See TakeSnapshotLocked.
                    var done   = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    traces     = _traceIdx.Count;
                    snapshot   = TakeSnapshotLocked();
                    inlineDone = done;
                    _flushTask = done.Task;
                }
            }
            finally { _lock.ExitWriteLock(); }

            if (snapshot is not null)
            {
                // On this thread — the caller wants it durable NOW.
                try     { CompleteFlush(snapshot, traces); }
                finally { inlineDone!.TrySetResult(); }
                return;
            }
            try { inflight?.Wait(); } catch { /* CompleteFlush logged it */ }
        }
    }

    /// <summary>
    /// Flushes only when the hot tier has earned a segment: enough spans to be worth the
    /// index build and compression AND old enough (<see cref="_hotFlushAge"/>), or old enough
    /// that it should become compactable and retention-eligible whatever its size
    /// (<see cref="MaxHotAge"/>). Called on <see cref="Ingestion.SpanDrainer"/>'s tick; spans that
    /// do not meet either bar stay in memory, durable through the WAL. A tier that reaches its
    /// byte budget or the span cap is flushed by the write path, without waiting for this.
    ///
    /// <para><b>THE AGE BAR IS WHAT KEEPS A SEGMENT A SEGMENT.</b> This used to flush any tier of
    /// <see cref="MinSegmentSpans"/> on every 30-second tick, so at a hundred spans a second —
    /// a modest production install — the tier never came near its budget: it wrote a ~3 000-span
    /// segment every 30 s, 120 an hour, each with its sort, LZ4-HC, four sidecars, an index run
    /// and an fsync, and every one of them a file the cold walks, the index and compaction then
    /// had to handle. Five minutes of the same traffic is one segment of ~30 000 spans.</para>
    /// </summary>
    internal void FlushIfDue()
    {
        _lock.EnterWriteLock();
        try
        {
            if (_hotSpans.Count == 0 || _hotSince is not { } since) return;
            var  age = FlushClockNow() - since;
            bool due = (_hotSpans.Count >= MinSegmentSpans && age >= _hotFlushAge)
                    || age >= MaxHotAge;
            if (due) TryStartFlushLocked();
        }
        finally { _lock.ExitWriteLock(); }
    }

    /// <summary>How old the hot tier must be before a due check writes it (<see cref="TracesOptions.HotTierFlushAge"/>).</summary>
    private readonly TimeSpan _hotFlushAge;

    /// <summary>Test seam: the clock <see cref="FlushIfDue"/> measures the tier's age against. Null: the wall clock.</summary>
    internal Func<DateTime>? _flushClockForTest;

    private DateTime FlushClockNow() => _flushClockForTest?.Invoke() ?? DateTime.UtcNow;

    /// <summary>
    /// Detaches the hot tier for a flush: the snapshot goes to the writer, a fresh list
    /// takes its place, and the WAL opens its two-generation window. Caller holds the
    /// write lock and MUST hand the snapshot to <see cref="CompleteFlush"/>.
    ///
    /// <para><b>NOTHING AFTER THE LOG OPENS ITS WINDOW MAY THROW</b> — every allocation the detach
    /// needs is made before <see cref="SpanWriteAheadLog.BeginFlush"/>, and after it there are only
    /// stores (<see cref="DetachTierLocked"/>). The name pool used to be built AFTER the window
    /// opened and the tier was detached, and an <see cref="OutOfMemoryException"/> there (the 512 MB
    /// stand runs a 384 MB heap hard limit, and has run out) left the snapshot referenced by
    /// nothing — up to 50 000 spans invisible to every query until a restart — and the window open
    /// for good: every later flush met "already open", so the tier and the log grew without bound.
    /// Allocated first, a failure leaves the tier and the log exactly where they were.</para>
    /// </summary>
    private List<SpanRecord> TakeSnapshotLocked()
    {
        var nextTier   = new List<SpanRecord>();
        var nextStarts = new SpanStartIndex(nextTier, _hotStarts);   // continues where this tier's left off
        var nextNames  = _pools.CreateNamePool();

        // The log opens its window only now, and first of the two: if BeginFlush throws, the tier
        // must still be where it was — detaching first would strand the snapshot with no flush to
        // carry it and no caller holding a reference.
        _wal.BeginFlush();
        return DetachTierLocked(nextTier, nextStarts, nextNames);
    }

    /// <summary>
    /// The detach itself, once the log's window is open: stores and a <c>Clear</c>, nothing that
    /// allocates or throws. <paramref name="nextTier"/>, its <paramref name="nextStarts"/> and
    /// <paramref name="nextNames"/> were built by the caller before the window opened. The snapshot
    /// takes its start index with it. Under _lock(write).
    /// </summary>
    private List<SpanRecord> DetachTierLocked(
        List<SpanRecord> nextTier, SpanStartIndex nextStarts, Ameto.Core.StringInternPool nextNames)
    {
        var snapshot = _hotSpans;
        _flushingStarts = _hotStarts;
        _hotSpans  = nextTier;
        _hotStarts = nextStarts;
        _traceIdx.Clear();
        _hotSince = null;
        _flushingBytes = _hotBytes;       // travels with the snapshot, back into the tier if it fails
        _hotBytes      = 0;
        // SHED ON FLUSH: the next tier interns into an empty name pool, so the pool never holds
        // more than one tier's distinct names. Safe at any moment — the tier stores the shared
        // instances, never pool indices, so nothing that was handed out can change meaning.
        _pools.InstallNames(nextNames);
        _flushInProgress = true;
        _flushingSpans   = snapshot;
        _unflushedGeneration++;           // the tier was swapped, not appended to: see AggregateKey
        return snapshot;
    }

    /// <summary>
    /// Test seam: the background flush task is about to be started, with the log's window already
    /// open and the tier not yet detached. Throwing from it is <c>Task.Start</c> failing — the
    /// thread pool's queue could not take the work item. Null in production.
    /// </summary>
    internal Action? _beforeFlushTaskStartForTest;

    /// <summary>
    /// Starts a background flush unless one is already running — or the engine is shutting
    /// down. <see cref="TryBeginHeavyPhase"/> is the FENCE that lets the teardown free the lock
    /// safely: without it a span arriving between the final drain and <c>_lock.Dispose()</c>
    /// could start a flush that publishes its segment and then faults trying to commit the WAL,
    /// leaving a segment on disk whose spans the log still replays — permanent duplicates.
    /// Spans refused here stay in the hot tier AND in the WAL, so the next start replays them.
    ///
    /// <para><b>A START THAT THROWS CHANGES NOTHING, AND GIVES ITS SLOT BACK.</b> The slot used to
    /// be released only from inside the task, so a throw before the task existed leaked one per
    /// attempt — and every due check and every hold over the threshold is an attempt — until the
    /// teardown spent its whole budget waiting for phases that would never end and left the engine
    /// frozen. Now everything that can fail runs while nothing has been touched: the next tier, its
    /// name pool and the task are built first; <c>BeginFlush</c> changes nothing when it throws; a
    /// task that cannot be started closes the window it opened (<c>AbandonFlush</c>, which leaves the
    /// log as a failed flush does: every entry still replays); and only a STARTED task is followed
    /// by the detach, which is stores alone. The task may begin while the detach is still running
    /// — it reads the snapshot list, which nothing appends to while this caller holds the write
    /// lock, and it touches the engine's fields only under that lock.</para>
    /// </summary>
    private void TryStartFlushLocked()
    {
        if (_flushInProgress || _hotSpans.Count == 0) return;
        // The slot is claimed BEFORE the tier is detached. Claimed after, there would be an
        // instant in which the spans are in neither tier and nothing counts the task that holds
        // them — the one state the teardown must never mistake for quiet.
        if (!TryBeginHeavyPhase()) return;
        bool started = false;
        try
        {
            var snapshot   = _hotSpans;
            int traces     = _traceIdx.Count;
            var nextTier   = new List<SpanRecord>();
            var nextStarts = new SpanStartIndex(nextTier, _hotStarts);   // continues where this tier's left off
            var nextNames  = _pools.CreateNamePool();
            var flush      = new Task(() =>
            {
                try     { CompleteFlush(snapshot, traces); }
                finally { EndHeavyPhase(); }
            }, TaskCreationOptions.DenyChildAttach);            // what Task.Run passes

            _wal.BeginFlush();
            try
            {
                _beforeFlushTaskStartForTest?.Invoke();
                flush.Start(TaskScheduler.Default);
            }
            catch
            {
                _wal.AbandonFlush();                            // flag-only, no I/O — fine under the lock
                throw;
            }
            started = true;                                     // the slot is the task's to release now

            DetachTierLocked(nextTier, nextStarts, nextNames);
            _flushTask = flush;
        }
        finally
        {
            if (!started) EndHeavyPhase();
        }
    }

    /// <summary>
    /// The heavy half of a flush, OFF the engine lock: builds the segment (sort, LZ4-HC,
    /// indexes, sidecars, fsync — see SpanWriter), then re-acquires only to publish and
    /// commit. On failure the snapshot returns to the hot tier — the WAL still holds
    /// every span of it (Abandon keeps its generation live), so nothing is lost and the
    /// next due-check retries.
    /// </summary>
    private void CompleteFlush(List<SpanRecord> snapshot, int traceCount)
    {
        SpanSegmentInfo? info    = null;
        Exception?       failure = null;

        // The writer hands over the trace-to-offsets map it built anyway. Taken from there rather
        // than read back out of the finished file, because an index derived from a second,
        // independent pass is an index that can disagree with the segment it describes.
        TraceIndexPairs? traceIndex = null;   // owned once handed over: released after its run is written
        bool registered = false;

        try
        {
            _beforeSegmentWrite?.Invoke();   // test seam: parks a flush mid-build
            // The guard is published as soon as the NAME exists, before the rename that makes
            // the file visible. Setting it from the return value happened after that rename, so
            // the startup cold scan could adopt the segment in between — while _flushingSpans
            // still held the same spans, which the stats, service-graph and volume paths add to
            // the cold tiers without de-duplicating. Narrow (microseconds, once per process) and
            // free to close.
            // Weighed while the spans are still at hand — the compaction planner prices this segment
            // by what it holds rather than by its span count — and the weight decides the LZ4 level
            // too: a flush the planner would never take is written at the merge level, since no
            // merge will rewrite it (FlushLevelFor); every other flush at the flush level.
            long weight = ReadBackBytesOf(CollectionsMarshal.AsSpan(snapshot));
            var  level  = FlushLevelFor(snapshot.Count, traceCount, weight, _mergeBudgetBytes, _streamingCompaction);
            info = SpanWriter.Write(_dataDir, snapshot,
                                    onNamed:      path => _publishingSegmentPath = path,
                                    // No index, no refs: a v4 flush then builds and sorts none at all.
                                    onTraceIndex: _indexEnabled ? pairs => traceIndex = pairs : null,
                                    version:      _segmentVersion,
                                    scratch:      _writeScratch,
                                    level:        level);
            info = info.WithWeight(weight);
        }
        catch (Exception ex) { failure = ex; }

        _publishingSegmentPath = info?.FilePath ?? _publishingSegmentPath;

        // NAMED AFTER THE RENAME, BEFORE THE SNAPSHOT SWAP. The file is durable by this point, so
        // an id recorded here always describes something that exists; and it is recorded before
        // any reader can see the segment, so no reader ever meets a segment the catalog has not
        // heard of. A crash between the two leaves a file the catalog does not name, which is the
        // ordinary adopt-on-load case that LoadColdSegments already has to handle for any segment
        // written before this catalog existed.
        //
        // Nothing here can fail the flush: the catalog is a convenience over the directory, and a
        // segment without an id is a segment read exactly as it was read before ids existed.
        if (info is { } named)
        {
            try
            {
                _beforeCatalogRegistrationForTest?.Invoke();   // test seam: a manifest write that fails
                ulong segId = _manifest.AllocateSegmentId();

                // The run goes to disk BEFORE the coverage claim, and the claim is what AddSegment
                // makes when it is handed one. A crash between them leaves an orphan .tix and an
                // uncovered segment — a wasted file and today's speed. The other order would leave
                // a segment the index is trusted for and has no run behind.
                TraceIndexRun? run = WriteIndexRun(named, segId, traceIndex);

                // OPENED BEFORE IT IS CLAIMED. AddSegment with a run records the coverage claim,
                // and a claim whose run then fails to open leaves the manifest saying "covered"
                // and the store holding nothing — a lookup racing that omits the segment's spans,
                // and it heals only at the next restart. Open first, claim on success, and pass
                // null otherwise: the segment is then simply uncovered, which is the scan this
                // engine did before the index existed.
                if (run is { } r && !_index.Add(r)) run = null;

                _manifest.AddSegment(
                    new TraceSegmentEntry(segId, named.FilePath, named.MinStartNano,
                                          named.MaxStartNano, named.SpanCount),
                    run);
                info = named.WithSegmentId(segId);
                registered = true;

                // THE WINDOW. The catalog now knows this segment and vouches for it; _coldSegments
                // does not, and will not until the swap below. Index compaction takes no engine
                // lock, so it can run right here — and if it judged liveness by the snapshot it
                // would call this segment dead. The seam exists because that window is otherwise
                // only reachable by luck.
                _inCatalogNotYetInSnapshotForTest?.Invoke();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex,
                    "Could not record {File} in the trace catalog — the segment is published and "
                  + "queryable, and is queued for adoption by the background worker", named.FilePath);
            }
        }
        traceIndex?.Release();   // the writer's refs: the run (if any) holds its own copies now

        try
        {
            _beforeFlushPublishForTest?.Invoke();   // test seam: the index worker, landing before the publish

            // ── Publish (short lock hold). _flushInProgress deliberately STAYS set: it is
            //    what stops another flush opening a WAL cycle before this one commits.
            _lock.EnterWriteLock();
            try
            {
                if (info is { } written)
                {
                    // Deduped by path: the segment became VISIBLE on disk (renamed) before
                    // this publish, so the cold scan may already have registered it. Two
                    // entries for one file double-count every aggregate and let compaction
                    // merge the file with itself.
                    if (!Array.Exists(_coldSegments,
                            s => string.Equals(s.FilePath, written.FilePath, StringComparison.Ordinal)))
                        _coldSegments = SortedByMaxStartDesc([.. _coldSegments, written]);
                }
                else
                {
                    _wal.AbandonFlush();          // flag-only, no I/O — fine under the lock
                    RestoreSnapshotLocked(snapshot);
                }
                _flushingSpans  = null;           // the segment (or the restored tier) now carries them
                _flushingStarts = null;
                _flushingBytes  = 0;
                _unflushedGeneration++;
            }
            finally { _lock.ExitWriteLock(); }

            // RETRIED BY THE BACKFILL, NOT ONLY BY THE NEXT START. A throw in the registration
            // above — both manifest calls end in a File.Move over the live file, which is where an
            // antivirus gives a sharing violation on Windows — left the segment with SegmentId 0
            // for the life of the process: the backfill skips id 0, and nothing else re-adopts a
            // segment already in the snapshot. Queued, so the background worker picks it up in
            // seconds.
            //
            // QUEUED AFTER THE PUBLISH, NOT BEFORE IT (#94). Adoption drops a queued path it cannot
            // find in the snapshot — that is how a path merged or retired away leaves the queue —
            // so a pass landing between a queueing before the publish and the publish itself threw
            // the path away, and the segment kept id 0 until the next restart.
            if (!registered && info is { } unnamed)
            {
                lock (_unnamedSegments) _unnamedSegments.Add(unnamed.FilePath);
            }

            // ── Commit the log OFF the lock: it relocates the tail and issues two
            //    whole-mapping device flushes. Under the exclusive lock that would stall
            //    every ingest and query for the duration — reinstating exactly the stall
            //    this whole design removed. A failure here is survivable and reported: the
            //    header keeps the flushed generation, so those spans replay next start as
            //    duplicates of a segment that is already durable, which the read paths
            //    dedupe by span id.
            if (info is not null)
            {
                try { _wal.CommitFlush(); }
                catch (Exception ex)
                {
                    _logger.LogError(ex,
                        "Span WAL commit failed after publishing {File} — its spans will replay on the next start",
                        info.FilePath);
                }
            }
        }
        finally
        {
            // Reopening the gate is the LAST thing and it always happens: an exception
            // anywhere above would otherwise leave _flushInProgress wedged true — no
            // further flush would ever start, and FlushHotTier/Dispose would spin.
            _lock.EnterWriteLock();
            try
            {
                _flushInProgress       = false;
                _flushTask             = null;
                _publishingSegmentPath = null;
            }
            finally { _lock.ExitWriteLock(); }
        }

        if (failure is null)
            _logger.LogInformation("Flushed {Count} spans to {File}", snapshot.Count, info!.FilePath);
        else
            _logger.LogError(failure, "Failed to flush hot-tier spans to cold storage — spans returned to the hot tier");
    }

    /// <summary>Spans in <see cref="UnflushedRunsLocked"/>'s two runs. Caller holds the read lock.</summary>
    private int UnflushedCountLocked() => _hotSpans.Count + (_flushingSpans?.Count ?? 0);

    /// <summary>
    /// Puts a failed flush's snapshot back in front of whatever arrived since, and
    /// rebuilds the trace index over the combined list. Under _lock(write). A NEW list —
    /// never the snapshot itself: readers may still be iterating it through the
    /// <see cref="_flushingSpans"/> reference they took lock-free, and mutating a list
    /// under a live enumerator faults them. Its start index is a new one too, built before
    /// anything is swapped, for the same readers.
    /// </summary>
    private void RestoreSnapshotLocked(List<SpanRecord> snapshot)
    {
        var combined = new List<SpanRecord>(snapshot.Count + _hotSpans.Count);
        combined.AddRange(snapshot);
        combined.AddRange(_hotSpans);
        var starts = SpanStartIndex.Build(combined);
        _hotSpans  = combined;
        _hotStarts = starts;
        _hotBytes += _flushingBytes;      // the snapshot's bytes come back with its spans
        _unflushedGeneration++;

        _traceIdx.Clear();
        for (int i = 0; i < _hotSpans.Count; i++)
        {
            var r = _hotSpans[i];
            if (!_traceIdx.TryGetValue(r.TraceId, out var offsets))
                _traceIdx[r.TraceId] = offsets = new List<int>(4);
            offsets.Add(i);
        }
        _hotSince ??= DateTime.UtcNow;
    }

    // ── Cold segment discovery ─────────────────────────────────────────────────

    /// <summary>
    /// Discovers existing cold segments. Runs in the background (see
    /// <c>TraceCompactionWorker</c>) — ingest and queries work from second zero,
    /// cold trace data becomes queryable when this completes. Merges with any
    /// segments flushed while the scan was running.
    /// </summary>
    internal void LoadColdSegments()
    {
        // Refused only by a teardown that has begun, and a closed engine answers Closed whatever
        // this flag says — so the early return need not end the loading state.
        if (!TryBeginHeavyPhase()) return;
        try { LoadColdSegmentsCore(); }
        finally
        {
            EndHeavyPhase();
            // AFTER the core has swapped the discovered segments into _coldSegments (under the
            // write lock, which publishes them): Availability reads Available only once a reader
            // taking its snapshot next would see them.
            _coldLoaded.TrySetResult();
        }
    }

    private void LoadColdSegmentsCore()
    {
        // A SCAN THAT FAILS AS A WHOLE — the directory would not list, the enumeration broke off —
        // is said ONCE, as an Error that names what it costs, and ends here (#94; the metric and
        // log engines say the same). The files it did not reach stay out of the cold tier until a
        // restart, so the tier is marked short and every trace read over any window reports an
        // unreadable region rather than a complete answer. It used to escape to the compaction
        // worker, which logged "cold-segment load failed" and nothing about the alert rules that go
        // on reading the missing window as a quiet one. A file that fails on its own is not this:
        // the scan handles those one by one, each with its own line.
        try { ScanColdSegments(); }
        catch (Exception ex)
        {
            _coldTierIncomplete = true;
            lock (_deferredGate)                     // Degraded, from the end of the load (#94)
            {
                _coldScanFailed = true;
                PublishColdScanShortLocked();
            }
            LogColdScanFailed(_logger, ex, _dataDir);
        }
    }

    /// <summary>
    /// The cold scan failed as a whole — see <see cref="LoadColdSegmentsCore"/>. The trace side's
    /// twin of the metric engine's line of the same name.
    /// </summary>
    [LoggerMessage(Level = Microsoft.Extensions.Logging.LogLevel.Error,
        Message = "The cold trace segment scan of {DataDirectory} failed: the segments on disk are not served until a "
                + "restart, and trace queries answer from the hot tier and what has been flushed since, reporting the "
                + "window as unreadable. The trace store reports itself Degraded until then, and trace ALERT RULES are "
                + "not evaluated on that partial data unless Ameto:Alerts:EvaluateOnDegradedStore is set — then every "
                + "rule reads its window in part, its count a floor, and says so. Restart once the cause is fixed")]
    private static partial void LogColdScanFailed(ILogger logger, Exception exception, string dataDirectory);

    /// <summary>
    /// Test seam: thrown from the start of the cold scan — the scan failing as a whole, which
    /// nothing else produces on demand. Null in production.
    /// </summary>
    internal Exception? _failColdScanForTest;

    /// <summary>
    /// Test seam: thrown by the cold scan after it has walked its listing — deferred what it could not
    /// open, recorded their ranges — and before it publishes: a scan that fails as a whole LATE, with a
    /// deferred file queued. What a listing that breaks off mid-way, or a publish that fails, would leave;
    /// nothing else produces it on demand. Null in production.
    /// </summary>
    internal Exception? _failColdScanAfterListingForTest;

    /// <summary>
    /// Test seam: called by the cold scan on its own thread after the catalog step and BEFORE it
    /// publishes what it read — the instant the index worker's adoption, which runs beside the scan,
    /// must still find nothing of this scan's queued. Null in production.
    /// </summary>
    internal Action? _beforeColdPublishForTest;

    /// <summary>
    /// Test seam: called by the scan's publish and by a retry's, UNDER the write lock, before the
    /// snapshot is replaced — the instant a segment being published is not in the snapshot yet, and so
    /// must not be in the adoption queue either: queued now, an adoption pass meeting it there would
    /// take it off the queue as a merge's (#186). The seams before the publish run before the lock, and
    /// cannot see a queueing moved up to just above it. Null in production.
    /// </summary>
    internal Action? _coldPublishingForTest;

    /// <summary>
    /// Test seam: reads a listed segment's header for the cold scan — its first attempt and every
    /// retry — in place of <see cref="SpanReader.ReadSegmentInfo"/>, so a test can fail one file's
    /// open the way a busy, vanishing or unreachable file fails it. Null in production.
    /// </summary>
    internal Func<string, SpanSegmentInfo>? _readColdSegmentInfoForTest;

    /// <summary>One attempt at a listed segment's header, with its file's length (see <see cref="WithFileLength"/>).</summary>
    private SpanSegmentInfo ReadColdSegmentInfo(string file) =>
        WithFileLength(_readColdSegmentInfoForTest is { } read ? read(file) : SpanReader.ReadSegmentInfo(file));

    /// <summary>
    /// A header time range that cannot be true, on a segment about to join the cold tier. The segment
    /// is kept and queried on the range as written — correcting it here is what hid readable spans,
    /// and refusing the file would DELETE it (the scan's damage path) — but a volume that dropped
    /// writes is worth an operator's attention, and the load is the only place that knows.
    /// </summary>
    private void NoteSuspectHeaderRange(SpanSegmentInfo info)
    {
        if (info.HeaderRangeSuspect)
            _logger.LogWarning(
                "Cold span segment {File} declares an impossible header time range "
              + "[{MinNano}, {MaxNano}] — it stays queryable on that range as written; "
              + "suspect the volume it was written to",
                info.FilePath, info.MinStartNano, info.MaxStartNano);
    }

    private void ScanColdSegments()
    {
        if (_failColdScanForTest is { } fault) throw fault;

        var  sw          = System.Diagnostics.Stopwatch.StartNew();
        var  loaded      = new List<SpanSegmentInfo>();
        var  listedBefore = _manifest.Retired;   // what earlier runs let go of; what this listing adds is tried on the tick
        long? cohortDueMs = null;                // see DeferColdSegment's call below
        List<DeferredColdSegment>? deferred = null;   // what this scan defers: due again from its end
        // The unreadable ranges this listing records are rebuilt ONCE, when it ends — before the
        // publish below and before the load completes (UnreadableRegionLog.Batch): a volume gone
        // mid-listing records every file after it, and a rebuild per file is quadratic in them.
        using (_unreadable.Batch())
        foreach (var file in Directory.EnumerateFiles(_dataDir, "*.trc").OrderBy(f => f))
        {
            // A flush that has renamed its segment into place but not yet published it owns
            // this file: its spans are ALSO still in _flushingSpans, so registering it here
            // would count them twice in every aggregate until the publish lands.
            if (string.Equals(file, _publishingSegmentPath, StringComparison.Ordinal)) continue;

            // A SEGMENT THE CATALOG LET GO OF is not read: a merge or retention took it out of the catalog
            // and an earlier run's delete of it did not complete. Deleted once the listing is over
            // (DeleteRetiredAtLoad), not compared, adopted or set aside.
            if (_manifest.IsRetired(Path.GetFileName(file))) continue;

            try
            {
                var info = ReadColdSegmentInfo(file);
                loaded.Add(info);
                NoteSuspectHeaderRange(info);
            }
            catch (FileNotFoundException) when (FileLook.Of(file) == FilePresence.Gone)
            {
                // GONE IS NOT BUSY. Between EnumerateFiles above and ReadSegmentInfo here, a
                // compaction can publish its merged output and unlink the sources — the ordinary
                // race this engine is built around, and the one RemoveColdSegment, MeetMissingSegment
                // File and ColdReadFault.Handover exist to classify. Treating it as a busy file spent
                // six hundred milliseconds retrying a path that does not exist and then raised the
                // process-wide incomplete flag, so every later query answered Unreadable for the
                // life of the process over a handover that lost nothing.
                //
                // A MISSING DIRECTORY IS NOT THIS (#119 review). The segments live directly in the
                // data directory and nothing in this engine removes a directory, so a listed file
                // whose directory has gone is a volume that dropped after the listing — a share,
                // a bind mount — not a handover. Skipped here at Debug, every file of the tier was,
                // and the store read Available over none of it: the #94 hazard. It falls to the
                // catch below instead — retried, and the store Degraded if it stays gone — which is
                // the reading MeetMissingSegmentFile gives the same evidence on a request.
                //
                // NOR IS A FILE THE FILE SYSTEM STILL SHOWS (#194 round 2): no open finds it, and the path is
                // there — a link whose target is gone. A handover unlinks its sources, and they are gone by
                // the look in this filter. Skipped here at Debug, such a link was read as nothing at all: no
                // window unreadable, the store not Degraded, every trace alert rule counting its window as
                // whole — while the retry settles the same link with a Warning, its window unreadable, and
                // says the next start tries it again. It falls to the catch below, as a missing directory
                // does: retried, then deferred, and the retry's two looks settle it (MeetDeferredLook).
                //
                // NOR ONE THE FILE SYSTEM WILL NOT DESCRIBE (#194 round 3). Only a look that finds the path gone
                // proves a handover: a merge's sources are gone by then (a delete-pending one refuses the open
                // with access denied, not "not found"). A look refused — a share that did not answer, an access
                // check — is no verdict, as the retry takes it; skipped here, its window was read as whole while
                // the file may be there. It falls to the catch below as well, and the retry's looks decide.
                _logger.LogDebug("Cold segment {File} vanished while loading — retired by the engine", file);
                continue;
            }
            catch (NewerSpanFormatException ex)
            {
                // The future, named by the read that met it (#119 review N1): not busy, not damage.
                MeetNewerColdSegment(file, ex);
                continue;
            }
            catch (Exception ex) when (ClassifyReadFailure(ex, "Cold segment load", file, byTheScan: true) is not ColdReadFault.Corrupt)
            {
                // Retried first, because most of what lands here clears by itself: an antivirus
                // scanning a freshly written file, a backup agent's handle, the compactor's own
                // File.Move. A few hundred milliseconds is the difference between a segment that
                // is missing for this process and one that was never really unavailable.
                var (recovered, last) = RetryReadSegmentInfo(file, ex);
                if (recovered is not null) { loaded.Add(recovered); continue; }

                // THE LAST FAILURE DECIDES, NOT THE FIRST (#119 review) — the metric scan's rule. A
                // retry that ends in a vanished file was a handover: on Windows the compactor's
                // delete-pending source refuses the first open with access denied and is gone by the
                // second, its spans already in the published merge. One that ends in refused bytes
                // is damage, and takes the damage path. Raising the flags below for either made the
                // store Degraded, and every trace alert rule silent, until a restart, over a file
                // that is not there or not readable by any restart.
                if (last is FileNotFoundException && FileLook.Of(file) == FilePresence.Gone)
                {
                    // Gone by the file system's word: a link whose target is gone, and a path no look could
                    // describe, are deferred (above).
                    _logger.LogDebug(last, "Cold segment {File} vanished while it was being retried — retired by the engine", file);
                    continue;
                }
                if (last is NewerSpanFormatException)
                {
                    MeetNewerColdSegment(file, last);
                    continue;
                }
                if (FileBounds.DescribesContent(last))
                {
                    MeetDamagedColdSegment(file, last);
                    continue;
                }

                // Still not readable. It is NOT deleted — that was the old answer and it took the
                // sidecars with it — but it is also not in the snapshot: deferred, retried on the
                // maintenance tick, and its window reported unreadable until a retry reads it.
                //
                // NOT EVERY FAILURE TO OPEN IS A REASON TO DESTROY. This catch answered anything at
                // all with DeleteSegmentFiles, so a segment held open by an antivirus, a backup
                // agent or the compactor's own File.Move was deleted at startup along with its
                // .stats, .svcgraph and .tracesum — measured, and on Linux, where File.Delete
                // succeeds against an open handle, the .trc goes too. The query path was taught in
                // this same change that a sharing violation is not damage; the startup path was
                // still answering it with destruction.
                //
                // UNLESS THIS PROCESS ALREADY SERVES IT. A segment this engine's own flush published
                // before the listing is in the snapshot (the flush's publish checks the path against
                // it for exactly that reason), and an antivirus scanning the fresh file can hold it
                // through every retry above. Deferred, its window read as unreadable and the store
                // as Degraded for nothing — and if a merge took it before the retry, the window
                // stayed unreadable until a restart while the merge served every span in it. A read
                // that meets the held file has the request path's answer: transient, ask again.
                if (InColdSnapshot(file))
                {
                    _logger.LogDebug(last,
                        "Cold segment {File} could not be opened by the scan, but this process already "
                      + "serves it: its own flush published it before the listing", file);
                    continue;
                }
                // ONE DUE TIME FOR EVERY FILE THIS SCAN DEFERS. Each with its own, the listing's order —
                // oldest window first — became the first pass's, the reverse of what a pass means to open
                // first (RetryDeferredColdSegmentsCore). Ten seconds after the first deferral for now: the
                // scan's end stamps them all again, below.
                (deferred ??= []).Add(DeferColdSegment(file, last, cohortDueMs ??= NowMs() + DeferredRetryDelayMs(0)));
                continue;
            }
            catch (Exception ex)
            {
                MeetDamagedColdSegment(file, ex);
            }
        }

        DeleteRetiredAtLoad(listedBefore);

        if (_failColdScanAfterListingForTest is { } late) throw late;

        loaded = SetAsideRedundantSegments(loaded);   // a merge's source that outlived its delete is not adopted
        loaded = ReconcileCatalog(loaded);
        _beforeColdPublishForTest?.Invoke();

        List<SpanSegmentInfo> added;
        _lock.EnterWriteLock();
        try
        {
            // Segments flushed while we were scanning are already in the snapshot;
            // keep them and add the discovered ones (dedup by path).
            var known = new HashSet<string>(_coldSegments.Select(s => s.FilePath), StringComparer.Ordinal);
            added = loaded.Where(s => !known.Contains(s.FilePath)).ToList();
            var next  = new List<SpanSegmentInfo>(added.Count + _coldSegments.Length);
            next.AddRange(added);
            next.AddRange(_coldSegments);
            _coldPublishingForTest?.Invoke();
            _coldSegments = SortedByMaxStartDesc(next);
        }
        finally { _lock.ExitWriteLock(); }

        // One the catalog would not name (ReconcileCatalog's refused write) is queued for the index
        // worker's adoption — AFTER the publish, which adoption looks it up in — as a flush queues a
        // segment whose registration failed. The worker runs beside this scan: queued before the
        // publish, a path its adoption met there was not in the snapshot yet, and was taken off the
        // queue as a segment a merge had retired — published a moment later at id 0, and never adopted.
        foreach (var s in added)
            if (s.SegmentId == 0)
                lock (_unnamedSegments) _unnamedSegments.Add(s.FilePath);

        // THE FIRST WAIT STARTS WHEN THE SCAN ENDS (#183 round 4): ten seconds from now, for every file
        // it deferred. Stamped from the first deferral, a file deferred late in a long scan — a slow
        // share, thousands of files — was due before the load had ended, and the first pass opened it at
        // once, without the pause that gives whatever held it time to let go; failing again, it waited
        // twenty seconds more. No retry runs before the load ends (RetryDeferredColdSegments), so nothing
        // has looked at them yet. A scan that throws after a deferral keeps the first stamp.
        if (deferred is not null)
        {
            long due = NowMs() + DeferredRetryDelayMs(0);
            lock (_deferredGate)
                foreach (var d in deferred) d.DueMs = due;
        }

        _logger.LogInformation("Loaded {Count} cold span segments in {Ms} ms",
            _coldSegments.Length, sw.ElapsedMilliseconds);
    }

    /// <summary>
    /// A listed segment written in a NEWER format than this build reads — named so by the read that
    /// met it (<see cref="NewerSpanFormatException"/>), on the first attempt or the last retry.
    /// </summary>
    private void MeetNewerColdSegment(string file, Exception ex)
    {
        // A VERSION THIS BUILD DOES NOT KNOW IS NOT DAMAGE — IT IS THE FUTURE, AND DELETING IT IS
        // HOW A ROLLBACK DESTROYS DATA. `Unsupported .trc version N` was an InvalidDataException
        // like any other, so it classified as Corrupt and reached the damage path, where
        // TryReadHeaderRange checks only the magic and therefore SUCCEEDS on a perfectly good newer
        // segment — and the file went, with its three sidecars, logged as "likely format v1". Roll
        // a binary back after a day of writing a newer format and that day is gone, unrecoverably,
        // on first start.
        //
        // A newer file is left alone and the cold tier says it is short: loud, reversible by
        // rolling forward again, and true. Not Degraded: no restart of this build reads it (#94).
        // Decided from the read that failed, not from a second open (#119 review N1): the probe
        // that used to ask answered "not newer" whenever its own open failed, and the damage path
        // then deleted the file.
        //
        // SHORT OVER THE WINDOW ITS NAME DECLARES, not over every window: one file a rollback
        // left behind made the whole install Unreadable until the roll-forward. The header is no
        // help — a newer layout may have moved its fields — and the name is what every build
        // writes (UnreadableRegionLog.TryClaimedRange).
        if (RecordUnreadableColdFile(file, out long minNano, out long maxNano))
            _logger.LogError(ex,
                "Segment {File} was written by a NEWER format than this build understands. "
              + "It is left untouched — this build cannot read it, and deleting it would "
              + "destroy data a newer build can. Every trace query over the window its name "
              + "declares, [{MinNano}, {MaxNano}], reports an unreadable region until this node "
              + "runs a build that knows the format", file, minNano, maxNano);
        else
            _logger.LogError(ex,
                "Segment {File} was written by a NEWER format than this build understands. "
              + "It is left untouched — this build cannot read it, and deleting it would "
              + "destroy data a newer build can. Its name does not say which window it holds, "
              + "so every trace query reports an unreadable region until this node runs a "
              + "build that knows the format", file);
    }

    /// <summary>
    /// A listed segment whose BYTES the reader refused — on the first attempt, or on the last of the
    /// retries a busy file got (#119 review). See the comments inside for the two verdicts.
    /// </summary>
    private void MeetDamagedColdSegment(string file, Exception ex)
    {
        // CONTENT-SHAPED DAMAGE — the caller has already ruled out everything that is about the
        // MACHINE rather than the file, and a newer format (MeetNewerColdSegment). v1 segments
        // (12-byte footer) land here on the footer magic, and deleting them is the migration path
        // they have always had.
        //
        // WHAT WAS MISSING IS THE RECORD. Deleting is a decision about disk; it is also, and
        // silently, a decision about every answer this process will ever give. The window
        // the file covered is now on no disk at all, so every later page over that band
        // reads out every file that still exists and makes the strong positive claim that
        // it read the window — `done {"complete":true}`. That claim is exactly what
        // VanishedRegionLog was added in this same branch to make impossible, and the query
        // path was taught it while the startup path went on destroying data behind its back.
        //
        // The range comes from the 27-byte header, which is intact in every version this
        // engine has written and is readable even when the rest of the file is not — see
        // SpanReader.TryReadHeaderRange. Recorded BEFORE the delete, because after it there
        // is nothing left to ask. Deletion stays for files whose header cannot be read at all,
        // which is where the v1 migration path actually lives.
        if (SpanReader.TryReadHeaderRange(file, out long minNano, out long maxNano))
        {
            _vanished.Record(minNano, maxNano);
            _vanished.RecordPath(file);
            _logger.LogWarning(ex,
                "Unreadable segment {File} — deleting (likely format v1). The window "
              + "[{MinNano}, {MaxNano}] it covered is recorded as unreadable, so queries over "
              + "that range will report truncation rather than claim to be complete",
                file, minNano, maxNano);
            DeleteOrList(file, "the start, as unreadable");
        }
        else
        {
            // NOT BEING ABLE TO RECORD A LOSS IS NOT A LICENCE TO CAUSE ONE. Without a range
            // the deletion would be unreportable: no region to overlap, no path to classify,
            // and every later window silently whole. The file stays, and the cold tier says it
            // is short — which is loud, recoverable by a restart once someone moves the file,
            // and true: over the window the file's NAME declares, which survives any damage to
            // its bytes, and over every window only when the name says nothing either.
            if (RecordUnreadableColdFile(file, out long namedMin, out long namedMax))
                _logger.LogError(ex,
                    "Segment {File} is unreadable AND its header range cannot be read, so deleting "
                  + "it would lose a window nothing could report. It is left on disk and excluded "
                  + "from this run's cold tier; every trace query over the window its name declares, "
                  + "[{MinNano}, {MaxNano}], reports an unreadable region until the file is moved aside "
                  + "and the service restarted", file, namedMin, namedMax);
            else
                _logger.LogError(ex,
                    "Segment {File} is unreadable AND its header range cannot be read, so deleting "
                  + "it would lose a window nothing could report. It is left on disk and excluded "
                  + "from this run's cold tier; its name does not say which window it holds either, "
                  + "so every trace query will report an unreadable region until the file is moved "
                  + "aside and the service restarted", file);
        }
    }

    /// <summary>
    /// Says that <paramref name="file"/>, on disk and out of the snapshot, will never be read by this
    /// process — a newer format, or damage: over the window it claims
    /// (<see cref="UnreadableRegionLog.TryClaimedRange"/>) when it claims one — true, with that
    /// window — and over every window, by the process-wide flag, when it does not; nothing will read
    /// the file to take either back. A file held at startup is not this: see <see cref="DeferColdSegment"/>.
    /// </summary>
    private bool RecordUnreadableColdFile(string file, out long minNano, out long maxNano)
    {
        if (UnreadableRegionLog.TryClaimedRange(file, out minNano, out maxNano))
        {
            _unreadable.Record(file, minNano, maxNano);
            return true;
        }
        _coldTierIncomplete = true;
        return false;
    }

    // ── Segments startup could not open ────────────────────────────────────────

    /// <summary>
    /// A listed segment still unreadable when the scan's retries ran out, for a reason that is not
    /// its bytes: held open by an antivirus or a backup agent, refused by a volume that is
    /// remounting. Queued for <see cref="RetryDeferredColdSegments()"/> rather than left to a restart,
    /// and its window reported unreadable until then.
    /// </summary>
    private sealed class DeferredColdSegment(string path, bool ranged, long claimMinNano, long claimMaxNano, long dueMs)
    {
        public string Path         { get; } = path;
        /// <summary>
        /// Whether the file claimed a window when it was deferred (<see cref="UnreadableRegionLog.TryClaimedRange"/>).
        /// One that claimed none claims every window: retention never passes it (<see cref="ExpireDeferredBelow"/>).
        /// </summary>
        public bool   Ranged       { get; } = ranged;
        /// <summary>
        /// The start of the window the file claimed when it was deferred — what <see cref="_unreadable"/>
        /// holds for it until a retry reads it or settles it — <see cref="long.MinValue"/> when it claimed none.
        /// </summary>
        public long   ClaimMinNano { get; } = claimMinNano;
        /// <summary>
        /// The end of that window — <see cref="long.MaxValue"/> when it claimed none: what retention goes
        /// by, and of two files due at once the newer window is opened first.
        /// </summary>
        public long   ClaimMaxNano { get; } = claimMaxNano;
        /// <summary>Failed retries so far; the next waits <see cref="DeferredRetryDelayMs"/> of it. Under <see cref="_deferredGate"/>.</summary>
        public int    Failures     { get; set; }
        /// <summary>The engine's clock (<see cref="NowMs"/>) from which the next attempt may run. Under <see cref="_deferredGate"/>.</summary>
        public long   DueMs        { get; set; } = dueMs;
        /// <summary>
        /// What the last look at the file SAW, when it saw what no retry reads — damage, with the file's
        /// length and last-write time, or no file at all: the next look settles the file only if it sees
        /// the same (<see cref="MeetDeferredLook"/>). Null when the last attempt saw nothing — a failed
        /// open — or none has been made. Under <see cref="_deferredGate"/>.
        /// </summary>
        public DeferredLook? Seen  { get; set; }
        /// <summary>
        /// The verdicts in a row that found the file there after two opens had found no file
        /// (<see cref="MeetDeferredLook"/>): the file system shows it, and no open finds it. Back to 0 when an
        /// open finds bytes, whether the file system then describes the file or not (#193). From the second,
        /// each is a failure. Under <see cref="_deferredGate"/>.
        /// </summary>
        public int    ShownNotFound { get; set; }
        /// <summary>
        /// Whether the Warning for a file the file system shows and no open finds has been said: once per
        /// file. Under <see cref="_deferredGate"/>.
        /// </summary>
        public bool   SaidShownNotFound { get; set; }
    }

    /// <summary>
    /// What one look at a deferred file saw, for the next look to compare with: no file, or damage in a
    /// file of this length and last-write time (UTC ticks).
    /// </summary>
    internal readonly record struct DeferredLook(bool Gone, long Length, long LastWriteTicks)
    {
        public static DeferredLook NoFile => new(true, 0, 0);

        /// <summary>
        /// The file as the file system describes it now, after a read found its bytes damaged: its length
        /// and last-write time — or null, which is no look (<see cref="MeetDeferredLook"/>), when it could not
        /// be asked (<see cref="FileLook.Of"/>), and when it says the file is NOT there: the read had it open
        /// a moment ago, so it went between the two. Taken as "no file", that look confirmed a "no file"
        /// before it, though the open in between had found the file there (#183 round 4).
        /// </summary>
        public static DeferredLook? Of(string path)
        {
            switch (FileLook.Of(path))
            {
                case FilePresence.Gone: return null;
                case FilePresence.Unknown: return null;
            }
            try
            {
                var info = new FileInfo(path);
                return info.Exists ? new DeferredLook(false, info.Length, info.LastWriteTimeUtc.Ticks) : null;
            }
            catch (Exception) { return null; }
        }
    }

    /// <summary>
    /// Whether <paramref name="path"/> is a LINK TO NOTHING (#193): a link whose final target the file system
    /// says is not there — what a look at a deferred file sees as there, the look reading the link, and no
    /// open finds, an open following it (<see cref="MeetDeferredLook"/>). False for a path that is no link,
    /// a target that is there or could not be asked (<see cref="FileLook.Of"/>), and a link that does not
    /// resolve: a loop of links, or one the file system refuses to follow.
    /// </summary>
    internal static bool LinkLeadsNowhere(string path)
    {
        try
        {
            return new FileInfo(path).ResolveLinkTarget(returnFinalTarget: true) is { } target
                && FileLook.Of(target.FullName) == FilePresence.Gone;
        }
        catch (Exception) { return false; }
    }

    /// <summary>
    /// <see cref="LinkLeadsNowhere"/>, unless a test says otherwise: a machine that cannot make a file link
    /// without a privilege — Windows outside Developer Mode — tests the engine's answer to one through this.
    /// </summary>
    private Func<string, bool> _linkLeadsNowhere = LinkLeadsNowhere;

    /// <summary>Test seam: what <see cref="_linkLeadsNowhere"/> answers. Never set in production.</summary>
    internal Func<string, bool> LinkLeadsNowhereForTest { set => _linkLeadsNowhere = value; }

    /// <summary>
    /// What one retry pass did: how many deferred segments joined the cold tier, and whether it stopped
    /// on its BUDGET with segments still due while the files it opened were ANSWERING — the index
    /// worker's cue to come back after its short pause rather than its ten-second floor
    /// (<c>TraceIndexBackfillWorker</c>). Answering: at least one look this pass read a file, or saw
    /// what it holds — damage, no file, a newer format. A pass that met only failures says false,
    /// however it stopped, by a run of them or by a budget a few slow ones spent: the floor is right
    /// there — the failures share a cause, and hurrying adds opens on a volume that is not answering.
    /// <para>ONE ANSWER IS ENOUGH, and that is wider than "a file was read or settled" (#186): a pass whose
    /// first look saw damage or no file, and whose budget slow failures spent after it, says more is due.
    /// Kept so: the look was the volume answering, and the slow failures are files held one by one. Wrong,
    /// it costs one pass after the short pause, which meets the cause and says false.</para>
    /// </summary>
    internal readonly record struct DeferredRetryPass(int Joined, bool MoreDue);

    /// <summary>The deferred segments. Under <see cref="_deferredGate"/>.</summary>
    private readonly List<DeferredColdSegment> _deferredCold = [];
    private readonly Lock _deferredGate = new();

    /// <summary>One retry pass at a time: a pass reads files and publishes, and two must not race on one path.</summary>
    private readonly Lock _deferredRetryGate = new();

    /// <summary>
    /// The pause before a deferred segment's next attempt: ten seconds, doubled after every failure,
    /// at most ten minutes — counted from the END of the failed attempt (<see cref="RescheduleDeferred"/>),
    /// so an open that took a minute to fail does not shorten the next wait by a minute. A handle an
    /// antivirus holds is gone in seconds and a backup agent's in minutes; a file on a volume that stays
    /// away is opened no more often than once every ten minutes — less often when there are many: a pass
    /// stops after a run of failures (<see cref="DeferredPassFailureRun"/>), so a few hundred such files
    /// take more than ten minutes to come round. A look that saw damage or no file is confirmed by the
    /// FIRST pause, not this one: see <see cref="MeetDeferredLook"/>.
    /// </summary>
    internal static long DeferredRetryDelayMs(int failures) =>
        Math.Min(10_000L << Math.Min(failures, 6), 600_000L);

    /// <summary>
    /// A retry pass stops OPENING files once it has run this long, by the engine's clock
    /// (<see cref="NowMs"/>). A pass is one tick of the index worker: adoption, the backfill and the
    /// index merge of that tick wait behind it, and so does a shutdown. The files it did not reach keep
    /// their due time — the oldest there is, so the next pass takes them first — and, when a file
    /// ANSWERED this pass, the pass says it stopped short (<see cref="DeferredRetryPass.MoreDue"/>), so
    /// that next pass comes after the worker's short pause: a volume back with three thousand deferred
    /// files on it is read in passes one pause apart, not one ten-second floor apart, with the store
    /// Degraded all the while. A pass whose budget only failures spent leaves the worker its floor.
    /// </summary>
    private const long DeferredPassBudgetMs = 5_000;

    /// <summary>
    /// A retry pass also stops after this many failures IN A ROW that are not about a file's bytes. A
    /// volume that dropped during the scan defers every file after it with one due time, and every
    /// open on it fails — often slowly. The cause is shared; the rest are not opened to learn it again
    /// on this tick, and keep their due time as the budget's leftovers do.
    /// </summary>
    internal const int DeferredPassFailureRun = 8;

    /// <summary>
    /// Test seam: the clock deferred segments and sidecar rebuilds are due by, and a retry pass spends
    /// its budget by, in milliseconds, in place of <see cref="Environment.TickCount64"/> — so a test can
    /// say "not yet", "now" and "out of time" without waiting seconds for any of them. Null in production.
    /// </summary>
    internal Func<long>? _clockMsForTest;

    /// <summary>
    /// The clock deferred segments and sidecar rebuilds (<c>TraceStorageEngine.WindowStats.cs</c>) are
    /// due by, and a retry pass's budget is spent by.
    /// </summary>
    private long NowMs() => _clockMsForTest?.Invoke() ?? Environment.TickCount64;

    /// <summary>Whether a segment startup could not open is still waiting for a retry.</summary>
    internal bool HasDeferredColdSegments
    {
        get { lock (_deferredGate) return _deferredCold.Count > 0; }
    }

    /// <summary>
    /// How long until the earliest deferred segment is due — zero when one is due now — or null when
    /// none is waiting: what the index worker sleeps by (<c>TraceIndexBackfillWorker</c>).
    /// </summary>
    internal TimeSpan? NextDeferredRetryIn()
    {
        long now = NowMs();
        lock (_deferredGate)
        {
            if (_deferredCold.Count == 0) return null;
            long due = long.MaxValue;
            foreach (var d in _deferredCold) due = Math.Min(due, d.DueMs);
            return TimeSpan.FromMilliseconds(Math.Max(0L, due - now));
        }
    }

    /// <summary>Test hook: how many segments startup could not open are still waiting for a retry.</summary>
    internal int DeferredColdSegmentCountForTest
    {
        get { lock (_deferredGate) return _deferredCold.Count; }
    }

    /// <summary>Test hook: a retry pass with every deferred segment due, whatever its backoff says; how many joined.</summary>
    internal int RetryDeferredColdSegmentsForTest() => RetryDeferredColdSegments(everyOne: true).Joined;

    /// <summary>
    /// Test seam: called by a retry pass on its own thread after the deferred segments it read are
    /// named and BEFORE they are published — the instant a read must still find their windows
    /// unreadable, and the one a second pass would have to land in to add a segment twice. Null in
    /// production.
    /// </summary>
    internal Action? _beforeDeferredPublishForTest;

    /// <summary>
    /// Test seam: called by a retry pass after the segments it read are IN the snapshot and BEFORE their
    /// ranges are removed — the instant both are true. A range removed any earlier, even under the
    /// write lock before the swap, leaves a span search (which takes the snapshot without that lock)
    /// a window that is neither unreadable nor served. Null in production.
    /// </summary>
    internal Action? _afterDeferredPublishForTest;

    /// <summary>
    /// Test seam: called by a span search right after it has taken the cold snapshot it walks, on the
    /// searching thread and outside any lock. A retry that publishes a deferred segment and removes its
    /// range HERE is the race the search's early question to <see cref="_unreadable"/> exists for: the
    /// walk has no segment, and by its end the range is gone too. Null in production.
    /// </summary>
    internal Action<CancellationToken>? _searchSnapshotTakenForTest;

    /// <summary>
    /// The scan's verdict on a segment it could not open, for a reason that is not its bytes. See
    /// <see cref="DeferredColdSegment"/>, which it returns. <paramref name="dueMs"/> is the scan's, one
    /// for every file it defers, and stamped again for all of them when it ends (<see cref="ScanColdSegments"/>).
    /// </summary>
    private DeferredColdSegment DeferColdSegment(string file, Exception last, long dueMs)
    {
        // The range BEFORE the queue entry: a retry can only ever remove a range that is there.
        // A file whose window nothing names is every window — recorded BY PATH all the same, not as
        // the process-wide flag: the retry that reads it has to be able to take it back, and a flag
        // cannot tell whether this file was the only reason it went up.
        bool ranged = UnreadableRegionLog.TryClaimedRange(file, out long minNano, out long maxNano);
        if (!ranged) (minNano, maxNano) = (long.MinValue, long.MaxValue);
        _unreadable.Record(file, minNano, maxNano);

        // Degraded (#94) while it waits: the store says its load is unfinished and the alert evaluator
        // skips it — until a retry has read the file and published it (see _coldScanShort).
        var deferred = new DeferredColdSegment(file, ranged, minNano, maxNano, dueMs);
        lock (_deferredGate)
        {
            _deferredCold.Add(deferred);
            PublishColdScanShortLocked();
        }

        // "AND RESTART": a file moved aside is settled as gone once two retries have seen it gone — the
        // store is no longer Degraded then — but the window recorded for it stays reported unreadable
        // until a restart, or until retention passes it; every window, for a file whose name says none.
        if (ranged)
            _logger.LogError(last,
                "Cold segment {File} could not be read at startup and is left on disk, not deleted — "
              + "but it is missing from the cold tier until a background retry reads it, so every trace "
              + "query over the window it claims, [{MinNano}, {MaxNano}], reports an unreadable "
              + "region until then — the trace list, the span search and the window statistics (stats, "
              + "latency) alike — and the trace store reports itself Degraded until then: trace alert "
              + "rules are not evaluated on the partial data unless Ameto:Alerts:EvaluateOnDegradedStore "
              + "is set, and then a rule over that window reads it in part, its count a floor, and says "
              + "so. If the retries never read it, or a restart "
              + "names the same file again, the failure is not transient — check the file's permissions "
              + "and its volume, or move it aside and restart the service", file, minNano, maxNano);
        else
            _logger.LogError(last,
                "Cold segment {File} could not be read at startup and is left on disk, not deleted — "
              + "but it is missing from the cold tier until a background retry reads it, and its name "
              + "does not say which window it holds, so every trace query reports an unreadable region "
              + "until then — the trace list, the span search and the window statistics (stats, latency) "
              + "alike — and the trace store reports itself Degraded until then: trace alert rules are "
              + "not evaluated on the partial data unless Ameto:Alerts:EvaluateOnDegradedStore is set, "
              + "and then every rule reads its window in part, its count a floor, and says so. If the "
              + "retries never read it, or a restart "
              + "names the same file again, the failure is not transient — check the file's permissions "
              + "and its volume, or move it aside and restart the service", file);
        return deferred;
    }

    /// <summary>
    /// Tries every deferred segment whose backoff has run out, and puts each one that reads into the
    /// cold tier the way the startup scan would have: the same read, the same catalog step, the same
    /// sorted publish. Says how many joined, and whether the pass stopped on its budget with more due.
    /// Run on the index worker's tick (<c>TraceIndexBackfillWorker</c>) whatever the backfill mode is;
    /// one lock and nothing else on an engine with nothing deferred.
    /// </summary>
    internal DeferredRetryPass RetryDeferredColdSegments() => RetryDeferredColdSegments(everyOne: false);

    private DeferredRetryPass RetryDeferredColdSegments(bool everyOne)
    {
        if (!HasDeferredColdSegments) return default;
        // The scan publishes what it read at its end; a retry landing before that would race it
        // for nothing — the first tick after it is soon enough.
        if (!_coldLoaded.Task.IsCompleted) return default;
        if (!_deferredRetryGate.TryEnter()) return default;
        try
        {
            if (!TryBeginHeavyPhase()) return default;
            try { return RetryDeferredColdSegmentsCore(everyOne); }
            finally { EndHeavyPhase(); }
        }
        finally { _deferredRetryGate.Exit(); }
    }

    private DeferredRetryPass RetryDeferredColdSegmentsCore(bool everyOne)
    {
        long started = NowMs();
        var  due     = new List<DeferredColdSegment>();
        lock (_deferredGate)
        {
            foreach (var d in _deferredCold)
                if (everyOne || d.DueMs <= started) due.Add(d);

            // THE LONGEST WAITING FIRST, and of two due at once the newer window — the one the trace
            // list and the alert rules read. In the queue's order instead, a pass that stopped short
            // (a run of failures, the budget) left the files it never reached behind the ones it had
            // just failed on: ten seconds later those were due again and were opened again, and a
            // file nobody had tried yet waited until the failing ones' backoff had grown past it —
            // minutes, with a few hundred of them ahead. By due time, a file not reached is older
            // than any file that failed in the meantime, so the next pass starts where this one
            // stopped. "At once" is real: every file one scan defers shares one due time
            // (ScanColdSegments), so the first pass after a load opens its newest windows first.
            due.Sort(static (a, b) => a.DueMs != b.DueMs
                ? a.DueMs.CompareTo(b.DueMs)
                : b.ClaimMaxNano.CompareTo(a.ClaimMaxNano));
        }
        if (due.Count == 0) return default;

        var  read     = new List<SpanSegmentInfo>(due.Count);
        int  inARow   = 0;
        bool answered = false, moreDue = false;
        foreach (var d in due)
        {
            // A PASS ENDS BY ITSELF: when the engine closes — nothing read is published, nothing is
            // settled — and, short of that, after a run of failures with one cause, or its budget. What
            // it did not reach keeps its due time and its recorded range; nothing is given up on. Only
            // the budget can say "more is due", and only once something has ANSWERED this pass: a pass
            // whose budget a few slow failures spent met the run's cause before the run was counted,
            // and the worker's floor is the point after it as after a run.
            if (Volatile.Read(ref _writesClosed) != 0) return default;
            if (inARow >= DeferredPassFailureRun) break;
            if (NowMs() - started >= DeferredPassBudgetMs) { moreDue = answered; break; }

            string file = d.Path;
            try
            {
                var info = ReadColdSegmentInfo(file);
                NoteSuspectHeaderRange(info);
                read.Add(info);
                inARow = 0; answered = true;
            }
            catch (FileNotFoundException ex) when (DataVolumeLooksAbsent())
            {
                // NOT GONE: NOT THERE TO LOOK AT. The request path does not believe a missing file
                // either while the data directory is missing, or holds no segment file and not even
                // the log this engine has open (MeetMissingSegmentFile) — a volume unmounted, or back
                // empty for a moment. Given up on here, every deferred file of a blip was "gone" at
                // once, and nothing tried them when the data came back.
                RescheduleDeferred(d, ex);
                inARow++;
            }
            catch (FileNotFoundException ex)
            {
                // NO FILE — by this look. Not a handover as a rule, as it is in the scan: this engine
                // merges, expires and deletes only what is in its snapshot, and the scan defers no file
                // its snapshot holds when it checks. Moved aside by somebody, then — an antivirus that
                // quarantined what it was holding, or the operator's own cure for a file that will not
                // read — or moved OUT for a moment: a restore that writes a copy and renames it over.
                // So one look settles nothing; MeetDeferredLook asks for a second.
                MeetDeferredLook(d, DeferredLook.NoFile, ex);
                inARow = 0; answered = true;
            }
            catch (DirectoryNotFoundException ex) when (FileLook.Of(file) == FilePresence.There && !DataVolumeLooksAbsent())
            {
                // NO FILE, BY A PATH THAT LEADS THROUGH A DIRECTORY THAT IS NOT THERE (#194 round 2), from a path
                // the file system shows: a link whose target's directory, or drive, is gone. Windows answers the
                // open of such a link with a path not found (ERROR_PATH_NOT_FOUND) — for a target in a directory
                // that is gone and for one on a drive letter with no drive alike, measured — where Linux says the
                // file is not found (ENOENT, the link's own directory being there). Failed here, the same link that
                // Linux settled kept the store Degraded on Windows for the life of the process, every trace alert
                // rule silent and nothing said above Debug. A look like any that found no file: two of them, the
                // file system asked again, and the link's own rule (LinkLeadsNowhere) decide.
                //
                // ONLY A PATH THE FILE SYSTEM SHOWS ITSELF (#194 round 3). A data directory that is a link — a
                // junction, a directory link, a mounted folder — whose volume dropped answers the same open with
                // the same path not found, for every file behind it, and DataVolumeLooksAbsent cannot see that
                // volume go on Windows: the file system reports on the link, so Directory.Exists says the directory
                // is there, and the listing behind it throws, which NoSegmentFilesLeft answers "not empty" —
                // measured. Taken for a look, two of them found the path gone through the link that leads nowhere
                // and settled every deferred file behind it as gone: the store Available, and nobody read them when
                // the volume came back. The file system shows the link of the rule above (There); a path through a
                // directory link that leads nowhere it does not (Gone), nor one it will not describe (Unknown) —
                // a failure, as any other: tried again on the failure's backoff, the store Degraded until a pass
                // reads it.
                MeetDeferredLook(d, DeferredLook.NoFile, ex);
                inARow = 0; answered = true;
            }
            catch (NewerSpanFormatException ex)
            {
                // What the disk holds for this build — kept, its window unreadable — and, as at startup,
                // no reason to stay Degraded. A version word is not a file half written: one look.
                if (Volatile.Read(ref _writesClosed) != 0) return default;
                MeetNewerColdSegment(file, ex);
                SettleDeferred(d);
                inARow = 0; answered = true;
            }
            catch (Exception ex) when (FileBounds.DescribesContent(ex))
            {
                // DAMAGE — by this look, at a file somebody held moments ago: on Linux, where nothing is
                // locked, a restore or a copy still writing it shows a header with no end. (On Windows a
                // writer's handle refuses this read's open, FileShare.Read: a failure, not a look.) What
                // the file system says of it now (its length, its last write) is what the second look
                // compares; see MeetDeferredLook.
                MeetDeferredLook(d, DeferredLook.Of(file), ex);
                inARow = 0; answered = true;
            }
            catch (Exception ex)
            {
                RescheduleDeferred(d, ex);
                inARow++;
            }
        }
        if (Volatile.Read(ref _writesClosed) != 0) return default;
        if (read.Count == 0) return new DeferredRetryPass(0, moreDue);

        // The catalog step of the load, for these files only: the id the catalog already gave the
        // path, or a new one. Before the publish, as at startup — a compaction can claim a segment
        // only once it is in the snapshot, and it must find it named.
        read = NameRetriedSegments(read);
        _beforeDeferredPublishForTest?.Invoke();

        // A PATH THE SNAPSHOT ALREADY HOLDS IS NOT ADDED AGAIN, decided under the write lock against
        // the array being replaced, as the scan's own publish decides it — nor a path twice from this
        // pass: each path is taken out of the set as it is added. Nothing but this pass publishes a
        // deferred path, and one pass runs at a time — but a second copy of a segment counts every span
        // in it twice, in every aggregate, for the life of the process. By a set of the paths read, so
        // the check is one walk of the snapshot, not one per file: ingest and every reader wait on this
        // lock.
        var pending = new HashSet<string>(read.Count, StringComparer.Ordinal);
        foreach (var s in read) pending.Add(s.FilePath);
        var joined = new List<SpanSegmentInfo>(read.Count);
        _lock.EnterWriteLock();
        try
        {
            var current = _coldSegments;
            foreach (var c in current)
                if (pending.Remove(c.FilePath) && pending.Count == 0) break;
            foreach (var s in read)
                if (pending.Remove(s.FilePath)) joined.Add(s);
            _coldPublishingForTest?.Invoke();
            if (joined.Count > 0) _coldSegments = SortedByMaxStartDesc([.. current, .. joined]);
        }
        finally { _lock.ExitWriteLock(); }
        _afterDeferredPublishForTest?.Invoke();

        // THE RANGE GOES AFTER THE PUBLISH, never before. Both read paths ask _unreadable before they
        // take their snapshot, so a read that finds no range here finds the segment there; the other
        // order left an instant in which a window was neither served nor unreadable — read out, and
        // labelled complete, without the file. One removal for all of them: one rebuild.
        var readPaths = new HashSet<string>(read.Count, StringComparer.Ordinal);
        foreach (var s in read) readPaths.Add(s.FilePath);
        _unreadable.RemoveAll(readPaths);

        // The queue entries last: the one that empties the queue ends Degraded, and a caller that sees
        // Available and then reads must find the segment in the snapshot (see _coldScanShort).
        lock (_deferredGate)
        {
            _deferredCold.RemoveAll(d => readPaths.Contains(d.Path));
            PublishColdScanShortLocked();
        }

        // One the catalog would not name is queryable, and queued for the index worker's adoption — as
        // a flush queues one whose registration failed — after the publish, which adoption looks it up in.
        foreach (var s in joined)
            if (s.SegmentId == 0)
                lock (_unnamedSegments) _unnamedSegments.Add(s.FilePath);

        foreach (var s in joined)
            _logger.LogInformation(
                "Cold segment {File}, unreadable at startup, was read by a retry and has joined the cold "
              + "tier: trace queries over [{MinNano}, {MaxNano}] are served from it again", s.FilePath,
                s.MinStartNano, s.MaxStartNano);
        return new DeferredRetryPass(joined.Count, moreDue);
    }

    /// <summary>
    /// A look at a deferred file that saw what no retry reads: no file, or damage (<paramref name="look"/>
    /// is then the file's length and last-write time). Null is no look — the file system would not say
    /// them, or said the file had gone since the read (<see cref="DeferredLook.Of"/>) — and a failure
    /// (<see cref="RescheduleDeferred"/>). Settled only when the look before it saw THE SAME; otherwise
    /// kept on the queue — the store stays Degraded — and looked at again after the first pause, ten
    /// seconds, whatever its failures had grown the backoff to.
    ///
    /// <para><b>ONE LOOK IS NOT A VERDICT.</b> The file was held by somebody until moments ago. On Linux,
    /// where nothing is locked, a restore or a copy still writing it shows a header with no end, which the
    /// reader calls damage — on Windows its writer's handle refuses the reader's open (FileShare.Read), a
    /// failure and not a look — and a restore that writes a copy and renames it over shows no file for an
    /// instant. Settled on one look, a file that was whole a minute later was read by
    /// nobody until a restart, while the store said Available and every trace alert rule read its
    /// window in part — where <c>main</c> stayed Degraded. Two looks at least ten seconds apart that agree on
    /// a file's length and last write (or that it is not there) are a file nobody is writing. Any other
    /// answer in between — a different length or last write, a failed open, a read — starts again.</para>
    ///
    /// <para><b>THE FIRST PAUSE FOR THE SECOND LOOK.</b> The first look comes when the file is due — after
    /// whatever its failures had grown the backoff to, up to ten minutes; the second comes ten seconds
    /// after it. An operator who moved a file aside on the startup Error's advice, once its backoff had
    /// grown to ten minutes, sees the store leave Degraded about ten minutes and ten seconds later at
    /// worst: not twenty, which a second grown wait would have made it.</para>
    ///
    /// <para><b>SHOWN, NOT FOUND.</b> Two opens that found no file are no verdict while the file system
    /// still shows the file — unless it is a link whose target the file system says is gone, which is
    /// settled as gone (<see cref="LinkLeadsNowhere"/>, #193). The first time, it is a file moved out and
    /// straight back: looked at twice again from the first pause. The second time in a row, it is a file no
    /// open finds, and a failure, its pause growing to ten minutes across the looks, said once as a Warning.
    /// The store stays Degraded until an open finds the file and reads it, finds it in a newer format or
    /// damaged at two looks; until the file system no longer shows it and two looks settle it as gone; or
    /// until retention passes the window it claims (<see cref="ExpireDeferredBelow"/>) — never, for a file
    /// that claims none. Its window is reported unreadable until an open reads it or retention passes the
    /// window (<see cref="UnreadableRegionLog.Forget"/>), settled or not; once two looks have settled it,
    /// a restart ends it too.</para>
    ///
    /// <para><b>TWO LOOKS ARE A LIMIT, NOT A PROOF.</b> What they can still mistake: on Linux, a writer
    /// that stalls for ten seconds or more between them — or one that sized the whole file first and
    /// fills it later — settled as damage; and a file moved away for longer than both looks and brought
    /// back only after the second, settled as gone, its catalog entry dropped and its index run deleted.
    /// Either is read by nobody until a restart: the store says Available, the trace list, the span
    /// search and the window statistics report its window unreadable, and a trace alert rule over it
    /// reads it in part and says so. The aggregates (<see cref="GetAggregateStatsAsync"/>) have no word
    /// for a short window and count without it; nothing in the server reads them since #181 (#193).</para>
    /// </summary>
    private void MeetDeferredLook(DeferredColdSegment d, DeferredLook? look, Exception ex)
    {
        if (look is null)
        {
            // NO LOOK (#183 round 4): the file system would not say the file's size and last write, or
            // that it is there at all, so there is nothing for the next look to agree with. Taken as a
            // first look, it came round every ten seconds for ever for a damaged file whose metadata never
            // reads, the store Degraded all the while. A failure, with the failure's growing pause; what
            // an earlier look saw is forgotten.
            //
            // It ENDS A RUN of "shown, not found" (#193): only an open that found bytes gives no look — the
            // read of a damaged file (DeferredLook.Of) — and a file an open found is no file "no open finds".
            // Kept, the next verdict that found the file shown and not found counted as the second in a row.
            lock (_deferredGate) d.ShownNotFound = 0;
            RescheduleDeferred(d, ex);
            return;
        }

        bool confirmed;
        long now = NowMs();
        lock (_deferredGate)
        {
            confirmed = d.Seen == look;
            if (!confirmed)
            {
                // Answered: the file is not on a volume that stays away, so its failures start again —
                // except within a run of verdicts that found it shown and not found (below), whose "no
                // file" is the failure itself: its pause grows across the looks, or it never grew past
                // twenty seconds. An open that found bytes found the file, and ends that run.
                if (!look.Value.Gone) d.ShownNotFound = 0;
                if (d.ShownNotFound == 0) d.Failures = 0;
                d.Seen  = look;
                d.DueMs = now + DeferredRetryDelayMs(0);
            }
        }
        if (!confirmed)
        {
            _logger.LogDebug(ex,
                "Cold segment {File}, unreadable since startup, {Seen} to a retry; it is looked at again in "
              + "{Seconds:N0} s, and settled only if that look sees the same — whatever held it may still be "
              + "writing it", d.Path,
                look is { Gone: true } ? "is not on disk" : "looks damaged", DeferredRetryDelayMs(0) / 1_000);
            return;
        }

        // A pass the engine closed under settles nothing: the next start decides.
        if (Volatile.Read(ref _writesClosed) != 0) return;
        if (look!.Value.Gone)
        {
            // BACK SINCE THE OPEN? (#183 round 4) Two opens found no file; the file system is asked once
            // more before the verdict, for a file moved out and straight back — a restore renaming its
            // copy over — is there again by now. Settled all the same, it was said to be gone and left
            // unread on disk until a restart, its window unreadable and the store Available, its catalog
            // entry kept only by DropCatalogEntryOfGoneFile's own look. There: not settled — a first look
            // again after the first pause, which reads it. Not to be asked: no answer, a failure.
            //
            // A LINK TO NOTHING (#193): the file system shows a link, and an open follows it to a target the
            // file system says is not there. Its data is not behind the link and does not come back by itself,
            // so it is settled as gone after the two looks, as before #190 round 2: the store leaves Degraded,
            // and its catalog entry is kept — DropCatalogEntryOfGoneFile sees the link — for the next start to
            // try it again. Its window stays reported unreadable until retention passes it, or until a restart
            // finds the link's target back or the link removed: a start that finds the link still leading
            // nowhere defers it and settles it again, the store Degraded meanwhile (#194 round 3).
            // Taken for "shown, not found" (below), it held the store Degraded for the life of the process, and
            // a file whose name claims no window never expires: every trace alert rule silent until a restart
            // (_coldScanShort, #183 review 2). A link that does not resolve — a loop, a target the file system
            // will not describe — is not this case: it stays "shown, not found".
            //
            // A LINK INTO A VOLUME NOT MOUNTED IS ONE TOO (#194 round 2): an empty mount point on Linux, a
            // directory or a drive letter with no drive behind it on Windows — the file system says its target
            // is not there, and it is settled as a link to nothing. Its data does come back when the volume is
            // mounted again, but this process does not look for it any more: the next start reads it.
            var  presence      = FileLook.Of(d.Path);
            bool linkToNothing = presence == FilePresence.There && _linkLeadsNowhere(d.Path);
            switch (linkToNothing ? FilePresence.Gone : presence)
            {
                case FilePresence.There:
                    int  shown;
                    bool say = false;
                    lock (_deferredGate)
                    {
                        shown = ++d.ShownNotFound;
                        if (shown == 1)
                        {
                            d.Seen  = null;
                            d.DueMs = NowMs() + DeferredRetryDelayMs(0);
                        }
                        else if (!d.SaidShownNotFound) d.SaidShownNotFound = say = true;
                    }
                    if (shown == 1)
                    {
                        _logger.LogDebug(ex,
                            "Cold segment {File}, unreadable since startup, was not found by two retries but is on "
                          + "disk again; it is tried again in {Seconds:N0} s", d.Path, DeferredRetryDelayMs(0) / 1_000);
                        return;
                    }

                    // SHOWN, AND NOT FOUND, TWICE IN A ROW (#190 round 2): the file system shows the file, it is
                    // no link to nothing (above), and no open finds it. Taken for a file moved out and straight
                    // back every time, it was reset to a first look every ten seconds until a restart, the store
                    // Degraded and nothing said above Debug. A failure, with the failure's growing pause; said
                    // once — with what ends what (#193, #194 round 2). The store's Degraded ends when an open
                    // finds the file and reads it, finds it in a newer format or damaged at two looks; when the
                    // file system no longer shows it and two looks settle it as gone; or when retention passes
                    // the window it claims (ExpireDeferredBelow) — never, for one that claims none. Its window
                    // is reported unreadable until an open reads the file or retention passes the window
                    // (UnreadableRegionLog.Forget, settled or not); once two looks have settled it, a restart
                    // ends it too.
                    if (say)
                    {
                        if (d.Ranged)
                            _logger.LogWarning(ex,
                                "Cold segment {File}, unreadable since startup, is on disk by the file system's word, "
                              + "but no open finds it: twice in a row, two retries at least ten seconds apart found no "
                              + "file where the file system shows one, and it is not a link whose target is gone (such "
                              + "a link is settled as gone). It is tried again with a pause that doubles up to ten "
                              + "minutes. The trace store stays Degraded until an open finds the file and reads it, finds "
                              + "it in a newer format or damaged at two looks; until the file system no longer shows it "
                              + "and two looks settle it as gone; or until retention passes the window recorded for it "
                              + "at startup, [{MinNano}, {MaxNano}]. That window is reported unreadable until an open "
                              + "reads the file or retention passes it — or, once two looks have settled the file, "
                              + "until the service restarts. Said once per file", d.Path, d.ClaimMinNano, d.ClaimMaxNano);
                        else
                            _logger.LogWarning(ex,
                                "Cold segment {File}, unreadable since startup, is on disk by the file system's word, "
                              + "but no open finds it: twice in a row, two retries at least ten seconds apart found no "
                              + "file where the file system shows one, and it is not a link whose target is gone (such "
                              + "a link is settled as gone). It is tried again with a pause that doubles up to ten "
                              + "minutes. The trace store stays Degraded until an open finds the file and reads it, finds "
                              + "it in a newer format or damaged at two looks, or until the file system no longer shows "
                              + "it and two looks settle it as gone. Neither its name nor its header said which window "
                              + "it held, so retention ends neither that nor the unreadable region every trace query "
                              + "reports for it: that lasts until an open reads the file — or, once two looks have "
                              + "settled the file, until the service restarts. Said once per file", d.Path);
                    }
                    RescheduleDeferred(d, ex);
                    return;
                case FilePresence.Unknown:
                    RescheduleDeferred(d, ex);
                    return;
            }
            MeetGoneDeferredSegment(d, ex, linkToNothing);
        }
        else MeetDamagedDeferredSegment(d, ex);
        SettleDeferred(d);
    }

    /// <summary>
    /// A deferred segment two looks have found gone (<see cref="MeetDeferredLook"/>): settled, its window
    /// left unreadable, its catalog entry dropped — or, for a <paramref name="linkToNothing"/>, a link
    /// whose target is gone (#193), kept: <see cref="DropCatalogEntryOfGoneFile"/> sees the link.
    /// </summary>
    private void MeetGoneDeferredSegment(DeferredColdSegment d, Exception ex, bool linkToNothing = false)
    {
        if (linkToNothing)
        {
            // WHAT A RESTART ENDS (#194 round 3): the report of its window, only if the link's target is back by
            // then or the link removed. A start that finds the link still leading nowhere defers it again, as
            // this one did, and two looks settle it again — the store Degraded meanwhile, its window unreadable.
            if (d.Ranged)
                _logger.LogWarning(ex,
                    "Cold segment {File}, unreadable since startup, is a link whose target is gone: two retries at "
                  + "least ten seconds apart found nothing behind it, and the file system says its target is not "
                  + "there. The trace store is not held Degraded for it, and the link is left where it is. The window "
                  + "recorded for it at startup, [{MinNano}, {MaxNano}], stays reported as unreadable until retention "
                  + "passes that window, or until a restart finds the link's target back or the link removed; a start "
                  + "that finds the link still leading nowhere defers it again, and the trace store is Degraded until "
                  + "two looks settle it the same way",
                    d.Path, d.ClaimMinNano, d.ClaimMaxNano);
            else
                _logger.LogWarning(ex,
                    "Cold segment {File}, unreadable since startup, is a link whose target is gone: two retries at "
                  + "least ten seconds apart found nothing behind it, and the file system says its target is not "
                  + "there. The trace store is not held Degraded for it, and the link is left where it is. Neither its "
                  + "name nor its header said which window it held, so every trace query reports an unreadable region "
                  + "until a restart finds the link's target back or the link removed; a start that finds the link "
                  + "still leading nowhere defers it again, and the trace store is Degraded until two looks settle it "
                  + "the same way", d.Path);
            DropCatalogEntryOfGoneFile(d.Path);
            return;
        }

        // The exception to "moved aside" is a file that LEFT the snapshot between the scan's listing and
        // its check of it, because retention took it while it was held — not a merge, which starts a
        // minute after the load (TraceCompactionWorker): deferred all the same, and gone now by this
        // engine's own hand, its spans past retention. Either way the window recorded for it stays
        // reported unreadable — over-reported in the exception, never under — and the store is not held
        // Degraded for it (#183 review 2): the load has reached what the disk holds, and a restart would
        // not find the file either.
        if (d.Ranged)
            _logger.LogWarning(ex,
                "Cold segment {File}, unreadable since startup, is gone from disk: two retries at least ten "
              + "seconds apart found no file. The window recorded for it at startup, [{MinNano}, {MaxNano}], "
              + "stays reported as unreadable until the service restarts or retention passes that window. The "
              + "trace store is not held Degraded for it", d.Path, d.ClaimMinNano, d.ClaimMaxNano);
        else
            _logger.LogWarning(ex,
                "Cold segment {File}, unreadable since startup, is gone from disk: two retries at least ten "
              + "seconds apart found no file. Neither its name nor its header said which window it held, so "
              + "every trace query reports an unreadable region until the service restarts. The trace store is "
              + "not held Degraded for it", d.Path);
        DropCatalogEntryOfGoneFile(d.Path);
    }

    /// <summary>
    /// A deferred segment two looks have found damaged and unchanged (<see cref="MeetDeferredLook"/>).
    /// Unlike at startup (<see cref="MeetDamagedColdSegment"/>), never deleted; see the comment inside.
    /// </summary>
    private void MeetDamagedDeferredSegment(DeferredColdSegment d, Exception ex)
    {
        // A RETRY DOES NOT DELETE. Two looks that agree are a file nobody is writing NOW, not a file
        // nobody will finish: a restore that stalled for ten seconds is the same length twice. The
        // startup scan takes the risk of deleting such a file for one instant per start; a retry would
        // take it on every tick for the life of the process, and the file a restore was bringing back
        // would go with its sidecars. So it is kept, its window unreadable, and settled — the store
        // leaves Degraded without a restart — and the next start decides as for any file it finds
        // damaged: deleted with its window recorded when its header can be read, kept when not; read,
        // if what was writing it has finished by then.
        //
        // ITS WINDOW IS WHAT IT CLAIMS NOW. Held at startup, a file whose name says nothing claimed every
        // window — its header could not be read either. Now the header can be (a version this build
        // knows), and that is the window: left at every window, one damaged copy made the whole install
        // unreadable until a restart, under a banner promising a background retry that no longer comes.
        // A file that claims nothing now keeps what was recorded for it when it was deferred: the header
        // the scan could read then — or, if it could read none either, every window.
        string file = d.Path;
        if (UnreadableRegionLog.TryClaimedRange(file, out long minNano, out long maxNano))
        {
            _unreadable.Replace(file, minNano, maxNano);
            _logger.LogError(ex,
                "Cold segment {File}, unreadable since startup, was opened by two retries at least ten seconds "
              + "apart and its bytes are damaged, its size and last write unchanged in between. It is left on "
              + "disk, not deleted, and every trace query over the window it claims, [{MinNano}, {MaxNano}], "
              + "reports an unreadable region until the next start, which deletes it if its header can still be "
              + "read then and keeps it otherwise, or until retention passes that window. If something was still "
              + "writing it, restart once that is done",
                file, minNano, maxNano);
        }
        else if (d.Ranged)
            _logger.LogError(ex,
                "Cold segment {File}, unreadable since startup, was opened by two retries at least ten seconds "
              + "apart and its bytes are damaged, its header too, its size and last write unchanged in between. "
              + "It is left on disk, not deleted, and every trace query over the window recorded for it at "
              + "startup, [{MinNano}, {MaxNano}], reports an unreadable region until the file is moved aside and "
              + "the service restarted, or until retention passes that window", file, d.ClaimMinNano, d.ClaimMaxNano);
        else
            _logger.LogError(ex,
                "Cold segment {File}, unreadable since startup, was opened by two retries at least ten seconds "
              + "apart and its bytes are damaged, its header too, its size and last write unchanged in between. "
              + "It is left on disk, not deleted, and since neither its name nor its header says which window it "
              + "holds, every trace query reports an unreadable region until the file is moved aside and the "
              + "service restarted", file);
    }

    /// <summary>
    /// A failed attempt: the next one waits <see cref="DeferredRetryDelayMs"/> of the failures so far,
    /// FROM NOW — the end of the attempt. From the start of the pass, an open that took longer than the
    /// pause came back already due, and a slow volume had the pass's first file opened again before the
    /// second had been tried once. A failure sees nothing: what an earlier look saw is forgotten, and the
    /// next look that sees damage or no file is a first look again (<see cref="MeetDeferredLook"/>).
    /// </summary>
    private void RescheduleDeferred(DeferredColdSegment d, Exception ex)
    {
        int  failures;
        long delayMs;
        long now = NowMs();
        lock (_deferredGate)
        {
            failures = ++d.Failures;
            delayMs  = DeferredRetryDelayMs(failures);
            d.DueMs  = now + delayMs;
            d.Seen   = null;
        }
        _logger.LogDebug(ex,
            "Cold segment {File} is still unreadable on retry {Attempt}; trying again in {Seconds:N0} s",
            d.Path, failures, delayMs / 1_000);
    }

    /// <summary>Takes <paramref name="d"/> off the queue — found to be something no retry will read.</summary>
    private void SettleDeferred(DeferredColdSegment d)
    {
        lock (_deferredGate)
        {
            _deferredCold.Remove(d);
            PublishColdScanShortLocked();
        }
    }

    /// <summary>
    /// RETENTION'S BOUND ON THE QUEUE, as <see cref="UnreadableRegionLog.Forget"/> is on the ranges, by
    /// the same cutoff and the same test — a window whose end is BELOW the cutoff, as the cold segments'
    /// own (<c>MaxStartNano &lt; cutoff</c>): a deferred segment whose claimed window lies wholly below it is
    /// not retried any more, and no longer holds the store Degraded. Its window may not be asked for, so
    /// every read the store answers is whole without it; held, a file that never reads — refused by its
    /// permissions — kept every trace alert rule silent for ever over data retention had already passed.
    /// The file is left on disk: a start that can read it serves it until retention deletes it, and one
    /// that cannot defers it again, for this to take off the queue again. One that claims no window
    /// claims every window, and never expires. Returns how many it took off the queue.
    /// </summary>
    private int ExpireDeferredBelow(long cutoffNano)
    {
        List<string>? expired = null;
        lock (_deferredGate)
        {
            for (int i = _deferredCold.Count - 1; i >= 0; i--)
            {
                var d = _deferredCold[i];
                if (!d.Ranged || d.ClaimMaxNano >= cutoffNano) continue;
                _deferredCold.RemoveAt(i);
                (expired ??= []).Add(d.Path);
            }
            if (expired is null) return 0;
            PublishColdScanShortLocked();
        }
        foreach (string path in expired)
            _logger.LogWarning(
                "Cold segment {File}, unreadable since startup, was never read by a retry, and retention has "
              + "now passed the window it claims: it is no longer retried and no longer keeps the trace store "
              + "Degraded. It is left on disk: a start that can read it serves it until retention deletes it; "
              + "one that cannot leaves it to retention again, as now", path);
        return expired.Count;
    }

    /// <summary>Test hook: <see cref="ExpireDeferredBelow"/> at a cutoff the test chooses, to the nanosecond.</summary>
    internal int ExpireDeferredBelowForTest(long cutoffNano) => ExpireDeferredBelow(cutoffNano);

    /// <summary>Republishes <see cref="_coldScanShort"/> from its two reasons. Under <see cref="_deferredGate"/>.</summary>
    private void PublishColdScanShortLocked() =>
        Volatile.Write(ref _coldScanShort, _coldScanFailed || _deferredCold.Count > 0 ? 1 : 0);

    /// <summary>Whether the snapshot holds <paramref name="path"/>. A walk of every cold segment: not for a per-request path.</summary>
    private bool InColdSnapshot(string path) =>
        Array.Exists(_coldSegments, s => string.Equals(s.FilePath, path, StringComparison.Ordinal));

    /// <summary>
    /// The evidence <see cref="MeetMissingSegmentFile"/> asks for before it believes a file is gone,
    /// for a file the snapshot does not hold: true when the data directory is not there, or holds no
    /// segment file and not even the log this engine opened — a volume unmounted, or one back empty
    /// for a moment, not a file moved aside.
    /// </summary>
    private bool DataVolumeLooksAbsent() =>
        !Directory.Exists(_dataDir) || (NoSegmentFilesLeft(_dataDir) && !WalFileStillThere());

    /// <summary>
    /// What <see cref="ReconcileCatalog"/> does at startup for an entry whose file is gone, for one file
    /// a retry has just seen go — moved aside or quarantined: the entry dropped, its index runs
    /// retired, rather than left naming the file until the next start. Only when the file system says
    /// the file is gone; a manifest that will not take the write leaves it to that start.
    /// </summary>
    private void DropCatalogEntryOfGoneFile(string path)
    {
        if (FileLook.Of(path) != FilePresence.Gone) return;
        try
        {
            List<ulong>? ids = null;
            foreach (var (id, entry) in _manifest.Segments)
                if (string.Equals(entry.FilePath, path, StringComparison.Ordinal)) (ids ??= []).Add(id);
            if (ids is not null) RetireDroppedRuns(_manifest.RemoveSegments(ids));
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Trace catalog could not drop the entry of {File}; the next start reconciles it", path);
        }
    }

    /// <summary>The <c>.tix</c> that sits beside a segment: same base name, different extension.</summary>
    private static string IndexPathFor(string trcPath) => Path.ChangeExtension(trcPath, ".tix");

    /// <summary>
    /// Closes and deletes runs the catalog has just stopped naming.
    ///
    /// <para>A merged run outlives all of its segments eventually, and until this existed the only
    /// thing that noticed was the startup sweep — so between two restarts an install accumulated
    /// open readers holding a bloom in native memory and handles on files no lookup would ever
    /// consult. Per-segment runs were always cleaned up by name because their path is derivable
    /// from the segment's; <c>tix-L*.tix</c> has no segment to derive it from, which is exactly why
    /// the catalog now hands the paths back.</para>
    /// </summary>
    private void RetireDroppedRuns(IReadOnlyList<string> paths)
    {
        // deleteFiles, not a delete loop here: the file is unlinked by the last hold on its reader,
        // so a lookup already inside one never meets a path that has stopped existing. See
        // TraceIndexStore.Remove.
        if (paths.Count > 0) _index.Remove(paths, deleteFiles: true);
    }

    /// <summary>
    /// Segments the backfill has tried and failed on. Without it a segment whose index cannot be
    /// read is picked again on every pass, for ever, at whatever rate the worker runs.
    /// </summary>
    private readonly HashSet<ulong> _backfillFailed = new();

    /// <summary>
    /// Segments that are published and queryable but never made it into the catalog, because a
    /// manifest write threw during their flush, the load's reconcile, a retry's, or the catalog step of
    /// the merge that wrote them. Adopted by the index
    /// worker (<see cref="AdoptUnnamedSegments"/>) rather than left until the next restart: an unnamed
    /// segment is invisible to the index for as long as the process lives, and being v4 it has no
    /// per-segment trace index either, so every lookup that reaches it pays a full span scan.
    /// </summary>
    private readonly HashSet<string> _unnamedSegments = new(StringComparer.Ordinal);

    /// <summary>
    /// What the trace-id index is currently worth, in the numbers an operator needs to answer two
    /// questions: is the migration finished, and what is it costing.
    ///
    /// <para>These were the numbers nobody had. The whole reason the fan-out went unnoticed is
    /// that the segment count and the size of their indexes were invisible from outside — so the
    /// first thing this feature owes anyone is a way to see them, before and after.</para>
    /// </summary>
    public TraceIndexReport DescribeIndex()
    {
        var segs = _coldSegments;
        int covered = 0;
        long spans = 0;
        foreach (var s in segs)
        {
            spans += s.SpanCount;
            if (s.SegmentId != 0 && _manifest.IsCovered(s.SegmentId)) covered++;
        }

        long runBytes = 0;
        foreach (var run in _manifest.Runs)
        {
            try { runBytes += new FileInfo(run.FilePath).Length; }
            catch { /* a run being replaced right now; the total is a report, not an invariant */ }
        }

        var (runs, retained) = _index.Stats;
        return new TraceIndexReport
        {
            ColdSegments      = segs.Length,
            CoveredSegments   = covered,
            ColdSpans         = spans,
            OpenRuns          = runs,
            IndexBytesOnDisk  = runBytes,
            IndexBytesInMemory= retained,
            CatalogGeneration = _manifest.Generation,
        };
    }

    /// <summary>How much of the cold tier the trace-id index answers for.</summary>
    internal (int Covered, int Total) IndexCoverage
    {
        get
        {
            var segs = _coldSegments;
            int covered = 0;
            foreach (var s in segs)
                if (s.SegmentId != 0 && _manifest.IsCovered(s.SegmentId)) covered++;
            return (covered, segs.Length);
        }
    }

    /// <summary>
    /// Gives a catalog id to every queued segment the catalog has not named — its registration threw at
    /// a flush, at the load's reconcile, when a retry read it or at the merge that wrote it — and puts it
    /// back in the snapshot
    /// carrying it: one manifest generation and one snapshot replacement for the whole queue. Cheap and
    /// usually a no-op: the set is empty on a healthy engine.
    ///
    /// <para>CALLED WHATEVER THE BACKFILL MODE IS, and it used to sit inside
    /// <see cref="BackfillNextSegment"/>, which the worker gates on the mode. So
    /// <c>IndexBackfill: Off</c> — an option whose documentation says the only difference is speed
    /// — quietly turned off the one thing that repairs a segment stuck at id 0, along with every
    /// other "this heals by itself" this engine claims. It is not an index operation: a segment
    /// with no id is invisible to the catalog, to retention's accounting and to any future feature
    /// that needs identity, whether or not anything is indexing it.</para>
    /// </summary>
    internal void AdoptUnnamedSegments()
    {
        if (!TryBeginHeavyPhase()) return;
        try { AdoptUnnamedSegmentsCore(); }
        finally { EndHeavyPhase(); }
    }

    /// <summary>
    /// Paths a running compaction pass has CLAIMED: it is about to retire them from the catalog and
    /// unlink them. Under <see cref="_adoptionGate"/>.
    /// </summary>
    private readonly HashSet<string> _mergingPaths = new(StringComparer.Ordinal);

    /// <summary>
    /// Makes "claimed by a merge" and "registered by adoption" mutually exclusive: adoption holds it
    /// across its check of <see cref="_mergingPaths"/> AND its registration, and a compaction pass
    /// takes it to claim its sources, then resolves their ids. So either the adoption finished first
    /// — and the pass, resolving after its claim, retires the id adoption gave — or the pass claimed
    /// first and adoption leaves the path queued, to find it gone on a later pass.
    ///
    /// <para><b>Why both halves.</b> Resolving the ids alone left a window: an adoption landing after
    /// the resolution registered a file the merge was about to delete, and the catalog named it for
    /// good. Skipping claimed paths alone left the other one: an adoption that finished between the
    /// merge's plan and its claim gave an id the plan never saw. Lock order: this, then the engine
    /// lock (the rename); nothing takes them the other way round.</para>
    /// </summary>
    private readonly Lock _adoptionGate = new();

    /// <summary>
    /// Test seam: called by adoption under <see cref="_adoptionGate"/> right before its manifest write —
    /// a throw from it is that write's refusal. Null in production.
    /// </summary>
    internal Action? _beforeAdoptionRegistrationForTest;

    /// <summary>
    /// Test seam: called by adoption under <see cref="_adoptionGate"/> once it has drafted the entries it
    /// would write, before it asks whether a shutdown has begun. Null in production.
    /// </summary>
    internal Action? _adoptionDraftedForTest;

    /// <summary>
    /// Test seam: called by adoption under <see cref="_adoptionGate"/> once it has copied its queue, before it writes
    /// the removals the catalog refused. Null in production.
    /// </summary>
    internal Action? _adoptionQueueCopiedForTest;

    /// <summary>Test hook: how many times adoption has replaced the cold snapshot to rename what it adopted.</summary>
    internal int AdoptionSnapshotSwapsForTest => Volatile.Read(ref _adoptionSnapshotSwaps);
    private int _adoptionSnapshotSwaps;

    /// <summary>Test hook: the paths queued for adoption.</summary>
    internal string[] UnnamedSegmentsForTest { get { lock (_unnamedSegments) return [.. _unnamedSegments]; } }

    /// <summary>
    /// Test hook: queues <paramref name="path"/> for adoption, as a flush whose registration failed
    /// queues its segment.
    /// </summary>
    internal void QueueForAdoptionForTest(string path)
    {
        lock (_unnamedSegments) _unnamedSegments.Add(path);
    }

    /// <summary>Test hook: claims <paramref name="path"/> as a compaction pass claims its sources, or lets it go.</summary>
    internal void ClaimForMergeForTest(string path, bool claim)
    {
        lock (_adoptionGate)
            if (claim) _mergingPaths.Add(path);
            else       _mergingPaths.Remove(path);
    }

    private void AdoptUnnamedSegmentsCore()
    {
        if (!HasPendingRemovals)
            lock (_unnamedSegments)
                if (_unnamedSegments.Count == 0) return;

        // THE WHOLE QUEUE IN ONE GENERATION, AND ONE SNAPSHOT REPLACEMENT. The queue used to be the
        // tail of a flush whose registration failed — a path or two — and adopting it one path at a
        // time was two manifest commits a path, each a rewrite and an fsync of the whole catalog, and
        // a copy and sort of the whole snapshot under the write lock. Since the load's reconcile and a
        // retry queue what a refused manifest would not name, the queue can be the whole load: thousands
        // of paths on the first start after an upgrade, O(N²) bytes, 2N fsyncs and N write locks in one
        // heavy phase that a shutdown waits behind — and, while the manifest kept refusing, N failed
        // commits on every tick. AdoptSegments is the load's own answer to exactly that.
        lock (_adoptionGate)
        {
            // THE QUEUE FIRST, THEN THE SNAPSHOT — in this order (#183 round 4). A segment is queued only
            // after its publish (a flush's, the load's, a retry's, a merge's), so every path in this copy
            // of the queue is in the snapshot read after it, unless something has taken it out since:
            // what "not in the snapshot" below means. Read the other way round, a segment published
            // between the two reads was in the queue and not in the snapshot, and left the queue as a
            // merge's — unnamed for the life of the process.
            string[] pending;
            lock (_unnamedSegments) pending = [.. _unnamedSegments];
            _adoptionQueueCopiedForTest?.Invoke();

            // THE REMOVALS THE CATALOG REFUSED, under this gate and AFTER the copy of the queue: a merge's output
            // adopted while the catalog still names its sources is the double count the removal is kept against.
            // A merge keeps its removal before it queues its output, and does neither under this gate, so a copy
            // that holds the output was made after its removal was kept, and this write sees it. Written before
            // the copy, a removal kept in between went unseen, and the output it was kept for was adopted beside
            // its sources. One whose removal will not write yet stays queued, unnamed (waitingSources).
            var waitingSources = WritePendingRemovals(atStop: false);

            var byPath = new Dictionary<string, SpanSegmentInfo>(_coldSegments.Length, StringComparer.Ordinal);
            foreach (var s in _coldSegments) byPath.TryAdd(s.FilePath, s);

            var paths  = new List<string>(pending.Length);
            var drafts = new List<TraceSegmentEntry>(pending.Length);
            List<string>? done = null;
            foreach (string path in pending)
            {
                // A SHUTDOWN THAT BEGINS WHILE THE DRAFTS ARE MADE ends the pass at the next path (#183
                // round 4): each one costs a look at the file system under this gate, and a queue the
                // size of the load on a slow share is thousands of them, out of the time a shutdown
                // waits. The paths stay queued, and the next start's reconcile names them.
                if (Volatile.Read(ref _writesClosed) != 0) return;

                // A merge has claimed it: it is leaving the catalog and the disk. Left queued; the
                // next pass finds it gone from the snapshot (or its file gone) and drops it.
                if (_mergingPaths.Contains(path)) continue;

                // A merge's output whose sources the catalog still names: left queued until their removal writes.
                if (waitingSources is not null && waitingSources.Contains(path)) continue;

                // OFF THE QUEUE, UNNAMED, when there is nothing to name: not in the snapshot — a merge or
                // retention took it out; named already — which nothing does today: a path is queued only at
                // id 0, and only adoption names a snapshot entry, under this gate, taking the path off the
                // queue as it does; kept so that a path named some other way one day gets no second id —
                // or its file gone. Gone only when the file system says so. A file that could not be looked
                // at is ADOPTED, as a file that is there would be: the snapshot lists it, and one that is
                // really gone is dropped at the next start, when the file system says so — where
                // File.Exists's false unnamed it for the life of the process (#138 item 7).
                if (!byPath.TryGetValue(path, out var seg) || seg.SegmentId != 0 || FileLook.Of(path) == FilePresence.Gone)
                {
                    (done ??= []).Add(path);
                    continue;
                }
                paths.Add(path);
                drafts.Add(new TraceSegmentEntry(0, seg.FilePath, seg.MinStartNano, seg.MaxStartNano, seg.SpanCount));
            }
            if (done is not null) lock (_unnamedSegments) _unnamedSegments.ExceptWith(done);
            if (drafts.Count == 0) return;
            _adoptionDraftedForTest?.Invoke();

            // A shutdown has begun: the pass ends here, and the next start's reconcile names them.
            if (Volatile.Read(ref _writesClosed) != 0) return;

            // RETENTION DOES NOT TAKE THIS GATE (PruneCore), and never did: a path it deletes between these
            // drafts and the write below is named by the catalog until the next start's reconcile drops
            // the entry — harmless, by #186's review (item 5), and said here so that it is not looked
            // for again.
            IReadOnlyList<ulong> ids;
            try
            {
                _beforeAdoptionRegistrationForTest?.Invoke();
                ids = _manifest.AdoptSegments(drafts);
            }
            catch (Exception ex)
            {
                // One line a pass, not one a path: they all met the same refusal.
                _logger.LogDebug(ex, "Trace catalog could not adopt {Count} segment(s) it has not named; retrying later",
                    drafts.Count);
                return;
            }
            RenameSegmentsInSnapshot(paths, ids);
            lock (_unnamedSegments) _unnamedSegments.ExceptWith(paths);
            _logger.LogInformation(
                "Trace catalog adopted {Count} segment(s) it had not named — their registration had failed at a "
              + "flush, at the load, when a retry read them or at the merge that wrote them", paths.Count);
        }
    }

    /// <summary>
    /// Gives the cold snapshot's entries for <paramref name="paths"/> the catalog ids
    /// <paramref name="ids"/> holds in the same order — ONE replacement, under the write lock. Matched by
    /// PATH, like <see cref="WriteBackWeights"/>: an entry read before the lock may have been replaced
    /// since (a pass writing back a weight), and a reference match then renamed nothing while the catalog
    /// had already named the file. Not re-sorted: an id is not what the snapshot is ordered by.
    /// </summary>
    private void RenameSegmentsInSnapshot(List<string> paths, IReadOnlyList<ulong> ids)
    {
        var idOf = new Dictionary<string, ulong>(paths.Count, StringComparer.Ordinal);
        for (int i = 0; i < paths.Count; i++) idOf[paths[i]] = ids[i];
        _lock.EnterWriteLock();
        try
        {
            var current = _coldSegments;
            var next    = new SpanSegmentInfo[current.Length];
            for (int i = 0; i < current.Length; i++)
                next[i] = idOf.TryGetValue(current[i].FilePath, out ulong id) ? current[i].WithSegmentId(id) : current[i];
            _coldSegments = next;
            _adoptionSnapshotSwaps++;
        }
        finally { _lock.ExitWriteLock(); }
    }

    /// <summary>
    /// Merges index runs into fewer, bigger ones when a level has accumulated enough. Returns
    /// whether it did any work.
    ///
    /// <para>ONE MERGE PER CALL, like the backfill, and for the same reason: the caller owns the
    /// pace. Unlike the backfill this can be skipped forever with no consequence but memory —
    /// which is exactly the trade it manages, so it only runs when a level is genuinely full.</para>
    ///
    /// <para>THE MANIFEST IS TOUCHED ONCE, AFTER THE RENAME. Coverage is unchanged by construction
    /// (the merged run carries the union of its inputs'), so there is no instant at which a segment
    /// is vouched for by a file that does not exist, and a crash anywhere before the manifest write
    /// leaves a temp file nobody names.</para>
    /// </summary>
    internal bool CompactIndexOnce(CancellationToken ct = default)
    {
        if (!_indexEnabled) return false;
        if (!TryBeginHeavyPhase()) return false;
        try { return CompactIndexOnceCore(ct); }
        finally { EndHeavyPhase(); }
    }

    private bool CompactIndexOnceCore(CancellationToken ct)
    {
        var batch = TraceIndexCompactor.SelectMergeBatch(_manifest.Runs, IndexMergeMaxEntries);
        if (batch.Count == 0) return false;

        ct.ThrowIfCancellationRequested();

        // LIVENESS COMES FROM THE CATALOG, NOT FROM THE SNAPSHOT, and the difference is a window
        // wide enough to lose a segment in permanently.
        //
        // A flush publishes into Segments / Runs / Covered and only then swaps _coldSegments, and
        // this method takes no engine lock — the backfill worker calls it straight through. Judging
        // liveness by _coldSegments therefore lets a merge run inside that window, decide the
        // freshly published segment is dead, drop every entry of its run as garbage, exclude it
        // from the merged run's CoveredSegments, and then ReplaceRuns takes its run away. When the
        // swap lands, that segment is covered with no run anywhere holding its entries, and
        // GetTraceAsync's covered/no-hit branch skips it: every trace in it returns empty.
        //
        // The other coverage faults in this design heal at startup. That one does not — nothing
        // re-derives Covered from the runs. Building the set from _manifest.Segments, which is the
        // same structure the coverage claim lives in, is what makes this method's "coverage is
        // unchanged by construction" true rather than nearly true.
        var live = new HashSet<ulong>(_manifest.Segments.Keys);

        var merged = new TraceIndexCompactor(_dataDir, _logger).Merge(batch, live);
        if (merged is not { } run)
        {
            // Nothing usable came out. Leaving the manifest alone leaves coverage exactly as it
            // was, which is the whole safety story of this operation.
            return false;
        }

        // OPEN THE MERGED RUN BEFORE THE MANIFEST HEARS ABOUT IT. ReplaceRuns is what transfers the
        // coverage claim onto it; if the open then fails, every segment the batch covered is
        // claimed with nothing serving it — and unlike the other coverage faults here, the sources
        // are already gone from the manifest, so a restart cannot put it right. Failing before the
        // manifest is touched leaves the old runs exactly as they were, which is the state the
        // merge was trying to improve on and is always safe.
        if (!_index.Add(run))
        {
            try { if (File.Exists(run.FilePath)) File.Delete(run.FilePath); }
            catch (Exception ex) { _logger.LogDebug(ex, "Could not delete the unusable merged run {Path}", run.FilePath); }
            return false;
        }

        var oldPaths = batch.Select(static r => r.FilePath).ToList();
        try
        {
            _manifest.ReplaceRuns(oldPaths, [run]);
        }
        catch (Exception ex)
        {
            // THE ONE STEP THAT CAN FAIL AFTER THE READER IS OPEN. Commit saves before it
            // publishes, so a throw here leaves memory and disk both still naming the OLD runs —
            // correct, and complete. What is left over is this process's reader and the merged
            // file, which no manifest names: the startup sweep would eventually take the file, but
            // the reader would hold its bloom and its handle until the process ended, and every
            // later merge would add another. Undoing it here costs one deleted file.
            _logger.LogWarning(ex,
                "Could not record the merged trace-index run — the existing runs are untouched "
              + "and the merge will be retried");
            _index.Remove([run.FilePath]);
            try { if (File.Exists(run.FilePath)) File.Delete(run.FilePath); }
            catch (Exception del) { _logger.LogDebug(del, "Could not delete the unrecorded merged run {Path}", run.FilePath); }
            return false;
        }

        // The old ones close only now: for the instant both are open a lookup can see the key
        // twice, which the read path already tolerates (a trace legitimately lives in two
        // segments). Closing them first would let a lookup find it in neither.
        //
        // AND THE FILES GO WITH THE LAST HOLD, NOT HERE. Unlinking them on this line undid the
        // overlap the two lines above just bought: a retired reader keeps no handle — ScanBlock
        // REOPENS the run for every block — so a lookup still holding one reads a path that no
        // longer exists. Under the old bool protocol that was swallowed as "not present"; under
        // the tri-state one it is Unreadable, and the store then treats EVERY segment the run
        // covered as unanswerable. For an L3 merge that is a thousand segments dropping to a full
        // scan because a file was deleted on purpose a microsecond earlier.
        _index.Remove(oldPaths, deleteFiles: true);
        return true;
    }

    /// <summary>
    /// Indexes ONE segment that has no run yet, and returns whether it did any work.
    ///
    /// <para>ONE AT A TIME, ON PURPOSE. Building a run means reading a segment's whole trace index
    /// — the expensive read this feature exists to abolish — so the backfill is the one place that
    /// still pays it. Paid once per segment in the background it buys every later lookup; paid for
    /// forty segments in a row on a 512 MB box it competes with ingest. The caller decides the
    /// pace; this method decides nothing but which segment is next.</para>
    ///
    /// <para>The order is: build the run, fsync it, rename it, and only THEN claim coverage. A
    /// crash anywhere before the last step costs a rebuilt run. The other order would leave a
    /// segment the index is trusted for with nothing behind the trust.</para>
    /// </summary>
    internal bool BackfillNextSegment(CancellationToken ct = default)
    {
        if (!_indexEnabled) return false;
        if (!TryBeginHeavyPhase()) return false;
        try { return BackfillNextSegmentCore(ct); }
        finally { EndHeavyPhase(); }
    }

    private bool BackfillNextSegmentCore(CancellationToken ct)
    {
        var segs = _coldSegments;

        SpanSegmentInfo? next = null;
        foreach (var s in segs)
        {
            if (s.SegmentId == 0 || _manifest.IsCovered(s.SegmentId)) continue;
            lock (_backfillFailed) { if (_backfillFailed.Contains(s.SegmentId)) continue; }
            next = s;
            break;
        }
        if (next is null) return false;

        ct.ThrowIfCancellationRequested();
        try
        {
            var map = SpanReader.ReadTraceIndex(next.FilePath);
            if (map is null)
            {
                // THE READ COULD NOT ACCOUNT FOR EVERY SPAN. A footer whose traceIdxOffset was
                // torn short still decodes and still ends the walk inside the file, so the map
                // that came back is well-formed and INCOMPLETE. Indexing it would claim coverage
                // — permission to skip the segment — over spans the scan never reached, and the
                // failure mode of that is a trace that quietly returns fewer spans than it has.
                // Uncovered is the safe state: the segment stays on the scanning path, whole.
                lock (_backfillFailed) _backfillFailed.Add(next.SegmentId);
                _logger.LogWarning(
                    "Trace index backfill refused {File}: its span count does not match its header, "
                  + "so an index built from it would vouch for spans that were never read. The "
                  + "segment stays uncovered and fully queryable by scanning",
                    Path.GetFileName(next.FilePath));
                return true;
            }
            if (map.Count == 0)
            {
                // A v2 segment, or one with no traces. Nothing to index and nothing to retry —
                // compaction migrates v2 to v3 in the background and it becomes eligible then.
                lock (_backfillFailed) _backfillFailed.Add(next.SegmentId);
                return true;
            }

            var run = WriteIndexRun(next, next.SegmentId, map);
            if (run is not { } r)
            {
                lock (_backfillFailed) _backfillFailed.Add(next.SegmentId);
                return true;
            }

            // Opened before the claim: MarkCovered is what lets this segment be skipped, and a
            // claim whose run will not open omits the segment's spans until the next restart.
            if (!_index.Add(r))
            {
                lock (_backfillFailed) _backfillFailed.Add(next.SegmentId);
                return true;
            }
            _manifest.MarkCovered(next.SegmentId, r);
            _logger.LogDebug("Trace index backfilled {File}: {Traces} traces",
                Path.GetFileName(next.FilePath), map.Count);
            return true;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            // Nothing here may cost the engine anything. The segment stays readable and uncovered,
            // and is not tried again — a file whose index will not parse will not parse next time.
            lock (_backfillFailed) _backfillFailed.Add(next.SegmentId);
            _logger.LogWarning(ex,
                "Trace index backfill skipped {File} — it stays queryable by scanning", next.FilePath);
            return true;
        }
    }

    /// <summary>
    /// Writes the per-segment index run, or returns null when it cannot be written.
    ///
    /// <para>NULL IS A COMPLETE ANSWER, and the caller must pass it on: a segment recorded without
    /// a run is a segment outside the coverage set, which is a segment read exactly as it was read
    /// before the index existed. Nothing here is allowed to fail a flush — the spans are already
    /// durable by this point, and an index is an optimisation over data that is safe either
    /// way.</para>
    /// </summary>
    private TraceIndexRun? WriteIndexRun(
        SpanSegmentInfo segment, ulong segmentId, Dictionary<TraceId, List<uint>>? traceIndex)
    {
        if (traceIndex is null || !_indexEnabled || SuppressIndexRunsForTest) return null;
        try
        {
            var w = new TraceIndexWriter();
            foreach (var (traceId, offsets) in traceIndex)
                w.Add(traceId, segmentId, [.. offsets]);
            return WriteRun(w, segment, segmentId);
        }
        catch (Exception ex)
        {
            NoteIndexRunFailed(ex, segment);
            return null;
        }
    }

    /// <summary>
    /// The same, from the segment writer's own sorted refs (TS#7(c)) — the flush's and the merge's
    /// run. The backfill's map, read out of a v3 file, takes the overload above. An empty
    /// <paramref name="traceIndex"/> (the writer handed nothing over) is the null of that one.
    /// </summary>
    private TraceIndexRun? WriteIndexRun(SpanSegmentInfo segment, ulong segmentId, TraceIndexPairs? traceIndex)
    {
        if (traceIndex is null || !_indexEnabled || SuppressIndexRunsForTest) return null;
        try
        {
            var w = new TraceIndexWriter();
            w.AddSegment(traceIndex, segmentId);
            return WriteRun(w, segment, segmentId);
        }
        catch (Exception ex)
        {
            NoteIndexRunFailed(ex, segment);
            return null;
        }
    }

    private TraceIndexRun WriteRun(TraceIndexWriter w, SpanSegmentInfo segment, ulong segmentId)
    {
        var written = w.Write(IndexPathFor(segment.FilePath), level: 1, coveredSegments: [segmentId]);
        _afterIndexRunWrittenForTest?.Invoke(written.FilePath);
        return written;
    }

    private void NoteIndexRunFailed(Exception ex, SpanSegmentInfo segment) =>
        _logger.LogWarning(ex,
            "Could not write the trace-id index for {File} — the segment stays outside the "
          + "index's coverage and is read by scanning, as before", segment.FilePath);

    /// <summary>
    /// Reconciles the catalog against what is actually on disk, and hands back the discovered
    /// segments carrying their ids.
    ///
    /// <para>THE DIRECTORY WINS, ALWAYS. That is the whole shape of this method and the reason the
    /// catalog can never become the single point of truth the scan is today. A file with no entry
    /// is ADOPTED — it gets an id, which is how every segment written before this catalog existed
    /// enters it, and how a segment survives a crash between its rename and its manifest write. An
    /// entry with no file is DROPPED, and with it any claim that the index covers it, because an
    /// index vouching for a file that is not there is the silent under-report this engine keeps
    /// closing.</para>
    ///
    /// <para>One file with no entry does not reach this method: one a compaction that did not finish
    /// left — a source that outlived its delete, or a merged segment never catalogued — every span of
    /// which the catalogued segments hold. The start has moved it aside by then
    /// (<see cref="SetAsideRedundantSegments"/>) — adopted, it was those spans a second time.</para>
    ///
    /// <para>"No file" means the file system said so (<see cref="FileLook.Of"/> answered Gone, not
    /// Unknown), not merely "absent from this scan". The
    /// scan deliberately skips the segment a flush is publishing, and a flush that lands while the
    /// scan runs is already in the snapshot — neither is gone, and dropping either would retire an
    /// id that something may already have recorded against.</para>
    /// </summary>
    private List<SpanSegmentInfo> ReconcileCatalog(List<SpanSegmentInfo> loaded)
    {
        try
        {
            var named = NameColdSegments(loaded, out int adopted);

            // Dropped from the catalog — with its index runs retired — only when the file system says the
            // file is gone. File.Exists answered false for a file it could not look at as well, and a live
            // segment then lost its id and its index runs on a share that did not answer (#138 item 7).
            var vanished = _manifest.Segments
                .Where(kv => FileLook.Of(kv.Value.FilePath) == FilePresence.Gone)
                .Select(kv => kv.Key)
                .ToList();
            if (vanished.Count > 0) RetireDroppedRuns(_manifest.RemoveSegments(vanished));

            if (adopted > 0 || vanished.Count > 0)
                _logger.LogInformation(
                    "Trace catalog reconciled: {Adopted} segment(s) adopted, {Dropped} entry(ies) "
                  + "dropped for files that are gone; {Total} named, {Covered} covered by the index",
                    adopted, vanished.Count, _manifest.Segments.Count, _manifest.CoveredCount);

            return named;
        }
        catch (Exception ex)
        {
            // The catalog is a convenience. Failing to keep it is worth a log line and nothing more —
            // and it costs only what it must. A path the catalog already names keeps its id: that needs
            // no write, and a manifest that refuses one is no reason to lose it. The rest carry id 0,
            // which every read path reads as "not covered" — the scan this engine did before ids
            // existed — and ScanColdSegments queues them for the index worker's adoption once they are
            // published, as a flush queues a segment whose registration failed. Every segment unnamed
            // and none queued, as it was, left the named ones without their ids and the rest unindexed
            // until a restart: the startup's twin of what NameRetriedSegments was built to avoid. The
            // split reads only the catalog's published snapshot; the write is what failed.
            _logger.LogWarning(ex,
                "Trace catalog could not be reconciled — the segments it already names keep their ids; "
              + "the others are queryable, and the trace-id index is not consulted for them until the "
              + "index worker adopts them");
            var (named, unknown, _) = SplitByCatalog(loaded);
            named.AddRange(unknown);
            return named;
        }
    }

    /// <summary>
    /// The per-file half of <see cref="ReconcileCatalog"/>: each loaded segment with the id the catalog
    /// gave its path, or a new one adopted for it. Throws what the manifest write throws.
    /// </summary>
    private List<SpanSegmentInfo> NameColdSegments(List<SpanSegmentInfo> loaded, out int adopted)
    {
        var (named, unknown, drafts) = SplitByCatalog(loaded);
        if (drafts.Count > 0) _beforeCatalogRegistrationForTest?.Invoke();   // test seam: a manifest write that fails
        var fresh = _manifest.AdoptSegments(drafts);
        for (int i = 0; i < unknown.Count; i++) named.Add(unknown[i].WithSegmentId(fresh[i]));
        adopted = unknown.Count;
        return named;
    }

    /// <summary>
    /// Each segment with the id the catalog already gave its path (<c>Named</c>), and the ones it has
    /// not named (<c>Unknown</c>) with the entries that would adopt them (<c>Drafts</c>).
    /// </summary>
    private (List<SpanSegmentInfo> Named, List<SpanSegmentInfo> Unknown, List<TraceSegmentEntry> Drafts)
        SplitByCatalog(List<SpanSegmentInfo> loaded)
    {
        var byPath = new Dictionary<string, ulong>(StringComparer.Ordinal);
        foreach (var (id, entry) in _manifest.Segments) byPath[entry.FilePath] = id;

        // ONE GENERATION FOR THE WHOLE ADOPTION. Every commit rewrites and fsyncs the entire
        // manifest, and adopting per segment was two of them each — O(N²) bytes and 2N flushes
        // on exactly the start that has the most to adopt, the first one after the upgrade.
        var named    = new List<SpanSegmentInfo>(loaded.Count);
        var unknown  = new List<SpanSegmentInfo>();
        var drafts   = new List<TraceSegmentEntry>();
        foreach (var seg in loaded)
        {
            if (byPath.TryGetValue(seg.FilePath, out ulong known))
            {
                named.Add(seg.WithSegmentId(known));
                continue;
            }
            unknown.Add(seg);
            drafts.Add(new TraceSegmentEntry(
                0, seg.FilePath, seg.MinStartNano, seg.MaxStartNano, seg.SpanCount));
        }
        return (named, unknown, drafts);
    }

    /// <summary>
    /// The catalog step for segments a retry read after startup (<see cref="RetryDeferredColdSegments()"/>).
    /// A manifest that refuses the write does not throw out of here. A path the catalog already names
    /// keeps its id — that needs no write, and a manifest that will not take one is no reason to lose it.
    /// The others are adopted in one write; when the manifest refuses it they join with id 0, queryable
    /// and scanned, and the caller queues them for <see cref="AdoptUnnamedSegments"/>, as a flush queues a
    /// segment whose registration failed — and as the load's reconcile now does too. The split by the
    /// catalog reads only its published snapshot and writes nothing, so it stands outside the
    /// <c>try</c>. Not the rest of the reconcile: dropping entries for files that are gone is the
    /// startup's sweep of the whole catalog, and one late file does not ask for it.
    /// </summary>
    private List<SpanSegmentInfo> NameRetriedSegments(List<SpanSegmentInfo> read)
    {
        var (named, unknown, drafts) = SplitByCatalog(read);
        if (unknown.Count == 0) return named;
        try
        {
            _beforeCatalogRegistrationForTest?.Invoke();   // test seam: a manifest write that fails
            var fresh = _manifest.AdoptSegments(drafts);
            for (int i = 0; i < unknown.Count; i++) named.Add(unknown[i].WithSegmentId(fresh[i]));
            _logger.LogInformation(
                "Trace catalog adopted {Adopted} segment(s) that startup could not open", unknown.Count);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex,
                "Trace catalog could not name {Count} segment(s) a retry read — they are queryable, and "
              + "the trace-id index is not consulted for them until the index worker adopts them",
                unknown.Count);
            named.AddRange(unknown);
        }
        return named;
    }

    /// <summary>Test hook: how many passes the last <see cref="CompactSmallSegments"/> run made (MaxPasses = 500 is the safety valve).</summary>
    internal int LastCompactionPassesForTest { get; private set; }

    /// <summary>
    /// Merges small cold segments until the backlog is drained. Each pass stays
    /// memory-bounded (≤ MaxSegmentsPerPass files, ≤ MaxSpansPerPass spans), but
    /// passes repeat until nothing small remains — one hourly run used to merge a
    /// single batch of 20, which on a busy instance was slower than the flush rate
    /// produced new files, so the backlog only ever grew.
    /// </summary>
    internal void CompactSmallSegments()
    {
        // ONE heavy phase for the whole run, not one per pass. A merge that wedges wedges inside
        // a pass, and the teardown has to see it as busy for as long as it is — a per-pass count
        // would show zero in the gap between two passes and let the lock go under the next one.
        // TraceCompactionWorker starts this with Task.Run(..., ct), and ct does not stop a pass
        // once it has begun: this counter is what shutdown actually waits on.
        if (!TryBeginHeavyPhase()) return;
        try
        {
            _inCompactionRunForTest?.Invoke();   // test seam: parks a run inside its heavy phase
            lock (_skipThisRun) _skipThisRun.Clear();
            const int MaxPasses = 500;   // safety valve, ~10k merged segments per run
            int passes = 0;
            // A TEARDOWN THAT BEGINS BETWEEN TWO PASSES ENDS THE RUN THERE. A run used to go on to the
            // valve whatever happened around it, and the teardown waited for the whole of it — harmless
            // while the stand's full flushes never merged, but a streamed backlog is hundreds of passes
            // of about a second each, and a stop in the middle of one would spend the shutdown budget
            // and leave the engine frozen. The pass in flight still finishes: it is what the heavy
            // phase protects.
            while (Volatile.Read(ref _writesClosed) == 0 && CompactOnePass() && ++passes < MaxPasses) { }
            LastCompactionPassesForTest = passes;
            if (passes > 0)
                _logger.LogInformation("Compaction run finished: {Passes} pass(es), {Count} cold segments remain",
                    passes, _coldSegments.Length);
        }
        finally { EndHeavyPhase(); }
    }

    /// <summary>
    /// Picks the next compaction batch: the oldest segments of COMPARABLE SIZE whose
    /// combined time range stays inside a 24-hour window.
    ///
    /// <para>Trace retention deletes a file only when its NEWEST span is past the TTL, so
    /// an unbounded batch span would keep old spans alive past their deadline — and a
    /// merged file that stays small on a quiet server would keep re-merging with newer
    /// files, advancing its MaxStartNano forever and never expiring at all. Hence the
    /// window.</para>
    ///
    /// <para>The size tier is what keeps the rewrite bounded. Merging strictly by age let
    /// one accumulator file absorb every new arrival hour after hour, rewriting all of its
    /// spans each time, until it finally crossed <see cref="CompactionThreshold"/> — about
    /// nine bytes written per byte of data retained. Restricting a batch to one tier means
    /// a file only ever merges with peers of its own magnitude, so it roughly doubles per
    /// merge and a span is rewritten O(log) times instead of O(n).</para>
    ///
    /// Empty result = nothing worth compacting.
    ///
    /// <para><b>IN BYTES</b> (TS#3). A candidate weighs less than
    /// <see cref="CompactionThresholdBytesFor"/> the pass budget, and a batch stops before its
    /// weight would pass the budget. A segment's weight is <see cref="EstimatedSegmentBytes"/>:
    /// measured when this process wrote it, else priced from its span count at the cap's own
    /// per-span figure — so on a host whose budget IS the cap, this admits and pairs exactly the
    /// segments the 60 000 / 120 000-span planner did. The size TIER stays in spans: it bounds
    /// how often a span is rewritten, which is a matter of counts, not of memory.</para>
    /// </summary>
    /// <remarks>This overload plans against the cap — a host with room for it.</remarks>
    internal static List<SpanSegmentInfo> SelectCompactionBatch(SpanSegmentInfo[] segments) =>
        SelectCompactionBatch(segments, MemoryBudgets.TraceMergeCapBytes);

    /// <inheritdoc cref="SelectCompactionBatch(SpanSegmentInfo[])"/>
    internal static List<SpanSegmentInfo> SelectCompactionBatch(SpanSegmentInfo[] segments, long mergeBudgetBytes) =>
        SelectCompactionBatch(segments, mergeBudgetBytes, quarantined: null);

    /// <inheritdoc cref="SelectCompactionBatch(SpanSegmentInfo[])"/>
    /// <param name="quarantined">Paths never to plan — segments a pass read back empty (see
    /// <see cref="QuarantineFromCompaction"/>). Null when there are none.</param>
    /// <param name="rewrite">Segments to plan as a v2 file is planned — a candidate whatever it weighs,
    /// and rewritten even alone — or null. See <see cref="NeedsSidecarRebuild"/>.</param>
    internal static List<SpanSegmentInfo> SelectCompactionBatch(
        SpanSegmentInfo[] segments, long mergeBudgetBytes, HashSet<string>? quarantined,
        Func<SpanSegmentInfo, bool>? rewrite = null)
    {
        const long MaxSpanNanos = 24L * 3600 * 1_000_000_000; // 24 h

        long thresholdBytes = CompactionThresholdBytesFor(mergeBudgetBytes);
        var candidates = segments
            .Where(s => (!SettledForMaterialising(s, thresholdBytes) || s.FormatVersion < 3 || rewrite?.Invoke(s) == true)
                     && (quarantined is null || !quarantined.Contains(s.FilePath)))
            .OrderBy(s => s.MinStartNano)
            .ToList();

        // Oldest candidate first, so old data still drains ahead of new. Each seed offers
        // its own tier and 24 h window; peers outside either are left for a later pass.
        for (int i = 0; i < candidates.Count; i++)
        {
            var  seed        = candidates[i];
            int  tier        = TierOf(seed.SpanCount);
            long windowStart = seed.MinStartNano;

            var batch = new List<SpanSegmentInfo>(MaxSegmentsPerPass) { seed };

            // THE PLAN CARRIES THE MEMORY BOUND, not the loader. CompactOnePass stopped adding
            // once it had ALREADY read MaxSpansPerPass, which overshoots by whatever the last
            // segment held — invisible while candidates were capped at 10 000 spans, and a quarter
            // of the budget once they can be 50 000. A batch that describes more than a pass may
            // hold is not a plan; it is a number the loader has to argue with.
            long batchBytes = EstimatedSegmentBytes(seed);

            for (int j = i + 1; j < candidates.Count && batch.Count < MaxSegmentsPerPass; j++)
            {
                var s = candidates[j];

                // MinStartNano is the sort key, so once it clears the window nothing later
                // can qualify — the only sound place to stop early.
                if (s.MinStartNano - windowStart > MaxSpanNanos) break;

                // MaxStartNano is NOT monotonic in that order: one wide segment (a long time
                // range, still under the compaction threshold) says nothing about the ones
                // behind it. Stopping here would strand same-tier peers that sit well inside
                // the window — with the tier filter narrowing matches, often to the point of
                // selecting nothing at all.
                if (s.MaxStartNano - windowStart > MaxSpanNanos) continue;
                if (TierOf(s.SpanCount) != tier) continue;                // wrong magnitude
                long weight = EstimatedSegmentBytes(s);
                if (batchBytes + weight > mergeBudgetBytes) break;         // past what a pass may hold
                batch.Add(s);
                batchBytes += weight;
            }

            if (batch.Count >= 2) return batch;
            // A lone legacy file has no peer to wait for — it is rewritten to migrate it (and a
            // lone segment whose sidecars a streaming merge refused, to rebuild them),
            // not to merge it, so the tier rule does not apply.
            if (seed.FormatVersion < 3 || rewrite?.Invoke(seed) == true) return [seed];
        }
        return [];
    }

    /// <summary>
    /// Size bucket of a segment: <c>floor(log4(spanCount))</c> by integer division, so a
    /// tier covers a 4× range of sizes. Four is a compromise — a smaller ratio merges more
    /// eagerly and rewrites more, a larger one leaves more files lying around for queries
    /// to open.
    /// </summary>
    private static int TierOf(int spanCount)
    {
        const int TierRatio = 4;
        int tier = 0;
        for (int n = Math.Max(1, spanCount); n >= TierRatio; n /= TierRatio) tier++;
        return tier;
    }

    /// <summary>
    /// Segments a compaction pass read back EMPTY, or could not read for their CONTENT, by path:
    /// never planned again by this process. See the loader in <see cref="CompactOnePass"/>. Like
    /// <see cref="_backfillFailed"/>, the memory of a failure that would otherwise be met on every
    /// pass; a path retention later removes stays here, a few dozen bytes per damaged file, for the
    /// process's life.
    /// </summary>
    private readonly HashSet<string> _compactionQuarantine = new(StringComparer.Ordinal);

    /// <summary>
    /// Takes <paramref name="seg"/> out of compaction planning, and says so once.
    /// <paramref name="fault"/> is the content fault its read threw, or null when it read back empty.
    /// </summary>
    private void QuarantineFromCompaction(SpanSegmentInfo seg, Exception? fault = null)
    {
        bool added;
        lock (_compactionQuarantine) added = _compactionQuarantine.Add(seg.FilePath);
        if (!added) return;
        if (fault is not null)
            _logger.LogWarning(fault,
                "Compaction: {File} will not decode — left on disk and out of compaction from now on; "
              + "retention removes it as usual", seg.FilePath);
        else if (seg.SpanCount > 0)
            _logger.LogWarning(
                "Compaction: {File} claims {Spans} spans and reads back none — left on disk and out of "
              + "compaction from now on; retention removes it as usual", seg.FilePath, seg.SpanCount);
    }

    /// <summary>A copy of the quarantine for one plan, or null when it is empty (the usual case: no allocation).</summary>
    private HashSet<string>? CompactionQuarantineSnapshot()
    {
        lock (_compactionQuarantine)
        {
            if (_compactionQuarantine.Count == 0) return null;
            var copy = new HashSet<string>(StringComparer.Ordinal);
            copy.UnionWith(_compactionQuarantine);
            return copy;
        }
    }

    /// <summary>
    /// Records, in the cold snapshot, the weight a pass measured for each segment it read and did
    /// not merge — matched by path, since the snapshot entry may have been renamed (a segment id
    /// learned) since the plan. True when anything was recorded: the planner then sees a different
    /// set of candidates, so the run should plan again.
    /// </summary>
    private bool WriteBackWeights(List<(SpanSegmentInfo Seg, long Weight)>? weighed)
    {
        if (weighed is null) return false;
        bool changed = false;
        _lock.EnterWriteLock();
        try
        {
            var current = _coldSegments;
            var next    = new SpanSegmentInfo[current.Length];
            for (int i = 0; i < current.Length; i++)
            {
                next[i]  = WeighedAs(current[i], weighed);
                changed |= !ReferenceEquals(next[i], current[i]);
            }
            if (changed) _coldSegments = next;   // weights only: the MaxStartNano order is untouched
        }
        finally { _lock.ExitWriteLock(); }
        return changed;
    }

    /// <summary>The snapshot entry with the weight a pass measured for its file, if it measured one and the entry has none.</summary>
    private static SpanSegmentInfo WeighedAs(SpanSegmentInfo s, List<(SpanSegmentInfo Seg, long Weight)>? weighed)
    {
        if (weighed is null || s.WeightBytes > 0) return s;
        foreach (var (seg, weight) in weighed)
            if (string.Equals(seg.FilePath, s.FilePath, StringComparison.Ordinal)) return s.WithWeight(weight);
        return s;
    }

    /// <summary>Test seam: the points of a compaction pass at which the index worker's adoption can land.</summary>
    internal enum CompactionStage { Merged, Claimed, Catalogued }

    /// <summary>
    /// Test seam, on the compaction thread: <see cref="CompactionStage.Merged"/> once the merged file
    /// is written and before the pass claims its sources, <see cref="CompactionStage.Claimed"/> right
    /// after the claim, <see cref="CompactionStage.Catalogued"/> after the catalog has retired the
    /// sources and before the snapshot swap. Running <see cref="AdoptUnnamedSegments"/> from it is
    /// the race the claim exists for. Null in production.
    /// </summary>
    internal Action<CompactionStage>? _compactionStageForTest;

    /// <summary>
    /// The catalog ids of a pass's sources, resolved AFTER the claim: every id the plan saw, and every
    /// id the catalog holds for one of their paths — an adoption that finished between the plan and
    /// the claim gave one the plan never saw.
    /// </summary>
    private List<ulong> CatalogIdsOfSources(List<SpanSegmentInfo> processed, HashSet<string> paths)
    {
        var ids = new List<ulong>(processed.Count);
        foreach (var s in processed)
            if (s.SegmentId != 0) ids.Add(s.SegmentId);
        foreach (var (id, entry) in _manifest.Segments)
            if (paths.Contains(entry.FilePath) && !ids.Contains(id)) ids.Add(id);
        return ids;
    }

    /// <summary>Test hook: the files the catalog names — every one must exist once a pass is over.</summary>
    internal IReadOnlyCollection<string> CatalogPathsForTest =>
        _manifest.Segments.Values.Select(static s => s.FilePath).ToList();

    /// <summary>The turn a compaction pass takes with the metric engine's rewrite chunks (#125).</summary>
    private readonly BackgroundRewriteGate _rewriteGate;

    /// <summary>Test hook: the gate this engine's compaction passes take their turn through.</summary>
    internal BackgroundRewriteGate RewriteGateForTest => _rewriteGate;

    /// <summary>
    /// One pass, in its turn: a pass holds up to <see cref="MergeBudgetBytes"/> — the spans a
    /// materialising pass reads back, or the blocks and side state of a streaming one — and
    /// by default a metric rewrite chunk is bounded by the same share — taking turns through
    /// <see cref="_rewriteGate"/> is what keeps the two from holding both at once (#125). Held for the
    /// pass, not the run, so the metric side's chunks interleave between passes.
    /// </summary>
    private bool CompactOnePass()
    {
        using var turn = _rewriteGate.Enter();
        return CompactOnePassInTurn();
    }

    /// <summary>
    /// One pass: a streaming merge when one is due, else a materialising one. True when the run should
    /// plan again — something merged, or a pass learned something that changes the plan.
    /// </summary>
    private bool CompactOnePassInTurn()
    {
        if (_streamingCompaction)
        {
            var quarantine = CompactionQuarantineSnapshot();
            var batch = SelectStreamingBatch(_coldSegments, _mergeBudgetBytes, CompactionNowNano(),
                                             Math.Min(_compactionMinAge.Ticks, long.MaxValue / 100) * 100L,
                                             // Priced FIRST: pricing is where a segment with no
                                             // sidecars at all is found out and handed over.
                                             s => SummaryRowsOf(s) >= 0 && StreamEligible(s, quarantine) && !SkippedThisRun(s),
                                             SummaryRowsOf);
            if (batch.Count > 0) return CompactStreamingPass(batch);
        }

        // THE MATERIALISING MERGE, for what a stream cannot take: legacy v2 files (migrated to v3, and
        // shrunk, by being rewritten), a segment whose header range is implausible, and one whose
        // sidecars will not read. With streaming off it is every merge, as it always was.
        var pool = _streamingCompaction
            ? Array.FindAll(_coldSegments, s => !StreamEligible(s, quarantined: null))
            : _coldSegments;
        return CompactMaterialisedPass(pool, _streamingCompaction ? NeedsSidecarRebuild : null);
    }

    /// <summary>
    /// A v3+ segment a streaming merge refused because a sidecar cannot be carried over. It is
    /// rewritten even ALONE — as a v2 file is migrated — because the rewrite is what repairs it: the
    /// materialising writer rebuilds every sidecar from the spans, and the file it writes is one a
    /// streaming merge takes. Without this, such a segment with no refused peer stayed as it was for
    /// good. A segment with an implausible header range is NOT one: rewriting it alone would give it
    /// the same range, and it would be refused again after the next restart, every restart.
    /// </summary>
    private bool NeedsSidecarRebuild(SpanSegmentInfo s)
    {
        if (s.FormatVersion < 3 || s.HeaderRangeSuspect) return false;
        lock (_streamIneligible) return _streamIneligible.Contains(s.FilePath);
    }

    /// <param name="rewrite">Segments to rewrite even alone (see <see cref="NeedsSidecarRebuild"/>), or null.</param>
    private bool CompactMaterialisedPass(SpanSegmentInfo[] pool, Func<SpanSegmentInfo, bool>? rewrite)
    {
        // Bounded pass: take only the oldest small segments and cap the spans loaded
        // into memory. Compaction used to merge ALL small segments at once, which on a
        // memory-limited container exhausted the heap (tiny allocations threw OOM) and
        // left the segments un-compacted — so they piled up and every pass failed worse.
        // Legacy-v2 files are selected regardless of size so old data migrates to the
        // v3 format (and shrinks) in the background.
        var small = SelectCompactionBatch(pool, _mergeBudgetBytes, CompactionQuarantineSnapshot(), rewrite);
        if (small.Count == 0) return false;

        var  allSpans    = new List<SpanRecord>();
        var  processed   = new List<SpanSegmentInfo>(small.Count);
        long loadedBytes = 0;
        bool quarantined = false;   // this pass took a segment out of planning: the run plans again

        // What this pass LEARNED: the measured weight of every unweighed segment it read, whether
        // or not it ends up merging it. See the write-back below for why that is the whole fix.
        List<(SpanSegmentInfo Seg, long Weight)>? weighed = null;

        foreach (var seg in small)
        {
            // THE LOADER'S OWN GUARD, IN BYTES, AS WELL AS THE PLAN. The plan is exact for a
            // segment this process wrote or weighed; one found on disk at startup is priced from
            // its span count and its file, and a segment of spans carrying SQL statements that
            // compress well weighs ten times both. So the pass stops once what it has ACTUALLY
            // read reaches the budget.
            if (loadedBytes >= _mergeBudgetBytes) break;
            try
            {
                int before = allSpans.Count;
                _beforeCompactionReadForTest?.Invoke(seg);
                allSpans.AddRange(SpanReader.ReadAll(seg.FilePath));
                long measured = ReadBackBytesOf(CollectionsMarshal.AsSpan(allSpans)[before..]);
                // AT LEAST ONE BYTE (review L1): 0 is the "never measured" value, so a segment that reads
                // back EMPTY (a footer whose trace-index offset points at the first block) recorded as 0
                // looked unweighed on every pass — each one reported a change, re-planned it and read it
                // again, to the run's 500-pass valve, on every run.
                if (seg.WeightBytes <= 0) (weighed ??= []).Add((seg, Math.Max(1, measured)));

                // A SEGMENT THAT READS BACK EMPTY LEAVES THE PLAN (#94). Weighing it (above) stopped
                // the run re-reading it to the valve, but not the planner choosing it: two such
                // segments of one tier and 24 h window still made the oldest batch, every pass read
                // them, merged nothing and ended the run — and every segment behind them waited for
                // retention. Quarantined from planning for this process instead, and NOT merged:
                // the file's header claims spans its blocks no longer yield (a damaged footer does
                // that), and merging it away would delete whatever a repair could still recover.
                // Retention removes it on its own clock, as it always did.
                if (allSpans.Count == before)
                {
                    QuarantineFromCompaction(seg);
                    quarantined = true;
                    continue;
                }

                // A SEGMENT THAT WOULD TAKE THE KEPT SPANS PAST THE BUDGET IS PUT BACK, not merged:
                // what a pass WRITES never weighs more than a pass may hold, so an underpriced
                // segment cannot grow a merged one past the budget either. The first segment is
                // always kept — alone it merges with nothing, or migrates if it is legacy.
                if (processed.Count > 0 && loadedBytes + measured > _mergeBudgetBytes)
                {
                    allSpans.RemoveRange(before, allSpans.Count - before);
                    break;
                }
                loadedBytes += measured;
                processed.Add(seg);
            }
            catch (Exception ex) when (FileBounds.DescribesContent(ex) && ex.InnerException is not OutOfMemoryException)
            {
                // A READ THAT FAILS ON THE FILE'S CONTENT FAILS THE SAME WAY ON EVERY PASS. It was
                // logged and nothing else: the segment was neither weighed nor put out of planning,
                // so with one readable peer of its tier in its window it seeded the same oldest
                // batch every pass of every run — read, one survivor, nothing merged, "no change" —
                // and everything behind it waited for retention. Quarantined as an empty read is.
                // A fault of the MACHINE (an IOException: a locked file, a mount blip) is not: it
                // is logged below and the next run tries again.
                //
                // RUNNING OUT OF MEMORY IS THE MACHINE TOO (review F1), though it arrives dressed as
                // the file: ReadAll reports it as an InvalidDataException carrying the
                // OutOfMemoryException (SpanReader.OutOfMemoryReading). On the 384 MB stand a pass
                // that met trace queries holding the heap quarantined a healthy segment until the
                // next restart — each such episode one more small file no pass would merge.
                QuarantineFromCompaction(seg, ex);
                quarantined = true;
            }
            catch (Exception ex) { _logger.LogWarning(ex, "Compaction: failed to read {File}", seg.FilePath); }
        }

        // A single v3 file needs no rewrite; a single v2 file still migrates.
        if (allSpans.Count == 0 || (processed.Count < 2 && processed.All(s => s.FormatVersion >= 3 && rewrite?.Invoke(s) != true)))
        {
            // F1: THE PASS THAT MERGED NOTHING MUST STILL LEAVE WHAT IT MEASURED BEHIND. Before, it
            // returned false with the weights thrown away: the oldest candidate, underpriced, seeded
            // the same batch on every run, was read in full, stopped the loader, and merged nothing
            // — and every segment behind it waited for retention. Written back, the heavy segment
            // is priced as what it is, drops out of the candidates, and the run plans again at once.
            // Each such pass weighs at least one unweighed segment, so the run cannot spin on it.
            // A pass that quarantined a segment re-plans too, and cannot spin either: each one
            // quarantines a segment that was still a candidate.
            return WriteBackWeights(weighed) | quarantined;
        }

        HashSet<string>? claimed = null;   // the sources this pass has claimed from adoption
        try
        {
            // recoverable:false — the sources are still on disk until the swap below, so a
            // merge temp resurrected after a crash would publish a SECOND copy of every
            // span it merged. Only a hot-tier flush's temp is worth recovering.
            TraceIndexPairs? mergedTraceIndex = null;   // released after its run is written
            var merged = SpanWriter.Write(_dataDir, allSpans, recoverable: false,
                                          onTraceIndex: _indexEnabled ? pairs => mergedTraceIndex = pairs : null,
                                          version: _segmentVersion, scratch: _writeScratch)
                                   .WithWeight(loadedBytes);   // weighed as it was read
            _logger.LogInformation("Compacted {Count} small segments → {File} ({Spans} spans)",
                processed.Count, Path.GetFileName(merged.FilePath), allSpans.Count);
            PublishMerged(merged, mergedTraceIndex, processed, weighed, ref claimed);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Compaction: failed to write merged segment");
            return false;
        }
        finally
        {
            // After the unlink, not before: an adoption let in between would still find the file on
            // disk, and would register a path the next instant makes a dangling one.
            if (claimed is not null) lock (_adoptionGate) _mergingPaths.ExceptWith(claimed);
        }
    }

    /// <summary>
    /// Everything a merge does once its output is on disk — the same for a materialising and a
    /// streaming merge: claim the sources from adoption, name the output in the catalog with its
    /// index run in ONE generation that retires the sources, swap the snapshot, and unlink the sources.
    /// </summary>
    /// <param name="mergedTraceIndex">The writer's refs, released here once the run is written.</param>
    /// <param name="weighed">Weights a materialising pass measured for segments it put back, or null.</param>
    /// <param name="claimed">Set to the claimed paths as soon as they are claimed — the caller's
    /// <c>finally</c> releases them, however this method leaves.</param>
    private void PublishMerged(SpanSegmentInfo merged, TraceIndexPairs? mergedTraceIndex,
                               List<SpanSegmentInfo> processed,
                               List<(SpanSegmentInfo Seg, long Weight)>? weighed,
                               ref HashSet<string>? claimed)
    {
        _compactionStageForTest?.Invoke(CompactionStage.Merged);

        // THE SOURCES ARE KNOWN BY PATH FROM HERE ON, NOT BY THE REFERENCES THE PLAN HELD. The
        // index worker's adoption (AdoptUnnamedSegments) runs beside this pass and REPLACES the
        // snapshot entry of a segment it names; matched by reference, the swap below then kept
        // that entry while its files were deleted, and the catalog went on naming the adopted id,
        // because the plan had seen id 0. Claimed now, so adoption leaves these paths alone until
        // the files are gone; the ids are resolved AFTER the claim, so one adoption finished
        // before it is retired too. See _adoptionGate.
        var processedPaths = new HashSet<string>(processed.Count, StringComparer.Ordinal);
        var sourceNames    = new List<string>(processed.Count);   // what the catalog lists as let go of
        foreach (var s in processed)
        {
            processedPaths.Add(s.FilePath);
            sourceNames.Add(Path.GetFileName(s.FilePath));
        }
        // Recorded BEFORE the union: a union that throws part-way (the set grows) must still be
        // undone by the finally, or the paths it did add stay claimed for the life of the process
        // and adoption skips them forever. ExceptWith of the whole set is safe either way.
        claimed = processedPaths;
        lock (_adoptionGate) _mergingPaths.UnionWith(processedPaths);
        _compactionStageForTest?.Invoke(CompactionStage.Claimed);

        // Swap the snapshot first (readers stop picking the old files up),
        // delete the merged-away files after. An in-flight reader that still
        // holds the old snapshot skips the deleted file gracefully.
        // The catalog moves in ONE generation: the sources leave, the merged file arrives.
        // Done before the snapshot swap for the same reason the flush does it — a reader must
        // never see a segment the catalog has not heard of — and it takes the sources' coverage
        // with them, because an index vouching for a file that is about to be unlinked is the
        // silent-loss shape this whole design exists to prevent.
        //
        // THE REMOVAL IS RESOLVED BEFORE THE WRITE, so that a refused write can keep it (KeepRemoval) — after
        // the claim all the same. With it go the removals an earlier merge could not write whose output is one
        // of these sources: this generation writes them too, or the catalog would name this pass's output and,
        // beside it, a source of a source whose spans it holds. They stay in the list until this pass settles
        // them — written below, or kept again with its own — so a pass that ends in an exception between loses
        // none of them (RemovalsMerging).
        var removedIds = CatalogIdsOfSources(processed, processedPaths);
        var folded     = RemovalsMerging(processedPaths);
        if (folded is not null)
            foreach (var p in folded)
            {
                removedIds.AddRange(p.Ids);
                sourceNames.AddRange(p.Names);
            }

        TraceIndexRun? run = null;
        bool mergedUnnamed = false;
        try
        {
            _beforeCatalogRegistrationForTest?.Invoke();   // test seam: a manifest write that fails
            ulong mergedId = _manifest.AllocateSegmentId();
            run = WriteIndexRun(merged, mergedId, mergedTraceIndex);

            // Opened before it is claimed — same reason as the flush path. ReplaceSegments with
            // a run is what makes the coverage claim, and a claim whose run will not open omits
            // the merged segment's spans until the next restart.
            if (run is { } fresh && !_index.Add(fresh)) run = null;

            var orphaned = _manifest.ReplaceSegments(
                removedIds,
                new TraceSegmentEntry(mergedId, merged.FilePath,
                                      merged.MinStartNano, merged.MaxStartNano, merged.SpanCount),
                run, sourceNames);
            if (folded is not null) RemovalsWritten(folded);

            // The sources' runs close here and their files are deleted below with the rest of
            // the sidecars. After the merged run is open, so a reader never finds the key in
            // neither. Any MERGED run whose last segment left with this batch goes too — it has
            // no segment to derive its path from, so the catalog is the only thing that knows.
            _index.Remove(processed.Select(static s => IndexPathFor(s.FilePath)));
            RetireDroppedRuns(orphaned);

            merged = merged.WithSegmentId(mergedId);
        }
        catch (Exception ex)
        {
            // THE SAME TWO REPAIRS CompactIndexOnce GOT, ON THE PATH THAT NEEDED THEM MORE.
            //
            // Rollback first. ReplaceSegments ends in a File.Move over the live manifest, and
            // by the time it can throw the merged run is already OPEN. Leaving it open leaks a
            // bloom in native memory behind a file no manifest names — and worse, the two lines
            // that close the SOURCES' runs are skipped, so their readers stay open while
            // DeleteLetGoFiles below unlinks the .tix underneath them. The merged run's path
            // is spans-*.tix, which the startup sweep does not touch (it takes tix-L* only),
            // so nothing would ever collect it either.
            if (run is { } stranded) _index.Remove([stranded.FilePath], deleteFiles: true);
            // The sources' own runs close as they do when the write succeeds: nothing in the snapshot is theirs
            // from the swap below, and DeleteLetGoFiles deletes their .tix.
            _index.Remove(processed.Select(static s => IndexPathFor(s.FilePath)));

            // And the queue, because the log line below used to be a promise this engine had
            // stopped keeping. "Adopted on the next start" was literal: BackfillNextSegment
            // skips id 0, and ReconcileCatalog runs once per process. The cost here is higher
            // than on the flush path — this file holds the spans of every source, the sources
            // are already gone, and every GET /api/traces/{id} would scan the largest file in
            // the directory until somebody restarted. Queued AFTER the swap below (#94):
            // adoption drops a path it cannot find in the snapshot, so one landing between a
            // queueing here and the swap threw the merged file away for the process's life.
            mergedUnnamed = true;

            _logger.LogWarning(ex,
                "Could not record the merged segment {File} in the trace catalog — it is "
              + "published and queryable, and is queued for adoption by the background worker",
                merged.FilePath);
        }
        // A REFUSED WRITE LEFT THE CATALOG NAMING THE SOURCES, and a source whose delete below is refused as well
        // was read at the next start beside the output, which holds its spans: they counted twice. The removal is
        // kept and written again (WritePendingRemovals) — before the output is adopted, by a merge of the output,
        // at the stop. Kept BEFORE the output is queued below: adoption copies its queue before it writes the
        // removals (AdoptUnnamedSegmentsCore), so a copy that holds the output finds this removal waiting.

        mergedTraceIndex?.Release();   // the writer's refs: the merged run (if any) holds its own copies now
        _compactionStageForTest?.Invoke(CompactionStage.Catalogued);
        _lock.EnterWriteLock();
        try
        {
            var next = new List<SpanSegmentInfo>(_coldSegments.Length);
            foreach (var s in _coldSegments)   // by path: see the claim above
                if (!processedPaths.Contains(s.FilePath)) next.Add(WeighedAs(s, weighed));   // a segment put back keeps what it weighed
            next.Add(merged);
            _coldSegments = SortedByMaxStartDesc(next);
        }
        finally { _lock.ExitWriteLock(); }

        if (mergedUnnamed)
        {
            KeepRemoval(removedIds, sourceNames, merged.FilePath, replacing: folded);
            lock (_unnamedSegments) _unnamedSegments.Add(merged.FilePath);
        }

        DeleteLetGoFiles(processedPaths, "a merge", listed: !mergedUnnamed);   // only the segments merged: .trc and every sidecar
        lock (_summaryRows)
            foreach (var seg in processed) _summaryRows.Remove(seg.FilePath);
    }

    // ── Streaming compaction ──────────────────────────────────────────────────
    //
    // THE MERGE THAT DOES NOT HOLD WHAT IT MERGES. A materialising pass reads every span of every
    // source into one list (~607 B each) and hands it to the writer, so the largest thing it can make
    // is what the budget can hold at once: 73 MB of spans on a host with room, 24 MB on the 512 MB
    // stand — where a full flush (~22 MB read back) was therefore NEVER a candidate, and a production
    // install sat at 2.6k flush-sized segments, each one opened by every wide query, every alert
    // window over it, every restart. SpanWriter.WriteMerged k-way merges the sources block by block;
    // what it holds is a block per source it is reading, the block it is writing, and per-span side
    // state of tens of bytes. The budget now bounds THAT, and an output can be many budgets' worth
    // of spans.

    /// <summary>Whether merges stream (<see cref="TracesOptions.StreamingCompaction"/>).</summary>
    private readonly bool _streamingCompaction;

    /// <summary>How old a segment's newest span must be before a streaming merge takes it (<see cref="TracesOptions.CompactionMinAge"/>).</summary>
    private readonly TimeSpan _compactionMinAge;

    /// <summary>Test seam: the clock the streaming planner's age rule reads. Null: the wall clock.</summary>
    internal Func<DateTimeOffset>? _compactionClockForTest;

    private long CompactionNowNano() =>
        (_compactionClockForTest?.Invoke() ?? DateTimeOffset.UtcNow).ToUnixTimeMilliseconds() * 1_000_000L;

    /// <summary>
    /// The most spans one streaming merge writes into one segment. Not a memory bound — the merge's
    /// memory does not grow with its output — but the reader's: every read path of a <c>.trc</c> is
    /// bounded at a million spans (<see cref="SpanReader.ReadAll"/>'s total), and the materialising
    /// merge must still be able to read anything this one writes.
    /// </summary>
    internal const int MaxSpansPerStreamedSegment = 1_000_000;

    /// <summary>The most sources one streaming merge reads — file handles, not memory: they open lazily.</summary>
    internal const int MaxSourcesPerStreamedMerge = 64;

    /// <summary>
    /// What one span of the OUTPUT costs a streaming merge while it runs: its trace-index ref (24 B,
    /// held until the run is written), its share of the v3 in-file index (4 B) and of the run's entry
    /// (4 B), with slack. The block it travels in is the read side's, priced separately.
    /// </summary>
    internal const int StreamedSpanStateBytes = 36;

    /// <summary>
    /// What one <c>.tracesum</c> row of the output costs while the merge runs: the row in the body
    /// buffer (~70-100 B with its strings), its compressed copy, the run's per-trace entry (~60 B) and
    /// the v3 index's per-trace header (20 B).
    /// </summary>
    internal const int StreamedRowStateBytes = 200;

    /// <summary>
    /// What a pass holds whatever its sources: the raw block the writer is building and its compressed
    /// copy (~2.5 MB for ordinary spans), the bloom set, the LZ4-HC tables, and the read buffers a
    /// cursor rents per block. The rented ones go back to <c>ArrayPool.Shared</c> and stay live there,
    /// often in more than one bucket (the <c>.tracesum</c> body grows by doubling) — measured, a pass
    /// over the stand's flushes peaked 2-5 MB above an estimate that left them out, so they are in it.
    /// </summary>
    internal const long StreamedWriterFixedBytes = 7L * 1024 * 1024;

    /// <summary>How far apart two spans may start and still be paired by the merge's sidecars — see <see cref="SpanWriter.MergeLimits"/>.</summary>
    internal static readonly long StreamedWindowNanos = TimeSpan.FromMinutes(5).Ticks * 100L;

    /// <summary>
    /// The sidecar windows' share of a pass budget: an eighth, split between the open traces of the
    /// <c>.tracesum</c> builder (~240 B each) and the span ids of the <c>.svcgraph</c> builder (~64 B
    /// each, with their queue entries). On the stand's 24 MB that is ~6 000 traces and ~23 000 spans —
    /// five minutes of its traffic; with room, ~19 000 and ~71 000.
    /// </summary>
    internal static SpanWriter.MergeLimits MergeLimitsFor(long mergeBudgetBytes)
    {
        long share = mergeBudgetBytes / 16;   // half of the eighth each
        return new SpanWriter.MergeLimits(
            StreamedWindowNanos,
            MaxActiveTraces: (int)Math.Clamp(share / 240, 1_024, 1_000_000),
            MaxWindowSpans:  (int)Math.Clamp(share / 64,  4_096, 4_000_000));
    }

    /// <summary>What a streaming pass holds whatever it merges: the writer's buffers and the sidecar windows.</summary>
    internal static long StreamedFixedBytes(long mergeBudgetBytes) => StreamedWriterFixedBytes + mergeBudgetBytes / 8;

    /// <summary>What a streaming pass may spend on its sources' blocks and state: the budget less <see cref="StreamedFixedBytes"/>. At or below zero no pass fits at all.</summary>
    internal static long StreamedAvailableBytes(long mergeBudgetBytes) => mergeBudgetBytes - StreamedFixedBytes(mergeBudgetBytes);

    /// <summary>
    /// Whether a segment whose block costs <paramref name="blockBytes"/> and whose output-side state costs
    /// <paramref name="stateBytes"/> has SETTLED: half or more of what a streaming pass may spend
    /// (<paramref name="availableBytes"/>, <see cref="StreamedAvailableBytes"/>) on its own, so
    /// <see cref="SelectStreamingBatch"/> never takes it. Every segment settles when no pass fits. One
    /// rule, asked by the planner for every segment and by <see cref="FlushLevelFor"/> for a flush
    /// about to be written, so the two cannot drift apart.
    /// </summary>
    internal static bool SettledForStreaming(long blockBytes, long stateBytes, long availableBytes) =>
        availableBytes <= 0 || blockBytes + stateBytes >= availableBytes / 2;

    /// <summary>
    /// One decoded block of <paramref name="s"/> — what reading it costs a streaming merge while the
    /// merge is inside its range. Priced at the segment's own per-span read-back weight
    /// (<see cref="EstimatedSegmentBytes"/>), so a segment of heavy spans costs what its blocks weigh.
    /// </summary>
    internal static long StreamedBlockBytes(SpanSegmentInfo s)
    {
        int  spans   = Math.Max(1, s.SpanCount);
        long perSpan = Math.Max(ReadBackSpanOverheadBytes, EstimatedSegmentBytes(s) / spans);
        return Math.Min(spans, SpanWriter.BlockSize) * perSpan;
    }

    /// <summary>What <paramref name="s"/>'s spans and rows add to a streaming merge's output-side state.</summary>
    internal static long StreamedStateBytes(SpanSegmentInfo s, long rows) =>
        (long)Math.Max(0, s.SpanCount) * StreamedSpanStateBytes + Math.Max(0, rows) * StreamedRowStateBytes;

    /// <summary>
    /// Plans the next streaming merge: the oldest run of consecutive candidates that one pass can take.
    ///
    /// <para><b>A CANDIDATE</b> is a v3+ segment the caller calls eligible, whose newest span is at
    /// least <paramref name="minAgeNanos"/> old, and whose own cost — its block and its output-side
    /// state — is under half of what a pass may spend on them. So an output of more than half a pass
    /// is never merged again: segments settle between half a pass and a full one, and a span is
    /// rewritten about once, not once per merge level.</para>
    ///
    /// <para><b>A BATCH</b> grows, oldest first, while: it spans at most 24 h (retention deletes a file
    /// by its NEWEST span, so a wider one keeps old spans past their TTL); it is at most
    /// <see cref="MaxSourcesPerStreamedMerge"/> sources and <see cref="MaxSpansPerStreamedSegment"/>
    /// spans; and its cost fits the budget. The cost is the fixed part, plus the read side — the
    /// deepest overlap of its sources' time ranges times its heaviest block, because sources open
    /// lazily and close at their last span, so only the overlapping ones are read at once — plus the
    /// output side, the sum of the sources' state.</para>
    /// </summary>
    /// <param name="rowsOf">The <c>.tracesum</c> rows a segment holds; null prices every span as a row.</param>
    internal static List<SpanSegmentInfo> SelectStreamingBatch(
        SpanSegmentInfo[] segments, long mergeBudgetBytes, long nowNano, long minAgeNanos,
        Func<SpanSegmentInfo, bool>? eligible = null, Func<SpanSegmentInfo, long>? rowsOf = null)
    {
        const long MaxSpanNanos = 24L * 3600 * 1_000_000_000;

        long available = StreamedAvailableBytes(mergeBudgetBytes);
        if (available <= 0) return [];
        long ageCutoff = nowNano - Math.Max(0, minAgeNanos);

        var candidates = new List<(SpanSegmentInfo Seg, long Block, long State)>();
        foreach (var s in segments)
        {
            if (s.FormatVersion < 3 || s.SpanCount <= 0) continue;
            if (s.MaxStartNano > ageCutoff) continue;
            if (eligible is not null && !eligible(s)) continue;
            long block = StreamedBlockBytes(s);
            long state = StreamedStateBytes(s, rowsOf?.Invoke(s) ?? s.SpanCount);
            if (SettledForStreaming(block, state, available)) continue;      // settled: more than half a pass by itself
            candidates.Add((s, block, state));
        }
        candidates.Sort(static (a, b) => a.Seg.MinStartNano.CompareTo(b.Seg.MinStartNano));

        for (int i = 0; i < candidates.Count; i++)
        {
            var  seed        = candidates[i];
            long windowStart = seed.Seg.MinStartNano;
            var  batch       = new List<SpanSegmentInfo>(8) { seed.Seg };
            long state       = seed.State;
            long maxBlock    = seed.Block;
            long spans       = seed.Seg.SpanCount;
            int  depth       = 1;

            for (int j = i + 1; j < candidates.Count && batch.Count < MaxSourcesPerStreamedMerge; j++)
            {
                var c = candidates[j];
                if (c.Seg.MinStartNano - windowStart > MaxSpanNanos) break;
                // MaxStartNano is not monotonic in MinStartNano order: one wide candidate says nothing
                // about the ones behind it, so it is passed over rather than ending the batch.
                if (c.Seg.MaxStartNano - windowStart > MaxSpanNanos) continue;
                if (spans + c.Seg.SpanCount > MaxSpansPerStreamedSegment) break;

                // Sources open when the merge reaches their first span and close at their last, so
                // the ones read at once are the ones whose ranges overlap there.
                int overlap = 1;
                foreach (var b in batch) if (b.MaxStartNano >= c.Seg.MinStartNano) overlap++;
                int  nextDepth = Math.Max(depth, overlap);
                long nextBlock = Math.Max(maxBlock, c.Block);
                long cost      = (long)(nextDepth + 1) * nextBlock + state + c.State;   // +1: the block being written
                if (cost > available) break;

                batch.Add(c.Seg);
                state    += c.State;
                maxBlock  = nextBlock;
                depth     = nextDepth;
                spans    += c.Seg.SpanCount;
            }

            if (batch.Count >= 2) return batch;
        }
        return [];
    }

    /// <summary>
    /// Whether a streaming merge may take <paramref name="s"/>: v3 or later (a cursor reads nothing
    /// older), a header range a merge can trust (its lazy open starts a source at its header's
    /// minimum), sidecars that read, and not quarantined.
    /// </summary>
    private bool StreamEligible(SpanSegmentInfo s, HashSet<string>? quarantined)
    {
        if (s.FormatVersion < 3 || s.HeaderRangeSuspect) return false;
        if (quarantined is not null && quarantined.Contains(s.FilePath)) return false;
        lock (_streamIneligible) return !_streamIneligible.Contains(s.FilePath);
    }

    /// <summary>
    /// Files a streaming pass could not read for a reason of the MACHINE, sitting out the rest of the
    /// current run (see <see cref="CompactStreamingPass"/>). Emptied when a run starts.
    /// </summary>
    private readonly HashSet<string> _skipThisRun = new(StringComparer.Ordinal);

    private bool SkippedThisRun(SpanSegmentInfo s)
    {
        lock (_skipThisRun) return _skipThisRun.Contains(s.FilePath);
    }

    /// <summary>
    /// Segments a streaming merge refused for something it cannot carry over — a sidecar that will not
    /// read, a <c>.tracesum</c> that is not there — by path. They go to the materialising merge, which
    /// rebuilds every sidecar from the spans. Like the quarantine, process-lifetime and a few dozen
    /// bytes a file.
    /// </summary>
    private readonly HashSet<string> _streamIneligible = new(StringComparer.Ordinal);

    /// <summary>
    /// Rows in each segment's <c>.tracesum</c>, by path, as its volume header counts them — the
    /// planner's price for the output's per-trace state. Read once per segment and kept; a segment
    /// with no readable summary is priced at a row a span and handed to the materialising merge.
    /// </summary>
    private readonly Dictionary<string, long> _summaryRows = new(StringComparer.Ordinal);

    private long SummaryRowsOf(SpanSegmentInfo s)
    {
        lock (_summaryRows)
            if (_summaryRows.TryGetValue(s.FilePath, out long known)) return known;

        long rows;
        var volume = TraceSummarySidecar.ReadVolume(s.FilePath);
        if (volume is null)
        {
            // Priced at a row a span — the most it could be. A streaming merge builds the output's
            // rows from the spans, so a missing or unreadable .tracesum costs it nothing; what it
            // DOES carry over is the source's .svcgraph, and a segment with neither sidecar was
            // written before either existed — its edges are in no file, and only the materialising
            // merge, which derives edges from the spans, would keep them.
            if (!File.Exists(Path.ChangeExtension(s.FilePath, ".tracesum"))
             && !File.Exists(Path.ChangeExtension(s.FilePath, ".svcgraph")))
                lock (_streamIneligible) _streamIneligible.Add(s.FilePath);
            rows = s.SpanCount;
        }
        else
        {
            rows = 0;
            foreach (var b in volume.Buckets) rows += b.TraceCount;
        }
        lock (_summaryRows) _summaryRows[s.FilePath] = rows;
        return rows;
    }

    /// <summary>Test hook: the last streaming merge's result, or null when none has run.</summary>
    internal SpanWriter.MergeResult? LastStreamedMergeForTest { get; private set; }

    private bool CompactStreamingPass(List<SpanSegmentInfo> batch)
    {
        HashSet<string>? claimed = null;
        try
        {
            TraceIndexPairs? mergedTraceIndex = null;
            SpanWriter.MergeResult result;
            try
            {
                result = SpanWriter.WriteMerged(_dataDir, batch, MergeLimitsFor(_mergeBudgetBytes),
                    onTraceIndex:     _indexEnabled ? pairs => mergedTraceIndex = pairs : null,
                    version:          _segmentVersion,
                    scratch:          _writeScratch,
                    beforeSourceRead: _beforeCompactionReadForTest);
            }
            catch (MergeSidecarException ex)
            {
                // Its sidecar cannot be carried over; the materialising merge rebuilds it from spans.
                lock (_streamIneligible) _streamIneligible.Add(ex.FilePath);
                _logger.LogWarning(ex,
                    "Compaction: {File} will be merged by rebuilding its sidecars from its spans", ex.FilePath);
                return true;
            }
            catch (MergeSourceException ex) when (SegmentOrderException.Is(ex.InnerException))
            {
                // Out of start order: damage a rewrite repairs, since the materialising merge sorts
                // what it reads. Handed to it, not quarantined.
                lock (_streamIneligible) _streamIneligible.Add(ex.FilePath);
                _logger.LogWarning(ex.InnerException,
                    "Compaction: {File} is not in start order and will be rewritten in order", ex.FilePath);
                return true;
            }
            catch (MergeSourceException ex) when (FileBounds.DescribesContent(ex.InnerException!)
                                               && ex.InnerException!.InnerException is not OutOfMemoryException)
            {
                // The same rule the materialising loader keeps: a read that fails on the file's
                // content fails the same way every pass, so the file leaves planning — and stays on
                // disk, for retention or a repair. Running out of memory is the machine, not the file.
                var seg = batch.Find(s => string.Equals(s.FilePath, ex.FilePath, StringComparison.Ordinal));
                if (seg is not null) QuarantineFromCompaction(seg, ex.InnerException);
                return true;
            }
            catch (MergeSourceException ex) when (ex.InnerException is OutOfMemoryException
                                               || ex.InnerException?.InnerException is OutOfMemoryException)
            {
                // The heap is short: another merge now would meet the same. The next run tries again,
                // and nothing is quarantined — a healthy segment read while queries held the heap.
                _logger.LogWarning(ex.InnerException, "Compaction: ran out of memory reading {File}; the next run retries", ex.FilePath);
                return false;
            }
            catch (MergeSourceException ex)
            {
                // A fault of the machine around ONE file — a lock, a mount blip. The materialising loader
                // read past such a file and merged the rest; this pass cannot (a merge is one stream), so
                // the file sits out the rest of THIS run and the run plans again without it. Each such
                // failure takes one more file out, so the run cannot spin on it; the next run retries it.
                lock (_skipThisRun) _skipThisRun.Add(ex.FilePath);
                _logger.LogWarning(ex.InnerException, "Compaction: failed to read {File}; it sits out this run", ex.FilePath);
                return true;
            }

            LastStreamedMergeForTest = result;
            var merged = result.Info;
            _logger.LogInformation(
                "Compacted {Count} segments by streaming → {File} ({Spans} spans, {Rows} summary rows, "
              + "{Calls} cross-source calls, {Open} sources read at once)",
                batch.Count, Path.GetFileName(merged.FilePath), merged.SpanCount, result.SummaryRows,
                result.CrossSourceCalls, result.MaxOpenSources);
            PublishMerged(merged, mergedTraceIndex, batch, weighed: null, ref claimed);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Compaction: failed to write the streamed merge of {Count} segments", batch.Count);
            return false;
        }
        finally
        {
            if (claimed is not null) lock (_adoptionGate) _mergingPaths.ExceptWith(claimed);
        }
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    // ── ITraceStatsProvider ────────────────────────────────────────────────────

    // ── Aggregates off the read lock (TS#6) ───────────────────────────────────
    //
    // The four aggregate reads — per-service stats, the service graph, the volume sparkline and
    // the trace list — used to walk every unflushed span INSIDE the read lock: up to two flush
    // thresholds' worth, with a uint[19] allocated per span for the stats and the graph and a
    // copy of the whole tier for the graph's two passes. Every one of those milliseconds is a
    // wait for the drainer, whose write hold ReaderWriterLockSlim queues behind any reader already
    // in. Now the lock is held only to take the view below and the cold array; the passes run
    // after it is released, accumulating into one histogram per service or edge.

    /// <summary>
    /// The unflushed spans as two runs — the detached flush snapshot, then the live tier — taken
    /// UNDER the read lock and walked AFTER it. Taking it is O(1) and allocates nothing.
    ///
    /// <para><b>WHY A RUN IS SAFE TO WALK WITHOUT THE LOCK.</b> Each is a prefix of a
    /// <c>List&lt;SpanRecord&gt;</c>'s backing array, and nothing ever writes inside that prefix:
    /// <c>_hotSpans</c> only grows (an <c>Add</c> writes past the captured count, or into a NEW
    /// array, leaving this one as it was); a flush SWAPS it for a fresh list instead of clearing it,
    /// and <see cref="RestoreSnapshotLocked"/> builds a new list too; the detached snapshot is never
    /// mutated — the segment writer sorts a copy (<c>SpanWriter.Write</c>), which readers already
    /// rely on when they take <see cref="_flushingSpans"/> lock-free. A <c>SpanRecord</c> is
    /// init-only. So the elements a run covers cannot change while it is walked.</para>
    ///
    /// <para><b>BOTH RUNS, ALWAYS.</b> Every reader of the unflushed spans reads the snapshot as well
    /// as the live tier. Once the segment build moved off the lock, the detached snapshot — up to
    /// <see cref="HotFlushThreshold"/> spans — belonged to neither tier for the build's whole
    /// duration, so the trace list, per-service stats, volume sparkline and service graph each
    /// carried a rolling hole just behind the live edge; at load, where flushes run back to back,
    /// that hole was close to permanent. Tier order is the snapshot, then the live tier: the
    /// snapshot left the tier before anything now in it arrived.</para>
    ///
    /// <para><b>EACH RUN WITH ITS START INDEX</b> (#94), captured in the same hold and safe to read
    /// after it for the reason <see cref="SpanStartIndex"/> gives. A run whose index is not the one
    /// built for its list, or does not count exactly its spans, is captured UNINDEXED and walked
    /// whole — the pairing is maintained at four sites by hand, and a slip at one of them must cost
    /// speed, never rows. <see cref="UnindexedCapturesForTest"/> counts it happening.</para>
    /// </summary>
    private readonly ref struct UnflushedRuns(
        ReadOnlySpan<SpanRecord> flushing, SpanStartView flushingStarts,
        ReadOnlySpan<SpanRecord> hot,      SpanStartView hotStarts)
    {
        public readonly ReadOnlySpan<SpanRecord> Flushing       = flushing;
        public readonly SpanStartView            FlushingStarts = flushingStarts;
        public readonly ReadOnlySpan<SpanRecord> Hot            = hot;
        public readonly SpanStartView            HotStarts      = hotStarts;
    }

    /// <summary>See <see cref="UnflushedRuns"/>. Caller holds the read lock.</summary>
    private UnflushedRuns UnflushedRunsLocked()
    {
        var flushing = _flushingSpans;
        return new(
            flushing is not null ? CollectionsMarshal.AsSpan(flushing) : default, StartViewLocked(_flushingStarts, flushing),
            CollectionsMarshal.AsSpan(_hotSpans),                                StartViewLocked(_hotStarts, _hotSpans));
    }

    /// <summary>The start view of <paramref name="list"/>, or an unindexed one when the index is not provably its own.</summary>
    private SpanStartView StartViewLocked(SpanStartIndex? index, List<SpanRecord>? list)
    {
        if (list is null) return default;
        if (index is not null && ReferenceEquals(index.Owner, list) && index.Count == list.Count)
            return index.View(list.Count);
        Interlocked.Increment(ref _unindexedCaptures);
        return default;
    }

    private long _unindexedCaptures;

    /// <summary>Test hook: runs captured without a start index they could prove was theirs. Zero in a healthy engine.</summary>
    internal long UnindexedCapturesForTest => Interlocked.Read(ref _unindexedCaptures);

    /// <summary>Test hook: the live tier's start index, captured as a reader captures it.</summary>
    internal SpanStartView HotStartsForTest
    {
        get
        {
            _lock.EnterReadLock();
            try     { return _hotStarts.View(_hotSpans.Count); }
            finally { _lock.ExitReadLock(); }
        }
    }

    /// <summary>Test hook: the unflushed spans the start indexes keep out of their blocks' ranges (#127).</summary>
    internal int HotOutliersForTest
    {
        get
        {
            _lock.EnterReadLock();
            try     { return _hotStarts.Outliers + (_flushingStarts?.Outliers ?? 0); }
            finally { _lock.ExitReadLock(); }
        }
    }

    /// <summary>
    /// Bumped (under the write lock) whenever the unflushed spans change other than by an append:
    /// a flush detaching the tier, a failed flush restoring it, a publish dropping the snapshot.
    /// Together with the live tier's count and the cold array's identity it names one state of
    /// everything an aggregate reads — the memo key below.
    /// </summary>
    private long _unflushedGeneration;

    /// <summary>
    /// What an aggregate was computed over: the window, the cold array (every change to the cold
    /// tier publishes a NEW array, so identity is enough), the unflushed state, and the
    /// <c>.stats</c> sidecars rebuilt in place under that array (<see cref="_statsSidecarGeneration"/>).
    /// Two calls with equal keys would read exactly the same spans and sidecars.
    /// </summary>
    private readonly record struct AggregateKey(
        long FromMs, long ToMs, SpanSegmentInfo[] Cold, long UnflushedGeneration, int HotCount, long SidecarGeneration);

    private sealed class AggregateMemo<T>(AggregateKey key, T value, long storedAt)
    {
        public readonly AggregateKey Key      = key;
        public readonly T            Value    = value;
        public readonly long         StoredAt = storedAt;
    }

    /// <summary>
    /// How long a memoised aggregate is served, 1 s. The key is exact, so this is not a staleness
    /// bound — an append changes the key at once — but a bound on how long one result (and a cold
    /// sidecar that failed to read into it) is kept.
    /// </summary>
    internal long _aggregateMemoTicks = System.Diagnostics.Stopwatch.Frequency;

    private AggregateMemo<TraceStatsRead>?  _statsMemo;
    private AggregateMemo<ServiceGraphDto>? _graphMemo;

    /// <summary>
    /// Test seam: called at the start of each aggregate's pass over the unflushed spans, with the
    /// read lock already released — a test asserts from inside it that the calling thread holds no
    /// read lock. Names the aggregate.
    /// </summary>
    internal Action<string>? _aggregatePassForTest;

    private bool TryMemo<T>(AggregateMemo<T>? memo, in AggregateKey key, out T value)
    {
        if (memo is not null && memo.Key == key
            && System.Diagnostics.Stopwatch.GetTimestamp() - memo.StoredAt < _aggregateMemoTicks)
        {
            value = memo.Value;
            return true;
        }
        value = default!;
        return false;
    }

    private static AggregateMemo<T> NewMemo<T>(in AggregateKey key, T value) =>
        new(key, value, System.Diagnostics.Stopwatch.GetTimestamp());

    /// <summary>One directed edge's running totals. The histogram is this accumulator's own array — never a sidecar's.</summary>
    private sealed class EdgeAcc
    {
        public readonly uint[] Buckets = new uint[HistogramBuckets.Count];
        public uint Calls, Errors;
        public long MinNanos = long.MaxValue, MaxNanos;
    }

    private static EdgeAcc EdgeFor(Dictionary<(string, string), EdgeAcc> agg, string from, string to)
    {
        ref var slot = ref CollectionsMarshal.GetValueRefOrAddDefault(agg, (from, to), out _);
        return slot ??= new EdgeAcc();
    }

    // ── IServiceGraphProvider ──────────────────────────────────────────────────

    /// <summary>
    /// The graph of <c>[from, to]</c>: its EDGES from each segment's <c>.svcgraph</c> whole — a
    /// segment the window touches gives every edge it holds, a merged one its whole time range's —
    /// and its NODES from the window's span statistics, exact at both edges
    /// (<see cref="GetWindowStatsAsync"/>). Cancelled like those: the nodes' read decompresses the
    /// block each edge cuts.
    /// </summary>
    public Task<ServiceGraphDto> GetServiceGraphAsync(
        DateTimeOffset from, DateTimeOffset to, CancellationToken ct = default)
    {
        if (ct.IsCancellationRequested) return Task.FromCanceled<ServiceGraphDto>(ct);
        if (!TryEnterEngine()) return Task.FromResult(new ServiceGraphDto());
        try { return Task.FromResult(GetServiceGraphCore(from, to, ct)); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return Task.FromCanceled<ServiceGraphDto>(ct);
        }
        finally { ExitEngine(); }
    }

    /// <summary>Records each in-window span's service by span id — the parents an edge is drawn from.</summary>
    private static void IndexServices(
        Dictionary<SpanId, string> spanSvc, ReadOnlySpan<SpanRecord> spans, long fromNano, long toNano)
    {
        foreach (var s in spans)
            if (s.StartTimeUnixNano >= fromNano && s.StartTimeUnixNano <= toNano)
                spanSvc[s.SpanId] = s.ServiceName;
    }

    /// <summary>Adds an edge for every in-window span whose parent is known and in another service, in place.</summary>
    private static void AccumulateEdges(
        Dictionary<(string, string), EdgeAcc> edges, Dictionary<SpanId, string> spanSvc,
        ReadOnlySpan<SpanRecord> spans, long fromNano, long toNano)
    {
        foreach (var s in spans)
        {
            if (s.StartTimeUnixNano < fromNano || s.StartTimeUnixNano > toNano) continue;
            if (s.ParentSpanId.IsEmpty) continue;
            if (!spanSvc.TryGetValue(s.ParentSpanId, out var psvc)) continue;
            if (string.Equals(psvc, s.ServiceName, StringComparison.Ordinal)) continue;
            var e = EdgeFor(edges, psvc, s.ServiceName);
            e.Calls++;
            if (s.Status == SpanStatusCode.Error) e.Errors++;
            e.Buckets[BucketIndex(s.DurationNanos)]++;
            e.MinNanos = Math.Min(e.MinNanos, s.DurationNanos);
            e.MaxNanos = Math.Max(e.MaxNanos, s.DurationNanos);
        }
    }

    private ServiceGraphDto GetServiceGraphCore(DateTimeOffset from, DateTimeOffset to, CancellationToken ct)
    {
        long fromNano = from.ToUnixTimeMilliseconds() * 1_000_000L;
        long toNano   = to.ToUnixTimeMilliseconds()   * 1_000_000L;

        // Includes the in-flight flush snapshot, and takes the cold array under the same hold —
        // see GetWindowStatsCore for why both halves must come from one instant.
        SpanSegmentInfo[] graphSegs;
        UnflushedRuns     runs;
        AggregateKey      key;
        _lock.EnterReadLock();
        try
        {
            graphSegs = _coldSegments;
            runs      = UnflushedRunsLocked();
            key       = new(from.ToUnixTimeMilliseconds(), to.ToUnixTimeMilliseconds(),
                            graphSegs, _unflushedGeneration, _hotSpans.Count,
                            Interlocked.Read(ref _statsSidecarGeneration));
        }
        finally { _lock.ExitReadLock(); }

        if (TryMemo(_graphMemo, in key, out var memoised)) return memoised;

        _aggregatePassForTest?.Invoke(nameof(GetServiceGraphAsync));
        var edgeAgg = new Dictionary<(string, string), EdgeAcc>(32);

        // Two passes over the unflushed spans — parents must be known before edges can be drawn —
        // straight over the two runs, where the locked version first copied the whole tier into a
        // list so that it could walk it twice.
        if (runs.Flushing.Length + runs.Hot.Length > 0)
        {
            var spanSvc = new Dictionary<SpanId, string>(runs.Flushing.Length + runs.Hot.Length);
            IndexServices(spanSvc, runs.Flushing, fromNano, toNano);
            IndexServices(spanSvc, runs.Hot,      fromNano, toNano);
            AccumulateEdges(edgeAgg, spanSvc, runs.Flushing, fromNano, toNano);
            AccumulateEdges(edgeAgg, spanSvc, runs.Hot,      fromNano, toNano);
        }

        // Cold tier — read .svcgraph sidecars (no span deserialization). Added, never adopted. WHOLE:
        // the sidecar has no blocks to cut by, so a segment the window touches gives every edge of
        // its time range — a merged one's reaching hours past the window. The nodes below are the
        // window's own; docs/API.md says which is which.
        foreach (var seg in graphSegs)
        {
            if (seg.MaxStartNano < fromNano || seg.MinStartNano > toNano) continue;
            ct.ThrowIfCancellationRequested();
            foreach (var e in ServiceGraphSidecar.ReadEdges(seg.FilePath))
            {
                var acc = EdgeFor(edgeAgg, e.From, e.To);
                acc.Calls  += e.CallCount;
                acc.Errors += e.ErrorCount;
                acc.MinNanos = Math.Min(acc.MinNanos, e.MinDurationNanos);
                acc.MaxNanos = Math.Max(acc.MaxNanos, e.MaxDurationNanos);
                var b = e.Buckets;
                for (int i = 0; i < HistogramBuckets.Count; i++) acc.Buckets[i] += b[i];
            }
        }

        var edgeDtos  = new ServiceEdgeDto[edgeAgg.Count];
        var nodeNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int k = 0;
        foreach (var ((from2, to2), e) in edgeAgg)
        {
            edgeDtos[k++] = new ServiceEdgeDto
            {
                From       = from2,
                To         = to2,
                CallCount  = e.Calls,
                ErrorCount = e.Errors,
                ErrorRate  = e.Calls > 0 ? (double)e.Errors / e.Calls : 0,
                P95Ms      = HistogramBuckets.Percentile(e.Buckets, 0.95, e.MinNanos, e.MaxNanos),
            };
            nodeNames.Add(from2);
            nodeNames.Add(to2);
        }

        // Node metrics from the per-service stats — the same window, so on a dashboard that asked
        // for the stats first this is the memoised result rather than a second pass over the tier.
        var statsMap = new Dictionary<string, ServiceSegmentStats>(StringComparer.OrdinalIgnoreCase);
        foreach (var s in GetWindowStatsCore(from, to, ct).Services)
            statsMap[s.ServiceName] = s;

        var nodeDtos = new ServiceNodeDto[nodeNames.Count];
        k = 0;
        foreach (var name in nodeNames)
        {
            statsMap.TryGetValue(name, out var st);
            nodeDtos[k++] = new ServiceNodeDto
            {
                ServiceName = name,
                SpanCount   = st?.SpanCount ?? 0,
                ErrorRate   = st is { SpanCount: > 0 } ? (double)st.ErrorCount / st.SpanCount : 0,
                P95Ms       = st is not null ? HistogramBuckets.Percentile(st.Buckets, 0.95, st.MinDurationNanos, st.MaxDurationNanos) : 0,
            };
        }

        var graph = new ServiceGraphDto { Nodes = nodeDtos, Edges = edgeDtos };
        _graphMemo = NewMemo(in key, graph);
        return graph;
    }

    // ── ITraceSummaryProvider ──────────────────────────────────────────────────

    // ONE list, shared with TraceQLExecutor.BuildRow — see HttpSemconvKeys for why the two readers
    // are not allowed their own copies.
    private static readonly string[] MethodKeys = HttpSemconvKeys.MethodKeys;
    private static readonly string[] PathKeys   = HttpSemconvKeys.PathKeys;

    // ── ITraceStoreStats ──────────────────────────────────────────────────────

    /// <summary>
    /// Segment file lengths the catalogue did not record, by path. A flush publishes its segment
    /// with <see cref="SpanSegmentInfo.FileBytes"/> 0 (only the startup scan measures files), and
    /// a segment file never changes once written — compaction writes a NEW file and unlinks its
    /// sources — so one stat per such file, kept until the path leaves the catalogue, is the cost.
    /// </summary>
    private readonly ConcurrentDictionary<string, long> _segmentFileBytes = new(StringComparer.Ordinal);

    /// <summary>
    /// The store as a whole for the Statistics page: one pass over the published cold array plus
    /// the hot tier's count, no span read. Zeros and no bounds from a closed engine.
    /// </summary>
    public TraceStoreStats GetStoreStats()
    {
        if (!TryEnterEngine()) return new TraceStoreStats();
        try
        {
            SpanSegmentInfo[] segs;
            int               hotSpans;
            _lock.EnterReadLock();
            try
            {
                segs     = _coldSegments;   // published whole and never mutated: no copy needed
                hotSpans = UnflushedCountLocked();
            }
            finally { _lock.ExitReadLock(); }

            long spans = hotSpans, bytes = 0, oldest = long.MaxValue, newest = long.MinValue;
            var  services = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var s in segs)
            {
                spans += s.SpanCount;
                bytes += s.FileBytes > 0 ? s.FileBytes : FileBytesOf(s.FilePath);
                if (s.MinStartNano < oldest) oldest = s.MinStartNano;
                if (s.MaxStartNano > newest) newest = s.MaxStartNano;
                foreach (var svc in s.Services) services.Add(svc);
            }
            if (_segmentFileBytes.Count > 2 * segs.Length + 64) PruneFileBytes(segs);

            return new TraceStoreStats
            {
                Spans           = spans,
                HotSpans        = hotSpans,
                Segments        = segs.Length,
                FileBytes       = bytes,
                Services        = services,
                OldestStartNano = segs.Length == 0 ? null : oldest,
                NewestStartNano = segs.Length == 0 ? null : newest,
            };
        }
        finally { ExitEngine(); }
    }

    /// <summary>A segment file's length, measured once; 0 — and not remembered — for a file that is not there to measure.</summary>
    private long FileBytesOf(string path)
    {
        if (_segmentFileBytes.TryGetValue(path, out long known)) return known;
        long length;
        try { length = new FileInfo(path).Length; }
        catch (IOException) { return 0; }                   // vanished under compaction, or not yet visible
        catch (UnauthorizedAccessException) { return 0; }
        _segmentFileBytes[path] = length;
        return length;
    }

    /// <summary>Forgets the lengths of files no longer in the catalogue, so the map tracks the segment count rather than the history.</summary>
    private void PruneFileBytes(SpanSegmentInfo[] live)
    {
        var keep = new HashSet<string>(StringComparer.Ordinal);
        foreach (var s in live) keep.Add(s.FilePath);
        foreach (var path in _segmentFileBytes.Keys)
            if (!keep.Contains(path)) _segmentFileBytes.TryRemove(path, out _);
    }

    /// <summary>
    /// Trace volume + sparkline over [from,to]. Cold tiers are served purely from the
    /// tiny <c>.tracesum</c> volume headers (no span deserialisation); the hot tier is
    /// grouped live. Bounded by (segments × grid-cells) — cheap for any window width.
    /// </summary>
    public async Task<TraceVolume> GetTraceVolumeAsync(
        DateTimeOffset from, DateTimeOffset to, int buckets, CancellationToken ct = default)
    {
        if (!TryEnterEngine()) return new TraceVolume();
        try { return await GetTraceVolumeCoreAsync(from, to, buckets, ct).ConfigureAwait(false); }
        finally { ExitEngine(); }
    }

    private async Task<TraceVolume> GetTraceVolumeCoreAsync(
        DateTimeOffset from, DateTimeOffset to, int buckets, CancellationToken ct)
    {
        long fromNano  = from.ToUnixTimeMilliseconds() * 1_000_000L;
        long toNano    = to.ToUnixTimeMilliseconds()   * 1_000_000L;
        long rangeNano = Math.Max(1L, toNano - fromNano);
        if (buckets < 1) buckets = 1;

        var total = new double[buckets];
        var error = new double[buckets];
        int totalTraces = 0, errorTraces = 0;

        void Add(long startNano, uint traces, uint errors)
        {
            if (startNano < fromNano || startNano > toNano) return;
            // In 128 bits: a quarter in nanoseconds (8e15) times the 2 000 columns the Statistics
            // page may ask for is past long.MaxValue, and the overflow put every such trace in the
            // first column (a negative product, clamped).
            int b = (int)Int128.Clamp((Int128)(startNano - fromNano) * buckets / rangeNano, 0, buckets - 1);
            total[b]    += traces;
            error[b]    += errors;
            totalTraces += (int)traces;
            errorTraces += (int)errors;
        }

        // The cold array and the unflushed view under one short read-lock; the grouping after it.
        // Includes the in-flight flush snapshot: without it a refresh mid-build shows a dip in the
        // sparkline exactly where the newest traces are.
        SpanSegmentInfo[] segs;
        UnflushedRuns     runs;
        int               hotTraces;
        _lock.EnterReadLock();
        try
        {
            segs      = _coldSegments;       // published whole and never mutated: no copy needed
            runs      = UnflushedRunsLocked();
            hotTraces = _traceIdx.Count;
        }
        finally { _lock.ExitReadLock(); }

        if (runs.Flushing.Length + runs.Hot.Length > 0)
        {
            _aggregatePassForTest?.Invoke(nameof(GetTraceVolumeAsync));
            // Presized to the live trace index's count, read under the lock above: an in-memory
            // figure, not a file field (the FileBounds scan cannot tell a captured local apart).
            var hot = new Dictionary<TraceId, HotVolAcc>();
            hot.EnsureCapacity(hotTraces);
            foreach (var s in runs.Flushing) AccumulateVolume(hot, s);
            foreach (var s in runs.Hot)      AccumulateVolume(hot, s);
            foreach (var a in hot.Values) Add(a.HasRoot ? a.RootStart : a.Earliest, 1, a.Err ? 1u : 0u);
        }

        long half = TraceSummarySidecar.GridNanos / 2;
        foreach (var seg in segs)
        {
            if (seg.MaxStartNano < fromNano || seg.MinStartNano > toNano) continue;
            ct.ThrowIfCancellationRequested();

            var vs = TraceSummarySidecar.ReadVolume(seg.FilePath);
            if (vs is not null)
            {
                foreach (var e in vs.Buckets)
                    Add(e.GridIndex * TraceSummarySidecar.GridNanos + half, e.TraceCount, e.ErrorCount);
            }
            else
            {
                // Legacy segment written before .tracesum existed — derive volume from spans
                // (bounded per segment). Such segments vanish as retention/compaction ages them out.
                var legacy = new Dictionary<TraceId, HotVolAcc>();
                await foreach (var s in SpanReader.SearchAsync(
                    seg.FilePath, fromNano, toNano, null, null, null, null, null, null, null, ct))
                    AccumulateVolume(legacy, s);
                foreach (var a in legacy.Values) Add(a.HasRoot ? a.RootStart : a.Earliest, 1, a.Err ? 1u : 0u);
            }
        }

        return new TraceVolume
        {
            TotalTraces    = totalTraces,
            ErrorTraces    = errorTraces,
            TotalSparkline = total,
            ErrorSparkline = error,
        };
    }

    private static void AccumulateVolume(Dictionary<TraceId, HotVolAcc> acc, SpanRecord s)
    {
        ref var a = ref CollectionsMarshal.GetValueRefOrAddDefault(acc, s.TraceId, out _);
        if (!a.Init) { a.Init = true; a.Earliest = long.MaxValue; }
        if (s.Status == SpanStatusCode.Error) a.Err = true;
        if (s.StartTimeUnixNano < a.Earliest) a.Earliest = s.StartTimeUnixNano;
        if (s.ParentSpanId.IsEmpty && !a.HasRoot) { a.HasRoot = true; a.RootStart = s.StartTimeUnixNano; }
    }

    /// <summary>
    /// Newest-first, filtered trace rows. Cold tiers are served from <c>.tracesum</c> bodies
    /// (no span deserialisation); the hot tier is grouped live. Traces are merged by id across
    /// tiers, then the cheap filters are applied and the newest <paramref name="limit"/> kept.
    /// </summary>
    public async Task<TraceListPage> GetTraceListAsync(
        DateTimeOffset   from,
        DateTimeOffset   to,
        string?          serviceName,
        string?          spanName,
        SpanStatusCode?  status,
        long?            minDurationNanos,
        long?            maxDurationNanos,
        int              limit,
        CancellationToken ct = default)
    {
        // An empty page, not a half-read one: Capped stays false because nothing was abandoned
        // part-way — there is no storage left to abandon.
        if (!TryEnterEngine()) return new TraceListPage([], false, long.MinValue);
        try
        {
            return await GetTraceListCoreAsync(from, to, serviceName, spanName, status,
                                               minDurationNanos, maxDurationNanos, limit, ct)
                        .ConfigureAwait(false);
        }
        finally { ExitEngine(); }
    }

    private async Task<TraceListPage> GetTraceListCoreAsync(
        DateTimeOffset   from,
        DateTimeOffset   to,
        string?          serviceName,
        string?          spanName,
        SpanStatusCode?  status,
        long?            minDurationNanos,
        long?            maxDurationNanos,
        int              limit,
        CancellationToken ct)
    {
        _beforeTraceListScan?.Invoke(ct);

        long fromNano = from.ToUnixTimeMilliseconds() * 1_000_000L;
        long toNano   = to.ToUnixTimeMilliseconds()   * 1_000_000L;
        int  scanCap  = Math.Max(limit * 5, 500);

        var merged = new Dictionary<TraceId, MergedTrace>(scanCap);

        // The cold array and the unflushed view under one short read-lock; the grouping of the live
        // spans after it (see UnflushedRuns). The cold snapshot is taken AS IT IS: `_coldSegments`
        // is maintained sorted by MaxStartNano DESCENDING wherever it is built, so neither this walk
        // nor SearchSpansAsync has to clone-and-sort an array of every segment on the box on every
        // page of every stream.
        //
        // The files startup left out of the cold tier are asked about BEFORE the snapshot, not with
        // the vanished regions after the walk: a deferred segment is published first and its range
        // removed after (RetryDeferredColdSegments), so a page that finds no range here finds the
        // segment in `segs` — and one that took `segs` before the publish still found the range.
        bool unreadableOnDisk = _unreadable.Overlaps(fromNano, toNano);

        SpanSegmentInfo[] segs;
        UnflushedRuns     runs;
        _lock.EnterReadLock();
        try
        {
            segs = _coldSegments;
            runs = UnflushedRunsLocked();
            _listCapturedForTest?.Invoke(segs, runs.Flushing.ToArray(), runs.Hot.ToArray());
        }
        finally { _lock.ExitReadLock(); }

        // Includes the in-flight flush snapshot — otherwise the newest rows disappear from the
        // trace list for the duration of every segment build. Every in-window span, in tier order:
        // see MergeRunInto for what the start index lets it skip and why it may skip no more.
        if (runs.Flushing.Length + runs.Hot.Length > 0) _aggregatePassForTest?.Invoke(nameof(GetTraceListAsync));
        int hotVisited = MergeRunInto(merged, runs.Flushing, runs.FlushingStarts, fromNano, toNano)
                       + MergeRunInto(merged, runs.Hot,      runs.HotStarts,      fromNano, toNano);
        _listHotVisitedForTest?.Invoke(hotVisited);

        // THE HEIGHT ABOVE WHICH THIS PAGE SETTLED ITS WINDOW — never a minimum over what it
        // merged, and the difference is the whole finding. Cold segments OVERLAP in time, so one
        // WIDE segment walked first (it sorts first: the order is by MaxStartNano) can trip the
        // cap all by itself while a NARROWER segment nested entirely inside its range is still
        // unread. The wide segment's own oldest row says nothing whatever about that.
        //
        // The sound statement is the one the walk can actually make: the list is ordered by
        // MaxStartNano DESCENDING, so nothing in an unvisited segment starts above the FIRST
        // unvisited segment's MaxStartNano. Everything strictly above that was examined, and
        // every match in it is in the returned rows.
        //
        // FLOORS COMPOSE BY MAXIMUM. Each one names a height above which some part of the work
        // is settled, so only the highest is a claim all the others sit under — and a floor
        // placed too LOW is a licence for the caller to page over rows nobody read. There are
        // three sources below: the budget break, a segment that could not be read, and the
        // `limit` cut at the end.
        long scanFloor  = long.MinValue;
        bool visitedAny = false;

        // A FAULT, not a height, and tracked apart from the floor for the reason spelled out on
        // TraceListPage.Unreadable: the catch blocks below HEAL the snapshot, so the floor a
        // vanished segment records is recorded exactly once and every later page finds no
        // segment, no fault and nothing to report.
        bool unreadable = false;

        for (int i = 0; i < segs.Length; i++)
        {
            var seg = segs[i];

            // Both skips come BEFORE the cap test on purpose. A segment holding nothing in
            // [from, to], or provably nothing for this service, is DECIDED rather than skipped
            // — walking past it costs two comparisons and leaves nothing owed. Testing the cap
            // first (as this loop used to) stopped on whichever segment happened to come next,
            // so "the walk was capped" could be recorded over a segment that was irrelevant
            // anyway, and the floor derived from it claimed less than the walk had earned.
            if (seg.MaxStartNano < fromNano || seg.MinStartNano > toNano) continue;
            // NOTE: this treats "the segment does not list the service" as "holds nothing this
            // query wants", which is exactly what the ROWS below already assume — a trace whose
            // only spans in the window live in a service-skipped segment is invisible to this
            // method with or without a floor. The floor is therefore precisely as sound as the
            // page it describes, which is the property that matters to a pager.
            if (serviceName is not null && seg.Services.Length > 0 &&
                !Array.Exists(seg.Services, x => x.Equals(serviceName, StringComparison.OrdinalIgnoreCase)))
                continue;

            // Out of room, with a segment in front of us that had something to contribute.
            // Clamped to `to` because nothing above the window's own ceiling is at stake.
            //
            // `visitedAny` buys the caller FORWARD PROGRESS, and it is not an optimisation. The
            // hot tier is merged before this loop and is not subject to the cap, so on a busy
            // server it can fill the budget by itself — and then the very first cold segment
            // trips this break untouched. Its MaxStartNano is at or above the window ceiling
            // (it is the newest segment), the floor clamps to `to`, and a pager whose cursor is
            // already `to` cannot move: one page of hot rows and a truthful but useless "these
            // results are truncated" over a month of cold data nobody looked at. Reading one
            // segment costs one segment's worth of summaries — bounded, and the same order as
            // the budget itself — and it puts the floor below the hot tier where the cursor can
            // get a grip.
            if (visitedAny && merged.Count >= scanCap)
            {
                scanFloor = Math.Max(scanFloor, Math.Min(seg.MaxStartNano, toNano));
                break;
            }
            visitedAny = true;

            ct.ThrowIfCancellationRequested();

            // PER-SEGMENT FAILURE HANDLING, which this walk was the only cold walk in the engine
            // to lack — GetTraceAsync and SearchSpansAsync have both had it for as long as they
            // have existed, and the whole capped/floor contract the SSE stream is built on is
            // derived from THIS method. Two shapes, both routine:
            //
            //   * a segment that VANISHED. CompactOnePass publishes its merged output and THEN
            //     unlinks its sources, so a scan holding a slightly older snapshot meets deleted
            //     files BY DESIGN — and SelectCompactionBatch takes everything under 10 000
            //     spans, which on a quiet install is every freshly flushed segment, often the
            //     newest one there is. The legacy branch below had no catch at all, so the
            //     FileNotFoundException escaped this method, escaped the Task.Run behind it, and
            //     reached the stream handler's outer catch as "the trace list failed while
            //     streaming results": a banner, a frozen list, and none of the rows from the
            //     segments that were perfectly readable;
            //   * a .trc or .tracesum a power cut truncated. Left in the snapshot deliberately —
            //     removing a file that still exists is a decision for compaction and retention,
            //     not for a read — so it fails again on every page. What it must NOT do is
            //     produce a false ending, and the floor is what stops that: with the segment's
            //     ceiling recorded, the page is capped, and once the cursor descends past that
            //     ceiling the stream reports the band as unexamined instead of exhausted.
            //
            // Either way the cost is ONE SEGMENT. A read that cannot see part of the window says
            // so through the floor; it does not fail the request and it does not stay silent.
            _beforeColdSegmentRead?.Invoke(seg);

            ColdReadFault? segFault = null;
            try
            {
                if (TraceSummarySidecar.Exists(seg.FilePath))
                {
                    // Range-bounded: the caller used to discard the out-of-window rows one at a
                    // time, having paid for a TraceSummary, a services array and three decoded
                    // strings for every trace in a segment compaction may have grown to 200 000
                    // spans — against a budget of `scanCap` rows.
                    if (TraceSummarySidecar.TryReadSummaries(seg.FilePath, fromNano, toNano, out var summaries))
                        foreach (var r in summaries) MergeSummaryInto(merged, r);
                    else
                        // THE BRANCH THE COMPACTION RACE ACTUALLY ARRIVES ON, and it used to be the
                        // one place with no classification at all. TryReadSummaries swallows every
                        // exception and reports false, so a sidecar that vanished between the
                        // Exists probe above and the open — which is precisely what compaction
                        // produces, publishing its merged output before unlinking its sources —
                        // reached the catch blocks below never, and set the fault bit outright.
                        // Re-probing is what tells the two apart: a sidecar that is no longer there
                        // is the missing-file question, a sidecar that is there and will not read
                        // is corrupt.
                        // Reached only when the sidecar itself said "this will not parse" — every
                        // other failure now propagates and lands in the catch chain below, where
                        // ClassifyReadFailure can tell a damaged file from a locked one. It used to
                        // be hardcoded here, so a lock that clears in seconds was a permanent
                        // deleted-or-damaged claim with nothing in the log.
                        segFault = TraceSummarySidecar.Exists(seg.FilePath)
                                 ? ColdReadFault.Corrupt
                                 : MeetMissingSegmentFile(seg);
                }
                else
                {
                    // A segment written before summaries were: its spans, EVERY one in the window. The
                    // search's filters are a trace's, not a span's, and are asked of the merged rows
                    // below, as they are of a summary's and of the hot tier's. Asked here they took the
                    // root out of a trace and left its children: under maxDurationMs=10 a root of 100 ms
                    // went, its 1 ms children stayed, and the trace was listed with no root at all (#210).
                    await foreach (var s in SpanReader.SearchAsync(
                        seg.FilePath, fromNano, toNano, null, null, null, null, null, null, null, ct))
                        MergeSpanInto(merged, s);
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (FileNotFoundException)
            {
                segFault = MeetMissingSegmentFile(seg);   // loss, handover or unreachable mount
            }
            catch (DirectoryNotFoundException)
            {
                // NOT a removal. This catch used to call RemoveColdSegment, which on a directory
                // fault is a claim the engine has no evidence for — see MeetMissingSegmentFile.
                _logger.LogWarning(
                    "Trace list: could not reach segment {File} — the data directory is not there. " +
                    "The segment stays in the snapshot for the next request", seg.FilePath);
                segFault = ColdReadFault.Transient;
            }
            catch (Exception ex)
            {
                segFault = ClassifyReadFailure(ex, "Trace list", seg.FilePath);
            }

            // Abandoned part-read, so nothing in it was decided. Reported as truncation rather
            // than swallowed: rows missing because a segment is unreadable are still rows
            // missing, and the sibling SearchSpansAsync has always said so for the same two
            // conditions — leaving this one silent made the two streams disagree about the same
            // fault, one calling it truncation and the other calling the window exhausted.
            //
            // The FLOOR is what a pager needs; the BIT is what a stream needs, and the two are
            // not the same statement. The floor says "below here I settled nothing", which the
            // next, narrower page can and usually does make good. The bit says "a file in this
            // window could not be read", and nothing makes that good — least of all the
            // RemoveColdSegment above, which guarantees the next page will not even find the
            // segment to fail on. See TraceListPage.Unreadable.
            //
            // EVERY FAULT OWES THE FLOOR; ONLY A PERMANENT ONE OWES THE BIT. That split is the
            // whole of this round's fix here. A compaction handover and a mount blip both mean
            // THIS walk did not read those rows — the floor, exactly — while the rows themselves
            // are in the replacement or still on the disk that came back. Setting the bit for them
            // told a user of a completely healthy server that their data was deleted or damaged,
            // and the client answers that bit with a red banner and a frozen list.
            if (segFault is { } fault)
            {
                scanFloor  = Math.Max(scanFloor, Math.Min(seg.MaxStartNano, toNano));
                unreadable |= IsPermanentFault(fault);
            }
        }

        // THE FAULT THIS WALK COULD NOT MEET. A segment that vanished was dropped from the
        // snapshot by whichever request tripped over it, so from the next one onwards the loop
        // above walks a clean list, finds every file it looks for, and — truthfully, as far as it
        // can see — reports a window it read out. The engine remembers what the loop cannot; see
        // VanishedRegionLog.
        //
        // THE BIT WITHOUT A FLOOR, deliberately, and it is the one asymmetry in this method. The
        // floor is a height a LATER, NARROWER page could settle: it says "I stopped here, ask me
        // again lower down". There is nothing to ask. This walk did not abandon a segment
        // part-read — it opened every file that exists and finished all of them — so no height
        // names work left undone, and raising one would send the pager down through band after
        // empty band to arrive at "the search could not be advanced", which is both the wrong
        // sentence and the wrong advice for a file that is simply gone. The BIT is the whole
        // statement: part of this window is on no disk, and no width of window will help.
        // TraceListPage.Unreadable exists precisely because those two are not the same fact.
        // See SearchSpansAsync: a segment startup could not load makes the window its file claims
        // unreadable (sampled above, before the snapshot), and one whose file claims none makes
        // every window unreadable.
        unreadable |= _coldTierIncomplete || unreadableOnDisk || _vanished.Overlaps(fromNano, toNano);

        // Filter + sort newest-first + take limit — and only THEN make rows (#94). A row is a
        // TraceSummary, its services array, and for a hot root the blob walk for the HTTP method
        // and path; the merge used to make one for every trace that passed the filters, sort them,
        // and throw away all but `limit` — 4 900 rows for 500 on a 49 000-span tier, every page.
        // The merged traces are sorted instead, by the key the row would have carried, in the order
        // the rows would have been listed in and by the same comparison: the same permutation, so
        // the same rows in the same order, including among equal keys.
        var kept = new List<MergedTrace>(merged.Count);
        foreach (var m in merged.Values)
        {
            var rowStatus = m.HasError ? SpanStatusCode.Error : m.RootStatus;
            if (status is not null && rowStatus != status.Value) continue;
            if (serviceName is not null && !ServiceMatch(m, serviceName)) continue;
            if (spanName is not null && !m.Name.Contains(spanName, StringComparison.OrdinalIgnoreCase)) continue;
            // A trace's duration is its root's. Of one whose root was not read it is unknown, and passes
            // neither bound — as a TraceQL field a span does not carry matches no comparison (#74). The 0
            // it is carried as passed every maximum (#210).
            if ((minDurationNanos ?? maxDurationNanos) is not null && !m.HasRoot) continue;
            if (minDurationNanos is not null && m.DurationNanos < minDurationNanos.Value) continue;
            if (maxDurationNanos is not null && m.DurationNanos > maxDurationNanos.Value) continue;
            kept.Add(m);
        }

        kept.Sort(static (a, b) => b.RowStartNano.CompareTo(a.RowStartNano));

        if (kept.Count > limit)
        {
            // The `limit` cut is the THIRD place this call stopped short. Rows under it were
            // merged and then thrown away without ever being handed to the caller, so the page
            // does not speak for them — and the height it settled down to is therefore the
            // OLDEST ROW IT KEPT, not the oldest it merged.
            //
            // This one costs the caller nothing, and the pair is worth seeing together: a pager
            // whose cursor is its own oldest returned row lands exactly ON this floor, so the
            // rows under the cut come back on the next page. It is the OTHER two floors — the
            // budget break and the unreadable segment — that can sit above such a cursor, and
            // that is precisely the gap the caller has to be told about.
            scanFloor = Math.Max(scanFloor, kept[Math.Max(0, limit - 1)].RowStartNano);
            kept.RemoveRange(limit, kept.Count - limit);
        }

        var list = new List<TraceSummary>(kept.Count);
        foreach (var m in kept) list.Add(m.ToSummary());

        // CAPPED and "there is a floor" are the same statement, so they are computed once from
        // one another. A floor above long.MinValue is exactly a region of [from, to] this page
        // does not speak for; no floor is exactly "the window was read out". Deriving one from
        // the other is what stops a caller ever seeing the contradictory pair — capped, no rows,
        // and a floor claiming nothing is left — which has no honest ending at all.
        return new TraceListPage(list, scanFloor != long.MinValue, scanFloor, unreadable);
    }

    private static MergedTrace GetOrAdd(Dictionary<TraceId, MergedTrace> merged, TraceId id)
    {
        if (!merged.TryGetValue(id, out var m)) { m = new MergedTrace { TraceId = id }; merged[id] = m; }
        return m;
    }

    private static void MergeSpanInto(Dictionary<TraceId, MergedTrace> merged, SpanRecord s)
    {
        var m = GetOrAdd(merged, s.TraceId);
        m.SpanCount++;
        if (s.Status == SpanStatusCode.Error) m.HasError = true;
        m.AddService(s.ServiceName);
        if (s.StartTimeUnixNano < m.EarliestNano) { m.EarliestNano = s.StartTimeUnixNano; m.EarliestService = s.ServiceName; }
        if (s.ParentSpanId.IsEmpty && !m.HasRoot)
        {
            m.HasRoot        = true;
            m.RootSpanId     = s.SpanId;
            m.RootStartNano  = s.StartTimeUnixNano;
            m.DurationNanos  = s.DurationNanos;
            m.RootStatus     = s.Status;
            m.HttpStatusCode = s.HttpStatusCode;
            m.Name           = s.Name;
            m.ServiceName    = s.ServiceName;
            m.HttpFrom       = s;         // read when the row is made — see SetHttpAttrs
        }
    }

    private static void MergeSummaryInto(Dictionary<TraceId, MergedTrace> merged, TraceSummary r)
    {
        var m = GetOrAdd(merged, r.TraceId);
        m.SpanCount += r.SpanCount;
        if (r.HasError) m.HasError = true;
        foreach (var sv in r.Services) m.AddService(sv);
        if (r.RootStartNano < m.EarliestNano) { m.EarliestNano = r.RootStartNano; m.EarliestService = r.ServiceName; }
        if (r.HasRoot && !m.HasRoot)
        {
            m.HasRoot        = true;
            m.RootSpanId     = r.RootSpanId;
            m.RootStartNano  = r.RootStartNano;
            m.DurationNanos  = r.DurationNanos;
            m.RootStatus     = r.RootStatus;
            m.HttpStatusCode = r.HttpStatusCode;
            m.Name           = r.Name;
            m.ServiceName    = r.ServiceName;
            m.HttpMethod     = r.HttpMethod;
            m.HttpPath       = r.HttpPath;
        }
    }

    private static bool ServiceMatch(MergedTrace m, string service) =>
        m.ServiceName.Equals(service, StringComparison.OrdinalIgnoreCase) || m.HasService(service);

    /// <summary>
    /// THE TRACE LIST READS TWO KEYS, SO IT READS TWO KEYS — not a whole attribute map, and above
    /// all not a whole attribute map from inside <c>_lock.EnterReadLock()</c>.
    ///
    /// <para>The merge used to ask it for the first root span of each trace, from inside the read
    /// lock. Reaching the answer through <see cref="SpanRecord.Attributes"/> made that ask the
    /// FIRST touch of the record's blob, so the lazy decode ran right there: a <c>Dictionary</c>, a
    /// key string and a box per attribute per root span of the tier, inside a lock the drainer's
    /// <c>WriteSpan</c> has to wait out — and memoised on the record afterwards, so a tier that had
    /// been listed once stayed that much heavier until it flushed. Release, 20 000-span tier, 2 000
    /// traces: 2 023 → 623 B allocated per root span, and 1 888 → 498 B LEFT ON THE TIER, which at
    /// the 50 000-span threshold is 9,0 → 2,4 MB the tier never gives back, on the first page after
    /// every flush.</para>
    ///
    /// <para>The walk is not memoised, so every page pays it again — ≈ 1 µs and 96 B (the one
    /// <c>GetString</c>) per root span asked. Deliberately: resident memory first, and the 512 MB
    /// stand died of the live set, not of a millisecond. What #94 changed is WHICH root spans are
    /// asked: the merge records the root (<see cref="MergedTrace.HttpFrom"/>) and
    /// <see cref="MergedTrace.ToSummary"/> calls this after the sort and the cut, so a page pays it
    /// for the rows it returns — 500 on the stream's page — where it paid it for every trace it
    /// merged, 4 900 of them on a 49 000-span tier. Same record, same walk, same two strings.</para>
    ///
    /// <para>ONE WALK, BOTH QUESTIONS, AND ONE COPY OF IT: the walk itself is
    /// <see cref="HttpSemconvKeys.Resolve"/>, beside the key lists it reads, because
    /// <c>TraceQLExecutor.BuildRow</c> asks the same question of the same records of the same
    /// tier and must not answer it a second way.</para>
    /// </summary>
    private static void SetHttpAttrs(SpanRecord s, out string method, out string path) =>
        HttpSemconvKeys.Resolve(s, out method, out path);

    private struct HotVolAcc
    {
        public bool Init;
        public long Earliest;
        public bool HasRoot;
        public long RootStart;
        public bool Err;
    }

    private sealed class MergedTrace
    {
        public TraceId         TraceId;
        public uint            SpanCount;
        public bool            HasError;
        public long            EarliestNano = long.MaxValue;
        public string          EarliestService = string.Empty;

        public bool            HasRoot;
        public SpanId          RootSpanId;
        public long            RootStartNano;
        public long            DurationNanos;
        public SpanStatusCode  RootStatus;
        public short           HttpStatusCode;
        public string          Name        = string.Empty;
        public string          ServiceName = string.Empty;
        public string          HttpMethod  = string.Empty;
        public string          HttpPath    = string.Empty;

        /// <summary>
        /// The root SPAN the row's HTTP method and path are read from, when the root came from a
        /// span rather than a summary — read in <see cref="ToSummary"/>, so only for the rows a page
        /// keeps (see <see cref="SetHttpAttrs"/>). A summary's root carries the two strings already
        /// and leaves this null.
        /// </summary>
        public SpanRecord?     HttpFrom;

        /// <summary>The start the row carries, and the key the list sorts on.</summary>
        public long RowStartNano => HasRoot ? RootStartNano : EarliestNano;

        // ── The trace's services: distinct by ordinal, in the order they were first met ──────
        //
        // A HashSet<string> per merged trace used to hold them — 176 B for the set's object and
        // two arrays, on every trace a page merged, in a list whose ordinary trace touches one to
        // three services. The first three live in fields now and a set exists only from a fourth
        // on; the order a row lists them in is the order they were added, exactly as the set
        // enumerated them (it is never removed from, so its enumeration order IS its insertion
        // order). Strings in the tier are the pools' shared instances, so the comparison is
        // almost always a reference check.

        private string?          _service0;
        private string?          _service1;
        private string?          _service2;
        private HashSet<string>? _moreServices;

        public void AddService(string service)
        {
            if (_service0 is null)                                          { _service0 = service; return; }
            if (string.Equals(_service0, service, StringComparison.Ordinal)) return;
            if (_service1 is null)                                          { _service1 = service; return; }
            if (string.Equals(_service1, service, StringComparison.Ordinal)) return;
            if (_service2 is null)                                          { _service2 = service; return; }
            if (string.Equals(_service2, service, StringComparison.Ordinal)) return;
            (_moreServices ??= new HashSet<string>(StringComparer.Ordinal)).Add(service);
        }

        /// <summary>Whether any service is <paramref name="service"/>, ignoring case — the list's service filter.</summary>
        public bool HasService(string service)
        {
            if (_service0 is not null && _service0.Equals(service, StringComparison.OrdinalIgnoreCase)) return true;
            if (_service1 is not null && _service1.Equals(service, StringComparison.OrdinalIgnoreCase)) return true;
            if (_service2 is not null && _service2.Equals(service, StringComparison.OrdinalIgnoreCase)) return true;
            if (_moreServices is null) return false;
            foreach (var sv in _moreServices)
                if (sv.Equals(service, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        private string[] ServicesArray()
        {
            int inline = _service0 is null ? 0 : _service1 is null ? 1 : _service2 is null ? 2 : 3;
            var all    = new string[inline + (_moreServices?.Count ?? 0)];
            if (inline > 0) all[0] = _service0!;
            if (inline > 1) all[1] = _service1!;
            if (inline > 2) all[2] = _service2!;
            if (_moreServices is not null) _moreServices.CopyTo(all, inline);
            return all;
        }

        public TraceSummary ToSummary()
        {
            string httpMethod = HttpMethod, httpPath = HttpPath;
            if (HttpFrom is not null) SetHttpAttrs(HttpFrom, out httpMethod, out httpPath);
            return new()
            {
                TraceId        = TraceId,
                RootSpanId     = RootSpanId,
                RootStartNano  = RowStartNano,
                DurationNanos  = DurationNanos,
                SpanCount      = SpanCount,
                HasRoot        = HasRoot,
                HasError       = HasError,
                RootStatus     = RootStatus,
                HttpStatusCode = HttpStatusCode,
                Name           = Name,
                ServiceName    = HasRoot ? ServiceName : EarliestService,
                HttpMethod     = httpMethod,
                HttpPath       = httpPath,
                Services       = ServicesArray(),
            };
        }
    }

    /// <summary>
    /// The histogram bucket of a duration. Was a private copy of the bounds while
    /// <c>HistogramBuckets.Bounds</c> allocated per access in unoptimized builds (72 B, 720 KB for
    /// the stats pass over 10 000 spans); it is a span over a static array now, so the canonical
    /// lookup is free and there is one list of bounds again.
    /// </summary>
    private static int BucketIndex(long durationNanos) => HistogramBuckets.IndexOf(durationNanos);

    /// <summary>
    /// The teardown. One caller runs it; the other five — the container holds this instance
    /// under six interfaces, and <c>TraceStorageHostedService</c> disposes it as well — await it.
    /// Returning early on the exchange is what let a test fixture delete the data directory, or
    /// a process exit, run on top of a flush that was still writing a segment.
    /// </summary>
    public ValueTask DisposeAsync() => _teardown.Run(ref _disposed, DisposeCoreAsync);

    /// <summary>
    /// The synchronous bridge, kept because <see cref="IDisposable"/> is how most of this
    /// engine's callers still stop it. It blocks on the same teardown; nothing on that path
    /// captures a synchronisation context, so there is none to deadlock against.
    /// </summary>
    public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();

    /// <summary>
    /// In the order the lifetime invariant needs: final flush (while writes are still open, so
    /// it is an ordinary heavy phase and the wait below covers it) → close the door on writes,
    /// new heavy phases and new readers → wait out running heavy phases → wait out callers
    /// inside the engine → free the lock, the index and the log. Both waits share one budget.
    ///
    /// <para>RUNNING OUT OF THE BUDGET FREES NOTHING. A compaction wedged on a network volume is
    /// still holding <c>_lock</c>, <c>_index</c> and the manifest; disposing them underneath it
    /// is the use-after-free this gate exists to prevent, and hanging the host instead is not an
    /// improvement on it. The engine is left allocated with an Error naming what is still
    /// running — the process is on its way out, and a leaked lock for its last second costs
    /// nothing.</para>
    ///
    /// <para>ONE BUDGET, AND THE FINAL FLUSH SPENDS IT TOO — deliberately. What the budget bounds is
    /// how long this teardown holds up the host's stop, and that is one number however the time is
    /// divided. A slow final flush leaving the heavy-phase wait little or nothing is the right
    /// trade: running out is SAFE by construction (the engine is left frozen, not freed, and the WAL
    /// replays whatever the flush did not commit), and a disk slow enough to eat the budget in a
    /// flush is the same disk the wedged compaction is on. A fresh budget per wait would double the
    /// worst-case stop to a minute — twice what the host allots its whole shutdown, and far past a
    /// container runtime's kill — to reach the same frozen state later. So the budget stays shared, and is a token rather
    /// than a deadline only so that a test can decide the instant it is spent
    /// (<see cref="_shutdownBudgetForTest"/>) instead of a disk's fsync latency deciding it.</para>
    ///
    /// <para>A WAIT THAT CANNOT BE SET UP — out of memory, past the owner builder's tries — ends neither the teardown nor
    /// the waiting: what it waited for is polled for, within the same budget (<see cref="SharedTeardown.Poll"/>), and a
    /// line says so. It used to throw out of here, and the engine stayed allocated with its log open and no line saying so.</para>
    ///
    /// <para>No lock, using or other finally in this method's own body (a fact holds it to that): from such a wait on, every
    /// finally of the method is skipped until an await suspends and resumes (<see cref="OwnerAsync"/>'s remarks). The
    /// budget's source is disposed by hand at each way out, and every line is guarded (#137): a line that runs out of
    /// memory after four seconds of failed registrations may not end the teardown before the log is closed.</para>
    /// </summary>
    [System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(OwnerTaskMethodBuilder))]
    private async Task DisposeCoreAsync()
    {
        var clockBudget = _shutdownBudgetForTest is null
            ? new CancellationTokenSource(_shutdownWaitBudget > TimeSpan.Zero ? _shutdownWaitBudget : TimeSpan.Zero)
            : null;
        CancellationToken budget = (clockBudget ?? _shutdownBudgetForTest!).Token;

        // ── Final flush, BEFORE the close, so it goes through the ordinary heavy-phase path.
        //    It waits out an in-flight background flush and then drains the tier — a clean stop
        //    commits the WAL and leaves nothing to replay. A failure leaves every span in the
        //    log (Abandon keeps its generation live). Off this thread and bounded, because the
        //    wait inside it is a blocking Task.Wait on whatever flush is already running.
        //    How it ended is read off its task: the await throws only when it cannot be set up,
        //    and the flush is then still at work — not failed — and polled for (#178).
        Task? flush = null;
        try
        {
            flush = Task.Run(FlushHotTier);
            await flush.WaitAsync(budget).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
        catch (Exception ex)
        {
            if (flush is not null)
            {
                SharedTeardown.Poll(flush, budget);
                LogWaitNotSetUp(ex, "the final span flush");
            }
            else
            {
                try { _logger.LogError(ex, "The final span flush could not be started — the WAL replays the tier next start"); }
                catch (Exception) { /* the line is lost; the teardown is not */ }
            }
        }
        try
        {
            if (flush is { IsCompleted: false })
                _logger.LogError(
                    "The final span flush did not finish within {Budget}s — the WAL replays the tier "
                  + "on the next start", _shutdownWaitBudget.TotalSeconds);
            else if (flush?.Exception?.InnerException is { } failed)
                _logger.LogError(failed, "Final span flush failed — the WAL replays the tier next start");
        }
        catch (Exception) { /* the line is lost; the teardown is not */ }

        // ── The removals the catalog refused to a merge or retention, once more: what this writes, the next start
        //    does not read again (WritePendingRemovalsAtStop). After the flush and before the close, an ordinary
        //    heavy phase, out of the same budget — and one that has not begun by the close is skipped. How it ended
        //    is read off its task: the await throws only when it cannot be set up (out of memory), and the write is
        //    then polled for, not left to the close, and that is said. No finally here, and every line guarded, as
        //    on the teardown's other roads (#178, #137). What this try can see is counted first: a removal kept
        //    after it is said once the phases have ended (SayRemovalsKeptAfter).
        long keptBefore = RemovalsKept;
        if (HasPendingRemovals)
        {
            Task? removals = null;
            Exception? notStarted = null;
            try
            {
                removals = Task.Run(WritePendingRemovalsAtStop);
                await removals.WaitAsync(budget).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
            catch (Exception ex)
            {
                if (removals is null) notStarted = ex;   // the line below says it
                else
                {
                    SharedTeardown.Poll(removals, budget);
                    LogWaitNotSetUp(ex, "the catalog's last try at the steps it had refused");
                }
            }
            try
            {
                if (removals is not { IsCompletedSuccessfully: true })
                    _logger.LogWarning(notStarted ?? removals?.Exception?.InnerException,
                        "The trace catalog's last try at the merge or retention steps it had refused did not end within "
                      + "{Budget}s or failed — the next start may read their files again", _shutdownWaitBudget.TotalSeconds);
            }
            catch (Exception) { /* the line is lost; the teardown is not */ }
        }

        // ── Close the door. A full fence: the other half of each handshake (WriteSpan,
        //    TryBeginHeavyPhase, TryEnterEngine) is a lock-free read, and a store sinking below
        //    those loads would let a phase start after shutdown had stopped counting.
        Interlocked.Exchange(ref _writesClosed, 1);
        Interlocked.MemoryBarrier();
        _onWritesClosedForTest?.Invoke();

        // ── Wait for heavy phases. Only a phase that passed the close check is counted, so from
        //    here the number can only fall.
        bool phasesEnded = true;
        var heavyDrained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Volatile.Write(ref _heavyPhasesDrained, heavyDrained);
        Interlocked.MemoryBarrier();   // the decrement's read of the source must see it, or this read must see the zero
        if (Volatile.Read(ref _heavyPhases) != 0)
        {
            _onWaitingForHeavyPhases?.Invoke();
            try { await heavyDrained.Task.WaitAsync(budget).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing); }
            catch (Exception ex)
            {
                SharedTeardown.Poll(heavyDrained.Task, budget);
                LogWaitNotSetUp(ex, "the heavy phases");
            }
            phasesEnded = heavyDrained.Task.IsCompleted;
        }

        // ── A removal the catalog refused AFTER the try above — a merge or retention pass still at work then — is
        //    not written: the door is closed. Said, as a refusal of that try is.
        SayRemovalsKeptAfter(keptBefore);

        // ── Wait for callers inside the engine: a query still scanning, a span still between
        //    EnterWriteLock and ExitWriteLock.
        bool callersEnded = true;
        var readersDrained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Volatile.Write(ref _readersDrained, readersDrained);
        Interlocked.MemoryBarrier();
        if (Volatile.Read(ref _activeReaders) != 0)
        {
            _onWaitingForReaders?.Invoke();
            try { await readersDrained.Task.WaitAsync(budget).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing); }
            catch (Exception ex)
            {
                SharedTeardown.Poll(readersDrained.Task, budget);
                LogWaitNotSetUp(ex, "the callers inside the engine");
            }
            callersEnded = readersDrained.Task.IsCompleted;
        }

        clockBudget?.Dispose();   // by hand, not by a using: see the summary
        if (!phasesEnded || !callersEnded)
        {
            try
            {
                _logger.LogError(
                    "Shutdown: {Phases} trace heavy phase(s) and {Callers} caller(s) still inside the "
                  + "engine after {Budget}s — the engine lock, the trace-id index and the span WAL are "
                  + "left frozen rather than freed under them",
                    Volatile.Read(ref _heavyPhases), Volatile.Read(ref _activeReaders),
                    _shutdownWaitBudget.TotalSeconds);
            }
            catch (Exception) { /* the line is lost; the engine stays frozen all the same */ }
            return;
        }

        FreeAtShutdown();
    }

    /// <summary>
    /// The line for a wait of the teardown that could not be set up and was polled for instead (#178): the teardown goes
    /// on, and without it nothing would say that it went that way. Guarded, as every line on these roads is (#137).
    /// </summary>
    private void LogWaitNotSetUp(Exception notSetUp, string what)
    {
        try
        {
            _logger.LogError(notSetUp, "Trace shutdown could not set up its wait for {What}; it was polled for within the "
                + "shutdown budget, and the teardown goes on", what);
        }
        catch (Exception) { /* the line is lost; the teardown is not */ }
    }

    /// <summary>
    /// The teardown's last step. The index holds native memory (the bloom bits) behind every open run, so it
    /// goes whatever else fails; the WAL's disposal carries the log's last fsync, so nothing above may be
    /// allowed to skip it.
    ///
    /// <para>A method of its own, and not an async one: a finally in <see cref="DisposeCoreAsync"/> is skipped once a
    /// wait of it could not be set up (<see cref="OwnerAsync"/>'s remarks), and the log's disposal is in one.</para>
    /// </summary>
    private void FreeAtShutdown()
    {
        try { _index.Dispose(); } catch (Exception ex) { _logger.LogWarning(ex, "Trace index store failed to close"); }

        try { _lock.Dispose(); }
        catch (SynchronizationLockException ex) { _logger.LogWarning(ex, "Trace engine lock still in use at shutdown — left to the finalizer"); }
        finally { _wal.Dispose(); ResourcesFreedForTest = true; }
    }

    // ── IRetentionTarget ───────────────────────────────────────────────────

    public string RetentionKey => "traces";

    public Task<int> PruneAsync(TimeSpan ttl, CancellationToken ct = default)
    {
        // RetentionService holds this engine as an IRetentionTarget and can call at any time,
        // including after the teardown — where it used to unlink .trc files through a disposed
        // lock. Gated, a late pass is a no-op and the next start expires the same segments.
        if (!TryBeginHeavyPhase()) return Task.FromResult(0);
        try { return PruneCore(ttl, ct); }
        finally { EndHeavyPhase(); }
    }

    private Task<int> PruneCore(TimeSpan ttl, CancellationToken ct)
    {
        // Saturating (#130): computed in DateTimeOffset and multiplied out, a TTL of some centuries —
        // 200 000 days typed for "forever" — wrapped into a cutoff in the FUTURE and this prune deleted
        // every trace file, every hour; a TTL past year 1 threw instead. Past the epoch, nothing is older.
        var cutoffNano = RetentionMath.CutoffNano(DateTimeOffset.UtcNow, ttl);

        List<SpanSegmentInfo> toDelete;
        _lock.EnterWriteLock();
        try
        {
            toDelete = _coldSegments.Where(s => s.MaxStartNano < cutoffNano).ToList();
            if (toDelete.Count > 0)
                _coldSegments = _coldSegments.Where(s => s.MaxStartNano >= cutoffNano).ToArray();
        }
        finally { _lock.ExitWriteLock(); }

        // The catalog first, then the files. A catalog entry outliving its file would have the
        // index vouching for data that is gone; a file outliving its entry is one the catalog lists
        // as let go of, in the same write, which the next load deletes instead of reading it.
        IReadOnlyList<string> orphanedRuns = [];
        var removedIds   = toDelete.Select(static s => s.SegmentId).Where(static id => id != 0).ToList();
        var removedNames = toDelete.Select(static s => Path.GetFileName(s.FilePath)).ToList();
        bool listed = true;   // the catalog's write went through, and lists them
        try
        {
            if (toDelete.Count > 0)
            {
                _beforeCatalogRemovalForTest?.Invoke();   // test seam: a manifest write that fails
                orphanedRuns = _manifest.RemoveSegments(removedIds, removedNames);
            }
        }
        catch (Exception ex)
        {
            // Kept and written again (WritePendingRemovals): a file whose delete below is refused as well is then
            // still deleted at the next start rather than read again.
            KeepRemoval(removedIds, removedNames, mergedPath: null);
            listed = false;
            _logger.LogWarning(ex, "Could not update the trace catalog while pruning — "
                                 + "the background worker writes it again, and the stop once more");
        }

        // Close the runs before their files go: a reader holding an open handle to a deleted .tix
        // is a handle to nothing, and on Windows it is a delete that fails.
        _index.Remove(toDelete.Select(static s => IndexPathFor(s.FilePath)));
        RetireDroppedRuns(orphanedRuns);

        DeleteLetGoFiles(toDelete.Select(static s => s.FilePath), "retention", listed);

        // The copies a start set aside go by the same cutoff: nothing keeps a span past the time it may be kept.
        int setAsideRemoved = PruneRedundantSegments(cutoffNano);

        // THE OTHER BOUND ON THE FAULT RECORD, and the one that keeps it from being a leak that
        // also never shuts up. A remembered vanished range is a statement that part of a window
        // cannot be served; once retention has passed that range, no part of that window can be
        // served, by design, and every query reaching there is outside the TTL anyway. Keeping the
        // record past this point would have the server explaining a lost file to users asking
        // about data it was told to throw away. Same cutoff as the deletion above, so the record
        // lives exactly as long as the data it describes could have been asked for.
        int forgotten = _vanished.Forget(cutoffNano);
        // The same bound on the files this process cannot read: a window past retention is not one
        // anybody may ask about, whether its file is gone or only unreadable. Such a file stays on
        // disk — it is not in the snapshot, so nothing above deletes it — until something reads it into
        // a snapshot (the next start, or a build that knows its format), where retention expires it.
        forgotten += _unreadable.Forget(cutoffNano);
        // And a deferred file whose window that was is no longer retried, nor holds the store Degraded —
        // taken off the queue by the same cutoff, once its range is forgotten (ExpireDeferredBelow).
        ExpireDeferredBelow(cutoffNano);

        if (toDelete.Count > 0 || forgotten > 0)
            _logger.LogInformation(
                "Retention pruned {Count} trace file(s) older than {Days:N0} days " +
                "(and forgot {Forgotten} vanished or unreadable segment range(s) below the cutoff)",
                toDelete.Count, ttl.TotalDays, forgotten);

        return Task.FromResult(toDelete.Count + setAsideRemoved);
    }

    /// <summary>Deletes a cold segment's <c>.trc</c> plus every companion sidecar. Best-effort.</summary>
    private static void DeleteSegmentFiles(string trcPath)
    {
        TryDelete(trcPath);
        foreach (string ext in SegmentSidecarExtensions)
            TryDelete(Path.ChangeExtension(trcPath, ext));

        static void TryDelete(string path)
        {
            try { if (File.Exists(path)) File.Delete(path); }
            catch { /* best effort */ }
        }
    }
}

/// <summary>Metadata about a cold-tier span segment file.</summary>
public sealed class SpanSegmentInfo
{
    public string   FilePath     { get; init; } = string.Empty;
    public long     MinStartNano { get; init; }
    public long     MaxStartNano { get; init; }
    public int      SpanCount    { get; init; }
    /// <summary>Service names present in this segment — enables O(1) cold-tier pre-filter.</summary>
    public string[] Services     { get; init; } = [];
    /// <summary>On-disk format version (2 = legacy string-keyed maps, 3 = current). Drives v2→v3 migration.</summary>
    public ushort   FormatVersion { get; init; } = 3;

    /// <summary>
    /// TRUE when this segment's <c>[MinStartNano, MaxStartNano]</c> is NOT what its file header
    /// said. <c>SpanReader.SaneHeaderRange</c> replaces a range no clock could have produced —
    /// negative, inverted, or past the file's own last-write time — because every later decision
    /// (window skip, sort order, retention's cutoff, and the range a vanished segment hands to
    /// <c>VanishedRegionLog</c>) is taken on these two numbers as if they were facts.
    ///
    /// <para>OBSERVED AND REPORTED, NEVER REPAIRED. An earlier version of this branch clamped an
    /// implausible Max down to the file's mtime plus a day, and hid readable spans: these two
    /// fields decide which segments a walk OPENS, so a value invented at load time can only close
    /// a door the data is behind — silently, because the skip leaves no fault and no floor. The
    /// range is believed as written; the hazard a torn field really creates is bounded where it
    /// does damage, in <c>VanishedRegionLog.Record</c>.</para>
    ///
    /// <para>So <c>Min</c> and <c>Max</c> ARE NOT SANITISED before use, and nothing downstream may
    /// assume they are — this flag reports, it does not repair. It is true when the range is
    /// negative, inverted, or later than the file's own last-write time by more than a day of
    /// clock slack; that third test is the one that catches a <c>Max</c> torn to
    /// <c>long.MaxValue</c>, which is neither of the first two and is the tear that motivated all
    /// of this.</para>
    /// </summary>
    public bool     HeaderRangeSuspect { get; init; }

    /// <summary>
    /// The segment file's last-write time in Unix nanoseconds, read when the file was opened and
    /// carried because the moment it is needed — the segment has vanished — is the moment it can
    /// no longer be read. The ceiling for the range handed to <c>VanishedRegionLog</c>.
    /// </summary>
    public long     LastWriteNano { get; init; }

    /// <summary>
    /// The catalog's name for this segment, or 0 when it has none.
    ///
    /// <para>A FILE PATH IS NOT AN IDENTITY. Compaction writes a merged file and unlinks its
    /// sources, so a path names something that stops existing; anything wanting to record "trace X
    /// is in segment Y" needs a Y that survives that. Allocated once by
    /// <see cref="TraceManifest"/> and carried here so the read paths can ask whether the trace-id
    /// index vouches for this segment.</para>
    ///
    /// <para>0 IS A FIRST-CLASS ANSWER, not a missing value: it means this segment is outside the
    /// catalog — no manifest, a manifest that would not parse, or a file adopted since the last
    /// reconcile. Every read path treats 0 as "not covered", which is the full scan it does today.
    /// The catalog is a convenience over the directory, never a replacement for it.</para>
    /// </summary>
    public ulong    SegmentId { get; init; }

    /// <summary>
    /// What this segment's spans weigh once a compaction pass has read them back, in bytes —
    /// known for a segment THIS process wrote (the flush and the merge weigh what they wrote,
    /// see <c>TraceStorageEngine.ReadBackSpanBytes</c>), 0 for one found on disk at startup.
    ///
    /// <para>0 is not "empty": the planner then estimates the weight from <see cref="SpanCount"/>
    /// at the per-span figure the merge budget was calibrated on, which is exactly the arithmetic
    /// the span-count planner did — so a restart plans the way the old engine did, and the loader's
    /// own byte guard is what bounds a pass whose spans turn out heavier than that. Nothing on disk
    /// records it; a format change for a planning hint was not worth its one-way door.</para>
    /// </summary>
    public long WeightBytes { get; init; }

    /// <summary>
    /// The segment file's length on disk, read when it was found at startup (0 when unknown) — a
    /// FLOOR on what its spans weigh read back, and what keeps an unweighed segment of heavy,
    /// poorly-compressing spans out of the compaction candidates before anything has read it:
    /// decompression never shrinks a block, and a record read back carries more than its row.
    /// </summary>
    public long FileBytes { get; init; }

    /// <summary>The same segment, named. Used where the id is learned after the file was read.</summary>
    public SpanSegmentInfo WithSegmentId(ulong id) => With(id, WeightBytes, FileBytes);

    /// <summary>The same segment, weighed. Used where the writer — or a pass that read it — has just measured it.</summary>
    public SpanSegmentInfo WithWeight(long weightBytes) => With(SegmentId, weightBytes, FileBytes);

    /// <summary>The same segment, with the length its file has on disk.</summary>
    public SpanSegmentInfo WithFileBytes(long fileBytes) => With(SegmentId, WeightBytes, fileBytes);

    private SpanSegmentInfo With(ulong id, long weightBytes, long fileBytes) => new()
    {
        FilePath           = FilePath,
        MinStartNano       = MinStartNano,
        MaxStartNano       = MaxStartNano,
        SpanCount          = SpanCount,
        Services           = Services,
        FormatVersion      = FormatVersion,
        HeaderRangeSuspect = HeaderRangeSuspect,
        LastWriteNano      = LastWriteNano,
        SegmentId          = id,
        WeightBytes        = weightBytes,
        FileBytes          = fileBytes,
    };
}

/// <summary>
/// A run of spans the write path takes into the log and the hot tier — the ONE shape the engine
/// consumes (TI#3), whichever door the spans came through: the raw ring's drained batch, or the
/// item adapter the tests and the WAL-era callers use. Implemented by <c>ref struct</c>s and
/// consumed through a generic constraint, so no batch is ever boxed.
/// </summary>
internal interface ISpanBatch
{
    int Count { get; }

    /// <summary>The span's fixed fields; only ids, times, kind, status and HTTP status are read.</summary>
    SpanHeader Header(int i);

    /// <summary>The name as UTF-8 — valid until the next <see cref="NameUtf8"/> call on this batch.</summary>
    ReadOnlySpan<byte> NameUtf8(int i);

    /// <summary>The service as UTF-8 — valid until the next <see cref="ServiceUtf8"/> call on this batch.</summary>
    ReadOnlySpan<byte> ServiceUtf8(int i);

    /// <summary>The msgpack attribute blob, for the log.</summary>
    ReadOnlySpan<byte> Attributes(int i);

    /// <summary>The name as the tier keeps it: through the pools.</summary>
    string Name(int i, SpanStringPools pools, out bool pooled);

    /// <summary>The service as the tier keeps it: through the pools.</summary>
    string Service(int i, SpanStringPools pools, out bool pooled);

    /// <summary>
    /// The blob as the tier keeps it — memory that lives as long as the record does. A batch whose
    /// bytes live in memory that is REUSED (the ring's arena) must copy here; see
    /// <c>TraceStorageEngine.WriteRaw</c> for why.
    /// </summary>
    ReadOnlyMemory<byte> AttributesForTier(int i);
}

/// <summary>
/// <see cref="SpanIngestItem"/>s as a <see cref="ISpanBatch"/>: the names and services are the items'
/// strings, transcoded to UTF-8 into pooled scratch for the log (one buffer for names, one for
/// services, so both are valid at the append); the blob is the item's own array.
/// </summary>
internal ref struct ItemSpanBatch : ISpanBatch
{
    private readonly ReadOnlySpan<SpanIngestItem> _items;
    private byte[]? _nameScratch;
    private byte[]? _serviceScratch;

    public ItemSpanBatch(ReadOnlySpan<SpanIngestItem> items) => _items = items;

    public readonly int Count => _items.Length;

    public readonly SpanHeader Header(int i) => TraceStorageEngine.HeaderOf(_items[i]);

    public ReadOnlySpan<byte> NameUtf8(int i)    => Utf8(_items[i].Name, ref _nameScratch);

    public ReadOnlySpan<byte> ServiceUtf8(int i) => Utf8(_items[i].ServiceName, ref _serviceScratch);

    public readonly ReadOnlySpan<byte> Attributes(int i) => _items[i].AttributesBytes;

    public readonly string Name(int i, SpanStringPools pools, out bool pooled) =>
        pools.Name(_items[i].Name ?? string.Empty, out pooled);

    public readonly string Service(int i, SpanStringPools pools, out bool pooled) =>
        pools.Service(_items[i].ServiceName ?? string.Empty, out pooled);

    public readonly ReadOnlyMemory<byte> AttributesForTier(int i) => _items[i].AttributesBytes ?? [];

    private static ReadOnlySpan<byte> Utf8(string? s, scoped ref byte[]? scratch)
    {
        if (string.IsNullOrEmpty(s)) return default;
        int max = System.Text.Encoding.UTF8.GetMaxByteCount(s.Length);
        if (scratch is null || scratch.Length < max)
        {
            if (scratch is not null) System.Buffers.ArrayPool<byte>.Shared.Return(scratch);
            scratch = System.Buffers.ArrayPool<byte>.Shared.Rent(Math.Max(256, (s.Length + 1) * 3));
        }
        int n = System.Text.Encoding.UTF8.GetBytes(s, scratch);
        return scratch.AsSpan(0, n);
    }

    public void Dispose()
    {
        if (_nameScratch    is not null) System.Buffers.ArrayPool<byte>.Shared.Return(_nameScratch);
        if (_serviceScratch is not null) System.Buffers.ArrayPool<byte>.Shared.Return(_serviceScratch);
        _nameScratch = _serviceScratch = null;
    }
}
