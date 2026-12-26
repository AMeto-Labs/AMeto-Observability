using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Ameto.Core;

namespace Ameto.Storage;

public sealed partial class StorageEngine
{
    // ── Write path (called by ingestion) ──────────────────────────────────────

    // TryWrite, WriteBatchAsync and the spill live in StorageEngine.Ingest.cs and StorageEngine.Spill.cs.

    // ── ISegmentManager ───────────────────────────────────────────────────────

    /// <summary>
    /// Flushes the live hot tier inline. Not registered in <see cref="_inFlightFlushes"/>, and
    /// does not need to be: its heavy phase is counted in <see cref="_heavyPhases"/> like every
    /// other, so shutdown waits for it. After shutdown has begun it does nothing.
    /// </summary>
    public async Task FlushHotTierAsync(CancellationToken ct = default) =>
        await TryFlushAsync(ct);

    /// <summary>
    /// Deletes the segment under <paramref name="key"/>, whichever node produced it.
    ///
    /// <para>By the pair, and with no id-only overload beside it: an id names a segment only
    /// within one node, so a delete taking one alone would unlink whichever of the overlapping
    /// series happened to hold it. Every caller here already has a <see cref="SegmentInfo"/> and
    /// passes <c>SegmentKey.Of(info)</c>.</para>
    /// </summary>
    public Task DeleteSegmentAsync(SegmentKey key, CancellationToken ct = default)
    {
        // Under _importLock, because an import PUBLISHES its entry before its File.Move lands
        // the file -- the reverse order was the earlier bug, the rename being the irreversible
        // half. A delete landing inside that window removed the fresh entry and failed to
        // delete a file that was not there yet; the import's move then produced a file no
        // entry names -- served by nobody, expired by nothing, compacted by no merge. Retention
        // is the caller that can land there (an imported segment may already be past its TTL).
        // A merge's commit takes the same two locks for its sources (see CommitMerge).
        //
        // And under _scanDeleteGate, the one lock the boot catalog scan registers under (that must
        // never wait for _importLock -- see LoadSegmentCatalog). Removing the entry, recording the
        // path for a running scan, unlinking the file and parking a failed unlink are then one step
        // to the scan: it cannot register this path after the entry has gone but before the record
        // or the park that tells it to leave the path alone.
        lock (_importLock)
        lock (_scanDeleteGate)
        {
            if (_segments.TryRemove(key, out var info))
            {
                ForgetRemovedSegment(key, info.FilePath);

                _afterSegmentEntryRemoved?.Invoke();

                // The merge bookkeeping (_mergeDeferStrikes, _mergeSkip) is deliberately NOT
                // touched here. Both are plain collections owned lock-free by the maintenance
                // thread, and this method also runs on retention's threads — a background
                // service and an HTTP endpoint — where a Remove would be a concurrent mutation
                // that _importLock does not cover: the merge takes it only for its commit and its
                // unlinks, and touches the bookkeeping outside it. Keys the delete orphans are
                // pruned at the top of the next merge pass, on the owner.
                UnlinkRemovedSegment(key, info.FilePath);
            }
        }
        return Task.CompletedTask;
    }

    /// <summary>
    /// What taking an entry out of the catalog owes everything else that tracks it, for
    /// <see cref="DeleteSegmentAsync"/> and a merge's commit (<see cref="CommitMerge"/>). The
    /// caller holds <c>_importLock</c> and <see cref="_scanDeleteGate"/>, has just removed the
    /// entry, and before it lets go of either lock either unlinks the file
    /// (<see cref="UnlinkRemovedSegment"/>, the delete) or parks it (the merge).
    /// </summary>
    private void ForgetRemovedSegment(SegmentKey key, string path)
    {
        // Whatever the unlink does -- succeeds, parks, or fails outright -- a running catalog
        // scan must not register this path again. Null, and so free, once no scan runs (see
        // _deletedDuringCatalogScan).
        _deletedDuringCatalogScan?.Add(path);

        // Its place under the header aggregation's warning cap goes with it: the set bounds
        // unreadable segments still SERVED, not every one this process has met.
        _warnedUnreadableSegments.TryRemove(key, out _);
    }

    /// <summary>
    /// Unlinks the file of an entry the caller has taken out of the catalog and passed through
    /// <see cref="ForgetRemovedSegment"/>, parking a failure a retry may fix. The caller holds
    /// <c>_importLock</c> and <see cref="_scanDeleteGate"/>, the same hold it removed the entry
    /// under: a catalog scan starting between the two would find the file neither gone, parked
    /// nor recorded for it, and register it again.
    /// </summary>
    private void UnlinkRemovedSegment(SegmentKey key, string path)
    {
        try { _deleteSegmentFile(path); }
        catch (Exception ex) when (IsAlreadyGone(ex))
        {
            // Gone is what the delete wanted. File.Delete is already silent about a missing
            // file; this only guards against a runtime that is not. A missing DIRECTORY is not
            // "gone": it is an unreachable one, and parks below.
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Windows: a query still maps the file (a prefilter reader lives for the whole
            // query). The entry stays removed, so no NEW query picks the segment, and the
            // unlink is retried once the reader is gone. The same exceptions also mean a
            // read-only volume or a denied ACL, which no retry fixes; the pending set is capped
            // for that. See ParkSegmentDelete.
            ParkSegmentDelete(key, path, ex);
        }
        catch (Exception ex) { _logger.LogWarning(ex, "Failed to delete segment {Key}", key); }
    }

    // ── Deferred segment-file deletes ─────────────────────────────────────────

    /// <summary>
    /// Segment files whose catalog entry is gone but whose <c>File.Delete</c> failed, by path,
    /// with the key the entry had. On Windows a file cannot be unlinked while any reader maps
    /// it, and a query holds its readers for its whole duration, so a retention or merge delete
    /// racing a query used to log a warning and leave the file behind for good. No entry named
    /// it any more, so nothing expired or deleted it, and after a restart the catalog scan
    /// loaded the expired segment back and served it until the next retention pass.
    ///
    /// <para>A path is in here from the failed delete until an attempt deletes it, finds it
    /// already gone, or finds the catalog naming it again. ONE background loop
    /// (<see cref="RunSegmentDeleteRetryLoopAsync"/>) serves every path for
    /// <see cref="SegmentDeleteRetryWindow"/> after it was parked; what outlasts that is retried
    /// by <see cref="RetryPendingSegmentDeletes"/> from every maintenance and retention pass. It
    /// used to be one task per path, each with its own 120 s of backoff.</para>
    ///
    /// <para>Bounded by <see cref="PendingSegmentDeleteCap"/>. The exceptions an open reader
    /// causes are also what a read-only volume or a denied ACL throws, and nothing about the
    /// failure tells them apart. Unbounded, such a volume parked every expired segment for the
    /// life of the process, and every maintenance and retention pass retried them all, one
    /// <c>_importLock</c> each. Past the cap a failed delete is logged and left on disk, where
    /// the next start's catalog scan and retention pass find it again.</para>
    ///
    /// <para>Added only under <c>_importLock</c> and <see cref="_scanDeleteGate"/>, and removed
    /// only under <c>_importLock</c>, so the cap check and the add are one step. A merge's commit
    /// adds its sources past the cap on purpose, as a guard for the catalog scan until their
    /// unlinks, and holds what is left to the cap once those are tried
    /// (<see cref="SettleMergedSources"/>); merge recovery does the same with a crashed merge's
    /// (<see cref="RecoverInterruptedMerges"/>).</para>
    /// </summary>
    private readonly ConcurrentDictionary<string, PendingSegmentDelete> _pendingSegmentDeletes = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>One parked path: the key its entry had, and when its delete failed.</summary>
    private sealed class PendingSegmentDelete(SegmentKey key, long parkedAtTimestamp)
    {
        public readonly SegmentKey Key               = key;
        public readonly long       ParkedAtTimestamp = parkedAtTimestamp;

        /// <summary>
        /// Set once the background loop has given up on this path and said so; the maintenance
        /// and retention passes still retry it. Written only by the loop, of which one runs at a
        /// time, and read by it (a stale read costs one extra attempt at most).
        /// </summary>
        public bool LeftToMaintenance;
    }

    /// <summary>
    /// Serialises the boot catalog scan's check-and-register with <see cref="DeleteSegmentAsync"/>'s
    /// remove, record, unlink and park, with a merge commit's swap, record and park
    /// (<see cref="CommitMerge"/>) and with merge recovery's removals, park and late commit
    /// (<see cref="RecoverInterruptedMerges"/>), and guards <see cref="_deletedDuringCatalogScan"/>
    /// and <see cref="_catalogScansRunning"/>. Its own lock and not <c>_importLock</c>, because an
    /// import holds that one across its publish and the scan must still be able to land inside
    /// that window (see <see cref="ImportSegment(string, string)"/>). Taken inside
    /// <c>_importLock</c> by the delete, the merge's commit and cap check, merge recovery's
    /// removals, park and late commit (the scan's own sweep's too, before its listing, holding
    /// nothing else) and the parked retry's record; alone by the scan's registrations and by the
    /// record of a file that leaves with no entry to remove (a flush's unpublished level files,
    /// merge recovery's output set aside or left waiting). Under it only the two leaves a merge's
    /// commit and merge recovery's late commit take: the catalog's build lock and
    /// <see cref="_mergedAwayGate"/> (see <c>_importLock</c> for the whole order).
    /// </summary>
    private readonly System.Threading.Lock _scanDeleteGate = new();

    /// <summary>
    /// Paths whose catalog entry <see cref="DeleteSegmentAsync"/> removed while a catalog scan was
    /// running, whatever became of the unlink, and parked paths a retry settled while one was
    /// running (see <see cref="TryCompletePendingSegmentDelete"/>); null while none runs. The scan
    /// skips a path in here, as it skips a parked one, whether it read the file or failed to.
    ///
    /// <para>A record the delete keeps, not a question put to the filesystem. The scan used to
    /// skip a path when <c>File.Exists</c> said false, and that says false for any error too: EIO
    /// or ESTALE on NFS, a bad network path during an SMB hiccup. A LIVE segment skipped on such an
    /// answer stayed out of queries, retention and merges until the next restart. Only a delete
    /// and its retry write here, so a path in here was deleted.</para>
    ///
    /// <para>Created when a scan starts and dropped when the last one ends, both under
    /// <see cref="_scanDeleteGate"/>, so it holds one boot scan's deletes and cannot grow for the
    /// life of the process.</para>
    /// </summary>
    private HashSet<string>? _deletedDuringCatalogScan;

    /// <summary>Catalog scans running: the boot scan, and any a test runs beside it. Under <see cref="_scanDeleteGate"/>.</summary>
    private int _catalogScansRunning;

    /// <summary>Paths recorded for running catalog scans (tests); 0 once none runs.</summary>
    internal int DeletedDuringCatalogScanCount
    {
        get { lock (_scanDeleteGate) return _deletedDuringCatalogScan?.Count ?? 0; }
    }

    /// <summary>
    /// Test hook: called by <see cref="DeleteSegmentAsync"/> after the entry is removed and
    /// before the file is unlinked, under both of its locks.
    /// </summary>
    internal Action? _afterSegmentEntryRemoved;

    /// <summary>
    /// Test hook: called by <see cref="LoadSegmentCatalog"/> with a file's path after it has read
    /// and closed the file and before it takes <see cref="_scanDeleteGate"/> to register it: the
    /// window in which retention can delete the segment under the scan.
    /// </summary>
    internal Action<string>? _beforeScanRegistersSegment;

    /// <summary>
    /// Test hook: called by <see cref="LoadSegmentCatalog"/> with a listed file's path just before
    /// each attempt to open the file: the window in which a delete can remove the file under the
    /// scan before the scan has read it. It runs inside the scan's open, so a throw from it is
    /// handled as that attempt's failure — classified, and retried when it says nothing about the
    /// bytes (see <see cref="ReadCatalogSegmentInfo"/>).
    /// </summary>
    internal Action<string>? _beforeScanOpensSegment;

    /// <summary>
    /// Test hook: called by <see cref="LoadSegmentCatalog"/> with a listed file's path while the scan
    /// has that file OPEN — its handle and its mapping, which on Windows keep the file from being
    /// deleted: the window a teardown that did not wait for the scan left open behind it. Like
    /// <see cref="_beforeScanOpensSegment"/> it runs inside the scan's open, so a throw from it is
    /// that attempt's failure.
    /// </summary>
    internal Action<string>? _whileScanHoldsSegmentOpen;

    /// <summary>
    /// Deletes a file of an older format for retention: File.Delete, except in a test that swaps in
    /// the refusal a holder or a permission gives, which no test can stage alike on every platform.
    /// Costs production one field read.
    /// </summary>
    internal Action<string> _deleteOldFormatFile = File.Delete;

    /// <summary>Whether this process has said that such a file could not be removed (0 or 1; see <see cref="DeleteExpiredOldFormatFiles"/>).</summary>
    private int _oldFormatDeleteFailureSaid;

    /// <summary>Test seam: runs as the boot scan moves a torn segment, or one of an older format, aside; throwing from it is a move that failed (the file held by another process). Null in production.</summary>
    internal Action<string>? _beforeQuarantineMoveForTest;

    /// <summary>
    /// Test hook: called by <see cref="LoadSegmentCatalog"/> before the scan begins, inside its
    /// failure handling — a throw from it is the scan failing as a whole, the case #94's Error line
    /// is for, which a real disk produces only by failing to list the directory.
    /// </summary>
    internal Action? _beforeCatalogScanForTest;

    /// <summary>The running background retry loop, or the last one to have run.</summary>
    private Task _segmentDeleteRetryLoop = Task.CompletedTask;

    /// <summary>1 while a retry loop runs; a compare-and-swap from 0 is what starts one.</summary>
    private int _segmentDeleteRetryLoopRunning;

    /// <summary>First pause of the background delete retry; it doubles up to <see cref="SegmentDeleteRetryMaxDelay"/>.</summary>
    internal TimeSpan SegmentDeleteRetryInitialDelay = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan SegmentDeleteRetryMaxDelay = TimeSpan.FromSeconds(30);

    /// <summary>
    /// How long after a path is parked the background loop keeps trying it before leaving it to
    /// the maintenance and retention passes: twice the query timeout, since a query holding the
    /// mapping is bounded by it (60 s when unbounded). Internal and settable so a test can make
    /// the give-up path fast.
    /// </summary>
    internal TimeSpan? SegmentDeleteRetryWindowOverride;

    private TimeSpan SegmentDeleteRetryWindow =>
        SegmentDeleteRetryWindowOverride
        ?? 2 * (_options.Query.Timeout > TimeSpan.Zero ? _options.Query.Timeout : TimeSpan.FromSeconds(60));

    /// <summary>
    /// Most paths parked at once. Reaching it takes a thousand deleted segment files held open at
    /// one moment by queries, a volume that refuses deletes, or a segments directory an operator
    /// deleted outright (on Windows every delete under it throws DirectoryNotFoundException, and
    /// parks: see <see cref="IsAlreadyGone"/>); the last two are the likelier.
    /// Past it a failed delete behaves as it did before deletes were retried: logged, and left
    /// on disk, for the next start's catalog scan and retention pass to find (a merge's source
    /// is also retried by the merge recovery sweep, from its manifest). Internal so a test can
    /// lower it.
    /// </summary>
    internal int PendingSegmentDeleteCap = 1024;

    /// <summary>1 once the cap's Warning is logged; cleared when the set drains to half the cap.</summary>
    private int _pendingSegmentDeleteCapWarned;

    /// <summary>Paths still waiting for their file to be unlinked (tests).</summary>
    internal int PendingSegmentDeleteCount => _pendingSegmentDeletes.Count;

    /// <summary>The running background retry loop, or the last one to have run (tests).</summary>
    internal Task SegmentDeleteRetryLoop => Volatile.Read(ref _segmentDeleteRetryLoop);

    /// <summary>
    /// Whether a segment-file delete that threw <paramref name="ex"/> found nothing to delete,
    /// which is success. Only <see cref="FileNotFoundException"/>, and File.Delete does not
    /// normally throw even that: the runtime swallows ERROR_FILE_NOT_FOUND and ENOENT and returns.
    /// It is kept so a runtime that does throw it is still not parked.
    ///
    /// <para>NEVER <see cref="DirectoryNotFoundException"/>. With a missing file under a directory
    /// that exists, File.Delete returns without throwing, so this exception already means a
    /// directory on the path could not be reached: a missing drive letter, or a broken junction or
    /// symlink during a volume outage (ERROR_PATH_NOT_FOUND), with the file still there behind a
    /// directory that will come back. It is parked like any other IO failure. Counted as gone,
    /// the path was dropped with no park and no log, the file leaked until restart, and the boot
    /// scan then served the expired segment again until the first retention pass.</para>
    ///
    /// <para>It used to count as gone while <c>Directory.Exists</c> said the parent was there.
    /// That probe cannot tell: when the segments directory is itself a junction or symlink whose
    /// target volume went offline, Windows reports on the link, the parent "exists", and the file
    /// leaked all the same. A segments directory an operator deleted outright now parks every
    /// delete instead, which <see cref="PendingSegmentDeleteCap"/> bounds.</para>
    /// </summary>
    private static bool IsAlreadyGone(Exception ex) => ex is FileNotFoundException;

    /// <summary>
    /// Unlinks a segment file for <see cref="DeleteSegmentAsync"/> and the parked retry: File.Delete,
    /// except in a test that swaps in a failure it cannot stage on disk, such as an unreachable
    /// directory whose link still resolves. Costs production one field read.
    /// </summary>
    internal Action<string> _deleteSegmentFile = File.Delete;

    /// <summary>
    /// Test hook: called by <see cref="TryCompletePendingSegmentDelete"/> with the parked path just
    /// before it reads the catalog for an entry naming that path, inside the same hold of
    /// <c>_importLock</c> as the unlink it then makes through <see cref="_deleteSegmentFile"/>.
    /// From the two a test asserts, on every run, that the read and the unlink are both under the
    /// lock (<see cref="ImportLockIsHeldByCurrentThread"/>); a re-import landing between them is
    /// otherwise only caught when the scheduler lets it in inside the test's wait. It runs outside
    /// the attempt's catch, so a throw from it leaves the retry. Costs production one field read
    /// per attempt, and attempts are made only for parked paths.
    /// </summary>
    internal Action<string>? _beforePendingDeleteCatalogCheck;

    /// <summary>
    /// Test hook: called by the retry loop with its token once a pause is set up, before it waits on it. A token runs its
    /// callbacks newest first, so one a test registers here runs ahead of the pause's own, and can hold it back: the
    /// road where a cancellation's callbacks never ran, the token cancelled all the same (see
    /// <see cref="DisposeCoreAsync"/>). Null in production.
    /// </summary>
    internal Action<CancellationToken>? _onSegmentDeleteRetryPausingForTest;

    /// <summary>Whether the calling thread holds <c>_importLock</c> (tests, from inside a hook).</summary>
    internal bool ImportLockIsHeldByCurrentThread => _importLock.IsHeldByCurrentThread;

    /// <summary>
    /// Parks a failed delete and makes sure the background loop runs. The caller holds
    /// <c>_importLock</c> and <see cref="_scanDeleteGate"/>. Never blocks.
    /// </summary>
    private void ParkSegmentDelete(SegmentKey key, string path, Exception ex)
    {
        // Already parked: that entry's retries cover this failure too.
        if (_pendingSegmentDeletes.ContainsKey(path)) return;

        // A merge's guard parks waiting for their unlink are not failed deletes, and do not fill
        // the set for one (see _mergeGuardParks).
        if (_pendingSegmentDeletes.Count - Volatile.Read(ref _mergeGuardParks) >= PendingSegmentDeleteCap)
        {
            LogNotRetried(path, ex);
            return;
        }

        _pendingSegmentDeletes.TryAdd(path, new PendingSegmentDelete(key, System.Diagnostics.Stopwatch.GetTimestamp()));
        _logger.LogDebug(ex, "Segment {Key} could not be deleted (still open?) — its file delete is retried in the background", key);
        EnsureSegmentDeleteRetryLoop();
    }

    /// <summary>
    /// Says that a segment file whose delete failed is left on disk unretried because the
    /// pending-delete set is full: once at Warning per episode, then per file at Information.
    /// </summary>
    private void LogNotRetried(string path, Exception? error)
    {
        if (Interlocked.Exchange(ref _pendingSegmentDeleteCapWarned, 1) == 0)
            _logger.LogWarning(
                "{Count} segment files are already waiting to be deleted, the most that are retried. A segment " +
                "file whose delete fails from now on is not retried: each is logged at Information and stays on " +
                "disk until the next start's catalog scan and retention pass find it. This many failing at once " +
                "usually means the volume refuses deletes (read-only, permissions), not that queries hold the files.",
                _pendingSegmentDeletes.Count);
        _logger.LogInformation(error,
            "Segment file {File} could not be deleted and is not retried: the pending-delete set is full", path);
    }

    /// <summary>Starts the background retry loop unless one is running or shutdown has begun.</summary>
    private void EnsureSegmentDeleteRetryLoop()
    {
        // A delete after shutdown began (a late retention call) stays parked: DisposeAsync makes
        // one last attempt, and nothing else in this process will.
        if (Volatile.Read(ref _disposed) != 0) return;
        if (Interlocked.CompareExchange(ref _segmentDeleteRetryLoopRunning, 1, 0) != 0) return;

        CancellationToken ct;
        try { ct = _cts.Token; }
        catch (ObjectDisposedException)
        {
            Volatile.Write(ref _segmentDeleteRetryLoopRunning, 0);
            return;
        }

        Volatile.Write(ref _segmentDeleteRetryLoop,
            Task.Run(() => RunSegmentDeleteRetryLoopAsync(ct), CancellationToken.None));
    }

    /// <summary>
    /// The one background retry loop. Each pass tries every path it has not yet left to
    /// maintenance, with exponential backoff between passes; a path still failing
    /// <see cref="SegmentDeleteRetryWindow"/> after it was parked is left to the maintenance and
    /// retention passes, with one Warning. The loop ends when no path is left to it, and the next
    /// park starts another. It holds <c>_importLock</c> only around each attempt.
    /// </summary>
    private async Task RunSegmentDeleteRetryLoopAsync(CancellationToken ct)
    {
        TimeSpan delay = SegmentDeleteRetryInitialDelay;
        // True once the running flag is no longer this loop's to clear: it stood down and found nothing
        // to do, or another loop took the flag in the window below. Every other way out — the
        // cancellation, and a fault nothing in the body caught — leaves the flag for the finally.
        bool handedOver = false;
        try
        {
            while (true)
            {
                try
                {
                    Task pause = Task.Delay(delay, ct);
                    _onSegmentDeleteRetryPausingForTest?.Invoke(ct);
                    await pause.ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    return;   // shutdown: DisposeAsync makes one last attempt
                }
                catch (Exception)
                {
                    // The pause could not be set up (a stand out of memory): a blocked second instead,
                    // which allocates nothing, and the pass goes on (#137).
                    Thread.Sleep(1000);
                }
                // Told to stop while it slept, by a cancellation whose callbacks never ran: the pause then ends on its
                // own timer, not at the cancellation, and a pass now could delete after the teardown has returned. The
                // token's state is set before its callbacks, so it is read here.
                if (ct.IsCancellationRequested) return;

                bool more;
                try { more = RetrySegmentDeletesInBackground(); }
                catch (Exception ex)
                {
                    try { _logger.LogWarning(ex, "Deferred segment delete pass failed"); }
                    catch (Exception) { /* the line is lost; the loop is not */ }
                    more = true;
                }

                if (more)
                {
                    delay = delay * 2 < SegmentDeleteRetryMaxDelay ? delay * 2 : SegmentDeleteRetryMaxDelay;
                    continue;
                }

                // Nothing left to this loop. Stand down, then look once more: a path parked after the
                // pass above saw this loop still running, and so did not start another.
                Volatile.Write(ref _segmentDeleteRetryLoopRunning, 0);
                handedOver = true;    // the flag is not this loop's from here: the look below allocates, and a
                                      // throw out of it must not clear a flag another loop may have taken since
                if (!HasSegmentDeletesForBackground()
                    || Interlocked.CompareExchange(ref _segmentDeleteRetryLoopRunning, 1, 0) != 0)
                    return;           // the flag is down, or another loop's
                handedOver = false;   // taken back: this loop's again
                delay = SegmentDeleteRetryInitialDelay;
            }
        }
        finally
        {
            // A LOOP THAT ENDED ANY OTHER WAY MUST NOT KEEP THE FLAG. It used to end with the flag at 1
            // when its own warning threw or its pause failed for a reason other than cancellation, and
            // EnsureSegmentDeleteRetryLoop then never started another: parked deletes waited for the
            // next maintenance or retention pass, the disk freed later than it should (#137).
            if (!handedOver) Volatile.Write(ref _segmentDeleteRetryLoopRunning, 0);
        }
    }

    /// <summary>One background pass. True while some path is still inside its window.</summary>
    private bool RetrySegmentDeletesInBackground()
    {
        TimeSpan window   = SegmentDeleteRetryWindow;
        bool     inWindow = false;
        foreach (var (path, pending) in _pendingSegmentDeletes)
        {
            if (pending.LeftToMaintenance || TryCompletePendingSegmentDelete(path)) continue;

            TimeSpan waited = System.Diagnostics.Stopwatch.GetElapsedTime(pending.ParkedAtTimestamp);
            if (waited < window)
            {
                inWindow = true;
                continue;
            }

            pending.LeftToMaintenance = true;
            _logger.LogWarning(
                "Segment file {File} still could not be deleted {Seconds:F0}s after its catalog entry was removed — " +
                "no longer retrying in the background; every maintenance and retention pass retries it",
                path, waited.TotalSeconds);
        }
        return inWindow;
    }

    private bool HasSegmentDeletesForBackground()
    {
        foreach (var (_, pending) in _pendingSegmentDeletes)
            if (!pending.LeftToMaintenance) return true;
        return false;
    }

    /// <summary>
    /// Retries every parked segment-file delete once. Called from the maintenance loop, from
    /// retention, and at shutdown; internal so tests can drive it deterministically.
    /// </summary>
    /// <returns>How many paths are still pending afterwards.</returns>
    internal int RetryPendingSegmentDeletes()
    {
        if (_pendingSegmentDeletes.IsEmpty) return 0;   // the common case costs no enumeration
        foreach (var (path, _) in _pendingSegmentDeletes)
            TryCompletePendingSegmentDelete(path);
        return _pendingSegmentDeletes.Count;
    }

    /// <summary>
    /// One attempt at a deferred delete. True when the path is settled: deleted, already gone,
    /// failed for a reason a retry will not fix, or named by the catalog again.
    /// </summary>
    private bool TryCompletePendingSegmentDelete(string path)
    {
        if (!_pendingSegmentDeletes.TryGetValue(path, out var pending)) return true;   // settled elsewhere

        // Under _importLock, the lock DeleteSegmentAsync and ImportSegment take. An import
        // publishes its entry BEFORE its File.Move lands the file, so checking the catalog
        // outside the lock could pass, let a re-import of the same segment to the same path
        // publish and land its file, and then unlink the file that import just registered.
        // Only the check and the unlink are under it; the waits between attempts are not.
        lock (_importLock)
        {
            // Named again: a re-import of the segment to the same path, and the file is live and
            // belongs to that entry now. A stale retry must not touch it. (Not the boot catalog
            // scan: it skips a parked path, and cannot slip in ahead of the park -- see
            // LoadSegmentCatalog. Flushes and merges only ever write new names.)
            _beforePendingDeleteCatalogCheck?.Invoke(path);
            if (_segments.TryGetValue(pending.Key, out var current)
                && string.Equals(current.FilePath, path, StringComparison.OrdinalIgnoreCase))
            {
                Unpark(path);
                return true;
            }

            try { _deleteSegmentFile(path); }   // silent when the file is already gone
            catch (Exception ex) when (IsAlreadyGone(ex))
            {
                // Nothing left to delete: settled. (A missing directory is an unreachable one,
                // and stays parked below.)
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return false;            // still held open, or refused — try again later
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to delete segment file {File} — not retried", path);
            }

            // Settled, and no entry names the path. A catalog scan running now may have listed it,
            // and the park is what has kept the scan off it; the record takes over BEFORE the park
            // goes, both under the gate the scan reads them under, so the scan never sees neither.
            // A path parked before the scan began has no record of the delete's, and without this
            // one the scan registered a file it had read just before this unlink (an entry for a
            // missing file), or quarantined it at Error when its open came after the unlink.
            // Recorded for an exception no retry fixes too, as the delete records it: that file
            // stays on disk unserved until the next start.
            lock (_scanDeleteGate) _deletedDuringCatalogScan?.Add(path);
            Unpark(path);
            return true;
        }
    }

    /// <summary>Removes a settled path, re-arming the cap's Warning once the set has drained to half.</summary>
    private void Unpark(string path)
    {
        _pendingSegmentDeletes.TryRemove(path, out _);
        if (_pendingSegmentDeletes.Count <= PendingSegmentDeleteCap / 2)
            Volatile.Write(ref _pendingSegmentDeleteCapWarned, 0);
    }

    public IReadOnlyList<SegmentInfo> ListSegments() => _segments.Values.ToList();

    // ── Retention ─────────────────────────────────────────────────────────────

    public Task<RetentionRunResult> EnforceRetentionAsync(CancellationToken ct = default) =>
        EnforceRetentionAsync(DateTimeOffset.UtcNow, ct);

    /// <param name="now">The moment the periods are counted back from: the clock's, but for a test.</param>
    internal async Task<RetentionRunResult> EnforceRetentionAsync(DateTimeOffset now, CancellationToken ct)
    {
        // Files an earlier pass could not unlink because a query held them open.
        RetryPendingSegmentDeletes();

        var policy = _retentionStore.GetPolicy();

        // With terms of services' own in force a file goes when everything in it is past its term,
        // which its level's term alone no longer says. With terms that cannot be read nothing goes
        // for a term at all: which service keeps its events for longer is not known.
        var ruling = ServiceTermRulingAt(now, out bool termsUnreadable);
        if (termsUnreadable) return new RetentionRunResult(0, 0, 0, 0, now);

        var expired = _segments.Values
            .Where(s => PastItsTerm(s, policy, ruling, now))
            .ToList();

        foreach (var seg in expired)
        {
            await DeleteSegmentAsync(SegmentKey.Of(seg), ct);
            _logger.LogInformation("Retention: deleted segment {Id} (expires {Max})", seg.Id, seg.MaxTimestamp);
        }

        // And the files no catalog names: those of an older format, set aside at a start.
        var (oldFiles, oldBytes) = DeleteExpiredOldFormatFiles(policy, ruling, now);

        // And the copies kept of those that were written again, once their days have passed.
        var (copies, copyBytes) = DeleteMigratedCopies(policy, ruling, now);

        return new RetentionRunResult(
            expired.Count + oldFiles + copies, expired.Sum(s => s.CompressedBytes) + oldBytes + copyBytes, 0, 0, now);
    }

    /// <summary>Whether a retention pass at <paramref name="now"/> removes <paramref name="seg"/>: by its level's term, or by the services' own where any is in force.</summary>
    private bool PastItsTerm(SegmentInfo seg, RetentionPolicy policy, ServiceTermRuling? ruling, DateTimeOffset now) =>
        ruling is null ? seg.IsExpired(policy, now) : ExpiredByServiceTerms(seg, ruling);

    /// <summary>
    /// The term a file of an older format is kept for, from the newest timestamp its header names.
    /// Whose events it holds it cannot say: with terms of services' own, the longest any of its
    /// level has. One whose header names no level (<paramref name="level"/> negative) is kept for
    /// the longest term there is, from its last write: late rather than early.
    /// </summary>
    private static TimeSpan OldFormatTerm(int level, RetentionPolicy policy, ServiceTermRuling? ruling)
    {
        if (level >= 0)
            return ruling?.LongestTermOf((Ameto.Core.LogLevel)level) ?? policy.GetTtl((Ameto.Core.LogLevel)level);

        var longest = TimeSpan.Zero;
        for (var each = Ameto.Core.LogLevel.Verbose; each <= Ameto.Core.LogLevel.Fatal; each++)
            if (policy.GetTtl(each) > longest) longest = policy.GetTtl(each);
        if (ruling is not null)
            for (int each = 0; each < ServiceTerms.Levels; each++)
                if (ruling.LongestTermOf((Ameto.Core.LogLevel)each) > longest)
                    longest = ruling.LongestTermOf((Ameto.Core.LogLevel)each);
        return longest;
    }

    /// <summary>
    /// Removes the files of an older format (<c>.seg.old</c>: set aside, unread, by the catalog scan
    /// of a start after an upgrade) whose time has come — the time each would have expired at had it
    /// been served: by the newest timestamp and the lowest level its header names, the rule of
    /// <see cref="SegmentInfo.IsExpired"/>. So an upgrade neither frees the disk at once, which a
    /// return to the build before could not undo, nor holds it for good.
    ///
    /// <para>A file whose header cannot be read just now, or does not begin as a segment does, goes
    /// by its last write and the longest period of the policy: late rather than early. One that
    /// cannot be deleted — held open, or by its permissions — is met again by every pass; the first
    /// pass of a process that meets any says so in one Warning, the rest at Debug.</para>
    /// </summary>
    private (int Files, long Bytes) DeleteExpiredOldFormatFiles(RetentionPolicy policy, ServiceTermRuling? ruling, DateTimeOffset now)
    {
        int        files = 0, stuck = 0;
        long       bytes = 0;
        Exception? why   = null;
        try
        {
            foreach (var path in Directory.EnumerateFiles(_segDir, "*.seg" + OldFormatMark))
            {
                try
                {
                    long     newest;
                    TimeSpan period;
                    if (SegmentReader.TryReadExpiryOfHeader(path, out long maxTicks, out var minLevel))
                    {
                        newest = maxTicks;
                        period = OldFormatTerm((int)minLevel, policy, ruling);
                    }
                    else
                    {
                        newest = File.GetLastWriteTimeUtc(path).Ticks;
                        period = OldFormatTerm(-1, policy, ruling);
                    }
                    if (now.UtcTicks - newest <= period.Ticks) continue;

                    long length = new FileInfo(path).Length;
                    _deleteOldFormatFile(path);
                    files++;
                    bytes += length;
                }
                catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
                {
                    // Gone since the listing — an operator deleting the files while the server runs,
                    // or another pass. Not a file that could not be removed: counted as one, it said
                    // a Warning that was not true and spent the one a process says.
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Past its period, and still here.
                    stuck++;
                    why ??= ex;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug(ex, "Retention: {Dir} could not be listed for old-format segment files", _segDir);
        }

        if (files > 0)
            _logger.LogInformation(
                "Retention: deleted {Count} segment file(s) of an older format ({Bytes:N0} bytes), whose own period had passed",
                files, bytes);
        if (stuck > 0)
        {
            // A file a scanner holds goes at the next pass; one whose permissions refuse the delete
            // never does, and held its disk with a Debug line an hour for good. Said once a process,
            // with the first reason: every pass meets the same files.
            bool first = Interlocked.Exchange(ref _oldFormatDeleteFailureSaid, 1) == 0;
            _logger.Log(first ? Microsoft.Extensions.Logging.LogLevel.Warning : Microsoft.Extensions.Logging.LogLevel.Debug, why,
                "Retention: {Count} segment file(s) of an older format in {Dir} are past their period and could not be " +
                "removed; every retention pass tries again. If this is said at every start, remove the *.seg.old files " +
                "that are left, or let the server delete them",
                stuck, _segDir);
        }
        return (files, bytes);
    }
}
