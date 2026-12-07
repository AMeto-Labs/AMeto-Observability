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
// counted whole across the edge and its spans are "possibly outside"; a sidecar that is missing is
// rebuilt in the background and its segment is "unreadable" until then — never counted from its
// spans on a caller's time.

public sealed partial class TraceStorageEngine
{
    /// <inheritdoc cref="ITraceStatsProvider.GetWindowStatsAsync"/>
    public Task<TraceStatsRead> GetWindowStatsAsync(
        DateTimeOffset from, DateTimeOffset to, CancellationToken ct = default)
    {
        if (ct.IsCancellationRequested) return Task.FromCanceled<TraceStatsRead>(ct);
        if (!TryEnterEngine())
            return Task.FromResult(new TraceStatsRead(
                [], from.ToUnixTimeMilliseconds() * 1_000_000L, to.ToUnixTimeMilliseconds() * 1_000_000L,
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
    /// what it could not vouch for. <paramref name="ct"/> is not observed, as it never was here: a
    /// caller that has to stop asks the new method.
    /// </summary>
    public Task<IReadOnlyList<ServiceSegmentStats>> GetAggregateStatsAsync(
        DateTimeOffset from, DateTimeOffset to, CancellationToken ct = default)
    {
        if (!TryEnterEngine()) return Task.FromResult<IReadOnlyList<ServiceSegmentStats>>([]);
        try { return Task.FromResult(GetWindowStatsCore(from, to, CancellationToken.None).Services); }
        finally { ExitEngine(); }
    }

    /// <summary>
    /// Part of the cold tier this window reaches is not in the snapshot: a segment that vanished
    /// from disk, or a load left unfinished.
    /// </summary>
    private bool ColdWindowUnreadable(long fromNano, long toNano) =>
        _coldTierIncomplete || _vanished.Overlaps(fromNano, toNano);

    private TraceStatsRead GetWindowStatsCore(DateTimeOffset from, DateTimeOffset to, CancellationToken ct)
    {
        long fromMs   = from.ToUnixTimeMilliseconds();
        long toMs     = to.ToUnixTimeMilliseconds();
        long fromNano = fromMs * 1_000_000L;
        long toNano   = toMs   * 1_000_000L;

        // TWO PASSES AT MOST. A merge or retention that retires a segment between this walk's
        // snapshot and its read of the segment's files is a HANDOVER (ColdReadFault): nothing is lost
        // — the spans are in the replacement, or expired on purpose — but this snapshot does not have
        // the replacement. The walk is cheap (sidecars, two blocks an edge), so it starts over once
        // from the snapshot that does, rather than call the window unreadable or quietly short. A
        // second handover in a row is said: unreadable.
        for (int pass = 0; ; pass++)
        {
            // ASKED ON BOTH SIDES OF THE SNAPSHOT. A segment that vanishes leaves the snapshot first
            // and is recorded after, so it is asked again once the walk is done; a file that joins
            // late is published first and its range taken back after, so it is asked before the
            // snapshot is.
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
            var window = new StatsSidecar.WindowStats(fromNano, toNano);
            window.AddRun(runs.Flushing);
            window.AddRun(runs.Hot);

            bool handedOver = false;
            foreach (var seg in segs)
            {
                if (seg.MaxStartNano < fromNano || seg.MinStartNano > toNano) continue;
                ct.ThrowIfCancellationRequested();
                var condition = StatsSidecar.AddWindow(seg, fromNano, toNano, window, ct);
                if (condition is StatsSidecar.Condition.Missing or StatsSidecar.Condition.Gone
                    && !IsColdListed(seg.FilePath))
                {
                    if (pass == 0) { handedOver = true; break; }
                    continue;   // retired again under the second pass: unreadable (AddWindow said so), nothing to rebuild
                }
                if (condition is StatsSidecar.Condition.Stale or StatsSidecar.Condition.Missing)
                    QueueStatsRebuild(seg);
            }
            if (handedOver) continue;

            window.Unreadable |= unreadable || ColdWindowUnreadable(fromNano, toNano);
            var read = window.Build();

            // SHARED between callers for as long as it is memoised: every consumer (the stats and
            // latency endpoints, the alert evaluator, the graph's nodes) only reads it.
            _statsMemo = NewMemo(in key, read);
            return read;
        }
    }

    // ── .stats sidecars rebuilt from their segments ───────────────────────────────
    //
    // A sidecar that is missing, will not read, or was written by a release before the block
    // section is rebuilt from the segment's spans — once, in the background, by the index worker's
    // tick (TraceIndexBackfillWorker), and read from then on. A read that meets one queues it and
    // answers honestly meanwhile: unreadable, or counted whole and said so. The first read after an
    // upgrade therefore costs what it always did, and the next ones are exact.

    /// <summary>How many times one segment's sidecar is rebuilt in one process: a fault of the machine's gets two more tries, the file's none.</summary>
    private const int MaxStatsRebuildAttempts = 3;

    private readonly Lock                     _statsRebuildGate     = new();
    private readonly HashSet<string>          _statsRebuildQueue    = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int>  _statsRebuildAttempts = new(StringComparer.Ordinal);

    /// <summary>Released when a rebuild is queued: wakes the worker from its idle wait (<see cref="WaitForStatsRebuildAsync"/>).</summary>
    private readonly SemaphoreSlim _statsRebuildWanted = new(0, 1);

    /// <summary>
    /// Bumped each time a rebuilt sidecar is renamed into place. The cold array does not change when
    /// a sidecar under it does, so the memo key carries this too.
    /// </summary>
    private long _statsSidecarGeneration;

    /// <summary>Test seam: called with the segment each time a rebuild reads its spans. Null in production.</summary>
    internal Action<string>? _statsRebuildReadForTest;

    /// <summary>Test hook: segments waiting for their sidecar to be rebuilt.</summary>
    internal int StatsRebuildQueuedForTest
    {
        get { lock (_statsRebuildGate) return _statsRebuildQueue.Count; }
    }

    private void QueueStatsRebuild(SpanSegmentInfo seg)
    {
        // A v2 segment's spans are maps, and compaction rewrites it — sidecar and all.
        if (seg.FormatVersion < 3) return;
        lock (_statsRebuildGate)
        {
            _statsRebuildAttempts.TryGetValue(seg.FilePath, out int attempts);
            if (attempts >= MaxStatsRebuildAttempts || !_statsRebuildQueue.Add(seg.FilePath)) return;
        }
        if (_statsRebuildWanted.CurrentCount == 0)
        {
            try { _statsRebuildWanted.Release(); }
            catch (SemaphoreFullException) { /* another queueing woke it first */ }
        }
    }

    /// <summary>
    /// The worker's idle wait: <paramref name="timeout"/>, or less when a read has queued a rebuild —
    /// so a sidecar a read found missing is back within seconds, not at the next five-minute tick.
    /// </summary>
    internal Task<bool> WaitForStatsRebuildAsync(TimeSpan timeout, CancellationToken ct) =>
        _statsRebuildWanted.WaitAsync(timeout, ct);

    /// <summary>
    /// Rebuilds the sidecar of one queued segment, if any is queued. True when one was taken off the
    /// queue, whatever came of it. Run on the index worker's tick, outside its mode gate: this is not
    /// an index operation, and <c>Off</c> must not leave a sidecar missing for the process's life.
    /// </summary>
    internal bool RebuildNextStatsSidecar(CancellationToken ct = default)
    {
        string? path = null;
        lock (_statsRebuildGate)
        {
            foreach (var queued in _statsRebuildQueue) { path = queued; break; }
            if (path is null) return false;
            _statsRebuildQueue.Remove(path);
            CollectionsMarshal.GetValueRefOrAddDefault(_statsRebuildAttempts, path, out _)++;
        }

        if (!TryBeginHeavyPhase()) return false;   // the teardown has begun
        try { RebuildStatsSidecar(path, ct); }
        finally { EndHeavyPhase(); }
        return true;
    }

    private void RebuildStatsSidecar(string trcPath, CancellationToken ct)
    {
        // Merged away or expired since a read queued it. Its path will not come back (a segment's name
        // carries a nonce), so its count goes too; a sidecar that was rebuilt keeps its count, which is
        // what bounds a sidecar that would read stale again however often it were rebuilt.
        if (!IsColdListed(trcPath))
        {
            lock (_statsRebuildGate) _statsRebuildAttempts.Remove(trcPath);
            return;
        }

        string statsPath = Path.ChangeExtension(trcPath, ".stats");
        string tmp       = statsPath + ".tmp";   // swept at startup like every other temp
        try
        {
            _statsRebuildReadForTest?.Invoke(trcPath);
            using (var builder = SpanReader.RebuildStats(trcPath, ct))
            {
                if (builder.ServiceCount == 0) return;   // no spans, nothing to say — as the flush writes nothing
                builder.WriteTo(tmp);                    // fsynced before the rename below
            }

            // UNDER THE READ LOCK, and only while the segment is still listed. Every deletion of a
            // segment's files — a merge retiring its sources, retention — first takes it out of the
            // snapshot under the WRITE lock, so a listed path is not being deleted, and one deleted
            // after this lock is released takes the new sidecar with the rest of its files.
            bool published = false;
            _lock.EnterReadLock();
            try
            {
                if (IsColdListedLocked(trcPath))
                {
                    File.Move(tmp, statsPath, overwrite: true);
                    published = true;
                }
            }
            finally { _lock.ExitReadLock(); }

            if (!published)
            {
                TryDeleteQuietly(tmp);
                lock (_statsRebuildGate) _statsRebuildAttempts.Remove(trcPath);
                return;
            }
            Interlocked.Increment(ref _statsSidecarGeneration);
            _logger.LogInformation(
                "Rebuilt the span statistics sidecar of {File} from its spans: window statistics read it "
              + "block by block from now on", trcPath);
        }
        catch (OperationCanceledException)
        {
            TryDeleteQuietly(tmp);
            throw;
        }
        catch (Exception ex) when (FileBounds.DescribesContent(ex) || ex is NotSupportedException)
        {
            // The segment's own bytes say no (or a format this build does not walk): asking again will
            // not change them. Every other read of the segment meets the same bytes and says so itself.
            TryDeleteQuietly(tmp);
            lock (_statsRebuildGate) _statsRebuildAttempts[trcPath] = MaxStatsRebuildAttempts;
            _logger.LogWarning(ex,
                "Could not rebuild the span statistics sidecar of {File}: its spans do not read. Window "
              + "statistics report the segment as unreadable, or count it whole and say so, until it is "
              + "merged or expires", trcPath);
        }
        catch (Exception ex)
        {
            TryDeleteQuietly(tmp);
            _logger.LogWarning(ex,
                "Could not rebuild the span statistics sidecar of {File} this time; the next read that "
              + "meets it queues it again (at most {Max} attempts in this process)",
                trcPath, MaxStatsRebuildAttempts);
        }
    }

    private bool IsColdListed(string trcPath)
    {
        _lock.EnterReadLock();
        try     { return IsColdListedLocked(trcPath); }
        finally { _lock.ExitReadLock(); }
    }

    /// <summary>Whether the snapshot lists <paramref name="trcPath"/>. Caller holds the lock.</summary>
    private bool IsColdListedLocked(string trcPath)
    {
        foreach (var s in _coldSegments)
            if (string.Equals(s.FilePath, trcPath, StringComparison.Ordinal)) return true;
        return false;
    }

    private static void TryDeleteQuietly(string path)
    {
        try { File.Delete(path); }
        catch { /* best effort: a temp left behind is swept at the next start */ }
    }
}
