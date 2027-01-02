using System.Buffers;
using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Ameto.Core;

namespace Ameto.Storage;

public sealed partial class StorageEngine
{
    // ── Flush loop ────────────────────────────────────────────────────────────

    [System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(OwnerTaskMethodBuilder))]
    private async Task RunFlushLoopAsync(CancellationToken ct)
    {
        var maxAge = _options.HotTier.MaxAge;
        using var timer = new PeriodicTimer(maxAge);
        // The journal's step. Its file's failures are its own and it tries again; whatever else it
        // throws — no memory for its image — must not cost this tick its flush.
        void TickTemplates()
        {
            try { Templates.Tick(); }
            catch (Exception ex)
            {
                try { _logger.LogError(ex, "The message template journal's step failed — retried next tick"); }
                catch (Exception) { /* the line is lost; the loop is not */ }
            }
        }
        // Round again whatever fails, as the WAL loop (round-5 review L-3, the same here): the line that
        // says a flush failed allocates, and so does the wait, and a throw out of either ended the loop
        // for good — no tier was flushed for its age again until a restart.
        while (true)
        {
            try
            {
                while (await NextTick(timer, "age", ct))
                {
                    TickTemplates();
                    try { _beforeAgeFlushForTest?.Invoke(); await TryFlushAsync(ct); }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
                    catch (Exception ex)
                    {
                        // A full disk fails the SWAP itself (creating the successor 64 MB WAL).
                        // The loop must survive it: this tick is the retry mechanism for swap
                        // failures, and a faulted loop would also detonate DisposeAsync's await.
                        try { _logger.LogError(ex, "Age-based flush failed — retried next tick"); }
                        catch (Exception) { /* the line is lost; the loop is not */ }
                    }
                }
                return;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception)
            {
                // The wait itself failed: a blocked pause, with nothing to allocate, then round again.
                Thread.Sleep((int)Math.Min(maxAge.TotalMilliseconds, 1000));
            }
        }
    }

    /// <summary>Test seam: runs before each age flush; throwing from it is a flush that failed.</summary>
    internal Action? _beforeAgeFlushForTest;

    /// <summary>A loop's wait for its timer's next tick, <see cref="_beforeLoopWaitForTest"/> first.</summary>
    private ValueTask<bool> NextTick(PeriodicTimer timer, string loop, CancellationToken ct)
    {
        _beforeLoopWaitForTest?.Invoke(loop);
        return timer.WaitForNextTickAsync(ct);
    }

    /// <summary>
    /// Test seam: runs before each wait of the WAL ("wal"), age ("age") and maintenance ("maintenance") loops, with
    /// the loop's name; throwing from it is a wait that could not be set up — the failure only a loop's outer
    /// catch-all handles (round-5 L-3; round-6 review).
    /// </summary>
    internal Action<string>? _beforeLoopWaitForTest;

    // ── Flush ─────────────────────────────────────────────────────────────────

    /// <summary>
    /// Fire-and-forget a parallel flush, tracked so shutdown can await it — the swap a write asks
    /// for: it swaps only while its reason still holds (<see cref="SwapWanted"/>), and a request
    /// that finds the swap lock held is asked again when the lock is released
    /// (<see cref="ReleaseFlushLock"/>).
    /// </summary>
    private void ScheduleFlush()
    {
        // After shutdown shut the write path there is nothing a new flush may swap.
        if (Volatile.Read(ref _writesClosed) != 0) return;

        var t = Task.Run(() => TryFlushAsync(onlyIfStillWanted: true));
        _inFlightFlushes[t] = 0;
        _ = t.ContinueWith(
            static (x, s) => ((ConcurrentDictionary<Task, byte>)s!).TryRemove(x, out _),
            _inFlightFlushes, CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    /// <param name="waitDeadline">
    /// 0 for every caller but shutdown's final flush: a busy swap lock or an exhausted slot budget
    /// means someone else is flushing, so the call drops out. The final flush instead WAITS for
    /// both until this <see cref="Environment.TickCount64"/> deadline — dropping out there left
    /// the live tier unflushed whenever a racing flush held the lock.
    /// </param>
    /// <param name="onlyIfStillWanted">
    /// True for the swap a write asked for (<see cref="ScheduleFlush"/>): it swaps only while the
    /// reason it was asked for still holds, read under the lock (<see cref="SwapWanted"/>). False —
    /// the age loop, <see cref="FlushHotTierAsync"/>, the final flush — swaps any non-empty tier.
    /// </param>
    [System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(OwnerTaskMethodBuilder))]
    private async Task TryFlushAsync(CancellationToken ct = default, long waitDeadline = 0, bool onlyIfStillWanted = false)
    {
        // Boxed first, owning nothing. A state machine is boxed at its first real suspension, and that
        // allocation can run out of memory like any other — with every finally of the method skipped,
        // since the compiler guards them with the state the suspension has already set. That first
        // suspension was the heavy phase's await of the flush, which always suspends: its failure was
        // caught as a failed FLUSH while the flush ran on — handed to a retry that flushed the same tier
        // beside it, and the finallys that give back the heavy-phase permit, the slot and the count
        // skipped (with one permit, every later heavy phase waited for ever). Or it was the final
        // flush's wait for the swap lock or a slot, which then stayed taken. Here nothing is owned yet.
        //
        // Its LATER suspensions throw the same way when their continuation cannot be registered (round 7):
        // the final flush's waits for the swap lock and for a slot, and the heavy phase's wait for its
        // permit. Each has a catch that gives back what this frame holds there, as the finally would — the
        // swap lock at the wait for a slot, the slot and the count at the wait for the permit. The flush
        // itself is not awaited (FlushTierByLevel): nothing of it runs on when this method ends.
        await Task.Yield();

        // ── SWAP PHASE — serialised (via _flushLock) and fast. Freezes the current
        //    hot tier, publishes it to the frozen list, installs a fresh hot tier and
        //    rotates the WAL, then releases the lock so the NEXT full tier can be
        //    swapped while this one is still being persisted by the heavy phase.
        HotTierSegment? oldHot     = null;
        WriteAheadLog?  oldWal     = null;
        string?         oldWalPath = null;
        ulong           reservedSegId = 0;

        bool finalFlush = waitDeadline != 0;
        if (!finalFlush && Volatile.Read(ref _writesClosed) != 0) return; // shutdown owns the tiers now

        // Said BEFORE trying the lock, so a holder that is releasing it sees the request and asks
        // again (ReleaseFlushLock): dropping it was safe only for a writer that re-checks, and the
        // swap that ends a spill — asked for once, by the flush that freed a slot — was lost to
        // whichever swap, merge or despill held the lock at that instant, leaving the engine
        // spilling beside an idle slot until the spill file filled or MaxAge came round.
        if (onlyIfStillWanted) Volatile.Write(ref _swapRequested, 1);
        ct.ThrowIfCancellationRequested();
        if (!_flushLock.Wait(0))
        {
            if (!finalFlush) return; // a swap is already in progress — and its release asks again for this one
            // The final flush waits its turn, never queued in the lock (OwnerPoll; round-5 M-B).
            bool locked = false;
            for (int pause = 1; !(locked = _flushLock.Wait(0)) && Environment.TickCount64 < waitDeadline; )
                await OwnerPoll(_flushLock, ref pause, waitDeadline, ct).ConfigureAwait(false);
            if (!locked) return;
        }
        bool swapFailed = false, lockReleased = false;
        try
        {
            // Every request made before this line is answered by the state read below.
            Volatile.Write(ref _swapRequested, 0);

            // Again under the lock: shutdown takes this lock after closing, so a flush that got
            // here first either sees the close or swaps before shutdown counts what is running.
            if (!finalFlush && Volatile.Read(ref _writesClosed) != 0) return;

            // A swap that failed a moment ago is not tried again by every write's request: each
            // writer waiting for room asks ten times a second, and each attempt would create a
            // 64 MB WAL on a disk that has just refused one, or allocate a tier that has just failed
            // to be. The failure has asked for its own retry (OnSwapFailed). With no slot free there
            // is nothing to hold back: the spill below may still take the events.
            if (onlyIfStillWanted && SwapBackingOff() && _flushSlots.CurrentCount != 0) return;

            _beforeSwap?.Invoke();

            var oldState = _write;

            // A write's request is answered by the swap it asked for or by one before it, and a
            // request answered already is stale: acted on, it swapped the FRESH tier — a segment
            // of a few events, for nothing, whenever a second slot was free.
            if (onlyIfStillWanted && !SwapWanted(oldState)) return;

            if (oldState.Hot.Count == 0)
            {
                // Nothing to freeze. A spill is entered only past a tier that refused a write, so
                // one beside an empty tier cannot arise — but if it did, it simply ends here.
                if (oldState.Spill is { } idle)
                {
                    InstallWriteState(new WriteState(oldState.Hot, oldState.Wal, oldState.WalSegId));
                    SpillEnded(idle);
                }
                return;
            }

            // The same for the text the frozen tiers hold of their events' own (round-5 H-D): a tier
            // whose freeze would take it past its budget waits as for a slot, and so do its events —
            // until a flush gives text back with its slot (GiveBackSlot), which asks for this swap
            // again. Never past a backlog that holds none, and never for the final flush.
            if (!finalFlush && !FrozenTextHasRoomFor(oldState.Hot))
            {
                if (SwapWanted(oldState)) StopSwapRunClock();   // no swap can be tried until text comes back, with a slot (round-6 review, L-4)
                SpillWithoutSlot(oldState);
                return;
            }

            // Back-pressure gate: if the in-flight tier budget is exhausted, no new tier. The
            // frozen tiers stay within their RAM budget, and the events that the full tier
            // refuses go to a spill file instead (SpillWithoutSlot) — or, with spilling off or
            // the disk at its floor, wait in their requests for a slot to come free.
            // The final flush waits for a slot instead: every holder is a heavy phase or a retry
            // that shutdown's cancellation has already ended, and none of them takes this lock.
            // Never queued in the semaphore (OwnerPoll; round-5 M-B).
            bool slot = TryTakeFlushSlot();
            if (!slot && finalFlush)
            {
                try
                {
                    for (int pause = 1; !(slot = TryTakeFlushSlot()) && Environment.TickCount64 < waitDeadline; )
                        await OwnerPoll(_flushSlots, ref pause, waitDeadline, ct).ConfigureAwait(false);
                }
                catch
                {
                    // The swap lock goes back HERE, as the finally below would give it back (round 7). A pause whose
                    // continuation could not be registered (out of memory) throws into this method with that finally
                    // skipped, and the lock stayed taken for good: shutdown waited its whole budget to take it, then
                    // left every tier allocated. A catch runs on every road.
                    lockReleased = true;
                    ReleaseFlushLock();
                    throw;
                }
            }
            if (!slot)
            {
                if (finalFlush)
                    _logger.LogWarning(
                        "Final hot-tier flush skipped: no flush slot came free within the shutdown budget — " +
                        "the WAL replays the tier on the next start");
                else
                {
                    // A swap the writers wait on found no slot: a live run's clock stops until one comes back (round-6
                    // review, L27's stale count). It stopped as the last slot was taken, wanted or not, and a run of
                    // failures nobody waited on did not age through a quiet spell spent under a despill.
                    if (SwapWanted(oldState)) StopSwapRunClock();
                    SpillWithoutSlot(oldState);
                }
                return;
            }
            WriteState? successor = null;
            try
            {
                // Open the SUCCESSOR first, so the swap installs a complete (tier, WAL)
                // pair in one store: there is never a window in which a writer sees a
                // live tier with no WAL (the old null-then-open order silently skipped
                // the WAL for events accepted during it, once per rotation). Opening the
                // next WAL also reserves the next id block, so the WAL on disk always
                // names the ids ITS events will occupy. The OLD WAL is disposed in the
                // heavy phase, off the swap lock — disposing flushes up to 64 MB of
                // dirty mmap pages to disk, and doing that here stalled every writer
                // (under sustained 100k/s load, long enough to overflow the ingest ring
                // logs then passed through).
                var (newWal, newSegId) = OpenWalCore();
                try { successor = new WriteState(CreateHotTier(), newWal, newSegId); }
                catch { try { newWal.Delete(); } catch { } throw; }

                reservedSegId = oldState.WalSegId;

                // Freeze, count, list as frozen and install the successor in one hold of the
                // writer lock (see InstallSwap for why each of those is where it is). It throws
                // only before the freeze, and it is the LAST step of this try: the catch below
                // means "nothing was swapped", and is wrong about anything that runs after it.
                InstallSwap(successor, oldState.Hot, reservedSegId);
            }
            catch
            {
                // Successor could not be built (disk full creating the WAL, native OOM on
                // the tier), or not installed: nothing was swapped, so the slot must not stay
                // consumed — and a successor built but not installed (InstallSwap throws only
                // before the install) is no one's: its tier is freed and its WAL deleted. It was
                // left behind, an open 64 MB WAL with its mapping and id block and a tier's
                // first chunk, at every attempt a request for the swap made.
                if (successor is not null) DiscardSuccessor(successor);
                ReleaseFlushSlot();   // never throws: the swap's own failure is the one that goes up
                throw;
            }

            // Installed: whatever failed before has cleared. The run's reset under its lock — guarded (round-6 review,
            // the LOW on d9abd2f's audit): a Lock's first contended enter allocates its wait, and a throw here, after the
            // install, skipped the hand-off of the slot and the count to the heavy phase below. The count goes to 0
            // without it.
            Volatile.Write(ref _swapFailedAt, 0);
            Volatile.Write(ref _swapRetryAt, 0);
            try
            {
                lock (_swapRunLock)
                {
                    Volatile.Write(ref _swapFailures, 0);
                    _swapsUntriableSince = 0;
                }
            }
            catch (Exception) { Volatile.Write(ref _swapFailures, 0); /* the clock's mark stays; it only ages a run */ }

            // Frozen: its events' own text is the frozen backlog's until its slot goes back. Allocates
            // nothing, so nothing stands between the slot and the heavy phase below.
            ChargeFrozenText(oldState.Hot);

            // ── SWAPPED. The heavy phase below owns the slot and the count from here, and nothing
            //    may stand between them and it. Ending a spill used to sit inside the try above —
            //    a Task.Run, a dictionary insert, a log line — so an out-of-memory there gave the
            //    slot back and left the frozen tier unflushed, unfreed and counted, with shutdown
            //    waiting its whole budget for a heavy phase that would never end.
            oldHot     = oldState.Hot;
            oldWal     = oldState.Wal;
            oldWalPath = oldWal?.FilePath;
            _spillFloorReported = false;   // a swap that had a slot ends any episode at the floor too

            // A spill ends with the swap that had a slot for a fresh tier: the full tier it
            // spilled beside is the one just frozen, and its block goes to the despill.
            if (oldState.Spill is { } last)
            {
                try { SpillEnded(last); }
                catch (Exception ex)
                {
                    // CloseSpill closes the block inline when it cannot queue the close, so what is
                    // lost here is at most the line that says the spill ended.
                    try { _logger.LogError(ex, "Ending the spill into {File} failed after the swap", last.Path); }
                    catch { /* the swap stands; the heavy phase below must still run */ }
                }
            }
        }
        catch when (!finalFlush)
        {
            // Nothing was swapped: everything that can throw above runs before the install, and
            // nothing after it throws (the spill's end is guarded). Shutdown's final flush is not
            // asked again — its WAL replays the tier.
            swapFailed = true;
            throw;
        }
        finally
        {
            // The failure first: the release below re-asks for a swap a write requested meanwhile,
            // and that request is held back like every other after a failure. Released first, it
            // went round at once — a second attempt at what had failed a moment before, and a
            // second count of one failure in the run that decides when the despill may take the slot.
            // And the release whatever the failure's bookkeeping does: OnSwapFailed throws nothing
            // now, but it once did — its retry's closure was allocated before its try — and a throw
            // here left the swap lock held for good: no swap, spill end, despill or merge ever again,
            // every request answered 503 until a restart, and shutdown without its final flush.
            try { if (swapFailed) OnSwapFailed(); }
            finally { if (!lockReleased) ReleaseFlushLock(); }
        }

        if (oldHot is null) return; // hot tier was empty — nothing swapped (no slot taken)

        // ── HEAVY PHASE — parallel, bounded by _flushConcurrency. Builds the page index,
        //    compresses and writes the cold segment. Runs off the
        //    swap lock so several segments persist at once on otherwise idle cores. The
        //    back-pressure slot (taken at swap) is held until the tier is fully persisted,
        //    and so is the heavy-phase count; a retry that takes the slot over takes both.
        bool slotTransferred = false;
        try
        {
            // Nobody writes to the old WAL any more (writers see the new _wal) — close its
            // handles before the flush so File.Delete below succeeds afterwards. Inside the
            // try, so a WAL that throws on close still hands back the slot and the count.
            oldWal?.Dispose();
            NoteKeptFlushFailures(oldWal);   // its last fsyncs: it is not ticked again (round-6 review)

            bool permit = false;
            try
            {
                ct.ThrowIfCancellationRequested();
                // Never queued in it (OwnerPoll; round-5 M-B). The final flush waits only until its deadline (ultra
                // review #7): it polled with none, and with a token nothing cancelled, so a permit another heavy phase
                // held past the shutdown budget — a slow disk, a large tier — held DisposeAsync for good, and the
                // service's stop timed out.
                for (int pause = 1; !(permit = _flushConcurrency.Wait(0)) && (!finalFlush || Environment.TickCount64 < waitDeadline); )
                    await OwnerPoll(_flushConcurrency, ref pause, finalFlush ? waitDeadline : 0, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Out of memory waiting for the permit, the tier unread: a retry flushes it (and owns the
                // slot and the count from here). It used to stay listed, unflushed, until shutdown.
                //
                // And when no retry can start, the slot and the count go back HERE (ultra review #3). This
                // catch runs on every road; the finally below does not when the pause's continuation could
                // not be registered (round 7): that skips it, and the slot and the count were held for good —
                // one slot fewer, and shutdown waited its whole budget for a heavy phase that would never end.
                if (!HandFailedFlushToRetry(ex, oldHot, oldWalPath, reservedSegId)) GiveBackSlot(endHeavyPhase: true, oldHot);
                slotTransferred = true;   // given up either way, by the retry or just now: not the finally's
                return;
            }
            if (!permit)
            {
                // The final flush's budget ran out with no permit. Its tier stays listed and unread, its WAL on disk
                // for the next start's replay; the slot and the count go back (the finally below), so shutdown frees
                // it: nothing reads it.
                try
                {
                    _logger.LogWarning(
                        "Final hot-tier flush skipped: no heavy-phase permit came free within the shutdown budget — " +
                        "the WAL replays the tier on the next start");
                }
                catch (Exception) { /* the line is lost */ }
                return;
            }
            // The flush runs in this frame (FlushTierByLevel): a throw here is the flush's own, and nothing of it
            // runs on — the tier goes to a retry. The flush was awaited, and a registration of that await's
            // continuation that ran out of memory threw here with the flush running on and the finally that gave
            // the permit back skipped — c42b5d4's filter let that throw out of the method — so the permit never
            // came back, and at width 1 no flush, despill or merge ran again (R6-M6). It goes back by plain code
            // and in the catches now, not in a finally: the compiler guards EVERY finally of an async method with
            // its state, one whose try holds no await too, and one left after a catch that took such a throw is
            // skipped until a suspension resumes (round 7; ReleaseHeavyPermit never throws).
            List<SegmentInfo> written;
            try { written = FlushTierByLevel(oldHot, reservedSegId, ct); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                slotTransferred = HandFailedFlushToRetry(ex, oldHot, oldWalPath, reservedSegId);   // never throws
                ReleaseHeavyPermit();
                return;
            }
            catch
            {
                ReleaseHeavyPermit();
                throw;
            }
            ReleaseHeavyPermit();

            // Published all or nothing (PublishFlushedTier): one that failed registered nothing, and its
            // tier goes to a retry as a failed flush's does. Left to the finally, the tier stayed listed
            // until shutdown beside whatever the failed registration had got in.
            try { PublishFlushedTier(written, oldHot, oldWalPath, reservedSegId); }
            catch (Exception ex) { slotTransferred = HandFailedFlushToRetry(ex, oldHot, oldWalPath, reservedSegId); }
        }
        finally
        {
            if (!slotTransferred)
                GiveBackSlot(endHeavyPhase: true, oldHot);
        }
    }

    /// <summary>
    /// Whether <paramref name="tier"/> may be frozen beside the frozen tiers' text of their events' own
    /// (<see cref="_frozenTextBytes"/>): yes when it holds none, when they hold none, or when both fit
    /// <see cref="_frozenTextBudgetBytes"/>.
    /// </summary>
    private bool FrozenTextHasRoomFor(HotTierSegment tier) => FrozenTextHasRoomFor(tier.ManagedBytes);

    /// <summary>As <see cref="FrozenTextHasRoomFor(HotTierSegment)"/>, for <paramref name="adding"/> bytes of a tier's own text.</summary>
    private bool FrozenTextHasRoomFor(long adding)
    {
        if (adding <= 0) return true;
        long frozen = Volatile.Read(ref _frozenTextBytes);
        return frozen == 0 || frozen + adding <= _frozenTextBudgetBytes;
    }

    /// <summary>Counts a tier just frozen against the frozen tiers' text, on the tier as well. Never throws.</summary>
    private void ChargeFrozenText(HotTierSegment tier) => ChargeFrozenText(tier, tier.ManagedBytes);

    /// <summary>
    /// Counts <paramref name="bytes"/> of <paramref name="tier"/>'s own text against the frozen tiers' — a despilled tier's,
    /// which the tier does not count itself (R5-M11) — on the tier as well, so its slot gives it back. Never throws.
    /// </summary>
    private void ChargeFrozenText(HotTierSegment tier, long bytes)
    {
        if (bytes <= 0) return;
        tier.ChargeFrozenText(bytes);
        Interlocked.Add(ref _frozenTextBytes, bytes);
    }

    /// <summary>
    /// A swapped tier whose flush — or whose publishing — failed goes to a background retry, which
    /// takes its slot and heavy-phase count over. True when it did; false when no retry could be
    /// started, and the caller still owns all three. Never throws.
    ///
    /// <para>A failed flush used to be TERMINAL: the tier stayed frozen in RAM with no retry for the
    /// life of the process, while its back-pressure slot was released — so under a full disk the
    /// engine leaked one native tier per interval, unboundedly, precisely when a log store must ride
    /// the pressure out. The retry (bounded RAM: slot exhaustion skips further swaps → spill, or
    /// ingest waits) re-attempts until the disk recovers or the engine shuts down — in which case the
    /// tier's WAL replays it on the next start. Nothing in here may throw past the hand-over: the line
    /// below used to be unguarded, and a throw from it left the tier listed and never flushed while
    /// the caller gave its slot and heavy phase back.</para>
    /// </summary>
    private bool HandFailedFlushToRetry(Exception ex, HotTierSegment oldHot, string? oldWalPath, ulong reservedSegId)
    {
        try
        {
            _logger.LogError(ex,
                "Segment flush failed — tier stays frozen and queryable; retrying in background every {Delay}s",
                FlushRetryDelay.TotalSeconds);
        }
        catch (Exception) { /* the line is lost; the hand-over below is not */ }
        if (TryScheduleFlushRetry(oldHot, oldWalPath, reservedSegId)) return true;

        // No retry could be started (out of memory): the tier stays listed, and queries go on serving
        // it, until shutdown frees it — under the kept tiers' cap (round-6 review R6-M7), past which it is
        // let go, unlisted and retired, its events unserved until then; its WAL stays on disk either way
        // and the next start replays it, skipping the levels the failed attempt got out. Its slot and heavy
        // phase go back — holding them for a tier nothing will flush would wedge ingest behind it.
        bool kept = TryKeepTier();
        if (!kept) LetGoOfTier(oldHot);
        try
        {
            if (kept)
                _logger.LogError(
                    "No flush retry could be started for block {Block}: its tier stays in memory, queryable, " +
                    "until shutdown, and its WAL replays it at the next start", reservedSegId);
            else
                _logger.LogError(
                    "No flush retry could be started for block {Block}: with the most tiers kept in memory so already, its " +
                    "tier is let go — its events are unserved until the next start replays its WAL", reservedSegId);
        }
        catch (Exception) { /* the line is lost */ }
        return false;
    }

    /// <summary>
    /// Frees a successor the swap built and did not install: no writer and no reader ever saw it.
    /// Never throws — it runs in the catch that gives the slot back.
    /// </summary>
    private void DiscardSuccessor(WriteState successor)
    {
        try { successor.Hot.Dispose(); }
        catch (Exception) { /* its native memory is lost; the slot still goes back */ }
        try { successor.Wal?.Delete(); }
        catch (Exception) { /* an empty WAL the next start deletes */ }
    }

    /// <summary>
    /// 1 while a swap a write asked for (<see cref="ScheduleFlush"/>) may be waiting on
    /// <see cref="_flushLock"/>'s holder: set by the request before it tries the lock, cleared by
    /// the swap that takes the lock, and turned into a fresh request by
    /// <see cref="ReleaseFlushLock"/> when it is still set there.
    /// </summary>
    private int _swapRequested;

    /// <summary>Test hook: a write's request for a swap is waiting on <see cref="_flushLock"/>'s holder.</summary>
    internal bool SwapRequestedForTest => Volatile.Read(ref _swapRequested) != 0;

    /// <summary>Failed swaps in a row, as the last failure counted them (<see cref="_swapFailures"/>).</summary>
    internal int SwapFailuresInARowForTest => Volatile.Read(ref _swapFailures);

    /// <summary>Whether a run's clock is stopped (<see cref="_swapsUntriableSince"/>).</summary>
    internal bool SwapRunClockStoppedForTest
    {
        get { lock (_swapRunLock) return _swapsUntriableSince != 0; }
    }

    // ── A swap that fails ─────────────────────────────────────────────────────
    //
    // The successor's WAL could not be created (an NTFS volume too full for the next 64 MB file),
    // or its tier not allocated. Nothing was swapped and the slot went back — and that used to be
    // all: nothing asked for the swap again but a writer that came back to find the tier still
    // refusing, the despill went on yielding its slot to the live tier for as long as the tier
    // refused, and a spill that the failed swap was to end went on beside an idle slot. With the
    // writers gone (answered 503), the backlog that would have freed the disk was never despilled.

    /// <summary><see cref="Environment.TickCount64"/> of the last swap that failed; 0 once one installs, or a slot comes free.</summary>
    private long _swapFailedAt;

    /// <summary><see cref="Environment.TickCount64"/> before which a write's request does not try a swap again; 0 for none.</summary>
    private long _swapRetryAt;

    /// <summary>1 while the retry a failed swap asked for is waiting to ask (<see cref="OnSwapFailed"/>).</summary>
    private int _swapRetryPending;

    /// <summary>The longest pause after a failed swap before it is tried again. Internal so a test can change it.</summary>
    internal TimeSpan _swapRetryDelay = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Swaps failed in a row: 0 once one installs, and counted from 1 again by a failure more than
    /// <see cref="SwapFailureStreakGapMs"/> after the one before. A slot coming free does not reset it.
    /// </summary>
    private int _swapFailures;

    /// <summary>
    /// <see cref="Environment.TickCount64"/> of the last failed swap, moved on by the time no swap could be tried
    /// since (<see cref="RestartSwapRunClockLocked"/>); nothing clears it. Under <see cref="_swapRunLock"/>.
    /// </summary>
    private long _lastSwapFailureAt;

    /// <summary>
    /// Since when a swap the writers wait on could not be tried while a run of failed swaps was live — no flush slot
    /// free, or the frozen tiers' text at its budget — as <see cref="Environment.TickCount64"/>; 0 from the next slot's
    /// release, or while no run is live. Under <see cref="_swapRunLock"/>.
    /// </summary>
    private long _swapsUntriableSince;

    /// <summary>
    /// Guards a run's clock — <see cref="_lastSwapFailureAt"/>, <see cref="_swapsUntriableSince"/> and the count's
    /// reset — across the slot's takers and givers, which hold different locks or none (a heavy phase gives its slot
    /// back off the swap lock). The slot's take and release run under it, so a release and the take that follows it
    /// are seen in order. Held for a few instructions; never across a wait.
    /// </summary>
    private readonly Lock _swapRunLock = new();

    /// <summary>
    /// How long after a failed swap the next failure still counts as one in a row: ten of the longest
    /// pauses between tries (round-4 L27), of the time a swap could have been tried — a slot free, the
    /// frozen tiers with room for a tier's text (see "A run's clock" below; round-5 L-4, round-6 review).
    /// A swap that is wanted and keeps failing is tried again
    /// within <see cref="_swapRetryDelay"/> — by its own retry, sooner by a slot coming free — so a
    /// longer silence means nothing asked for it: the failures before it were of swaps no writer was
    /// waiting on (the age loop's, an explicit flush's, whose retries find nothing to swap). Their
    /// count used to stand for good, and one transient failure hours later, the first of a busy
    /// spell, was the third "in a row": the despill took the slot at once, for a whole block, with
    /// spilling off the writers were answered 503 though the swap installed at its next try (R4-3's
    /// case again), and the hold-back started at its long end.
    ///
    /// <para>A slot coming free does not reset the count, deliberately. It says nothing of the cause —
    /// the flush that ended freed what it held, which may or may not be what the swap failed on, and
    /// the release already lets the swap try first — and the count is what carries a failure that
    /// persists across the flushes ending around it: the first failure after a release is then the
    /// third or later, and hands the slot to the backlog's despill at once, the backlog whose despill
    /// frees the disk the swap fails on (M4). Reset there, a run of flushes ending would hold that
    /// despill back after each of them.</para>
    /// </summary>
    private long SwapFailureStreakGapMs => 10 * (long)_swapRetryDelay.TotalMilliseconds;

    /// <summary>Failed swaps in a row after which the despill takes a free slot even with no spill to take the writers.</summary>
    private const int SwapFailuresBeforeDespillTakesTheSlot = 3;

    // ── A run's clock (round-5 review L-4; round-6 review) ────────────────────
    //
    // The gap that ends a run (SwapFailureStreakGapMs) counts the time a swap could have been tried: a slot was free,
    // and the frozen tiers had room for a tier's text. Not the time a despill or a flush held the last slot — a
    // despill longer than the gap restarted the count at the first failure after it, and the despill then yielded
    // the slot again (the "a release does not reset" decision, undone; L-4) — nor the time the text budget held the
    // swaps. L-4 kept the run's clock going by stamping the last failure anew whenever a swap the writers waited on
    // found no slot: a run that had already aged out with a slot free was revived by that stamp, and the first
    // failure after it was the third "in a row" (round-4 L27's stale count, back: the despill took the slot for a
    // whole block while the writers, spilling off, waited out BackPressureWait). The clock stops instead when a swap
    // the writers wait on (SwapWanted) finds no slot, or the text budget full, while a run is live, and starts again
    // — the last failure moved on by the time it stood — when a slot comes back. Stopping it never revives a run: the
    // time before the stop still counts. It stopped at every take of the last slot, wanted or not, and so a run of
    // failures nobody waited on did not age through a quiet spell spent under a despill (round-6 review: L27's stale
    // count, back). A failure leaves a stop as it is (OnSwapFailed).

    /// <summary>
    /// Takes a flush slot if one is free — never queued (round-5 M-B). Under the run's lock, so a release and the take
    /// that follows it are seen in order. The take of the last slot no longer stops a run's clock: the swap the writers
    /// wait on that then finds none does (see "A run's clock").
    /// </summary>
    private bool TryTakeFlushSlot()
    {
        lock (_swapRunLock) return _flushSlots.Wait(0);
    }

    /// <summary>
    /// Gives a flush slot back, starting a stopped run's clock again first (<see cref="RestartSwapRunClockLocked"/>).
    /// Never throws: it ends the finally blocks and catches that own the slot.
    /// </summary>
    private void ReleaseFlushSlot()
    {
        // The lock's enter can throw — a Lock's first contended enter allocates its wait — and this must not (round-6
        // review, the LOW on d9abd2f's audit): without the lock the clock's restart is lost, and the slot goes back.
        bool locked = false;
        try
        {
            try
            {
                _releaseSlotLockForTest?.Invoke();
                _swapRunLock.Enter();
                locked = true;
            }
            catch (Exception) { /* below, without the clock */ }
            if (locked) RestartSwapRunClockLocked();
            try { _flushSlots.Release(); }
            catch (Exception) { /* ObjectDisposedException; or out of memory waking a waiter, which has the slot */ }
        }
        finally { if (locked) _swapRunLock.Exit(); }
    }

    /// <summary>Test seam: runs as a slot's release enters the run's lock; throwing from it is that enter running out of memory.</summary>
    internal Action? _releaseSlotLockForTest;

    /// <summary>
    /// A swap the writers wait on found no slot, or the frozen tiers' text at its budget, and was not tried: a live run's
    /// clock stops until a slot (with its text) comes back. Never throws: a Lock's first contended enter allocates its
    /// wait, and the swap goes on to its spill; the clock then runs on, which only ages a run.
    /// </summary>
    private void StopSwapRunClock()
    {
        try
        {
            lock (_swapRunLock) StopSwapRunClockLocked();
        }
        catch (Exception) { /* the clock runs on */ }
    }

    /// <summary>Stops a live run's clock now, unless it is stopped already. Under <see cref="_swapRunLock"/>.</summary>
    private void StopSwapRunClockLocked()
    {
        long now = Environment.TickCount64;
        if (_swapsUntriableSince == 0 && Volatile.Read(ref _swapFailures) > 0 && now - _lastSwapFailureAt <= SwapFailureStreakGapMs)
            _swapsUntriableSince = now;
    }

    /// <summary>Starts a stopped run's clock again: the last failure is moved on by the time it stood. Under <see cref="_swapRunLock"/>.</summary>
    private void RestartSwapRunClockLocked()
    {
        long since = _swapsUntriableSince;
        if (since == 0) return;
        _swapsUntriableSince  = 0;
        _lastSwapFailureAt   += Environment.TickCount64 - since;
    }

    /// <summary>
    /// The despill may take a free slot from a live tier whose swap cannot install (see
    /// RunDespillLoopAsync): the last swap attempt failed, no slot has come free since — and either
    /// the failures persist (<see cref="SwapFailuresBeforeDespillTakesTheSlot"/> in a row), or a
    /// spill can take the writers meanwhile (<see cref="SpillCanTakeTheWriters"/>). It used to take
    /// the slot at the first failure, for a whole block: one transient failure, and with spilling off
    /// the writers were answered 503 while the swap would have installed at its next try.
    /// </summary>
    private bool SwapFailing =>
        Volatile.Read(ref _swapFailedAt) != 0
        && (Volatile.Read(ref _swapFailures) >= SwapFailuresBeforeDespillTakesTheSlot || SpillCanTakeTheWriters);

    /// <summary>
    /// The pause after the <paramref name="failures"/>-th failed swap in a row: from the writers'
    /// re-check interval, doubling, up to <see cref="_swapRetryDelay"/>. It was a fixed second from
    /// the first failure, which held a transient one's writers back that long.
    /// </summary>
    private long SwapRetryDelayMs(int failures) =>
        Math.Min((long)_roomRecheckMs << Math.Clamp(failures - 1, 0, 16), (long)_swapRetryDelay.TotalMilliseconds);

    /// <summary>Whether a write's request for a swap is held back after a failure (see TryFlushAsync).</summary>
    private bool SwapBackingOff()
    {
        long at = Volatile.Read(ref _swapRetryAt);
        return at != 0 && Environment.TickCount64 < at;
    }

    /// <summary>
    /// A swap failed before it installed anything; called with the swap lock still held, by the
    /// finally that releases it. Asks for the swap again itself, after <see cref="SwapRetryDelayMs"/>
    /// — one retry waiting at a time — and wakes the despill, which may now take the slot the swap
    /// could not use. Never throws, and allocates nothing outside its try: the retry's closure is
    /// built in <see cref="StartSwapRetry"/>. Captured by a lambda here, the delay was hoisted into a
    /// closure allocated on entry, before any of this ran, and an out-of-memory there left the swap
    /// lock held for good.
    /// </summary>
    private void OnSwapFailed()
    {
        try
        {
            _onSwapFailedForTest?.Invoke();
            long now = Environment.TickCount64;
            long delay;
            lock (_swapRunLock)
            {
                // A stopped clock stays stopped (round-6 review): only a slot coming back starts it again. This failure
                // restarted it, and a slot the despill took between this swap's release and here was then held with the
                // clock running — L-4's hole. The time it stood is left out of the gap all the same, and the stop is
                // moved on to this failure, which is the run's last now.
                long since = _swapsUntriableSince;
                long last  = since == 0 ? _lastSwapFailureAt : _lastSwapFailureAt + (now - since);
                if (now - last > SwapFailureStreakGapMs) Volatile.Write(ref _swapFailures, 0);   // not in a row
                _lastSwapFailureAt = now;
                if (since != 0) _swapsUntriableSince = now;
                delay = SwapRetryDelayMs(Interlocked.Increment(ref _swapFailures));
            }
            Volatile.Write(ref _swapFailedAt, Math.Max(1, now));
            Volatile.Write(ref _swapRetryAt, now + delay);
            if (Interlocked.Exchange(ref _swapRetryPending, 1) == 0)
            {
                try { StartSwapRetry(delay); }
                catch (Exception)
                {
                    // No retry of its own: the writers' requests, a released slot and the age loop
                    // still ask, and the hold-back above lets them once its time is up.
                    Volatile.Write(ref _swapRetryPending, 0);
                }
            }
        }
        catch (Exception) { /* the bookkeeping is lost; the swap lock is released all the same */ }
        WakeDespill();
    }

    /// <summary>
    /// Starts the retry a failed swap asks for, <paramref name="delay"/> ms from now. Its own method
    /// so the closure over the delay is allocated in here, inside <see cref="OnSwapFailed"/>'s try.
    /// </summary>
    private void StartSwapRetry(long delay)
    {
        _swapRetryClosureForTest?.Invoke();
        var t = Task.Run(async () =>
        {
            try { await Task.Delay(TimeSpan.FromMilliseconds(delay), _cts.Token).ConfigureAwait(false); }
            catch (Exception) { Volatile.Write(ref _swapRetryPending, 0); return; }   // shutdown
            Volatile.Write(ref _swapRetryPending, 0);
            // The wait is over, whatever the two clocks say: the request below is not held back.
            Volatile.Write(ref _swapRetryAt, 0);
            ScheduleFlush();
        });
        _inFlightFlushes[t] = 0;
        _ = t.ContinueWith(
            static (x, s) => ((ConcurrentDictionary<Task, byte>)s!).TryRemove(x, out _),
            _inFlightFlushes, CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    /// <summary>Test seam: runs where a failed swap's retry allocates its closure; throwing from it is that allocation failing.</summary>
    internal Action? _swapRetryClosureForTest;

    /// <summary>Test seam: runs as a failed swap's bookkeeping starts, inside its try; a test stretches the bookkeeping with it.</summary>
    internal Action? _onSwapFailedForTest;

    /// <summary>
    /// Releases <see cref="_flushLock"/> and, if a write's request for a swap found it held in the
    /// meantime, asks again — so that request is answered by the next holder, not dropped. Every
    /// holder but shutdown's (which keeps the lock) releases through here: the swap, a merge
    /// reserving its id, a despill registering its tier. Never throws: it runs in finally blocks
    /// whose callers own a flush slot or a heavy phase.
    /// </summary>
    private void ReleaseFlushLock()
    {
        _flushLock.Release();
        if (Interlocked.Exchange(ref _swapRequested, 0) == 0) return;
        try { ScheduleFlush(); }
        catch (Exception) { Volatile.Write(ref _swapRequested, 1); /* the next release asks again */ }
    }

    /// <summary>
    /// Whether the swap a write asked for still has its reason: a spill is installed (its block is
    /// full, or a slot has come free to end it), the tier has refused a write (full, wedged on a
    /// chunk, its WAL faulted) or has reached its limit. What every <see cref="ScheduleFlush"/>
    /// caller asks from; read under <see cref="_flushLock"/>.
    /// </summary>
    private static bool SwapWanted(WriteState s) =>
        s.Spill is not null || Volatile.Read(ref s.HotRefused) || s.Hot.IsFull;

    /// <summary>Ends one counted heavy phase and wakes shutdown if it was the last.</summary>
    private void EndHeavyPhase()
    {
        if (Interlocked.Decrement(ref _heavyPhases) == 0)
            Volatile.Read(ref _heavyPhasesDrained)?.TrySetResult();
    }

    /// <summary>Time left until a <see cref="Environment.TickCount64"/> deadline, never negative.</summary>
    private static TimeSpan Until(long deadline) =>
        TimeSpan.FromMilliseconds(Math.Max(0, deadline - Environment.TickCount64));

    /// <summary>
    /// Registers a persisted tier's cold segments, unlists the frozen tier, deletes its WAL
    /// (authorised by the completion marker) and retires the native memory. Shared by the
    /// normal heavy phase and the failure-retry task.
    /// </summary>
    private void PublishFlushedTier(List<SegmentInfo> written, HotTierSegment oldHot, string? oldWalPath, ulong reservedSegId)
    {
        // Register the cold segments AND drop oldHot from the frozen list atomically — under the lock,
        // and all or nothing. A registration that ran out of memory part way (a dictionary node, the
        // displaced-segment line) left the levels before it registered while its caller took the
        // throw for "not published": the flush retry's next attempt then unlinked their files as
        // leftovers — registered segments, gone from disk under the catalog. What a failed attempt
        // registered is taken back now, allocating nothing, so the throw means what its caller takes
        // it for; the entries each registration displaced (null for none) are kept here first, for
        // that. A loop, not RemoveAll(lambda): the lambda was allocated after the segments were
        // registered.
        var displaced = new SegmentInfo?[written.Count];
        lock (_frozenLock)
        {
            int registered = 0;
            try
            {
                for (; registered < written.Count; registered++)
                {
                    _beforeSegmentPublishForTest?.Invoke(written[registered]);
                    displaced[registered] = PublishLocalSegment(written[registered]);
                }
            }
            catch
            {
                for (int i = registered - 1; i >= 0; i--) UnpublishLocalSegment(written[i], displaced[i]);
                throw;
            }
            for (int i = _frozenHot.Count - 1; i >= 0; i--)
                if (ReferenceEquals(_frozenHot[i].Tier, oldHot)) _frozenHot.RemoveAt(i);
        }

        // PUBLISHED. Nothing below throws: a caller takes a throw for "not published", and the flush
        // retry then went round again — unlinking the level files just registered and flushing a
        // tier handed to be freed. Each step is best-effort and says so when it fails.
        try
        {
            long events = 0;
            foreach (var w in written) events += w.EventCount;
            _logger.LogInformation("Flushed {Segments} level segment(s), {Count} events total", written.Count, events);
        }
        catch (Exception) { /* the line is lost */ }

        foreach (var w in written)
        {
            try { SegmentFlushed?.Invoke(w); }
            catch (Exception ex)
            {
                try { _logger.LogWarning(ex, "A subscriber to SegmentFlushed failed for {File}", w.FilePath); }
                catch (Exception) { /* the line is lost */ }
            }
        }

        if (oldWalPath is not null) DeleteLogAndMarker(oldWalPath, reservedSegId);

        try { RetireHotTier(oldHot); }
        catch (Exception) { /* out of memory growing the retire list: the tier's native memory is lost, never freed under a reader */ }
    }

    /// <summary>
    /// Deletes a flushed block's log — a WAL, or a spill file — with its pool, and then its
    /// completion marker, but only once the log is gone.
    ///
    /// <para>The marker is what AUTHORISES the delete, so it outlives it: dropping it first would
    /// leave a log that recovery has to replay to find out its levels are all published. A crash in
    /// between leaves a marker with no log, which the startup sweep clears. And it outlives a delete
    /// that FAILED — a scanner holding the file on Windows, say: the marker used to go regardless,
    /// and the next start then found the log with no marker and wrote its block again, where a merge
    /// may since have taken a level into another segment — the same events twice, for good. With
    /// the marker kept, that start finds the block published and only deletes the log.</para>
    /// </summary>
    private void DeleteLogAndMarker(string logPath, ulong segId)
    {
        // Never throws: it runs after a block was published (PublishFlushedTier).
        bool gone = true;
        try { _deleteWalFile(logPath); }
        catch (Exception ex)
        {
            gone = Look(logPath) == Presence.Gone;   // a log that cannot be looked at is not gone (L-18)
            if (!gone)
                try { _logger.LogWarning(ex, "Failed to delete {Path} — its completion marker is kept, and the next start deletes both", logPath); }
                catch (Exception) { /* the line is lost; the marker is kept all the same */ }
        }
        try { _deleteWalFile(logPath + ".pool"); } catch { /* best-effort */ }
        if (gone)
            try { File.Delete(FlushMarkerPath(segId)); } catch { /* swept at startup */ }
    }

    /// <summary>Test seam: deletes a flushed block's log file and its pool. <see cref="File.Delete"/> in production.</summary>
    internal Action<string> _deleteWalFile = File.Delete;

    /// <summary>
    /// Background retry for a frozen tier whose flush failed. Owns the tier's back-pressure
    /// slot AND its heavy-phase count until the tier is persisted or the engine shuts down
    /// (then both are released and the tier's WAL replays it on the next start). Tracked in
    /// <see cref="_inFlightFlushes"/> as well, so DisposeAsync awaits it after cancelling.
    /// </summary>
    /// <param name="onPublished">
    /// Called with the segments once the retry has published the tier — how a despill's retry
    /// counts its events and takes its block out of the spill queue. It used to do neither.
    /// </param>
    /// <param name="publishedLevels">
    /// A despill's levels an earlier run published (see <c>FlushTierByLevelAsync</c>): kept on disk
    /// and not written again. The retry used to unlink them as leftovers and rewrite every level.
    /// </param>
    /// <param name="onAbandoned">
    /// Called, at most once, if the retry ends without giving its owners back itself — it could not be
    /// queued, or one of its suspensions ran out of memory (its box at the first; the registration of its
    /// continuation at a later one, round 7), which skips its finally — before the slot and the count go
    /// back: how a despill's retry gives its tier up and queues its block again, as the despill does when
    /// no retry starts. Nothing of the retry runs then (see <c>FlushRetryOwners</c>). A swap's tier stays
    /// listed, served, until shutdown frees it, and its WAL replays it at the next start.
    /// </param>
    /// <returns>
    /// True once the retry is handed the tier: from then on it — or, if it ends without giving them
    /// back, its continuation — owns the tier, its slot and its heavy-phase count, and nothing here
    /// throws. False when nothing was handed over (out of memory before the start): nothing of it
    /// runs, and the caller still owns all three — exactly one of the two gives them up. Never throws.
    /// </returns>
    private bool TryScheduleFlushRetry(HotTierSegment oldHot, string? oldWalPath, ulong reservedSegId,
                                       Action<List<SegmentInfo>>? onPublished = null, byte publishedLevels = 0,
                                       Action? onAbandoned = null)
    {
        // Everything the retry needs is allocated BEFORE it starts: its task, the promise DisposeAsync
        // awaits, its owners and the continuation that gives them back if the retry cannot (and
        // forgets it), and its entry in _inFlightFlushes. Task.Run allocated its promise after
        // queueing the work, and the bookkeeping came after that: an out-of-memory there reached the
        // caller as "not started" while the retry was running, and the caller freed the tier the
        // retry went on to flush.
        Task<Task> start;
        Task?      retry = null;
        try
        {
            _beforeFlushRetryStartForTest?.Invoke();
            var owners = new FlushRetryOwners(this, reservedSegId, onAbandoned, oldHot);
            start = NewFlushRetryTask(oldHot, oldWalPath, reservedSegId, onPublished, publishedLevels, owners);
            retry = start.Unwrap();
            _ = retry.ContinueWith(
                static (x, s) => ((FlushRetryOwners)s!).RetryEnded(x),
                owners, CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            _inFlightFlushes[retry] = 0;
        }
        catch (Exception)
        {
            // Not started. An entry the dictionary took before it threw must not outlive this:
            // DisposeAsync awaits every entry, and this one would never complete.
            if (retry is not null) _inFlightFlushes.TryRemove(retry, out _);
            return false;
        }

        // The hand-over. From here the retry owns the tier, its slot and its count — or, when it ends
        // without giving them back, the continuation above does. Start throws only when the work could
        // not be queued: the task is then faulted and never runs, and its continuation, run as the
        // fault completes it, has already given the owners back (onAbandoned) — so that is handed over
        // too. It used to be the caller's to give up as well, and with the continuation that was twice.
        try { start.Start(_flushRetrySchedulerForTest ?? TaskScheduler.Default); }
        catch (Exception)
        {
            if (!start.IsCompleted)
            {
                // Not even faulted (out of memory recording why it was not queued): it never runs and
                // its continuation never comes, so the owners are still the caller's.
                _inFlightFlushes.TryRemove(retry, out _);
                return false;
            }
        }

        // Anything here runs after the hand-over and must not undo it.
        try { _afterFlushRetryStartForTest?.Invoke(); }
        catch (Exception) { /* the retry has the tier, its slot and its count */ }
        return true;
    }

    /// <summary>Test seam: runs before a flush retry is set up; throwing from it is a retry that could not be started.</summary>
    internal Action? _beforeFlushRetryStartForTest;

    /// <summary>
    /// Test seam: runs right after a flush retry has started, where Task.Run's promise and the
    /// bookkeeping used to allocate; throwing from it must not undo the hand-over.
    /// </summary>
    internal Action? _afterFlushRetryStartForTest;

    /// <summary>Test seam: the scheduler a flush retry is started on; one that refuses the task is a start that failed.</summary>
    internal TaskScheduler? _flushRetrySchedulerForTest;

    /// <summary>Test seam: runs as a flush retry begins an attempt, before it touches the tier.</summary>
    internal Action? _beforeFlushRetryAttemptForTest;

    /// <summary>
    /// The retry's task, not started. Its own method so the closure over the arguments is allocated
    /// in here, inside the caller's try — captured by a lambda in the caller, they were allocated
    /// on entry, before any of its code ran.
    /// </summary>
    private Task<Task> NewFlushRetryTask(HotTierSegment oldHot, string? oldWalPath, ulong reservedSegId,
                                         Action<List<SegmentInfo>>? onPublished, byte publishedLevels,
                                         FlushRetryOwners owners) =>
        new(() => FlushRetryLoopAsync(oldHot, oldWalPath, reservedSegId, onPublished, publishedLevels, owners));

    /// <summary>
    /// What a started flush retry owns — its tier's flush slot and heavy-phase count — given back
    /// exactly once: by the retry itself as it ends, or, when it ended without, by the continuation
    /// that sees the retry's task end (registered before the retry started). The retry's finally does
    /// not run when one of its suspensions runs out of memory — the first, where its state machine is
    /// boxed, or a later one, whose continuation's registration fails (round 7): the compiler guards it
    /// with the state the suspension has already set. The slot and the count were then held for good,
    /// and the tier never flushed.
    ///
    /// <para>A retry that ended that way has nothing of it running (round 7): the attempt's flush runs
    /// in the loop's own frame, so its suspensions are pauses — the wait before an attempt, the wait for
    /// the permit — and no flush runs across one. c42b5d4's audit, and 788264c's, said the opposite road
    /// left the phase counted; it did not: the loop awaited its attempt's flush, a registration that
    /// failed there ended it with the flush running on, and this gave the slot, the count and the text
    /// back and gave a despill's tier up under the flush (round-6 review R6-H3).</para>
    /// </summary>
    private sealed class FlushRetryOwners(StorageEngine engine, ulong block, Action? onAbandoned, HotTierSegment tier)
    {
        private int _givenBack;

        /// <summary>The retry's finally: it ended — published, or shut down — and gives them back.</summary>
        internal void GiveBack()
        {
            if (Interlocked.Exchange(ref _givenBack, 1) == 0) engine.ReleaseFlushRetryOwners(tier);
        }

        /// <summary>The retry's task ended. Never throws: it runs as that task's continuation.</summary>
        internal void RetryEnded(Task retry)
        {
            try { engine._inFlightFlushes.TryRemove(retry, out _); }
            catch (Exception) { /* DisposeAsync's wait for it is bounded */ }
            if (Interlocked.Exchange(ref _givenBack, 1) != 0) return;
            // Ended without giving them back: nothing of it runs now, so its tier is given up as when
            // no retry starts — a swap's left listed until shutdown (its WAL replays it), a despill's
            // unlisted and its block queued again (onAbandoned).
            try { engine._logger.LogError("The flush retry of block {Block} ended without finishing; its slot is given back", block); }
            catch (Exception) { /* the line is lost */ }
            try { onAbandoned?.Invoke(); }
            catch (Exception) { /* each step of it is guarded */ }
            // A swap's tier is kept under the kept tiers' cap, or let go past it (round-6 review R6-M7; its WAL replays it).
            if (onAbandoned is null && !engine.TryKeepTier()) engine.LetGoOfTier(tier);
            engine.ReleaseFlushRetryOwners(tier);
        }
    }

    // ── Waiting for an owner semaphore (round-5 review M-B) ────────────────────
    //
    // SemaphoreSlim.WaitAsync with a token or a timeout links its waiter into the semaphore's queue and
    // only then allocates — WaitUntilCountOrTimeoutAsync's box, the registration, the timer, the
    // promise. An out of memory there faulted the wait with its waiter still queued, and the next
    // Release granted the permit, or the swap lock, to that waiter, which nobody would ever give back:
    // with one heavy-phase permit no flush, merge or despill ran again; with the swap lock no swap, and
    // every request was answered 503 until a restart. The owner semaphores (_flushLock, _flushSlots,
    // _flushConcurrency) are never waited on that way. A contended take tries Wait(0), which never
    // queues, and pauses between tries with a Task.Delay, whose allocations own nothing: an out of
    // memory there is a failed wait and no more. The pause carries the cancellation and the deadline.
    // (WaitAsync with neither returns its queued waiter itself, allocating nothing after the link, but
    // a cancellation or a deadline would still need a way to take a waiter out of the queue.)
    //
    // The cost, stated (round-6 review). The waiters are not ordered, and the order is against the one that has
    // waited longest: a taker that comes as the semaphore is let go takes it with its first try, while a poller's
    // next try is up to a pause away. Under a stream of takers each arriving within a timer tick of the release
    // before it — fresh heavy phases under sustained overload on a width-1 host — a merge or the oldest tier's
    // heavy phase polling for the permit is passed by every one of them until the stream breaks (a synthetic
    // chain of 200 ms holders, successors 1-8 ms after each release: passed by 25 of 25 in 4-5 trials of 6, at
    // an 8 ms pause as at 16 — the pause below does not change it;
    // the round-5 review measured merges about halving on such a host, with no cost in throughput, 503s,
    // shutdown or idle CPU). And a contended take is up to a pause late: Windows rounds every pause up to its
    // 15.6 ms timer tick, so a pause of 16 ms was two ticks (31 ms measured, p50 and max alike), 8 ms is one
    // (16 ms) — hence OwnerPollMaxMs; elsewhere the timer is ~1 ms, and a waiter polls at most 125 times a
    // second, one Task.Delay each. A ticket would order the waiters, but one that dies with its turn — an out
    // of memory at its pause — would hold every waiter behind it: M-B's failure, which polling rules out.

    /// <summary>
    /// The longest pause between two tries at an owner semaphore: under one tick of the Windows timer (15.6 ms),
    /// which rounds a pause up to a whole tick — at 16 ms two (round-6 review).
    /// </summary>
    private const int OwnerPollMaxMs = 8;

    /// <summary>
    /// The pause before the next try at <paramref name="semaphore"/>: <paramref name="pauseMs"/>, which
    /// doubles up to <see cref="OwnerPollMaxMs"/>, cut to <paramref name="deadline"/>
    /// (<see cref="Environment.TickCount64"/>; 0 for none). Not an async method: the caller awaits the
    /// delay itself and takes the semaphore in its own frame, so nothing takes it on behalf of a caller
    /// whose await has failed.
    /// </summary>
    private Task OwnerPoll(SemaphoreSlim semaphore, ref int pauseMs, long deadline, CancellationToken ct)
    {
        _beforeOwnerPollForTest?.Invoke(semaphore);
        int pause = NextOwnerPollPause(ref pauseMs);
        if (deadline != 0) pause = (int)Math.Clamp(deadline - Environment.TickCount64, 0, pause);
        return Task.Delay(pause, ct);
    }

    /// <summary>The pause before a contended take's next try, from 1 ms, and the one after it: doubled, up to <see cref="OwnerPollMaxMs"/>.</summary>
    internal static int NextOwnerPollPause(ref int pauseMs)
    {
        int pause = pauseMs;
        pauseMs = Math.Min(2 * pause, OwnerPollMaxMs);
        return pause;
    }

    /// <summary>
    /// Test seam: runs before each pause of a contended take of an owner semaphore, with the semaphore;
    /// throwing from it is an out of memory while waiting for it.
    /// </summary>
    internal Action<SemaphoreSlim>? _beforeOwnerPollForTest;

    /// <summary>
    /// Test hook: on the calling thread, whether it holds the writer lock or the frozen-tier list's, and whether the swap
    /// lock (a semaphore, held by no thread in particular) is taken — what a flush in its owner's frame must find (round 7).
    /// </summary>
    internal (bool WriterLockHeld, bool FrozenLockHeld, bool SwapLockTaken) LocksAsSeenHereForTest =>
        (_writerLock.IsHeldByCurrentThread, Monitor.IsEntered(_frozenLock), _flushLock.CurrentCount == 0);

    /// <summary>Test hooks: the owner semaphores, for a seam to tell apart and a test to count.</summary>
    internal SemaphoreSlim FlushLockForTest        => _flushLock;
    internal SemaphoreSlim FlushConcurrencyForTest => _flushConcurrency;
    internal SemaphoreSlim FlushSlotsForTest       => _flushSlots;

    /// <summary>Gives a flush retry's slot, its tier's frozen text and its heavy-phase count back. Never throws.</summary>
    private void ReleaseFlushRetryOwners(HotTierSegment tier) => GiveBackSlot(endHeavyPhase: true, tier);

    /// <summary>
    /// Gives a heavy-phase permit (<see cref="_flushConcurrency"/>) back. Never throws: a release that
    /// fails waking a parked waiter has handed that waiter the permit, and a throw out of the finally
    /// it ends skipped the publish or the slot's release after it.
    /// </summary>
    private void ReleaseHeavyPermit()
    {
        try { _flushConcurrency.Release(); }
        catch (Exception) { /* the waiter has it */ }
    }

    /// <summary>
    /// Gives a flush slot back — and the heavy-phase count with it when <paramref name="endHeavyPhase"/>,
    /// and the frozen text <paramref name="tier"/> was charged with at its swap, or as its despill listed
    /// it (round-6 R5-M11) — then says the slot is free. Each step on its own: the slot's release
    /// allocates when it wakes a parked async waiter, and a throw from it skipped the count's end,
    /// which shutdown then waited for its whole budget. The text goes first, so the swap the free slot
    /// asks for finds it gone. Never throws; it ends the finally blocks that own all three.
    /// </summary>
    private void GiveBackSlot(bool endHeavyPhase, HotTierSegment? tier = null)
    {
        if (tier is not null)
        {
            long text = tier.TakeFrozenTextCharge();
            if (text != 0) Interlocked.Add(ref _frozenTextBytes, -text);
        }
        ReleaseFlushSlot();   // and a run's clock, stopped while no swap could be tried, goes on (L-4; round-6 review)
        if (endHeavyPhase)
        {
            try { EndHeavyPhase(); }
            catch (Exception) { /* the count fell; only shutdown's wake is lost, and its wait is bounded */ }
        }
        OnFlushSlotReleased();
    }

    /// <summary>The flush retry itself (see <see cref="TryScheduleFlushRetry"/>).</summary>
    [System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(OwnerTaskMethodBuilder))]
    private async Task FlushRetryLoopAsync(HotTierSegment oldHot, string? oldWalPath, ulong reservedSegId,
                                           Action<List<SegmentInfo>>? onPublished, byte publishedLevels,
                                           FlushRetryOwners owners)
    {
        try
        {
            while (true)
            {
                await Task.Delay(_flushRetryDelay, _cts.Token).ConfigureAwait(false);
                List<SegmentInfo> written;
                try
                {
                    _beforeFlushRetryAttemptForTest?.Invoke();
                    _cts.Token.ThrowIfCancellationRequested();
                    for (int pause = 1; !_flushConcurrency.Wait(0); )   // never queued in it (OwnerPoll; round-5 M-B)
                        await OwnerPoll(_flushConcurrency, ref pause, 0, _cts.Token).ConfigureAwait(false);
                    try
                    {
                        // The failed attempt may have MOVED some level files into place
                        // without registering them (the publish block never ran, so no
                        // query, merge or replication can hold them). Delete the
                        // leftovers and rewrite the whole block — simpler to prove
                        // correct than resuming, and the block's ids are reserved to
                        // this WAL so nothing else can have produced these files. Save
                        // a despill's levels an EARLIER run published: those are
                        // registered segments, and are kept and not rewritten.
                        DeleteUnpublishedLevelFiles(reservedSegId, publishedLevels);
                        // In this frame, not awaited (see FlushTierByLevel): when an attempt ends, nothing of it runs.
                        written = FlushTierByLevel(oldHot, reservedSegId, _cts.Token, publishedLevels: publishedLevels);
                    }
                    catch
                    {
                        ReleaseHeavyPermit();
                        throw;
                    }
                    // By plain code and the catch, as at every heavy phase's end (R6-M6; see TryFlushAsync's): a finally
                    // is guarded by the compiler's state, which an attempt that caught a failed registration leaves set
                    // until a suspension resumes — or until the loop re-enters this attempt's try, whose dispatch resumes
                    // the failed wait (round 7). Plain code does not depend on which.
                    ReleaseHeavyPermit();

                    PublishFlushedTier(written, oldHot, oldWalPath, reservedSegId);
                }
                catch (OperationCanceledException) { throw; }
                // The attempt failed, and nothing of it runs on: its flush ran in this frame. It was awaited, and a
                // registration of that await's continuation that ran out of memory left it running: the next attempt
                // voided the marker and unlinked the levels it was writing (21eb088's LOW), and c42b5d4's filter,
                // which let such a throw out of the loop, handed the loop's end to RetryEnded with every finally
                // skipped — the slot, the count and the text given back, and a despill's tier freed, its levels
                // unlinked and its block queued again, all under the running flush (round-6 review R6-H3; c42b5d4's
                // audit and 788264c said the phase stayed counted: it did not).
                catch (Exception ex)
                {
                    try
                    {
                        _logger.LogError(ex,
                            "Frozen-tier flush retry failed for block {Block} — next attempt in {Delay}s",
                            reservedSegId, FlushRetryDelay.TotalSeconds);
                    }
                    catch (Exception) { /* the line is lost; the next attempt is not */ }
                    continue;
                }

                // Published: the block is registered and the tier retired. Nothing from here goes
                // round again — the success line used to sit inside the attempt, and a throw from it
                // sent the loop into a second attempt, which unlinked the level files just
                // published (registered segments) and flushed a tier already handed to be freed.
                try { _logger.LogInformation("Frozen-tier flush retry succeeded for block {Block}", reservedSegId); }
                catch (Exception) { /* the line is lost */ }
                try { onPublished?.Invoke(written); }
                catch (Exception ex)
                {
                    try { _logger.LogWarning(ex, "Bookkeeping after the retry of block {Block} failed", reservedSegId); }
                    catch (Exception) { /* the line is lost */ }
                }
                // Given back here, by plain code, and in the catches below; the finally only backs them up (round 7).
                // An attempt whose pause for the permit failed at its registration is caught above, and the loop goes
                // round with the compiler's state still that suspension's: a finally is skipped until a suspension
                // resumes, or until the next attempt's try resets the state as it re-enters (its dispatch resumes the
                // failed wait). Had neither happened, the loop would have returned through a skipped finally, and
                // RetryEnded taken that for a retry that ended unfinished — for a despill, a give-up that unlinks the
                // levels just published. Plain code does not depend on the dispatch.
                owners.GiveBack();
                return;
            }
        }
        catch (OperationCanceledException) { owners.GiveBack(); /* shutdown — WAL replays the tier next start */ }
        catch (ObjectDisposedException)    { owners.GiveBack(); /* raced DisposeAsync's CTS teardown — same outcome */ }
        finally { owners.GiveBack(); }   // once: GiveBack gives them back only the first time
    }

    /// <summary>
    /// Removes level files of a reserved block that were moved into place by a flush attempt that
    /// failed before publishing. internal so a test can run it under the boot scan.
    ///
    /// <para>The block's completion marker goes first, durably, or nothing does (round-5 H-A; see
    /// <see cref="RemoveFlushMarkerDurably"/>): an attempt whose flush completed and whose publish
    /// failed left one, and a level unlinked under it was a level the next start, or the block's next
    /// despill, took for written — and deleted the only other copy of. Throws when the marker may
    /// still be there.</para>
    /// </summary>
    /// <param name="keepLevels">
    /// Levels an EARLIER run published (a despill's; see <c>FlushTierByLevelAsync</c>): the boot
    /// scan registered their files as ordinary segments, and unlinking them left the catalog naming
    /// files that were gone, for a merge or a query to trip over.
    /// </param>
    internal void DeleteUnpublishedLevelFiles(ulong firstSegId, byte keepLevels = 0)
    {
        RemoveFlushMarkerDurably(firstSegId);
        for (ulong s = 0; s < (ulong)LevelSegmentSlots; s++)
        {
            if ((keepLevels & (1 << (int)s)) != 0) continue;
            foreach (var f in Directory.EnumerateFiles(_segDir, $"{_options.NodeId.Value}-{firstSegId + s}-*.seg"))
            {
                // Recorded for a running catalog scan before the unlink, as every other delete of a
                // segment is (#119 review, note 1). This runs 15 s after a failed flush and a boot
                // scan of a large catalog runs for minutes, so a level the failed attempt moved into
                // place before the scan listed the directory met the scan's open as a file gone with
                // no delete of ours: left unread, the store Degraded until a restart, over our own
                // unlink. The record makes it the delete it is: skipped at Debug.
                //
                // And unregistered, if the scan got there first (round-5 H-C). The scan runs beside
                // the startup replay and beside every flush of its first minutes, and may have
                // registered the file already: the entry outlived the unlink, naming a path the
                // despill or the retry later filled again with the same level, and a merge that took
                // it while that file was there stored the level's events a second time once the block
                // was published. Only the scan registers an unpublished level, and only under this
                // gate: a scan that comes later finds the record and skips the file; one that came
                // earlier left the entry that goes here — the same step as a delete of a segment.
                lock (_importLock)
                lock (_scanDeleteGate)
                {
                    _deletedDuringCatalogScan?.Add(f);
                    UnregisterScannedLevel(f);
                }
                try { File.Delete(f); }
                catch (Exception ex) { _logger.LogWarning(ex, "Failed to delete unpublished level file {File}", f); }
            }
        }
    }

    /// <summary>
    /// Takes out of the catalog the entry the boot scan registered for an unpublished level file that is
    /// about to be unlinked (see <see cref="DeleteUnpublishedLevelFiles"/>), if there is one: the entry under
    /// the file's key whose path is the file. The caller holds <c>_importLock</c> and
    /// <see cref="_scanDeleteGate"/>, as for every removal (<see cref="ForgetRemovedSegment"/>).
    /// </summary>
    private void UnregisterScannedLevel(string file)
    {
        var key = KeyOfSegmentFileName(file);
        if (key.Equals(default(SegmentKey)) || !_segments.TryGetValue(key, out var entry)) return;
        if (!string.Equals(entry.FilePath, file, StringComparison.OrdinalIgnoreCase)) return;
        if (_segments.TryRemove(new KeyValuePair<SegmentKey, SegmentInfo>(key, entry)))
            ForgetRemovedSegment(key, file);
    }

    /// <summary>
    /// Frees a flushed hot tier once no query can still be reading it. Any query holding
    /// a reference snapshotted it (and incremented <see cref="_activeReaders"/>) under
    /// <see cref="_frozenLock"/> before it was removed from <see cref="_frozenHot"/>, so
    /// <c>_activeReaders == 0</c> proves no reader holds this — or any earlier-retired —
    /// tier. A list (not one slot) because parallel flushes retire tiers concurrently.
    /// </summary>
    private void RetireHotTier(HotTierSegment tier)
    {
        lock (_retireLock)
        {
            _retired.Add(tier);
            if (Volatile.Read(ref _activeReaders) == 0)
            {
                foreach (var t in _retired) t.Dispose();
                _retired.Clear();
            }
        }
    }

    /// <summary>Disposes retired tiers once the last concurrent reader finishes.</summary>
    private void DrainRetired()
    {
        lock (_retireLock)
        {
            if (_retired.Count == 0 || Volatile.Read(ref _activeReaders) != 0) return;
            foreach (var t in _retired) t.Dispose();
            _retired.Clear();
        }
    }

    /// <summary>
    /// Writes a frozen tier as ONE SEGMENT PER LOG LEVEL, so every segment holds a single
    /// level and its retention deadline is exact rather than governed by whichever level
    /// happened to have the lowest enum value inside it.
    ///
    /// <para>The tier is sorted once; the order is then partitioned by level, which keeps
    /// each level's subsequence sorted by (ts, id) — everything downstream (block order,
    /// the query k-way merge, cursor pagination) is unaffected. Levels absent from the
    /// tier produce no file. The level's id is <c>firstSegId + (byte)level</c>, matching
    /// the block of ids reserved at freeze so a concurrent query skips them all.</para>
    ///
    /// <para>CRASH-SAFE VIA A COMPLETION MARKER, and like the merge protocol the ORDER is the
    /// proof. Each level is built at <c>.seg.tmp</c> and moved into place one at a time, so
    /// between the first move and the last the directory holds a PARTIAL set — and the WAL that
    /// still holds every one of those events is only deleted afterwards. Recovery therefore
    /// cannot read "some segment of this block exists" as "the flush finished": that predicate
    /// answers true for a set of one, and the WAL it then deletes is the only copy of the levels
    /// that never got published. So the last thing this method does, after every move, is write
    /// and FSYNC <c>{nodeId}-{firstSegId}.flushed</c>. A present marker — nothing else — means
    /// the block is complete, and it is dropped together with the WAL it authorises.</para>
    /// </summary>
    /// <param name="skipPublishedLevels">
    /// Recovery only. A level is published by ONE move of ONE whole file, so a segment already
    /// sitting at <c>firstSegId + level</c> means that level is fully persisted and its rows must
    /// not be written a second time — the replayed tier fills in the missing levels and nothing
    /// else. This is what makes replaying a markerless WAL idempotent, which in turn is what lets
    /// a data directory written by the previous build (complete flush, no marker anywhere) be
    /// replayed without producing a single duplicate.
    /// </param>
    /// <param name="publishedLevels">
    /// A despill's: the levels of the block an earlier run published, as found when this run
    /// STARTED (bit <c>1 &lt;&lt; level</c>; see <c>DiscoverSpillFiles</c>). Skipped whether or not
    /// their file is still there — a merge or retention pass may have taken it since, and asking
    /// the disk now would write those events a second time.
    /// </param>
    /// <remarks>
    /// <para><b>Synchronous, on the caller's thread</b> (round-7, the registration class). Every caller — the swap's
    /// heavy phase, a despill, a flush retry, the startup replay — runs on a pool thread of its own and runs this in
    /// its own frame, so nothing awaits a flush while the flush reads the tier. It was an async method that queued
    /// each level's write (a Task.Run) and awaited it, and its callers awaited it in turn: an await whose
    /// continuation could not be registered (out of memory under the TPL event source or async debugging, or a task
    /// completed meanwhile queued to a pool queue that must grow) threw into the awaiting method with every finally
    /// skipped while the flush ran on. Round 5 boxed this method first (H-B) and round 6 filtered its callers'
    /// catches (c42b5d4), but a LATER suspension's registration was the same road: the retry loop's task faulted
    /// and its RetryEnded gave the slot, the count and the text back and freed a despill's tier, unlinking its
    /// levels, under the running flush (R6-H3); the heavy phase's permit was never given back, so at width 1 no
    /// flush, despill or merge ran again (R6-M6); this method's own await of a level write faulted it while the
    /// write read on, and the startup replay's <c>using</c> or a despill whose retry could not start freed the tier
    /// under the write. With no await there is no orphan to free anything under: the method returns, or throws,
    /// once nothing of it runs. The thread a level's write used to run on is the caller's now: the same one
    /// blocked thread per flush, one hop fewer.</para>
    /// </remarks>
    private List<SegmentInfo> FlushTierByLevel(
        HotTierSegment hot, ulong firstSegId, CancellationToken ct, bool skipPublishedLevels = false, byte publishedLevels = 0)
    {
        int[]? order = SegmentWriter.OrderForSplit(hot);

        var perLevel = new int[LevelSegmentSlots][];
        var counts   = new int[LevelSegmentSlots];
        var written  = new List<SegmentInfo>(LevelSegmentSlots);
        try
        {
            SplitOrderByLevel(hot, order, perLevel, counts);

            for (int lvl = 0; lvl < LevelSegmentSlots; lvl++)
            {
                int n = counts[lvl];
                if (n == 0) continue;

                var segId = new SegmentId(firstSegId + (ulong)lvl);
                if ((publishedLevels & (1 << lvl)) != 0)
                {
                    _logger.LogInformation(
                        "Despill: level {Level} of block {Block} was published by an earlier run — {Count} event(s) not rewritten",
                        (Ameto.Core.LogLevel)lvl, firstSegId, n);
                    continue;
                }
                if (skipPublishedLevels && SegmentFileExists(segId.Value))
                {
                    _logger.LogInformation(
                        "WAL recovery: level {Level} is already published as segment {Id} — {Count} event(s) not rewritten",
                        (Ameto.Core.LogLevel)lvl, segId.Value, n);
                    continue;
                }

                _beforeLevelWriteForTest?.Invoke(lvl);

                // A RENTED array is longer than its level's event count, so every consumer
                // below is told how much of it is real. The writer would otherwise stage the
                // rent's tail — stale tier indices from a previous flush — as events.
                var subset  = perLevel[lvl];
                var segPath = BuildSegmentPath(segId, hot, subset, n);
                // Where the level's Task.Run took its token: a level not begun is not begun after a cancellation.
                ct.ThrowIfCancellationRequested();
                written.Add(FlushToCold(hot, segId, segPath, subset, n));
                _afterLevelPublished?.Invoke(lvl);
            }
        }
        finally
        {
            // Returned only here: each level's array is read by the write it was handed to,
            // and that write runs inside the loop, so nothing below still holds one.
            for (int lvl = 0; lvl < LevelSegmentSlots; lvl++)
                if (perLevel[lvl] is { } a) LargeArrayPool<int>.Shared.Return(a);
        }

        // ── MARKER LAST. Every level is on disk and fsynced (SegmentWriter.Finalise flushes to
        //    the platter before the move), so this file is the durable "the block is complete"
        //    record the WAL delete keys off. Written THROUGH for the same reason the merge
        //    manifest is: the protocol is an ordering between these files and an unlink, and an
        //    ordering only the page cache observes does not survive a power loss.
        WriteFlushCompletionMarker(firstSegId, written);
        return written;
    }

    /// <summary>
    /// Partitions a tier's sort order by log level: <paramref name="perLevel"/>[l] comes back
    /// holding <paramref name="counts"/>[l] tier indices, still ascending by (timestamp, id).
    ///
    /// <para>COUNT, THEN FILL, into POOLED arrays. The straightforward
    /// <c>(perLevel[lvl] ??= new List&lt;int&gt;()).Add(…)</c> followed by <c>ToArray()</c> cost
    /// the dominant level three large-object copies per flush: the list doubling its way up to
    /// ~800 KB — every step past 85 KB an LOH allocation of immediately-dead bytes — and then
    /// one more full-size copy to hand the writer an array. Counting first costs one extra pass
    /// over a rented BYTE array, which is where the first pass parks each event's level, so the
    /// expensive part (a random <c>GetHeader</c> into a ~12.5 MB header set) still happens
    /// exactly once per event.</para>
    ///
    /// <para>The arrays come from <see cref="ArrayPool{T}"/> and are therefore LONGER than their
    /// level's count — every consumer must be told how much of one is real, or it stages the
    /// rent's tail (stale tier indices from an earlier flush) as events. The caller returns them.</para>
    /// </summary>
    internal static void SplitOrderByLevel(HotTierSegment hot, int[]? order, int[]?[] perLevel, int[] counts)
    {
        int length = order?.Length ?? hot.Count; // null denotes the identity permutation
        var levels = LargeArrayPool<byte>.Shared.Rent(length);
        try
        {
            for (int oi = 0; oi < length; oi++)
            {
                int lvl = (int)hot.GetHeader(order is null ? oi : order[oi]).Level;
                if ((uint)lvl >= LevelSegmentSlots) lvl = (int)Ameto.Core.LogLevel.Information;   // defensive
                levels[oi] = (byte)lvl;
                counts[lvl]++;
            }

            for (int lvl = 0; lvl < LevelSegmentSlots; lvl++)
                if (counts[lvl] > 0) perLevel[lvl] = LargeArrayPool<int>.Shared.Rent(counts[lvl]);

            Span<int> fill = stackalloc int[LevelSegmentSlots];
            for (int oi = 0; oi < length; oi++)
            {
                int lvl = levels[oi];
                perLevel[lvl]![fill[lvl]++] = order is null ? oi : order[oi];
            }
        }
        finally
        {
            LargeArrayPool<byte>.Shared.Return(levels);
        }
    }

    /// <summary>True when a segment file carrying <paramref name="segId"/> is on disk.</summary>
    private bool SegmentFileExists(ulong segId)
    {
        foreach (var _ in Directory.EnumerateFiles(_segDir, $"{_options.NodeId.Value}-{segId}-*.seg"))
            return true;
        return false;
    }

    /// <summary>
    /// Path of the record that a tier's whole level block reached disk. It lives beside the WAL
    /// it certifies rather than among the segments: its lifetime is exactly that WAL's — created
    /// after the last level is published, deleted immediately after the WAL — and the segment
    /// directory is enumerated by the catalog load, the merge planner and every retention pass.
    /// </summary>
    private string FlushMarkerPath(ulong firstSegId) =>
        Path.Combine(_walDir, $"{_options.NodeId.Value}-{firstSegId}.flushed");

    /// <summary>
    /// Writes and fsyncs the completion marker for a level block. Failure to write it is NOT
    /// fatal to the flush — the segments are already durable — it only costs a re-flush of the
    /// levels the next restart cannot prove were published, so it is logged and swallowed.
    /// </summary>
    private void WriteFlushCompletionMarker(ulong firstSegId, List<SegmentInfo> written)
    {
        string path = FlushMarkerPath(firstSegId);
        try
        {
            using var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None,
                                          4096, FileOptions.WriteThrough);
            using (var w = new StreamWriter(fs, leaveOpen: true))
            {
                // The names are for diagnostics only — recovery decides on the file's EXISTENCE,
                // exactly as merge recovery decides on the manifest's.
                for (int i = 0; i < written.Count; i++) w.WriteLine(Path.GetFileName(written[i].FilePath));
                w.Flush();
            }
            fs.Flush(flushToDisk: true);
        }
        catch (Exception ex)
        {
            // Never throws (round-6 review R5-M7): the marker is the flush's last step, so a flush that
            // failed has written none of its own — what a despill's give-up relies on to give up without
            // a removal (AbandonDespilledTier) — and a throw from this line was a failed flush with one.
            try { _logger.LogWarning(ex, "Failed to write flush completion marker {Path} — the WAL will be replayed on restart", path); }
            catch (Exception) { /* the line is lost */ }
        }
    }

    /// <summary>
    /// Round-5 H-A. Removes a block's completion marker so that no power loss brings it back, before
    /// anything its presence would make wrong: the unlink of a level it vouches for. The marker is
    /// written last in <see cref="FlushTierByLevelAsync"/>, BEFORE the publish, so a publish that failed
    /// left a marker over levels nobody registered; the retry and the despill's give-up then unlinked
    /// those levels under it, and the next start's replay ("already flushed"), or the block's next
    /// despill, deleted the WAL or the spill file unread — the whole block lost. Throws when it cannot
    /// say the marker is gone for good; the caller then unlinks nothing.
    ///
    /// <para>Durable, because recovery reads the marker's NAME and nothing else. Elsewhere than Windows
    /// an unlink and an fsync of the directory; on Windows, where a delete is committed lazily, a
    /// write-through move to a name nothing reads (<see cref="VoidedMarkerPath"/>) and then a plain
    /// delete of that, which the next start sweeps if it is lost.</para>
    ///
    /// <para>A marker that is not there — gone, as the file system says it (<see cref="Look"/>) — is the
    /// common case, a give-up whose flush never wrote one, and needs neither (round-6 review, the LOW of
    /// two reviewers): the directory was fsynced, and a failed fsync thrown, for a marker that never was,
    /// so on a mount whose directory fsync fails every retry failed for good at its first step, every
    /// despill give-up parked and every failed-replay hand-off threw. A look that fails is not "gone":
    /// the removal is tried, and made durable, as for a marker that is there.</para>
    ///
    /// <para><paramref name="marker"/> and <paramref name="voided"/>, when the caller has them: made
    /// before the despill whose give-up runs this in an out of memory (round-6 review R5-M7).</para>
    /// </summary>
    private void RemoveFlushMarkerDurably(ulong firstSegId, string? marker = null, string? voided = null)
    {
        _removeFlushMarkerForTest?.Invoke(firstSegId);
        marker ??= FlushMarkerPath(firstSegId);
        if (Look(marker) == Presence.Gone) return;
        if (OperatingSystem.IsWindows())
        {
            voided ??= VoidedMarkerPath(firstSegId);
            try { DurableFile.Replace(marker, voided); }
            catch (IOException ex) when (ex.HResult == unchecked((int)0x80070002)) { return; }   // ERROR_FILE_NOT_FOUND: gone since the look
            try { File.Delete(voided); }
            catch (Exception) { /* a name nothing reads; swept at the next start */ }
            return;
        }

        File.Delete(marker);   // a file that is not there is no error; anything else throws
        if ((OperatingSystem.IsLinux() || OperatingSystem.IsMacOS()) && !SyncWalDirectory())
            throw new IOException($"The removal of {marker} could not be made durable: the fsync of {_walDir} failed");
    }

    /// <summary>fsync of the WAL directory (<see cref="DurableFile.SyncDirectory"/>), or the test's answer.</summary>
    private bool SyncWalDirectory() => _syncWalDirectoryForTest?.Invoke() ?? DurableFile.SyncDirectory(_walDir);

    /// <summary>Test seam: answers the WAL directory's fsync (false: it failed). Null in production.</summary>
    internal Func<bool>? _syncWalDirectoryForTest;

    /// <summary>Where <see cref="RemoveFlushMarkerDurably"/> moves a marker on Windows: a name no recovery reads, swept at the start.</summary>
    private string VoidedMarkerPath(ulong firstSegId) =>
        Path.Combine(_walDir, $"{_options.NodeId.Value}-{firstSegId}{VoidedMarkerExtension}");

    /// <summary>The extension of a completion marker a retry or a give-up voided (see <see cref="RemoveFlushMarkerDurably"/>).</summary>
    private const string VoidedMarkerExtension = ".voided";

    /// <summary>Test seam: runs as a block's marker is about to be removed; throwing from it is a marker that cannot be. Null in production.</summary>
    internal Action<ulong>? _removeFlushMarkerForTest;

    /// <summary>
    /// Test seam: called with the tier as a level write begins, on its thread, before it reads anything
    /// — how a test holds a write and sees whether its tier is freed or written again beside it. An
    /// <see cref="AsyncLocal{T}"/>: the startup replay's flush runs in the constructor. Null in production.
    /// </summary>
    internal static readonly AsyncLocal<Action<HotTierSegment>?> LevelWriteStartingForTest = new();

    /// <summary>
    /// Writes one level of a frozen tier into its segment, on the calling thread (see <see cref="FlushTierByLevel"/>:
    /// it was a Task.Run its caller awaited, and a failed registration of that await left it reading the tier for
    /// nobody).
    /// </summary>
    /// <param name="orderCount">
    /// How many of <paramref name="order_"/>'s entries are this segment's, or -1 for all of it.
    /// A level-split flush hands over a POOLED array, which is longer than the level it holds.
    /// </param>
    private SegmentInfo FlushToCold(HotTierSegment hot, SegmentId segId, string segPath, int[]? order_ = null, int orderCount = -1)
    {
        LevelWriteStartingForTest.Value?.Invoke(hot);
        // One sort order shared by the index build and the block writer: a row's place in
        // the file is its ordinal. A caller-supplied order may be a SUBSET of the tier
        // (level-split flush).
        int[] order = order_ ?? SegmentWriter.ComputeSortOrder(hot);
        int   count = orderCount >= 0 ? orderCount : order.Length;

        // The writer drives the index build now, one INDEX GROUP at a time: it knows
        // where the group's payload budget falls, and only it can interleave a group's
        // sections between its own blocks. Building the whole file up front is what
        // made index memory scale with segment size — the ceiling that kept segments
        // small in the first place.

        // Write to a temp file first; rename to final path only after Finalise()
        // succeeds. This prevents corrupt .seg files when the process is killed mid-flush.
        string tmpPath = segPath + ".tmp";
        try
        {
            SegmentInfo info;
            using (var writer = new SegmentWriter(tmpPath, _groupPayloadBudgetBytes)
                                { WritesCountsSummary = _segmentsCarryCounts })
            {
                writer.WriteEvents(new HotTierEventSource(hot, TemplatePool, order, 0, count), IndexSinkFactory);
                info = writer.Finalise(_options.NodeId, segId);
            } // FileStream closed here before Move
            File.Move(tmpPath, segPath, overwrite: false);
            // SegmentWriter captured tmpPath as FilePath; rewrite it to
            // point at the final segment file so subsequent queries can
            // open it. Without this, queries silently fail (file not
            // found) until the next restart re-scans the segment dir.
            return info.At(segPath);
        }
        catch
        {
            try { File.Delete(tmpPath); } catch { /* best-effort cleanup */ }
            throw;
        }
    }
}
