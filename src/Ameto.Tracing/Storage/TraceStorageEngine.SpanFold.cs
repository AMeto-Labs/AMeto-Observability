using Ameto.Tracing.Storage.Segments;
using Ameto.Tracing.TraceQL;

namespace Ameto.Tracing.Storage;

public sealed partial class TraceStorageEngine : ISpanFold
{
    /// <summary>Test seam: what the next fold knows its spans again by.</summary>
    internal SpanCopies? _copiesForTest;

    /// <inheritdoc/>
    public void FoldSpans(SpanFold fold, SpanTake take, TraceReadReport report, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(fold);
        ArgumentNullException.ThrowIfNull(take);
        ArgumentNullException.ThrowIfNull(report);
        if (!TryEnterEngine()) return;
        try     { FoldSpansCore(fold, take, report, ct); }
        finally { ExitEngine(); }
    }

    private void FoldSpansCore(SpanFold fold, SpanTake take, TraceReadReport report, CancellationToken ct)
    {
        if (fold.FromNano > fold.ToNano) return;

        // Before the view is taken, as every read asks it.
        if (_unreadable.HighestOverlap(fold.FromNano, fold.ToNano) is not null) report.Missed(TraceReadGaps.Unreadable);
        if (fold.Stop.IsCancellationRequested) { report.WasStopped(); return; }

        var services = SpanServiceScope.Of(fold.Predicate);
        if (services.IsNone) return;   // no service can answer it: nothing to read

        using var view = TakeView();
        _searchSnapshotTakenForTest?.Invoke(ct);

        long traces = view.Runs.Flushing.Length + view.Runs.Hot.Length;
        foreach (var file in view.Files) traces += file.CutTraces;
        using var run = new SpanFoldRun(fold, services, take, traces, ct) { PageRead = _pageReadForTest, Copies = _copiesForTest ?? new SpanCopies() };

        var hot = new HotScan(view.Runs.Flushing, view.Runs.FlushingStarts, view.Runs.Hot, view.Runs.HotStarts, fold.FromNano, fold.ToNano);
        try
        {
            while (!run.Done && !report.Stopped && hot.TryPeek(fold.ToNano, out _))
                if (GoesOn()) hot.ReadNext(run);
        }
        finally { hot.Return(); }

        using var pages = new PageFold(view.Files, run, _pools);
        while (!run.Done && !report.Stopped && pages.HasNext)
        {
            if (!GoesOn()) break;
            try { pages.ReadNext(); }
            catch (Exception fault) when (SpanSegment.IsReadFault(fault))
            {
                report.Missed(_store.Met(pages.Reading!, fault) ? TraceReadGaps.Unreadable : TraceReadGaps.Retry);
            }
        }
        run.ThrowIfFailed();
        if (run.Copies.IsFull) report.Missed(TraceReadGaps.Limit);

        bool GoesOn()
        {
            ct.ThrowIfCancellationRequested();
            if (fold.Stop.IsCancellationRequested) report.WasStopped();
            return !report.Stopped;
        }
    }
}
