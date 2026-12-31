using System.Buffers;
using Ameto.Tracing.Storage.Segments;
using Ameto.Tracing.TraceQL;

namespace Ameto.Tracing.Storage;

// ── The span scan (Д1) ───────────────────────────────────────────────────────────
//
// A search that hands its caller the newest spans its hints let through, and leaves the filter to the
// caller, spends its limit on spans the caller then throws away: a page of the newest spans of any route
// held one match in a hundred. ScanSpansAsync takes the filter itself and asks it inside the read, so the
// limit counts selected spans only, the budget counts the spans the filter is asked about — those its
// hints let through — and every selected span above the floor it reports is handed over.

public sealed partial class TraceStorageEngine
{
    /// <summary>
    /// <see cref="ITraceProvider.ScanSpansAsync"/>: the newest spans of the window the filter selects.
    ///
    /// <para><b>ONE WALK, NEWEST FIRST, OVER EVERYTHING.</b> The unflushed spans (by the blocks of their start
    /// index and its outliers) and the pages of all files are each an item with a height — the newest start it
    /// can still hold — and the walk always reads the highest. One heap keeps the newest
    /// <see cref="SpanScan.Limit"/> selected spans of all of them. Read one source after another instead, a
    /// budget spent in the first of two that reach the window's top left the second's top as the floor: the
    /// window's top, page after page, and the pager stood still.</para>
    ///
    /// <para><b>WHERE IT STOPS</b> (<see cref="SpanScanFloor"/>): at the height of the next item, when the heap is
    /// full and nothing there could get in (<see cref="SpanScanStop.Limit"/> — nothing of the oldest instant either,
    /// once that is cut: <see cref="SpanScanRun.CutAt"/>), when the budget ran out in an
    /// instant above it (<see cref="SpanScanStop.Budget"/> — the instant is read whole: everything that might hold
    /// it is read first), or at the soft stop (<see cref="SpanScanStop.Time"/>). A page that could not be read
    /// right now holds <see cref="SpanScanFloor.RetryAboveNano"/>; one damaged or gone, or a file that never
    /// opened, lifts <see cref="SpanScanFloor.UnreadableAboveNano"/> and holds no floor. The walk goes on below
    /// either.</para>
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

    /// <summary>Test seam: a scan, a fold or a read of many traces has taken its view and is about to read it. It is handed the read's token.</summary>
    internal Action<CancellationToken>? _searchSnapshotTakenForTest;

    /// <summary>Test seam: how many unflushed spans the scan that just ended looked at, in the window or not.</summary>
    internal Action<int>? _hotSearchVisitedForTest;

    /// <summary>Test seam: a scan, or a read of many traces, of THIS engine opens a page of a file — its number in the file.</summary>
    internal Action<int>? _pageReadForTest;

    private List<SpanRecord> ScanSpansCore(SpanScan scan, SpanScanFloor floor, CancellationToken ct)
    {
        long fromNano = scan.FromNano;
        long toNano   = scan.ToNano;
        if (fromNano > toNano) { floor.Counted(0, 0); return []; }

        // What is known to be missing of this window: with its height, and without a floor. Before the view is
        // taken, as every read asks it.
        if (_unreadable.HighestOverlap(fromNano, toNano) is { } lost) floor.MetUnreadable(lost);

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
            PageRead = _pageReadForTest,
        };

        using var view = TakeView();
        _searchSnapshotTakenForTest?.Invoke(ct);

        var hot = new HotScan(view.Runs.Flushing, view.Runs.FlushingStarts, view.Runs.Hot, view.Runs.HotStarts, fromNano, toNano);
        try
        {
            using var pages = new PageScan(view.Files, run, _pools);
            while (true)
            {
                bool hasHot  = hot.TryPeek(toNano, out long hotTop);
                bool hasPage = pages.TryPeek(out long pageTop);
                if (!hasHot && !hasPage) break;   // read out
                bool takesHot = hasHot && (!hasPage || hotTop >= pageTop);
                long top      = takesHot ? hotTop : pageTop;

                // THE STOPS, on the height of the newest thing left — everything not read lies at or below it.
                if (run.ClosedAt(top))                  { floor.StoppedAbove(top, SpanScanStop.Limit);  break; }
                if (run.Spent && top < run.SpentAt)     { floor.StoppedAbove(top, SpanScanStop.Budget); break; }
                if (scan.Stop.IsCancellationRequested)  { floor.StoppedAbove(top, SpanScanStop.Time);   break; }
                ct.ThrowIfCancellationRequested();

                if (takesHot) hot.ReadNext(run);
                else
                    try { pages.ReadNext(); }
                    catch (Exception fault) when (SpanSegment.IsReadFault(fault))
                    {
                        if (_store.Met(pages.Reading!, fault)) floor.MetUnreadable(top);
                        else                                   floor.StoppedAbove(top, SpanScanStop.Fault);
                    }
                run.NoteSpent(top);   // read whole: its top is the instant the budget may have run out in
            }
        }
        finally { hot.Return(); }
        _hotSearchVisitedForTest?.Invoke(run.HotRead);
        return Finish(run, floor);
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
        // A page of a file is asked about whole, however little of it lies above the floor: that part is told by the
        // share of the selected spans that are handed over.
        long passed = stop == long.MinValue || run.Selected == 0 ? run.Examined : run.Examined * kept.Count / run.Selected;
        floor.Counted(run.Examined, kept.Count, passed);
        return kept;
    }
}
