using System.Runtime.InteropServices;
using Ameto.Core;
using Microsoft.Extensions.Logging;

namespace Ameto.Tracing.Storage;

// ── A window's span statistics (ITraceStatsProvider) ─────────────────────────────
//
// THE WINDOW, NOT THE SEGMENTS IT TOUCHES. The aggregate used to add up the .stats sidecar of every
// segment that overlapped the window, whole: a segment of a merge reaches a day back, so "the last
// five minutes" could count a day of spans and say nothing. Now the unflushed spans are counted by
// their own starts, a segment inside the window by its sidecar's totals, and a segment an edge cuts
// block by block — the blocks inside from the sidecar's section (StatsSidecar, format 2), the block
// the edge falls in from its own spans. What the read cannot place it counts and SAYS
// (TraceStatsRead): a sidecar an older release wrote has no blocks to cut by, so its segment is
// counted whole across the edge and its spans are "possibly outside"; a sidecar that is missing or
// does not pass is rebuilt in the background and its segment is "unreadable" until then — never
// counted from its spans on a caller's time.

public sealed partial class TraceStorageEngine
{
    /// <inheritdoc cref="ITraceStatsProvider.GetWindowStatsAsync"/>
    public Task<TraceStatsRead> GetWindowStatsAsync(
        DateTimeOffset from, DateTimeOffset to, CancellationToken ct = default)
    {
        if (ct.IsCancellationRequested) return Task.FromCanceled<TraceStatsRead>(ct);
        if (!TryEnterEngine())
            return Task.FromResult(new TraceStatsRead(
                [], NanosOf(from.ToUnixTimeMilliseconds()), NanosOf(to.ToUnixTimeMilliseconds()),
                OutsideAtMost: 0, Unreadable: true));
        try { return Task.FromResult(GetWindowStatsCore(from, to, ct)); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return Task.FromCanceled<TraceStatsRead>(ct);
        }
        finally { ExitEngine(); }   // the core is synchronous to its last statement
    }

    /// <summary>
    /// <see cref="GetWindowStatsAsync"/>'s services — the same object while it is memoised — for the
    /// callers that predate what it says about them. Exact at the edges like it, and silent about
    /// what it could not vouch for. Cancelled like it: a read decompresses the block each edge cuts,
    /// in every segment the edge falls in (at most <see cref="StatsSidecar.MaxCutBlocksPerRead"/>),
    /// and a caller that has gone stops that.
    /// </summary>
    public Task<IReadOnlyList<ServiceSegmentStats>> GetAggregateStatsAsync(
        DateTimeOffset from, DateTimeOffset to, CancellationToken ct = default)
    {
        if (ct.IsCancellationRequested) return Task.FromCanceled<IReadOnlyList<ServiceSegmentStats>>(ct);
        if (!TryEnterEngine()) return Task.FromResult<IReadOnlyList<ServiceSegmentStats>>([]);
        try { return Task.FromResult(GetWindowStatsCore(from, to, ct).Services); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return Task.FromCanceled<IReadOnlyList<ServiceSegmentStats>>(ct);
        }
        finally { ExitEngine(); }
    }

    /// <summary>
    /// A window's edge in nanoseconds, from its milliseconds — held at the ends of <c>long</c> past
    /// them (before 1677 and after 2262), where the product would wrap to the other side of the
    /// epoch and an "exact" answer would count the wrong window.
    /// </summary>
    private static long NanosOf(long ms) =>
        ms > long.MaxValue / 1_000_000L ? long.MaxValue
      : ms < long.MinValue / 1_000_000L ? long.MinValue
      : ms * 1_000_000L;

    /// <summary>
    /// Part of the cold tier this window reaches is not in the snapshot: the load has not ended — the
    /// cold tier is empty until <see cref="LoadColdSegments"/> publishes it whole, and before that any
    /// window may reach a segment on disk; a segment startup could not open, by the window its file
    /// claims (<see cref="_unreadable"/>) — held by another program until a retry reads it, or one this
    /// build will never read; one that claims no window, or a load left unfinished
    /// (<see cref="_coldTierIncomplete"/>); a segment that vanished from disk.
    /// <para>The load publishes the tier BEFORE it says it has ended (<see cref="_coldLoaded"/>, set in
    /// <see cref="LoadColdSegments"/>'s <c>finally</c>), so a read that finds it ended and then takes its
    /// snapshot has the tier. An answer memoised under a snapshot from before the publish is not served
    /// after it: the publish changes the snapshot the memo is keyed by. A read that asked while the load
    /// was under way and took its snapshot after the publish is memoised as unreadable under the new
    /// key — for the memo's life (a second at most), on the safe side.</para>
    /// </summary>
    private bool ColdWindowUnreadable(long fromNano, long toNano) =>
        !_coldLoaded.Task.IsCompleted
     || _coldTierIncomplete || _unreadable.Overlaps(fromNano, toNano) || _vanished.Overlaps(fromNano, toNano);

    private TraceStatsRead GetWindowStatsCore(DateTimeOffset from, DateTimeOffset to, CancellationToken ct)
    {
        long fromMs   = from.ToUnixTimeMilliseconds();
        long toMs     = to.ToUnixTimeMilliseconds();
        long fromNano = NanosOf(fromMs);
        long toNano   = NanosOf(toMs);

        // THE CUT-BLOCK BUDGET IS THE READ'S, not a pass's: a read that starts over after a handover
        // decompresses no more cut blocks in all than one that does not (MaxCutBlocksPerRead).
        int cutBlocksLeft = StatsSidecar.MaxCutBlocksPerRead;

        // TWO PASSES AT MOST. A merge or retention that retires a segment between this walk's
        // snapshot and its read of the segment's files is a HANDOVER (ColdReadFault): nothing is lost
        // — the spans are in the replacement, or expired on purpose — but this snapshot does not have
        // the replacement. The walk is cheap (sidecars, two blocks an edge), so it starts over once
        // from the snapshot that does, rather than call the window unreadable or quietly short. A
        // second handover in a row is said: unreadable.
        for (int pass = 0; ; pass++)
        {
            // ASKED BEFORE THE SNAPSHOT AND AGAIN AFTER THE WALK. A segment that vanishes leaves the
            // snapshot first and has its range recorded after (RemoveColdSegment): a walk over the
            // snapshot without it can end before the range is recorded, and its answer is memoised
            // under that snapshot's key. Asked after the walk, the range reaches a walk that was under
            // way when it was recorded; asked before, it reaches the memoised answer the next read of
            // the same snapshot finds. A segment startup could not open goes the other way — a retry
            // that reads it publishes it first and drops its range after (RetryDeferredColdSegments) —
            // and there it is the asking BEFORE that counts: a snapshot without the segment was taken
            // before the publish, so after this asking, which found the range still there.
            bool unreadable = ColdWindowUnreadable(fromNano, toNano);

            // The cold array and the unflushed view come from ONE hold: taken separately, a flush
            // publishing in between would be counted twice (once from the detached snapshot, once
            // from its sidecar). That is all the lock is held for.
            SpanSegmentInfo[] segs;
            UnflushedRuns     runs;
            AggregateKey      key;
            _lock.EnterReadLock();
            try
            {
                segs = _coldSegments;
                runs = UnflushedRunsLocked();
                key  = new(fromMs, toMs, segs, _unflushedGeneration, _hotSpans.Count,
                           Interlocked.Read(ref _statsSidecarGeneration));
            }
            finally { _lock.ExitReadLock(); }

            if (TryMemo(_statsMemo, in key, out var memoised))
                return unreadable && !memoised.Unreadable ? memoised with { Unreadable = true } : memoised;

            _aggregatePassForTest?.Invoke(nameof(GetAggregateStatsAsync));
            var window = new StatsSidecar.WindowStats(fromNano, toNano) { CutBlocksLeft = cutBlocksLeft };
            window.AddRun(runs.Flushing);
            window.AddRun(runs.Hot);

            bool handedOver = false;
            foreach (var seg in segs)
            {
                if (seg.MaxStartNano < fromNano || seg.MinStartNano > toNano) continue;
                ct.ThrowIfCancellationRequested();
                var condition = StatsSidecar.AddWindow(seg, fromNano, toNano, window, ct);
                if (condition == StatsSidecar.Condition.Sound) continue;

                // HANDED OVER, WHATEVER THE READ MET. A segment retired under the read — merged away,
                // expired — is in the next snapshot's replacement or gone on purpose, so its sidecar
                // missing, its .trc gone, a sharing violation from the deletion under way, even a
                // sidecar counted from its body alone: the next pass reads the snapshot that has the
                // replacement, from a fresh total.
                if (!IsStillListed(segs, seg.FilePath))
                {
                    if (pass == 0) { handedOver = true; break; }
                    continue;   // retired again under the second pass: what AddWindow said stands, nothing to rebuild
                }

                switch (condition)
                {
                    case StatsSidecar.Condition.Missing:
                        QueueStatsRebuild(seg, StatsRebuildPriority.Missing, key.SidecarGeneration);
                        break;
                    case StatsSidecar.Condition.Disagrees:
                        SettleChangedSegment(seg, key.SidecarGeneration);
                        break;
                    case StatsSidecar.Condition.CountedWhole:
                        QueueStatsRebuild(seg, StatsRebuildPriority.CountedWhole, key.SidecarGeneration);
                        break;
                    case StatsSidecar.Condition.Stale:
                        QueueStatsRebuild(seg, StatsRebuildPriority.Inside, key.SidecarGeneration);
                        break;
                    case StatsSidecar.Condition.Gone:
                        // THE .TRC LOST UNDER A BLOCK AN EDGE CUTS, the segment still listed: met as a
                        // search or a trace by id meets it (MeetMissingSegmentFile) — a lost segment
                        // leaves the snapshot and its range is recorded, so a window over the whole of
                        // it, which its sidecar alone would answer, says unreadable from then on too.
                        // A data directory out of reach is the machine's: the segment stays.
                        MeetMissingSegmentFile(seg);
                        break;
                    // Unreachable on a listed segment: a lock — nothing a rebuild of the sidecar changes.
                }
            }
            cutBlocksLeft = window.CutBlocksLeft;
            if (handedOver) continue;

            window.Unreadable |= unreadable || ColdWindowUnreadable(fromNano, toNano);
            var read = window.Build();

            // SHARED between callers for as long as it is memoised: every consumer (the stats and
            // latency endpoints, the alert evaluator, the graph's nodes) only reads it.
            _statsMemo = NewMemo(in key, read);
            return read;
        }
    }

    /// <summary>
    /// Whether <paramref name="trcPath"/>, met in the snapshot <paramref name="segs"/>, is listed
    /// still: at once while that snapshot is the engine's — a snapshot is replaced, never changed —
    /// and by a walk of the current one otherwise.
    /// </summary>
    private bool IsStillListed(SpanSegmentInfo[] segs, string trcPath) =>
        ReferenceEquals(_coldSegments, segs) || IsColdListed(trcPath);

    // ── .stats sidecars rebuilt from their segments ───────────────────────────────
    //
    // A sidecar that is missing, does not pass what its release put in it, or was written by a release
    // before the block section is rebuilt from the segment's spans — in the background, by the index
    // worker's tick (TraceIndexBackfillWorker) whatever its mode, and read from then on. A read that
    // meets one queues it and answers honestly meanwhile: unreadable, or counted whole and said so.
    // One that passes every check it carries and disagrees with the spans of a block an edge cuts is
    // NOT rebuilt (SettleChangedSegment): its segment has changed since it was written.
    //
    // IN THE ORDER OF WHAT IT COSTS AN ANSWER: a missing or unreadable sidecar first (its window is
    // unreadable until it is back), then one counted whole across an edge (the answer says it is
    // inexact), then one inside a window (exact already, without duration sums: only a later edge
    // needs its section) — first come, first served within each. One a tick: every rebuild reads its
    // whole segment, and after an upgrade every sidecar is an older release's — though only the
    // segments a window has read are queued.
    //
    // NOTHING HERE GIVES UP FOR GOOD ON THE MACHINE'S ACCOUNT. A fault of the machine's — a disk
    // error, a full disk, a handle limit — holds the WHOLE queue StatsRebuildRetryMs, and after
    // MaxStatsRebuildAttempts of them in a row StatsRebuildPauseMs, for the process's life: a full
    // disk fails every segment alike, and is not to be met by reading each one whole in turn. The
    // segment it failed waits longer than the queue (StatsRebuildFaultDelayMs, growing with its own
    // faults), so that after the pause the others go first: a file only it cannot read — a bad
    // sector, its permissions — does not hold the rest of the queue back for the process's life, and
    // a machine that fails them all stops the queue again at the next. Only the segment's own bytes
    // are final — they will not change — and a rebuild's own sidecar that does not read back: a
    // second rebuild writes the same bytes. So is a segment one of whose cut blocks disagrees with a
    // sidecar that passes every check it carries: that sidecar is what the writer wrote from this
    // segment's spans, so the .trc has changed since — and a rebuild from it would describe the
    // changed spans as exact. A segment whose .trc is gone is the missing-segment path's
    // (MeetMissingSegmentFile), not a fault. And a rename the old sidecar's readers hold off is no
    // fault at all: the new sidecar waits beside it.

    /// <summary>Machine faults in a row before the queue waits <see cref="StatsRebuildPauseMs"/> instead of <see cref="StatsRebuildRetryMs"/>.</summary>
    internal const int MaxStatsRebuildAttempts = 3;

    /// <summary>How long the whole queue waits after a machine fault, while fewer than <see cref="MaxStatsRebuildAttempts"/> have come in a row.</summary>
    internal const long StatsRebuildRetryMs = 15_000;

    /// <summary>
    /// How long the whole queue waits after <see cref="MaxStatsRebuildAttempts"/> machine faults in a
    /// row. And after a rebuild that took its place, before the same segment is rebuilt again: a
    /// sidecar a later read meets stale or missing again is either one a rebuild does not cure — not
    /// to be rebuilt on every tick — or one deleted by hand, which can wait.
    /// </summary>
    internal const long StatsRebuildPauseMs = 10 * 60_000;

    /// <summary>
    /// How much longer than the queue's pause a segment whose rebuild the machine failed waits: 15 s
    /// after its first fault in a row, doubling with each, at most <see cref="StatsRebuildPauseMs"/>.
    /// </summary>
    internal static long StatsRebuildFaultDelayMs(int faults) =>
        Math.Min(StatsRebuildRetryMs << Math.Min(Math.Max(faults, 1) - 1, 6), StatsRebuildPauseMs);

    /// <summary>The first wait after the old sidecar's readers held a rename off; doubling, up to <see cref="StatsRebuildPauseMs"/>.</summary>
    internal const long StatsRenameRetryMs = 5_000;

    /// <summary>Tries of one rename — 5 ms apart, doubling, about 0.6 s in all — before the new sidecar waits for a later tick.</summary>
    internal const int StatsRenameTries = 8;

    /// <summary>The order the rebuild queue is taken in: what costs an answer most, first.</summary>
    private enum StatsRebuildPriority : byte
    {
        /// <summary>Missing, or not passing what its release put in it: the window is unreadable until it is back.</summary>
        Missing,

        /// <summary>Counted whole across an edge: the answer says it is inexact until it is back.</summary>
        CountedWhole,

        /// <summary>Inside the window: exact from its body already; only a later edge needs its section.</summary>
        Inside,
    }

    /// <summary>One segment's place in the rebuild queue, and what its rebuilds have come to in this process.</summary>
    private sealed class StatsRebuild
    {
        public bool Queued;
        public StatsRebuildPriority Priority;
        /// <summary>The order it was queued in, within its priority.</summary>
        public long Seq;
        /// <summary>Not taken before this (<see cref="NowMs"/>): a held rename's wait, or the pause after a rebuild took its place.</summary>
        public long DueMs;
        /// <summary>Renames the old sidecar's readers held off, in a row.</summary>
        public int Held;
        /// <summary>The Warning that its wait has reached the ceiling has been said: once an entry.</summary>
        public bool HeldWarned;
        /// <summary>Machine faults of its own rebuilds in a row: how long after the queue's pause it waits (<see cref="StatsRebuildFaultDelayMs"/>).</summary>
        public int Faults;
        /// <summary>
        /// Not rebuilt again in this process, nor put back on the queue: its own bytes say no, a rebuild's
        /// sidecar of it would not read back, or its .trc has changed since a sidecar that passes was
        /// written from it.
        /// </summary>
        public bool Final;
        /// <summary>Its new sidecar is written (<c>.stats.tmp</c>) and waits to take the old one's place.</summary>
        public bool Written;
        /// <summary>
        /// <see cref="_statsSidecarGeneration"/> once its rebuild took its place: a read whose snapshot
        /// is older met the sidecar it replaced, and does not queue it again.
        /// </summary>
        public long PublishedAt = -1;
    }

    private readonly Lock                              _statsRebuildGate = new();
    private readonly Dictionary<string, StatsRebuild>  _statsRebuilds    = new(StringComparer.Ordinal);
    private int  _statsRebuildQueued;
    private long _statsRebuildSeq;

    /// <summary>Machine faults in a row, whichever segments they met. Under the gate.</summary>
    private int  _statsRebuildFaults;

    /// <summary>No rebuild is taken before this (<see cref="NowMs"/>): the pause after a machine fault, the whole queue's. Under the gate.</summary>
    private long _statsRebuildPausedUntil = long.MinValue;

    /// <summary>Released when a rebuild is queued: wakes the worker from its idle wait (<see cref="WaitForStatsRebuildAsync"/>), to take it or to sleep until it is due.</summary>
    private readonly SemaphoreSlim _statsRebuildWanted = new(0, 1);

    /// <summary>
    /// Bumped each time a rebuilt sidecar is renamed into place. The cold array does not change when
    /// a sidecar under it does, so the memo key carries this too.
    /// </summary>
    private long _statsSidecarGeneration;

    /// <summary>Test seam: called with the segment each time a rebuild reads its spans. Null in production.</summary>
    internal Action<string>? _statsRebuildReadForTest;

    /// <summary>Test seam: called with the new sidecar's temp path once a rebuild has written it, before it is read back. Null in production.</summary>
    internal Action<string>? _statsRebuildWrittenForTest;

    /// <summary>Test seam: called with the segment and the try each time the old sidecar's readers hold a rename off, before the wait. Null in production.</summary>
    internal Action<string, int>? _statsRenameHeldForTest;

    /// <summary>
    /// Test seam: called with the segment and the try just before each rename, inside its catch — so a
    /// test can refuse a rename as an open file does, on any OS. Null in production.
    /// </summary>
    internal Action<string, int>? _beforeStatsRenameForTest;

    /// <summary>Test hook: segments waiting for their sidecar to be rebuilt, due or not.</summary>
    internal int StatsRebuildQueuedForTest
    {
        get { lock (_statsRebuildGate) return _statsRebuildQueued; }
    }

    private void QueueStatsRebuild(SpanSegmentInfo seg, StatsRebuildPriority priority, long readGeneration)
    {
        // A v2 segment's spans are maps, and compaction rewrites it — sidecar and all.
        if (seg.FormatVersion < 3) return;
        lock (_statsRebuildGate)
        {
            var r = StatsRebuildLocked(seg.FilePath);
            if (r.Final || readGeneration < r.PublishedAt) return;
            if (r.Queued)
            {
                if (priority < r.Priority) r.Priority = priority;   // met again where it costs more
                return;
            }
            r.Queued   = true;
            r.Priority = priority;
            r.Seq      = ++_statsRebuildSeq;
            _statsRebuildQueued++;
        }

        // WOKEN FOR EVERY ENTRY IT QUEUES, due now or not: the worker's idle wait was reckoned from the
        // queue as it was, and an entry new to it — one waiting out the pause after its last rebuild,
        // say — may be due long before that wait ends. One already queued is in that reckoning.
        WakeStatsRebuild();
    }

    /// <summary>
    /// A read met a block an edge cuts whose spans its entries do not describe, in a sidecar that passes
    /// every check it carries (<see cref="StatsSidecar.Condition.Disagrees"/>) — what the writer wrote
    /// from this segment's spans. So the <c>.trc</c> has changed since, and a rebuild from it would
    /// describe the changed spans and count them as exact: the segment is settled at once, never
    /// rebuilt, and that is said once. Its sidecar stays: every read that decompresses the block —
    /// within the read's budget, <see cref="StatsSidecar.MaxCutBlocksPerRead"/> — counts it whole from
    /// the sidecar, says so, and reports the window as unreadable; a read past that budget counts it
    /// whole without decompressing it, as it counts every cut block past that budget, and does not
    /// report the window unreadable for it.
    /// <para>WHICHEVER SIDECAR IS IN PLACE BY THE VERDICT: one that passed and disagrees is evidence
    /// that the .trc changed, even if a rebuild replaced it under this read — which takes a sidecar
    /// put back by hand while its segment waited for one. That rebuild was written from the changed
    /// spans, and windows read it as exact: the limit of any rebuild over a damaged .trc until
    /// segment blocks carry a checksum of their own. The Warning says which: a rebuild published
    /// after this read's snapshot (<paramref name="readGeneration"/> older than its
    /// <see cref="StatsRebuild.PublishedAt"/>) is the one in place.</para>
    /// </summary>
    private void SettleChangedSegment(SpanSegmentInfo seg, long readGeneration)
    {
        bool tmpLeft, rebuiltUnder;
        lock (_statsRebuildGate)
        {
            var r = StatsRebuildLocked(seg.FilePath);
            if (r.Final) return;
            rebuiltUnder = readGeneration < r.PublishedAt;

            // A rebuild under way is not put in place: PublishRebuiltSidecar asks for Final under this
            // gate before each rename, and nothing puts a Final entry back on the queue. One whose new
            // sidecar waits beside the old one (a held rename) is queued, and no rebuild has it: its
            // temp goes now.
            tmpLeft = r.Queued && r.Written;
            SettleFinalLocked(r);
        }
        if (tmpLeft) TryDeleteQuietly(StatsTmpOf(seg.FilePath));
        if (rebuiltUnder)
        {
            _logger.LogWarning(
                "The spans of a block a window edge cuts in {File} were not the ones its span statistics sidecar "
              + "described, though that sidecar passed every check it carries: the segment file has changed since that "
              + "sidecar was written, and is probably damaged. A rebuild put a new sidecar in its place while the read "
              + "ran: written from the spans as they now read, it is read as exact, the limit of any rebuild over a "
              + "damaged segment until segment blocks carry a checksum of their own. The segment is not rebuilt again. "
              + "Said once per process",
                seg.FilePath);
            return;
        }
        _logger.LogWarning(
            "The spans of a block a window edge cuts in {File} are not the ones its span statistics sidecar "
          + "describes, though the sidecar passes every check it carries: the segment file has changed since its "
          + "sidecar was written, and is probably damaged. That block is counted whole from the sidecar and said, "
          + "and a window whose edge cuts it reported as unreadable, until the segment is merged or expires — by "
          + "each read that decompresses the block: one that has spent its budget of {Budget} cut blocks counts it "
          + "whole without decompressing it, as it counts every cut block past that budget, and does not call the "
          + "window unreadable for it. The "
          + "sidecar is kept and never rebuilt from this segment: a rebuild would describe the changed spans and "
          + "count them as exact. Until segment blocks carry a checksum of their own, a merge of this segment "
          + "carries its spans as they now read into the new segment, whose new sidecar describes them. Said once "
          + "per process",
            seg.FilePath, StatsSidecar.MaxCutBlocksPerRead);
    }

    /// <summary>The temp a rebuild writes the new sidecar of <paramref name="trcPath"/> to, swept at startup like every other temp.</summary>
    private static string StatsTmpOf(string trcPath) => Path.ChangeExtension(trcPath, ".stats") + ".tmp";

    private void WakeStatsRebuild()
    {
        if (_statsRebuildWanted.CurrentCount != 0) return;
        try { _statsRebuildWanted.Release(); }
        catch (SemaphoreFullException) { /* another queueing woke it first */ }
    }

    /// <summary>
    /// The worker's idle wait: <paramref name="timeout"/>, or less when a read queues a rebuild — any
    /// entry new to the queue, due now or not — so a sidecar a read found missing is back within
    /// seconds, not at the next five-minute tick, and one that is not due yet is taken when it is
    /// (the worker reckons its next wait from <see cref="NextStatsRebuildIn"/>).
    /// </summary>
    internal Task<bool> WaitForStatsRebuildAsync(TimeSpan timeout, CancellationToken ct) =>
        _statsRebuildWanted.WaitAsync(timeout, ct);

    /// <summary>
    /// How long until a queued rebuild may be taken — the earliest one due, and not before a machine
    /// fault's pause is over; zero when one may be taken now — or null when none is queued: what bounds
    /// the index worker's idle wait.
    /// </summary>
    internal TimeSpan? NextStatsRebuildIn()
    {
        long now = NowMs();
        lock (_statsRebuildGate)
        {
            if (_statsRebuildQueued == 0) return null;
            long due = long.MaxValue;
            foreach (var r in _statsRebuilds.Values)
                if (r.Queued && r.DueMs < due) due = r.DueMs;
            if (_statsRebuildPausedUntil > due) due = _statsRebuildPausedUntil;
            return TimeSpan.FromMilliseconds(Math.Max(0L, due - now));
        }
    }

    /// <summary>
    /// Rebuilds the sidecar of the queued segment that is due and costs an answer most, if any is.
    /// True when one was taken off the queue — rebuilt, or tried — whatever came of it; false when none
    /// was due, the queue waits out a machine fault, or the engine's teardown has begun. Run on the
    /// index worker's tick, outside its mode gate: this is not an index operation, and <c>Off</c> must
    /// not leave a sidecar missing for the process's life.
    /// </summary>
    internal bool RebuildNextStatsSidecar(CancellationToken ct = default)
    {
        // THE TEARDOWN FIRST: an entry taken off the queue and then not rebuilt, the engine closing
        // under it, would be lost to the queue — and "taken off" would be a word for nothing done.
        if (!TryBeginHeavyPhase()) return false;
        try
        {
            string? path    = null;
            bool    written = false;
            long    now     = NowMs();
            lock (_statsRebuildGate)
            {
                if (now < _statsRebuildPausedUntil) return false;   // a machine fault's pause: the whole queue's

                StatsRebuild? next = null;
                foreach (var (p, r) in _statsRebuilds)
                {
                    if (!r.Queued)
                    {
                        // Settled, and its pause over: nothing left to remember. (Removal while
                        // enumerating a Dictionary is allowed.)
                        if (!r.Final && !r.Written && r.Held == 0 && r.DueMs <= now)
                            _statsRebuilds.Remove(p);
                        continue;
                    }
                    if (r.DueMs > now) continue;
                    if (next is null || r.Priority < next.Priority || (r.Priority == next.Priority && r.Seq < next.Seq))
                    {
                        next = r;
                        path = p;
                    }
                }
                if (next is null) return false;
                next.Queued = false;
                _statsRebuildQueued--;
                written = next.Written;
            }

            RebuildStatsSidecar(path!, written, ct);
            return true;
        }
        finally { EndHeavyPhase(); }
    }

    private void RebuildStatsSidecar(string trcPath, bool written, CancellationToken ct)
    {
        string statsPath = Path.ChangeExtension(trcPath, ".stats");
        string tmp       = StatsTmpOf(trcPath);

        // Merged away or expired since a read queued it. Its path will not come back (a segment's name
        // carries a nonce), so neither does its entry.
        if (!IsColdListed(trcPath))
        {
            if (written) TryDeleteQuietly(tmp);
            ForgetStatsRebuild(trcPath);
            return;
        }

        try
        {
            // A sidecar written on an earlier tick, whose rename the old one's readers held off, is not
            // written again: a segment's spans under one path never change.
            if (!written || !File.Exists(tmp))
            {
                _statsRebuildReadForTest?.Invoke(trcPath);
                StatsSidecar.Builder builder;
                try { builder = SpanReader.RebuildStats(trcPath, ct); }
                catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
                {
                    if (MeetGoneStatsSegment(trcPath)) return;
                    throw;   // the data directory out of reach: the machine's, below
                }
                using (builder)
                {
                    if (builder.ServiceCount == 0)             // no spans, nothing to say — as the flush writes nothing
                    {
                        ForgetUnsettledStatsRebuild(trcPath);
                        MachineAnswered();
                        return;
                    }
                    builder.WriteTo(tmp);                      // fsynced before the rename below
                }

                // READ BACK BEFORE IT TAKES THE OLD ONE'S PLACE, as a window read will read it: a
                // sidecar this release has just written from the segment's spans that does not pass
                // what this release checks is the writer and the reader disagreeing, and a second
                // rebuild would write the same bytes. Not put in place — the old sidecar, if any,
                // still says what it can — and not rebuilt again.
                _statsRebuildWrittenForTest?.Invoke(tmp);
                if (!StatsSidecar.Verifies(tmp))
                {
                    TryDeleteQuietly(tmp);
                    lock (_statsRebuildGate)
                    {
                        SettleFinalLocked(StatsRebuildLocked(trcPath));
                        _statsRebuildFaults = 0;
                    }
                    _logger.LogWarning(
                        "The span statistics sidecar rebuilt for {File} does not read back as written: it is not "
                      + "put in place, and the segment's sidecar is not rebuilt again before the server restarts. "
                      + "Window statistics report the segment as unreadable, or count it whole and say so, until "
                      + "it is merged or expires", trcPath);
                    return;
                }
            }

            switch (PublishRebuiltSidecar(trcPath, tmp, statsPath, out var held, ct))
            {
                case Publish.Published:   // its entry marked with the rename (PublishRebuiltSidecar)
                    _logger.LogInformation(
                        "Rebuilt the span statistics sidecar of {File} from its spans: window statistics read it "
                      + "block by block from now on", trcPath);
                    return;

                case Publish.NotListed:
                    TryDeleteQuietly(tmp);
                    ForgetStatsRebuild(trcPath);
                    MachineAnswered();
                    return;

                case Publish.Settled:
                    // A read settled the segment while this rebuild ran (SettleChangedSegment): its .trc has
                    // changed since a sidecar that passes was written from it, and this one was written
                    // from the changed spans. Not put in place; the old sidecar stays.
                    TryDeleteQuietly(tmp);
                    MachineAnswered();
                    return;

                default:   // Publish.Held: its entry marked with the last try (PublishRebuiltSidecar)
                {
                    if (held.Count == 1)
                        // BOTH STORIES FROM THE FIRST LINE: "access denied" is a held file on Windows, and
                        // a read-only target or a closed ACL there and everywhere — on Linux, where a
                        // rename over an open file goes through, nothing else.
                        _logger.LogInformation(
                            "The rebuilt span statistics sidecar of {File} could not take the old one's place: the "
                          + "old one is held open (a window read, or another program), or the permissions on the "
                          + "directory or on the file refuse the rename — on Linux, where a rename over an open file "
                          + "goes through, always the latter. It waits beside it and is renamed in on a later tick, "
                          + "without reading the segment again", trcPath);
                    else if (held.Ceiling)
                        // ON LINUX A RENAME OVER AN OPEN FILE SUCCEEDS, and a read-only target or a closed
                        // ACL refuses it in the same words as a held file on Windows: past the ceiling, the
                        // likelier story is the permissions.
                        _logger.LogWarning(
                            "The rebuilt span statistics sidecar of {File} has not taken the old one's place in "
                          + "{Tries} tries; if no program holds the old one open, check the permissions on the "
                          + "directory and on the file. It is tried again every {Wait}, without reading the "
                          + "segment again", trcPath, held.Count * StatsRenameTries, TimeSpan.FromMilliseconds(held.WaitMs));
                    return;
                }
            }
        }
        catch (OperationCanceledException)
        {
            TryDeleteQuietly(tmp);
            lock (_statsRebuildGate)
            {
                var r = StatsRebuildLocked(trcPath);
                r.Written = false;
                RequeueLocked(r, r.DueMs);   // not a fault: it is taken up again where it was
            }
            throw;
        }
        catch (Exception ex) when (FileBounds.DescribesContent(ex) || ex is NotSupportedException)
        {
            // The segment's own bytes say no (or a format this build does not walk): asking again will
            // not change them. Every other read of the segment meets the same bytes and says so itself.
            TryDeleteQuietly(tmp);
            lock (_statsRebuildGate)
            {
                SettleFinalLocked(StatsRebuildLocked(trcPath));
                _statsRebuildFaults = 0;
            }
            _logger.LogWarning(ex,
                "Could not rebuild the span statistics sidecar of {File}: its spans do not read. Window "
              + "statistics report the segment as unreadable, or count it whole and say so, until it is "
              + "merged or expires; it is not rebuilt again before the server restarts", trcPath);
        }
        catch (Exception ex)
        {
            TryDeleteQuietly(tmp);

            // MERGED AWAY OR EXPIRED UNDER THIS REBUILD, after the check above: its files are being
            // deleted, and on Windows a file whose deletion waits on another program's handle answers
            // "access denied" — a handover, as the cold scan calls it, not the machine's fault. Forgotten
            // as above: no Warning, no pause, no count toward a run of faults.
            if (!IsColdListed(trcPath))
            {
                ForgetStatsRebuild(trcPath);
                return;
            }

            // The machine's, not the file's: a disk error, a full disk, a handle limit. THE WHOLE QUEUE
            // waits — a few seconds, and after a run of faults a pause — for the process's life: what
            // failed this segment would fail the next the same way, after reading it whole. And this
            // segment waits LONGER than the queue, by its own faults in a row: after the pause the rest
            // goes first, so a file only it cannot read does not starve the segments queued behind it —
            // the older release's sidecars after an upgrade among them — for the process's life.
            int  faults;
            long wait, own;
            bool settled;
            lock (_statsRebuildGate)
            {
                var r = StatsRebuildLocked(trcPath);
                r.Written = false;
                faults    = ++_statsRebuildFaults;
                wait      = faults >= MaxStatsRebuildAttempts ? StatsRebuildPauseMs : StatsRebuildRetryMs;
                if (faults >= MaxStatsRebuildAttempts) _statsRebuildFaults = 0;
                _statsRebuildPausedUntil = NowMs() + wait;
                own       = StatsRebuildFaultDelayMs(++r.Faults);
                RequeueLocked(r, _statsRebuildPausedUntil + own);
                settled   = r.Final;     // a read settled it under this rebuild: not queued again, nothing to wait for
            }
            if (settled)
            {
                _logger.LogWarning(ex,
                    "Could not rebuild the span statistics sidecar of {File} ({Failures} machine fault(s) in a row); no "
                  + "sidecar is rebuilt for {Wait}. This segment is not tried again: a read settled it while its rebuild "
                  + "was under way, its spans changed since its sidecar was written",
                    trcPath, faults, TimeSpan.FromMilliseconds(wait));
                return;
            }
            _logger.LogWarning(ex,
                "Could not rebuild the span statistics sidecar of {File} ({Failures} machine fault(s) in a row); no "
              + "sidecar is rebuilt for {Wait}, and this segment's not for {Own} after that. Window statistics report "
              + "the segment as unreadable, or count it whole and say so, until it is",
                trcPath, faults, TimeSpan.FromMilliseconds(wait), TimeSpan.FromMilliseconds(own));
        }
    }

    /// <summary>
    /// The segment's <c>.trc</c> was not there for its rebuild: on the missing-segment path
    /// (<see cref="MeetMissingSegmentFile"/>), which takes a lost segment out of the snapshot and
    /// records its range — and its entry off the queue. False when the data directory itself was out
    /// of reach: no evidence about the file, and the machine's fault.
    /// </summary>
    private bool MeetGoneStatsSegment(string trcPath)
    {
        SpanSegmentInfo? seg;
        _lock.EnterReadLock();
        try     { seg = ColdSegmentLocked(trcPath); }
        finally { _lock.ExitReadLock(); }

        if (seg is not null && MeetMissingSegmentFile(seg) == ColdReadFault.Transient) return false;
        ForgetStatsRebuild(trcPath);
        MachineAnswered();
        return true;
    }

    /// <summary>A rebuild the machine did not fail: the run of machine faults is over.</summary>
    private void MachineAnswered()
    {
        lock (_statsRebuildGate) _statsRebuildFaults = 0;
    }

    /// <summary>Not rebuilt again in this process, and off the queue. Caller holds the gate.</summary>
    private void SettleFinalLocked(StatsRebuild r)
    {
        r.Final   = true;
        r.Written = false;
        if (r.Queued)
        {
            r.Queued = false;
            _statsRebuildQueued--;
        }
    }

    private enum Publish : byte { Published, NotListed, Held, Settled }

    /// <summary>A rename held off past its tries: the holds in a row, the wait before the next, and whether that wait's ceiling is to be said now.</summary>
    private readonly record struct HeldRename(int Count, long WaitMs, bool Ceiling);

    /// <summary>
    /// Renames the rebuilt sidecar into place — while the segment is listed and not settled, and trying
    /// again for a moment when the old sidecar is held open: on Windows a rename over an open file is refused
    /// even when every handle shares delete, as a window read's does (<c>StatsSidecar.AddWindow</c>).
    /// A read holds it for as long as it reads the sidecar's bytes; another program (an antivirus, a
    /// backup agent) may hold it longer, and then the new sidecar waits for a later tick.
    /// </summary>
    private Publish PublishRebuiltSidecar(string trcPath, string tmp, string statsPath, out HeldRename held, CancellationToken ct)
    {
        held = default;
        for (int attempt = 1; ; attempt++)
        {
            // UNDER THE READ LOCK, and only while the segment is still listed. Every deletion of a
            // segment's files — a merge retiring its sources, retention — first takes it out of the
            // snapshot under the WRITE lock, so a listed path is not being deleted, and one deleted
            // after this lock is released takes the new sidecar with the rest of its files. Held for
            // one rename and released between tries: flushes and merges publish under the write
            // lock, and wait for it.
            _lock.EnterReadLock();
            try
            {
                if (!IsColdListedLocked(trcPath)) return Publish.NotListed;

                // AND UNDER THE GATE A READ SETTLES THE SEGMENT UNDER (SettleChangedSegment), with the
                // entry marked in the same hold, whatever came of the try. Settled before it, the rebuild
                // is not put in place: it was written from spans that have changed since a sidecar that
                // passes was written from them. Settled after a rename held off past its tries, the read
                // finds the new sidecar written and queued, and takes its temp away. Nothing takes the
                // engine's lock under the gate, so the order — the lock, then the gate — is the only one.
                lock (_statsRebuildGate)
                {
                    var  r     = StatsRebuildLocked(trcPath);
                    bool moved = false;
                    if (r.Final) return Publish.Settled;
                    try
                    {
                        _beforeStatsRenameForTest?.Invoke(trcPath, attempt);
                        File.Move(tmp, statsPath, overwrite: true);
                        moved = true;
                    }
                    catch (Exception ex) when (IsHeldOpen(ex))
                    {
                        if (attempt >= StatsRenameTries)
                        {
                            // Waits beside the old one, due again after a wait that doubles. Not a fault:
                            // the machine wrote it, so the runs of faults are over.
                            r.Written = true;
                            r.Faults  = 0;
                            int  count   = ++r.Held;
                            long wait    = Math.Min(StatsRenameRetryMs << Math.Min(count - 1, 16), StatsRebuildPauseMs);
                            bool ceiling = wait == StatsRebuildPauseMs && !r.HeldWarned;
                            if (ceiling) r.HeldWarned = true;
                            _statsRebuildFaults = 0;
                            RequeueLocked(r, NowMs() + wait);
                            held = new HeldRename(count, wait, ceiling);
                            return Publish.Held;
                        }
                    }
                    if (moved)
                    {
                        if (r.Queued) { r.Queued = false; _statsRebuildQueued--; }   // a read that met the old sidecar
                        r.Written     = false;
                        r.Held        = 0;
                        r.Faults      = 0;
                        r.PublishedAt = Interlocked.Increment(ref _statsSidecarGeneration);
                        r.DueMs       = NowMs() + StatsRebuildPauseMs;
                        _statsRebuildFaults = 0;
                        return Publish.Published;
                    }
                }
            }
            finally { _lock.ExitReadLock(); }

            _statsRenameHeldForTest?.Invoke(trcPath, attempt);
            if (ct.WaitHandle.WaitOne(TimeSpan.FromMilliseconds(5 << (attempt - 1))))
                ct.ThrowIfCancellationRequested();
        }
    }

    /// <summary>
    /// A rename refused because the file it replaces is open: access denied when every handle shares
    /// delete (a window read's), a sharing or lock violation when one does not (another program's).
    /// Access denied is also what a read-only target or a closed ACL answers — and on Linux, where a
    /// rename over an open file goes through, nothing else: the Warning at the wait's ceiling says so.
    /// </summary>
    private static bool IsHeldOpen(Exception ex) =>
        ex is UnauthorizedAccessException
        || ex is IOException { HResult: unchecked((int)0x80070020) or unchecked((int)0x80070021) };

    /// <summary>The entry of <paramref name="trcPath"/>, made when there is none. Caller holds the gate.</summary>
    private StatsRebuild StatsRebuildLocked(string trcPath)
    {
        ref var r = ref CollectionsMarshal.GetValueRefOrAddDefault(_statsRebuilds, trcPath, out _);
        return r ??= new StatsRebuild();
    }

    /// <summary>
    /// Back on the queue, due at <paramref name="dueMs"/>, keeping its priority — unless it is
    /// <see cref="StatsRebuild.Final"/>: a read may settle the segment while its rebuild runs, and a
    /// rebuild that met a hold or a fault after that would otherwise queue it again. Caller holds the gate.
    /// </summary>
    private void RequeueLocked(StatsRebuild r, long dueMs)
    {
        if (r.Final) return;
        if (!r.Queued)
        {
            r.Queued = true;
            r.Seq    = ++_statsRebuildSeq;
            _statsRebuildQueued++;
        }
        r.DueMs = dueMs;
    }

    private void ForgetStatsRebuild(string trcPath)
    {
        lock (_statsRebuildGate)
        {
            if (_statsRebuilds.Remove(trcPath, out var r) && r.Queued) _statsRebuildQueued--;
        }
    }

    /// <summary>
    /// Forgotten as <see cref="ForgetStatsRebuild"/> does — unless a read has settled the segment for good
    /// while its rebuild was under way (<see cref="StatsRebuild.Final"/>): for a segment still listed that
    /// entry is what keeps the next read from settling it, and saying so, again.
    /// </summary>
    private void ForgetUnsettledStatsRebuild(string trcPath)
    {
        lock (_statsRebuildGate)
        {
            if (_statsRebuilds.TryGetValue(trcPath, out var r) && !r.Final && _statsRebuilds.Remove(trcPath) && r.Queued)
                _statsRebuildQueued--;
        }
    }

    private bool IsColdListed(string trcPath)
    {
        _lock.EnterReadLock();
        try     { return IsColdListedLocked(trcPath); }
        finally { _lock.ExitReadLock(); }
    }

    /// <summary>Whether the snapshot lists <paramref name="trcPath"/>. Caller holds the lock.</summary>
    private bool IsColdListedLocked(string trcPath) => ColdSegmentLocked(trcPath) is not null;

    /// <summary>The snapshot's segment at <paramref name="trcPath"/>, if it lists one. Caller holds the lock.</summary>
    private SpanSegmentInfo? ColdSegmentLocked(string trcPath)
    {
        foreach (var s in _coldSegments)
            if (string.Equals(s.FilePath, trcPath, StringComparison.Ordinal)) return s;
        return null;
    }

    private static void TryDeleteQuietly(string path)
    {
        try { File.Delete(path); }
        catch { /* best effort: a temp left behind is swept at the next start */ }
    }
}
