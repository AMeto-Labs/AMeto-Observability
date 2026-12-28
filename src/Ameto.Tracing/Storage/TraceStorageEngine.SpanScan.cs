using System.Buffers;
using Ameto.Tracing.TraceQL;
using Microsoft.Extensions.Logging;

namespace Ameto.Tracing.Storage;

// ── The span scan (Д1) ───────────────────────────────────────────────────────────
//
// SearchSpansAsync hands its caller the newest spans its hints let through and leaves the filter to the
// caller: a filter the hints cannot express — an OR, an attribute — spent the limit on spans it then
// threw away, and a page of the newest spans of any route held one match in a hundred. ScanSpansAsync
// takes the filter itself and asks it inside the read, so the limit counts selected spans only, the
// budget counts the spans the filter is asked about — those its hints let through, as the search's limit
// counted them — and every selected span above the floor it reports is handed over.

public sealed partial class TraceStorageEngine
{
    /// <summary>
    /// <see cref="ITraceProvider.ScanSpansAsync"/>: the newest spans of the window the filter selects.
    ///
    /// <para><b>ONE WALK, NEWEST FIRST, OVER EVERYTHING.</b> The unflushed spans (by the blocks of their start
    /// index and its outliers), the sorted segments (a block at a time, from the newest down) and every other
    /// segment (whole) are each an item with a height — the newest start it can still hold — and the walk
    /// always reads the highest. One heap keeps the newest <see cref="SpanScan.Limit"/> selected spans of all
    /// of them. Read one source after another instead — the search's order — a budget spent in the first of
    /// two segments that reach the window's top left the second's top as the floor: the window's top, page
    /// after page, and the pager stood still.</para>
    ///
    /// <para><b>WHERE IT STOPS</b> (<see cref="SpanScanFloor"/>): at the height of the next item, when the heap is
    /// full and nothing there could get in (<see cref="SpanScanStop.Limit"/> — nothing of the oldest instant either,
    /// once that is cut: <see cref="SpanScanRun.CutAt"/>), when the budget ran out in an
    /// instant above it (<see cref="SpanScanStop.Budget"/> — the instant is read whole: everything that might hold
    /// it is read first), or at the soft stop (<see cref="SpanScanStop.Time"/>). A segment that would not open
    /// right now holds <see cref="SpanScanFloor.RetryAboveNano"/>; one damaged or gone, or a range startup could
    /// not load, lifts <see cref="SpanScanFloor.UnreadableAboveNano"/> and holds no floor — the walk goes on
    /// below it, as nothing a later read does will make it good.</para>
    ///
    /// <para><b>What is handed over</b>: every selected span above <see cref="SpanScanFloor.StopFloorNano"/>,
    /// newest first, once each — none at or below it, so a reading of the spans handed over is a reading of
    /// <c>(StopFloorNano, to]</c>; and, when the instant at the floor was cut
    /// (<see cref="SpanScanFloor.InstantCut"/>), the spans the heap kept of it.</para>
    /// </summary>
    public IAsyncEnumerable<SpanRecord> ScanSpansAsync(SpanScan scan, SpanScanFloor floor, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(scan);
        ArgumentNullException.ThrowIfNull(floor);
        ArgumentNullException.ThrowIfNull(scan.Predicate);
        ArgumentOutOfRangeException.ThrowIfLessThan(scan.Limit, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(scan.Budget, 1);
        return ScanSpansIterator(scan, floor, ct);
    }

    private async IAsyncEnumerable<SpanRecord> ScanSpansIterator(
        SpanScan scan, SpanScanFloor floor, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        if (!TryEnterEngine()) yield break;
        List<SpanRecord> kept;
        try     { kept = ScanSpansCore(scan, floor, ct); }
        finally { ExitEngine(); }

        // Everything is read before the first span is handed over: a later item can push out an earlier
        // one's spans. The engine is left before the caller sees any — what it holds is the caller's now.
        for (int i = 0; i < kept.Count; i++)
        {
            if ((i + 1) % CancelStride == 0) ct.ThrowIfCancellationRequested();
            yield return kept[i];
        }
        await Task.CompletedTask.ConfigureAwait(false);   // an iterator whose every step completes at once
    }

    /// <summary>Test seam: a span scan is about to read a cold segment — opened, not yet read.</summary>
    internal Action<SpanSegmentInfo>? _beforeScanSegmentOpenForTest;

    /// <summary>
    /// Test seam: a span scan is opening a cold segment — what it throws, the open threw: a file refused the way
    /// one is refused for real, such as a delete-pending file without POSIX delete semantics (access denied).
    /// </summary>
    internal Action<SpanSegmentInfo>? _scanSegmentOpeningForTest;

    /// <summary>Test seam: the index of every cold block a span scan of THIS engine decodes — a sorted segment's
    /// newest first. Per engine, not per process: the tests that count blocks run beside others.</summary>
    internal Action<uint>? _scanBlockDecodedForTest;

    private List<SpanRecord> ScanSpansCore(SpanScan scan, SpanScanFloor floor, CancellationToken ct)
    {
        long fromNano = scan.FromNano;
        long toNano   = scan.ToNano;
        if (fromNano > toNano) { floor.Counted(0, 0); return []; }

        // WHAT THE STORE ALREADY KNOWS IT CANNOT READ in this window — a segment lost on an earlier request, a
        // range startup could not load, a cold tier not all loaded — with its height, and without a floor: no
        // read makes it good. Asked BEFORE the snapshot is taken, as the search asks it: a deferred segment is
        // published first and its range removed after.
        if (_coldTierIncomplete) floor.MetUnreadable(toNano);
        if (_unreadable.HighestOverlap(fromNano, toNano) is { } lost)   floor.MetUnreadable(lost);
        if (_vanished.HighestOverlap(fromNano, toNano) is { } vanished) floor.MetUnreadable(vanished);

        // The soft stop, already spent: nothing read, the floor at the window's top.
        if (scan.Stop.IsCancellationRequested)
        {
            floor.StoppedAbove(toNano, SpanScanStop.Time);
            floor.Counted(0, 0);
            return [];
        }

        var services = SpanServiceScope.Of(scan.Predicate);
        if (services.IsNone) { floor.Counted(0, 0); return []; }   // no service can answer it: nothing to read

        var run = new SpanScanRun(scan, scan.Evaluator ?? new SpanPredicateEvaluator(scan.Predicate), services,
                                  TraceQLExecutor.ExtractHints(scan.Predicate), scan.Budget, ct)
        {
            BlockDecoded = _scanBlockDecodedForTest,
        };

        // The unflushed spans, captured under the read lock and walked after it — BEFORE the cold list is taken:
        // a flush that lands in between puts its spans in both, never in neither.
        UnflushedRuns runs;
        _lock.EnterReadLock();
        try
        {
            runs = UnflushedRunsLocked();
            _hotSearchCapturedForTest?.Invoke(runs.Flushing.ToArray(), runs.Hot.ToArray());
        }
        finally { _lock.ExitReadLock(); }
        _hotSearchPassForTest?.Invoke();

        var ordered = _coldSegments;
        _searchSnapshotTakenForTest?.Invoke(ct);

        var hot     = new HotScan(runs.Flushing, runs.FlushingStarts, runs.Hot, runs.HotStarts, fromNano, toNano);
        var open    = new PriorityQueue<(SpanSegmentInfo Segment, SpanReader.ScanCursor Cursor), long>(NewestFirst);
        var buffers = new SpanReader.ScanBuffers();
        try
        {
            int nextSegment = NextRelevant(ordered, 0, fromNano, toNano, services);
            while (true)
            {
                // The three heads: the next unflushed item, the open segment with the newest unread start, the
                // next segment not yet opened (by MaxStartNano, descending: none after it starts higher).
                bool hasHot  = hot.TryPeek(toNano, out long hotTop);
                bool hasOpen = open.TryPeek(out _, out long openTop);
                bool hasSeg  = nextSegment < ordered.Length;
                long segTop  = hasSeg ? Math.Min(ordered[nextSegment].MaxStartNano, toNano) : long.MinValue;
                if (!hasHot && !hasOpen && !hasSeg) break;   // read out

                long top = long.MinValue;
                if (hasHot  && hotTop  > top) top = hotTop;
                if (hasOpen && openTop > top) top = openTop;
                if (hasSeg  && segTop  > top) top = segTop;

                // THE STOPS, on the height of the newest thing left — everything not read lies at or below it.
                if (run.ClosedAt(top))                  { floor.StoppedAbove(top, SpanScanStop.Limit);  break; }
                if (run.Spent && top < run.SpentAt)     { floor.StoppedAbove(top, SpanScanStop.Budget); break; }
                if (scan.Stop.IsCancellationRequested)  { floor.StoppedAbove(top, SpanScanStop.Time);   break; }
                ct.ThrowIfCancellationRequested();

                if (hasSeg && segTop == top)
                {
                    // Opened when the walk reaches its top, not before: a segment the walk never gets down to
                    // costs nothing.
                    var seg = ordered[nextSegment];
                    nextSegment = NextRelevant(ordered, nextSegment + 1, fromNano, toNano, services);
                    OpenForScan(seg, segTop, run, open, floor);
                    continue;
                }

                if (hasHot && hotTop == top)
                {
                    hot.ReadNext(run);
                    run.NoteSpent(hotTop);   // read whole: its top is the instant it may have run out in
                    continue;
                }

                var (segment, cursor) = open.Dequeue();
                long before = cursor.Upper;
                SpanReader.ScanStepEnd end;
                try
                {
                    end = SpanReader.ScanStep(cursor, run, buffers);
                }
                catch (Exception ex) when (ex is not OperationCanceledException and not TraceQLException)
                {
                    // Abandoned part-read. What it gave before stays — those spans were read — and what it
                    // had not reached is a hole with a height: the top of what was left.
                    cursor.Dispose();
                    MeetScanFault(segment, before, ex, floor);
                    continue;
                }
                catch
                {
                    // THE READ'S OWN END — cancelled, or its filter's fault (a pattern past its clock, the query's
                    // matches past their budget) — goes up as it came. The cursor was taken out of line for this
                    // step, so the finally below, which empties the line, never sees it: let go here, or its file
                    // stays open until a collection finalizes the stream — a handle held for nothing, and the disk
                    // of a segment that retention or a merge deletes held with it until then. (Before the readers
                    // shared delete, a Windows delete under it failed, and the next start adopted the .trc again.)
                    cursor.Dispose();
                    throw;
                }

                if (end == SpanReader.ScanStepEnd.ReadOut) { cursor.Dispose(); continue; }
                // More to read, or the soft stop met inside a segment read whole: back in line at the top of
                // what is left of it — the stop above then names it.
                open.Enqueue((segment, cursor), cursor.Upper);
            }
        }
        finally
        {
            while (open.TryDequeue(out var item, out _)) item.Cursor.Dispose();
            buffers.Return();
            hot.Return();
        }
        _hotSearchVisitedForTest?.Invoke(run.HotRead);
        return Finish(run, floor);
    }

    /// <summary>The walk's order: the newest start first.</summary>
    private static readonly Comparer<long> NewestFirst = Comparer<long>.Create(static (a, b) => b.CompareTo(a));

    /// <summary>The first segment at or after <paramref name="from"/> that can hold a span of the window the filter could select.</summary>
    private static int NextRelevant(SpanSegmentInfo[] ordered, int from, long fromNano, long toNano, SpanServiceScope services)
    {
        for (int j = from; j < ordered.Length; j++)
        {
            var s = ordered[j];
            if (s.MaxStartNano >= fromNano && s.MinStartNano <= toNano &&
                (s.Services.Length == 0 || services.AdmitsAny(s.Services)))
                return j;
        }
        return ordered.Length;
    }

    /// <summary>Opens a segment for the walk and puts it in line, or meets the fault that kept it shut.</summary>
    private void OpenForScan(SpanSegmentInfo seg, long ceiling, SpanScanRun run,
                             PriorityQueue<(SpanSegmentInfo, SpanReader.ScanCursor), long> open, SpanScanFloor floor)
    {
        _beforeColdSegmentRead?.Invoke(seg);
        SpanReader.ScanCursor? cursor;
        try
        {
            _scanSegmentOpeningForTest?.Invoke(seg);
            cursor = SpanReader.OpenScanCursor(seg.FilePath, run, ceiling, trustOrder: !seg.HeaderRangeSuspect);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            MeetScanFault(seg, ceiling, ex, floor);
            return;
        }
        if (cursor is null) return;   // nothing in it the filter could select inside the window
        _beforeScanSegmentOpenForTest?.Invoke(seg);
        open.Enqueue((seg, cursor), cursor.Upper);
    }

    /// <summary>
    /// A segment the scan could not read, from <paramref name="aboveNano"/> down: gone or damaged — a hole with a
    /// height and no floor, the walk goes on below it; one that will open on the next ask — the floor held at
    /// its height, <see cref="SpanScanFloor.RetryAboveNano"/>.
    /// </summary>
    private void MeetScanFault(SpanSegmentInfo seg, long aboveNano, Exception ex, SpanScanFloor floor)
    {
        ColdReadFault fault;
        if (ex is FileNotFoundException) fault = MeetMissingSegmentFile(seg);
        else if (ex is DirectoryNotFoundException)
        {
            _logger.LogWarning(
                "Span scan: could not reach segment {File} — the data directory is not there. " +
                "The segment stays in the snapshot for the next request", seg.FilePath);
            fault = ColdReadFault.Transient;
        }
        else fault = ClassifyReadFailure(ex, "Span scan", seg.FilePath);

        if (IsPermanentFault(fault)) floor.MetUnreadable(aboveNano);
        else                         floor.StoppedAbove(aboveNano, SpanScanStop.Fault);
    }

    /// <summary>
    /// The heap's own floor recorded, and the spans kept handed over newest first — those at or below the
    /// scan's own floor left out: the reading is of <c>(StopFloorNano, to]</c>, and a span below it was met
    /// on the way, not read to. All but the spans of an instant the heap CUT when the floor is that instant:
    /// those are handed over, and the cut said (<see cref="SpanScanFloor.InstantCut"/>) — dropped, a page of
    /// that instant alone would hand over nothing and come back to it for ever.
    /// </summary>
    internal static List<SpanRecord> Finish(SpanScanRun run, SpanScanFloor floor)
    {
        if (run.TurnedAway != long.MinValue) floor.StoppedAbove(run.TurnedAway, SpanScanStop.Limit);
        var kept = run.TakeNewestFirst();
        long stop = floor.StopFloorNano;
        bool cut  = run.CutAt != long.MinValue && run.CutAt == stop;
        if (stop != long.MinValue)
        {
            int keep = kept.Count;
            while (keep > 0 && (kept[keep - 1].StartTimeUnixNano < stop || (!cut && kept[keep - 1].StartTimeUnixNano == stop))) keep--;
            if (keep < kept.Count) kept.RemoveRange(keep, kept.Count - keep);
        }
        if (cut) floor.CutInstant();
        floor.Counted(run.Examined, kept.Count);
        return kept;
    }

    // ── The unflushed spans ──────────────────────────────────────────────────

    /// <summary>
    /// The unflushed spans as items of the walk, newest first: the blocks of each run's start index by their
    /// largest start, each run's outliers by their own — the order of the search's hot pass
    /// (<see cref="NewestMatches"/>), one item at a time. A run captured without its index is one item that
    /// may hold anything: read first, whole.
    /// </summary>
    private ref struct HotScan
    {
        private readonly ReadOnlySpan<SpanRecord> _flushing;
        private readonly ReadOnlySpan<SpanRecord> _hot;
        private readonly SpanStartView            _flushingStarts;
        private readonly SpanStartView            _hotStarts;
        private readonly HotBlock[]               _blocks;
        private readonly HotOutlier[]             _flushingOut;
        private readonly HotOutlier[]             _hotOut;
        private readonly int _n, _m0, _m1;
        private int _nb, _n0, _n1;

        public HotScan(ReadOnlySpan<SpanRecord> flushing, SpanStartView flushingStarts,
                       ReadOnlySpan<SpanRecord> hot,      SpanStartView hotStarts, long fromNano, long toNano)
        {
            _flushing       = flushing;
            _hot            = hot;
            _flushingStarts = flushingStarts;
            _hotStarts      = hotStarts;
            _blocks      = ArrayPool<HotBlock>.Shared.Rent(Math.Max(1, BlockCount(flushing.Length, flushingStarts) + BlockCount(hot.Length, hotStarts)));
            _flushingOut = ArrayPool<HotOutlier>.Shared.Rent(Math.Max(1, OutliersIn(flushingStarts, fromNano, toNano)));
            _hotOut      = ArrayPool<HotOutlier>.Shared.Rent(Math.Max(1, OutliersIn(hotStarts,      fromNano, toNano)));

            int candidates = 0;
            _n  = AddBlocks(_blocks, 0,  run: 0, flushing.Length, flushingStarts, fromNano, toNano, ref candidates);
            _n  = AddBlocks(_blocks, _n, run: 1, hot.Length,      hotStarts,      fromNano, toNano, ref candidates);
            _m0 = AddOutliers(_flushingOut, run: 0, flushingStarts, fromNano, toNano);
            _m1 = AddOutliers(_hotOut,      run: 1, hotStarts,      fromNano, toNano);

            _blocks.AsSpan(0, _n).Sort(static (a, b) =>
                a.Max != b.Max ? b.Max.CompareTo(a.Max)
              : a.Run != b.Run ? b.Run.CompareTo(a.Run)
              :                  b.From.CompareTo(a.From));
            _flushingOut.AsSpan(0, _m0).Sort(NewestOutlierFirst);
            _hotOut.AsSpan(0, _m1).Sort(NewestOutlierFirst);
        }

        /// <summary>The newest start the next item can hold, at most <paramref name="toNano"/>; false when none is left.</summary>
        public readonly bool TryPeek(long toNano, out long top)
        {
            if (_nb >= _n && _n0 >= _m0 && _n1 >= _m1) { top = long.MinValue; return false; }
            bool one = NextIsOutlier(out bool live);
            top = Math.Min(toNano, !one ? _blocks[_nb].Max : live ? _hotOut[_n1].Start : _flushingOut[_n0].Start);
            return true;
        }

        /// <summary>Reads the next item whole, each span in it offered to the scan.</summary>
        public void ReadNext(SpanScanRun run)
        {
            if (NextIsOutlier(out bool live))
            {
                if (live) OfferHot(_hot[_hotOut[_n1++].Position], run);
                else      OfferHot(_flushing[_flushingOut[_n0++].Position], run);
                return;
            }

            ref readonly var block = ref _blocks[_nb++];
            var spans  = block.Run == 0 ? _flushing : _hot;
            var starts = block.Run == 0 ? _flushingStarts : _hotStarts;
            int skip   = block.OutFrom;
            int skipAt = skip < starts.Outliers ? starts.OutlierPosition(skip) : int.MaxValue;
            for (int i = block.From; i < block.To; i++)
            {
                if (i == skipAt)   // an outlier: read as an item of its own, if it starts in the window
                {
                    skipAt = ++skip < starts.Outliers ? starts.OutlierPosition(skip) : int.MaxValue;
                    continue;
                }
                OfferHot(spans[i], run);
            }
        }

        /// <summary>Whether the next item is an outlier — and whose: the live tier's at a tie — as the hot pass orders them.</summary>
        private readonly bool NextIsOutlier(out bool live)
        {
            live = _n1 < _m1 && (_n0 == _m0 || _hotOut[_n1].Start >= _flushingOut[_n0].Start);
            return (live || _n0 < _m0) && (_nb == _n || ComesFirst(live ? _hotOut[_n1] : _flushingOut[_n0], _blocks[_nb]));
        }

        public readonly void Return()
        {
            ArrayPool<HotBlock>.Shared.Return(_blocks);
            ArrayPool<HotOutlier>.Shared.Return(_flushingOut);
            ArrayPool<HotOutlier>.Shared.Return(_hotOut);
        }
    }

    /// <summary>One unflushed span: the window, the service, the hints, then the filter — asked, and counted — and the heap.</summary>
    internal static void OfferHot(SpanRecord s, SpanScanRun run)
    {
        run.HotRead++;
        long ts = s.StartTimeUnixNano;
        if (ts < run.FromNano || ts > run.ToNano) return;
        if (!run.Services.Admits(s.ServiceName)) return;
        run.Ct.ThrowIfCancellationRequested();
        if (!run.PassesHints(s.ParentSpanId, s.DurationNanos, s.Status, s.HttpStatusCode)) return;
        run.Examined++;
        if (run.Evaluator.Evaluate(s) != true) return;
        // Kept as it is: an unflushed record is never changed, and the search hands it over the same way.
        if (run.Judge(s.TraceId, s.SpanId, ts) == SpanScanRun.Verdict.Keep) run.Add(s);
    }
}
