using Microsoft.Extensions.Logging;
using Ameto.Core;

namespace Ameto.Storage;

public sealed partial class StorageEngine
{
    /// <summary>
    /// The teardown's join of a background loop threw something other than the loop's cancellation, and the teardown
    /// goes on to its final flush either way. Two roads:
    /// <list type="bullet">
    /// <item>The loop had FAILED: its task faulted, and the join rethrew that failure.</item>
    /// <item>The join itself could not be set up: the registration of its continuation ran out of memory past the owner
    /// builder's tries (<see cref="OwnerTaskMethodBuilder"/>). The loop, told to stop, was still running then — or the
    /// join would not have suspended — and may be still: it is waited for here instead — polled, which allocates
    /// nothing — but, unlike the join, only within the budget the teardown's waits share. A loop left running is not only
    /// a matter of locks: a merge of the maintenance loop writes and deletes segment files, and nothing else in the
    /// teardown waits for it. Past the budget the teardown goes on without the loop, which may then still run after
    /// <see cref="DisposeAsync"/> has returned. Going on leaves nothing locked: the teardown takes its locks only in
    /// methods of their own (see <see cref="DisposeCoreAsync"/>).</item>
    /// <item>The cancellation reached nobody (<paramref name="told"/> false): no join was set up, the loop was polled for
    /// within the budget (<see cref="EndedByItself"/>), and it had not ended. It was never woken, and the line says that,
    /// not that a wait failed.</item>
    /// </list>
    /// Said at Error, told apart by how the loop's task ended: failed (with the loop's own failure, which the join's
    /// registration may have hidden), ended, or still running. The line used to blame the loop on every road; a sink
    /// that throws on it loses the line, not the teardown.
    ///
    /// <para>The poll blocks the teardown's thread: the thread the join's registration failed on, the caller's when the
    /// join was the teardown's first suspension. Under a single-threaded synchronization context that can also be where
    /// the loop's own continuation is posted, and the poll then waits out the budget and says the loop had not ended: what
    /// a loop stuck in its round costs, and no more. Left so (#178, item 4): it takes an engine CONSTRUCTED on such a
    /// context — the loops capture it there — and an ASP.NET Core host has none; loops that captured nothing would change
    /// the ordinary road for it.</para>
    /// </summary>
    private void LoopNotJoinedAtShutdown(Exception ex, Task loop, string name, long deadline, bool told)
    {
        PollAtShutdown(loop, name, deadline);
        try
        {
            if (loop.IsFaulted)
            {
                // Read apart: Task.Exception builds a new AggregateException at every read, and one that ran out of
                // memory here took the whole line with it.
                Exception own = ex;
                try { own = loop.Exception?.InnerException ?? ex; }
                catch (Exception) { /* said with the join's failure */ }
                // Where the cancellation reached nobody no wait was set up: what threw beside the loop's own failure was
                // the poll that gave up on it before it failed (EndedByItself), and that is not a failure of its own.
                if (ReferenceEquals(own, ex) || !told)
                    _logger.LogError(own, "The {Loop} loop had failed — the teardown goes on", name);
                else
                    _logger.LogError(own, "The {Loop} loop had failed — the teardown goes on. Shutdown could not set up its wait " +
                                          "for the loop either: {JoinFailure}", name, ex.Message);
            }
            else if (!told)
            {
                // No wait was set up on this road (EndedByItself polls instead): the loop was not woken, and is said so.
                if (loop.IsCompleted)
                    _logger.LogError(ex,
                        "The cancellation did not reach the {Loop} loop; the loop has ended since, and the teardown goes on", name);
                else
                    _logger.LogError(ex,
                        "The cancellation did not reach the {Loop} loop, and the loop had not ended after {Budget}s. The teardown " +
                        "goes on without it: the loop ends at its next check, maybe after the teardown has returned",
                        name, _shutdownWaitBudget.TotalSeconds);
            }
            else if (loop.IsCompleted)
                _logger.LogError(ex,
                    "Shutdown could not set up its wait for the {Loop} loop; the loop, told to stop, has ended since, and the " +
                    "teardown goes on", name);
            else
                _logger.LogError(ex,
                    "Shutdown could not set up its wait for the {Loop} loop, and the loop, told to stop, had not ended after " +
                    "{Budget}s. The teardown goes on without it: the loop ends at its next check, maybe after the teardown has " +
                    "returned", name, _shutdownWaitBudget.TotalSeconds);
        }
        catch (Exception) { /* the line is lost; the teardown is not */ }
    }

    /// <summary>
    /// The teardown's wait for the boot catalog scan did not see it end, and the teardown goes on (#178, item 2). Two roads:
    /// <list type="bullet">
    /// <item>The budget ran out (<paramref name="notSetUp"/> null): the scan is inside one call that has not returned.</item>
    /// <item>The wait itself could not be set up — out of memory, <paramref name="notSetUp"/>: the scan is polled for
    /// instead, within the budget, as a loop whose join failed the same way is
    /// (<see cref="LoopNotJoinedAtShutdown"/>). The scan runs on the pool and posts nothing to the caller's context.</item>
    /// </list>
    /// Said at Error, apart by whether the scan then ended; how it ended is its own line
    /// (<see cref="LoadSegmentCatalog"/>). The line may not end the teardown: a sink that threw on it did, before the final
    /// flush, the write path never closed and the log and counts.db left open.
    /// </summary>
    private void ScanNotWaitedForAtShutdown(Exception? notSetUp, long deadline)
    {
        const string LeftBehind =
            "had not ended after {Budget}s. It has been told to stop, " +
            "and does at its next check: it is inside one file (a read that has not returned, the recovery of " +
            "one interrupted merge), in the listing of the directory, or has not been given a thread yet. " +
            "Until it ends it may hold a segment open. The rest of the teardown goes on without it";

        if (notSetUp is not null) PollAtShutdown(_catalogLoad, "boot catalog scan", deadline);
        try
        {
            if (notSetUp is null)
                _logger.LogError("Shutdown: the boot catalog scan of {Dir} " + LeftBehind, _segDir, _shutdownWaitBudget.TotalSeconds);
            else if (_catalogLoad.IsCompleted)
                _logger.LogError(notSetUp,
                    "Shutdown could not set up its wait for the boot catalog scan of {Dir}; the scan, told to stop, has ended " +
                    "since, and the teardown goes on", _segDir);
            else
                _logger.LogError(notSetUp,
                    "Shutdown could not set up its wait for the boot catalog scan of {Dir}, and the scan " + LeftBehind,
                    _segDir, _shutdownWaitBudget.TotalSeconds);
        }
        catch (Exception) { /* the line is lost; the teardown is not */ }
    }

    /// <summary>
    /// Waits for a task of this engine whose awaited wait could not be set up at shutdown: on the teardown's thread, in
    /// pauses that allocate nothing, until it has ended or the <see cref="Environment.TickCount64"/>
    /// <paramref name="deadline"/> of the budget the teardown's waits share.
    /// </summary>
    private void PollAtShutdown(Task task, string name, long deadline)
    {
        if (task.IsCompleted) return;
        _onPollingAtShutdownForTest?.Invoke(name, deadline);
        while (!task.IsCompleted && Environment.TickCount64 < deadline)
        {
            _onPollPauseAtShutdownForTest?.Invoke(name);
            Thread.Sleep(10);
        }
    }

    /// <summary>The same wait for a count — of heavy phases, of open readers — to fall to zero. Whether it did.</summary>
    private bool PollAtShutdown(ref int count, string name, long deadline)
    {
        if (Volatile.Read(ref count) == 0) return true;
        _onPollingAtShutdownForTest?.Invoke(name, deadline);
        while (Volatile.Read(ref count) != 0 && Environment.TickCount64 < deadline)
        {
            _onPollPauseAtShutdownForTest?.Invoke(name);
            Thread.Sleep(10);
        }
        return Volatile.Read(ref count) == 0;
    }

    /// <summary>
    /// The loop to join where the cancellation may have reached nobody (<see cref="DisposeCoreAsync"/>): it is told to stop
    /// all the same, and ends at its next look at the token — after the rest of its sleep, which may be longer than a
    /// shutdown waits. So it is polled for within the budget, and one that has not ended then is said and left
    /// (<see cref="LoopNotJoinedAtShutdown"/>).
    /// </summary>
    private Task EndedByItself(Task loop, string name, long deadline)
    {
        PollAtShutdown(loop, name, deadline);
        return loop.IsCompleted ? loop : throw new TimeoutException("the cancellation did not reach it");
    }

    /// <summary>The shutdown's cancellation failed. Said, and the teardown goes on: the line may not end it, nor what it says.</summary>
    private void NotToldAtShutdown(Exception ex)
    {
        try
        {
            _logger.LogError(ex, "Shutdown could not cancel the background work in full. The teardown goes on, and gives the " +
                                 "background loops {Budget}s in all to see it by themselves", _shutdownWaitBudget.TotalSeconds);
        }
        catch (Exception) { /* the line is lost; the teardown is not */ }
    }

    /// <summary>
    /// Test hook: called by the teardown, with a name and the budget's deadline (on
    /// <see cref="Environment.TickCount64"/>), when its wait for a background loop, for the boot scan, for the heavy phases or
    /// for the readers could not be set up and what it waits for is still running — just before it polls for it instead
    /// (<see cref="PollAtShutdown(Task, string, long)"/>). Null in production.
    /// </summary>
    internal Action<string, long>? _onPollingAtShutdownForTest;

    /// <summary>
    /// Test hook: called, with the same name, before each pause of that poll — the teardown's own mark of a poll that
    /// goes on, for a test to tell one that ends at the shared deadline from one that does not, with no clock of its
    /// own (#178, item 5). Null in production.
    /// </summary>
    internal Action<string>? _onPollPauseAtShutdownForTest;

    private int _disposed;

    /// <summary>
    /// The teardown's own task, handed over by the <see cref="DisposeAsync"/> call that began it, as soon as it has
    /// first suspended or ended. A later caller awaits it: host shutdown can dispose this engine from two chains at
    /// once, and the one that returned on the exchange used to let the process — or a test fixture deleting the data
    /// directory — run on top of a flush still writing.
    /// </summary>
    private readonly TaskCompletionSource<Task> _teardown =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// The first call runs the teardown (<see cref="DisposeCoreAsync"/>); every later one waits for it to end, and does
    /// not hear how it ended.
    ///
    /// <para>NOT an async method (#178, item 1; a fact holds it to that). It was one — <c>try { await the teardown; }
    /// finally { complete the source later callers await; }</c> — and an async method's finally is skipped when the await
    /// inside it cannot be set up (<see cref="OwnerAsync"/>'s remarks): out of memory there, the first caller got the
    /// exception, the teardown ran on to its end, and every later caller waited for good. Here nothing is awaited and the
    /// finally is an ordinary one: the first caller is handed the teardown's task itself, and so are the later ones, so
    /// that what a caller's own await does to that caller is no other's.</para>
    /// </summary>
    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return new ValueTask(TeardownEndedAsync());

        Task? teardown = null;
        try { return new ValueTask(teardown = DisposeCoreAsync()); }
        // A teardown with no task to hand over threw out of its own start: ended, for whoever waits.
        finally { _teardown.TrySetResult(teardown ?? Task.CompletedTask); }
    }

    /// <summary>Completes once the teardown a first <see cref="DisposeAsync"/> began has ended, however it ended.</summary>
    private async Task TeardownEndedAsync()
    {
        Task teardown = await _teardown.Task.ConfigureAwait(false);
        await teardown.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }

    /// <summary>
    /// The teardown, in the order the tier-lifetime invariant needs (see <see cref="_writesClosed"/>):
    /// stop the background loops and the boot catalog scan → final flush, waiting its turn → close
    /// the write path → take the swap lock for good → fence the writer → wait for every heavy phase
    /// → close reader snapshots → wait for readers → free. Each wait shares one budget, and running
    /// out of it leaves the tier that might still be in use allocated, with an Error, rather than
    /// freeing it — and a scan that has not ended running, with an Error, rather than waited for.
    ///
    /// <para>No lock, using or other finally in this method's own body (a fact holds it to that). Any
    /// of its awaits can throw into it with the compiler's state still that suspension's — a
    /// registration that runs out of memory past the owner builder's tries
    /// (<see cref="OwnerTaskMethodBuilder"/>) — and from there every finally of the method is skipped
    /// until an await suspends and resumes. Every one of them takes such a failure and goes on — the cancellation, the
    /// joins of the loops, the wait for the scan, the best-effort waits, and the waits for the swap lock, the heavy phases
    /// and the readers, which are polled for instead — in this method's own state, also when the await
    /// that failed was its first suspension and had made its box already (the builder lets go of that
    /// box; #178). The writer fence and the two lock sections used to be in here: on an idle
    /// engine nothing resumed the method, the teardown reported the store closed, and a write after it
    /// blocked for good. They are methods of their own (<see cref="FenceWritersAtShutdown"/>,
    /// <see cref="CloseSnapshotsAtShutdown"/>, <see cref="RetireTiersAtShutdown"/>), whose exits are
    /// real finallys — the despill loop's remedy (<see cref="RunDespillLoopAsync"/>).</para>
    /// </summary>
    [System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(OwnerTaskMethodBuilder))]
    private async Task DisposeCoreAsync()
    {
        long deadline = Environment.TickCount64 + (long)_shutdownWaitBudget.TotalMilliseconds;

        // Told to stop. This await can fail as the joins below do — its registration out of memory, or the task the
        // cancellation would have run on never started, and then nothing has woken a loop that sleeps out its interval.
        bool told = true;
        try { await _cts.CancelAsync(); }
        catch (Exception ex) { told = false; NotToldAtShutdown(ex); }
        // A loop that died of anything else must not stop the teardown here, before the final flush
        // (round-5 review L-3: the WAL loop's own warning, thrown, ended it, and this await rethrew it).
        // Nor a join that could not be set up — its registration out of memory, the loop still in its
        // round: the loop is polled for instead, within the budget, the line tells the roads apart
        // (LoopNotJoinedAtShutdown), and the teardown goes on.
        try { await (told ? _flushLoop : EndedByItself(_flushLoop, "hot-tier age", deadline)); }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        catch (Exception ex) { LoopNotJoinedAtShutdown(ex, _flushLoop, "hot-tier age", deadline, told); }
        try { await (told ? _walFlushLoop : EndedByItself(_walFlushLoop, "WAL flush", deadline)); }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        catch (Exception ex) { LoopNotJoinedAtShutdown(ex, _walFlushLoop, "WAL flush", deadline, told); }
        try { await (told ? _maintenanceLoop : EndedByItself(_maintenanceLoop, "maintenance", deadline)); }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        catch (Exception ex) { LoopNotJoinedAtShutdown(ex, _maintenanceLoop, "maintenance", deadline, told); }
        // The despill loop: cancellation ends its wait at once. A despill in its heavy phase is
        // counted like a flush and waited for below; one that had not reached it leaves its file
        // for the next start, as a loop that died anyway (it survives its own failures now) leaves
        // its blocks.
        try { await (told ? _despillLoop : EndedByItself(_despillLoop, "despill", deadline)); }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        catch (Exception ex) { LoopNotJoinedAtShutdown(ex, _despillLoop, "despill", deadline, told); }
        // The boot catalog scan. The cancellation above stops it at its next file — or ends the hold
        // of one a test never released — and it is waited for here: once this teardown has returned,
        // no task of this engine reads the segments directory, so a host may remove it, or open a
        // new engine on it, at once. (It used to run on after the engine was gone; see
        // LoadSegmentCatalogCore.) Before the last attempts at the parked deletes below, which a
        // segment the scan still had open would refuse. Within the budget the waits below share: a
        // scan that does not come back from a file — a volume that has stopped answering — is left
        // behind with an Error, and stops as soon as that one call returns.
        if (!_catalogLoad.IsCompleted)
        {
            _onWaitingForCatalogScan?.Invoke();
            // However the scan ends — stopped, failed, or not within the budget — the wait does not throw
            // for it: what it did is read off its task below. What throws here is the wait's own setup
            // running out of memory, and that does not end the teardown either (#178): the scan is polled
            // for instead, like a loop whose join failed the same way. It used to end it here — the write
            // path never closed, the log and counts.db left open, and a second DisposeAsync returning at
            // once — for a reason that has gone: the lock sections below, whose exits it would have
            // skipped, are methods of their own (see the summary).
            Exception? notSetUp = null;
            try { await _catalogLoad.WaitAsync(Until(deadline)).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing); }
            catch (Exception ex) { notSetUp = ex; }
            if (notSetUp is not null || !_catalogLoad.IsCompleted) ScanNotWaitedForAtShutdown(notSetUp, deadline);
        }
        // Deferred segment deletes: cancellation ends the retry loop's delay at once, so this
        // waits out at most one pass in progress, never a backoff. Then one last attempt each;
        // what is still held stays on disk and the next start's retention pass expires it again.
        // A cancellation that reached nobody leaves the loop asleep in its backoff, up to
        // SegmentDeleteRetryMaxDelay: it is polled for within the budget, and when it wakes it finds
        // the token and ends without a pass. Said like the loops above when it has not ended.
        Task retries = Volatile.Read(ref _segmentDeleteRetryLoop);
        try { await (told ? retries : EndedByItself(retries, "segment delete retry", deadline)); }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        catch (Exception ex) { LoopNotJoinedAtShutdown(ex, retries, "segment delete retry", deadline, told); }
        try { RetryPendingSegmentDeletes(); } catch { /* best-effort */ }

        // Flushes scheduled before shutdown. Not the guarantee (see _inFlightFlushes) — only a
        // way to let them finish before the final flush competes with them for the lock. Within the
        // budget: an entry whose task never started cannot hold shutdown for good.
        try { await CompletesBy(Task.WhenAll(_inFlightFlushes.Keys.ToArray()), deadline).ConfigureAwait(false); }
        catch { /* best-effort */ }

        // ── Final flush. Waits for its turn at the lock and for a slot rather than dropping out
        //    when a racing flush holds either: dropping out left the live tier to the WAL replay.
        //
        //    Its WAITS are within the budget (ultra review #7): the swap lock, a slot and the heavy-phase permit
        //    are each polled until the deadline, and past it the final flush gives the tier up to the WAL's
        //    replay. The permit was polled with no deadline, and a permit another heavy phase held past the
        //    budget held this await for good. The flush itself runs in its own frame (FlushTierByLevel) to its
        //    end, as the level's Task.Run it awaited did: a level begun is written. One level's write is
        //    bounded by the tier — at most MaxSizeBytes of its events and their index, written in sequence to
        //    a local file, waiting on no thread and no lock but the disk — and only a disk that stops
        //    answering holds it, as it held that Task.Run.
        if (_write.Hot.Count > 0)
        {
            try { await TryFlushAsync(waitDeadline: deadline); }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Final hot-tier flush failed — the WAL replays the tier on the next start");
            }
        }

        // ── Close the write path. A full fence, because the other half of this handshake is a
        //    lock-free read: ScheduleFlush loads the flag, and a store that sank below those loads
        //    could let a flush swap a tier after shutdown stopped counting. Writers read it under
        //    the writer lock, and the fence below takes that lock. Writers waiting for room are
        //    woken to find it closed rather than sit out their wait.
        Interlocked.Exchange(ref _writesClosed, 1);
        Interlocked.MemoryBarrier();
        SignalRoom();

        // Spill files a swap closed off its lock: closed and on disk before the teardown goes on,
        // for the next start to despill. One the final flush ended is among them.
        try { await Task.WhenAll(_spillCloses.Keys.ToArray()); } catch { /* best-effort */ }

        // ── Take the swap lock and KEEP it. A flush that holds it now finishes its swap (and is
        //    counted) first; every later one finds the close, or the lock taken, and swaps nothing.
        //    Never queued in the lock (OwnerPoll; round-5 M-B).
        bool swapLockTaken = _flushLock.Wait(0);
        if (!swapLockTaken)
        {
            _onWaitingForFlushLock?.Invoke();
            for (int pause = 1; !(swapLockTaken = _flushLock.Wait(0)) && Environment.TickCount64 < deadline; )
            {
                // A pause that could not be set up — out of memory — is slept out on this thread, and the poll goes on.
                try { await OwnerPoll(_flushLock, ref pause, deadline, CancellationToken.None).ConfigureAwait(false); }
                catch (Exception) { Thread.Sleep(pause); }
            }
        }
        if (!swapLockTaken)
        {
            _logger.LogError(
                "Shutdown could not take the hot-tier swap lock within {Budget}s — every hot tier is left " +
                "allocated rather than freed under a flush that may still be swapping it",
                _shutdownWaitBudget.TotalSeconds);
            SaveTemplatesAtClose();
            return;
        }

        // ── Fence the writers. Every write checks the close under the writer lock, so once this
        //    hold has the lock no write is in progress and none can start: a write that passed the
        //    check before the close finished first — in the live tier AND its WAL, or in a spill
        //    file, so the next start replays it — and every later one found the path closed.
        WriteState live = FenceWritersAtShutdown();

        // ── Wait for every heavy phase: the ones scheduled after the snapshot above, the inline
        //    FlushHotTierAsync one, the retries shutdown's cancellation is ending. Only the swap
        //    increments the count, under the lock now held, so it can only fall.
        //    A wait that could not be set up — out of memory — is a poll of the count (PollAtShutdown), and so is the
        //    readers' below: a teardown that ended here left the WALs and counts.db open behind it.
        bool flushesEnded;
        try
        {
            Task? drained = DrainOf(ref _heavyPhases, ref _heavyPhasesDrained);
            if (drained is not null) _onWaitingForHeavyPhases?.Invoke();
            flushesEnded = drained is null || await CompletesBy(drained, deadline).ConfigureAwait(false);
        }
        catch (Exception) { flushesEnded = PollAtShutdown(ref _heavyPhases, "heavy phases", deadline); }

        // ── Collect what to free and close reader snapshots in the same step, under the lock
        //    snapshots are taken under. From here _activeReaders only falls.
        var (tiers, leftFrozen) = CloseSnapshotsAtShutdown(live.Hot, flushesEnded);
        if (!flushesEnded)
            _logger.LogError(
                "Shutdown: {Running} hot-tier flush(es) still running after {Budget}s — {Frozen} frozen tier(s) " +
                "are left allocated rather than freed under them",
                Volatile.Read(ref _heavyPhases), _shutdownWaitBudget.TotalSeconds, leftFrozen);

        // ── Wait for open readers (queries still scanning a snapshot).
        bool readersClosed;
        try
        {
            Task? drained = DrainOf(ref _activeReaders, ref _readersDrained);
            if (drained is not null) _onWaitingForReaders?.Invoke();
            readersClosed = drained is null || await CompletesBy(drained, deadline).ConfigureAwait(false);
        }
        catch (Exception) { readersClosed = PollAtShutdown(ref _activeReaders, "readers", deadline); }
        if (!readersClosed)
            _logger.LogError(
                "Shutdown: {Readers} hot-tier reader(s) still open after {Budget}s — {Tiers} tier(s) stay " +
                "allocated until the last of them closes",
                Volatile.Read(ref _activeReaders), _shutdownWaitBudget.TotalSeconds, tiers.Count);

        _beforeTiersFreed?.Invoke();

        // ── Free, by the retire list's rule: now if no reader is open, otherwise when the last
        //    one closes (OnReaderDisposed → DrainRetired). Tiers retired before shutdown too.
        RetireTiersAtShutdown(tiers);

        live.Wal?.Dispose();
        // A spill still open — the final flush found no slot to end it with — stays on disk for
        // the next start's despill, like the WAL beside it.
        try { live.Spill?.Wal.Dispose(); }
        catch (Exception ex) { _logger.LogWarning(ex, "Closing the open spill file failed at shutdown"); }
        // Their last fsyncs, and any failure not said yet: now, as there is no next tick (round-6 review).
        NoteKeptFlushFailures(live.Wal);
        NoteKeptFlushFailures(live.Spill?.Wal, sayNow: true);

        // The three semaphores are deliberately NOT disposed. A SemaphoreSlim holds nothing to
        // release unless its wait handle was asked for, and disposing one turns a late
        // Release — a flush left running past the budget, a WaitAsync that read the close flag
        // just before it was set — into an ObjectDisposedException on a pool thread.
        _cts.Dispose();
        // The door is shut and the loops have ended: what the journal was told since its last tick.
        SaveTemplatesAtClose();
        // Last: a counting request that outlived the teardown finds a closed store and counts
        // without it; the store's own lock makes that a miss, not a fault.
        _countsStore?.Dispose();
    }

    /// <summary>The journal's last save. What it throws beyond its file's failures ends nothing of the teardown.</summary>
    private void SaveTemplatesAtClose()
    {
        try { Templates.Save(); }
        catch (Exception ex) { _logger.LogError(ex, "The message template journal was not saved at shutdown"); }
    }

    // ── The teardown's lock sections, each a method of its own (see DisposeCoreAsync's summary):
    //    here a lock's exit is a real finally, which no await of the teardown can skip.

    /// <summary>
    /// The teardown's writer fence (see <see cref="DisposeCoreAsync"/>): takes the writer lock — no write is in
    /// progress then and none can start — and freezes the live tier under it. Returns the write state it froze.
    /// </summary>
    private WriteState FenceWritersAtShutdown()
    {
        EnterWriterLock();
        try
        {
            var live = _write;
            live.Hot.Freeze();
            return live;
        }
        finally { _writerLock.Exit(); }
    }

    /// <summary>
    /// Closes reader snapshots and collects the teardown's tiers in the same step, under the lock snapshots are taken
    /// under (see <see cref="DisposeCoreAsync"/>): the live tier, and the frozen ones when every flush has ended —
    /// otherwise none of them, and how many it left.
    /// </summary>
    private (List<HotTierSegment> Tiers, int LeftFrozen) CloseSnapshotsAtShutdown(HotTierSegment liveTier, bool flushesEnded)
    {
        lock (_frozenLock)
        {
            _snapshotsClosed = true;
            var tiers = new List<HotTierSegment>(1 + _frozenHot.Count) { liveTier };
            int leftFrozen = 0;
            if (flushesEnded)
            {
                foreach (var (tier, _) in _frozenHot) tiers.Add(tier);
                _frozenHot.Clear();
            }
            else
            {
                // Which of them a still-running flush reads cannot be told apart, so none is
                // freed here. A flush that finishes later retires its own tier the usual way.
                leftFrozen = _frozenHot.Count;
            }
            return (tiers, leftFrozen);
        }
    }

    /// <summary>
    /// Frees the teardown's tiers by the retire list's rule, as <see cref="RetireHotTier"/> frees one: now if no reader
    /// is open, otherwise when the last one closes (<see cref="DrainRetired"/>). Tiers retired before shutdown too.
    /// </summary>
    private void RetireTiersAtShutdown(List<HotTierSegment> tiers)
    {
        lock (_retireLock)
        {
            _retired.AddRange(tiers);
            if (Volatile.Read(ref _activeReaders) == 0)
            {
                foreach (var t in _retired) t.Dispose();
                _retired.Clear();
            }
        }
    }

    /// <summary>
    /// What to wait on for <paramref name="count"/> to fall to zero — a task that whoever brings it there completes, through
    /// <paramref name="source"/> — or null when it is zero already.
    /// </summary>
    private static Task? DrainOf(ref int count, ref TaskCompletionSource? source)
    {
        var drained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Volatile.Write(ref source, drained);
        Interlocked.MemoryBarrier();   // the decrement's read of the source must see it, or this read must see the zero
        return Volatile.Read(ref count) == 0 ? null : drained.Task;
    }

    /// <summary>True if <paramref name="task"/> completes by the <see cref="Environment.TickCount64"/> deadline.</summary>
    private static async Task<bool> CompletesBy(Task task, long deadline)
    {
        try
        {
            await task.WaitAsync(Until(deadline)).ConfigureAwait(false);
            return true;
        }
        catch (TimeoutException) { return false; }
    }
}
