using System.Runtime.CompilerServices;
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

        SpanFoldRun? run   = null;
        SegmentList? files = null;
        try
        {
            FoldUnflushed(fold, services, take, report, ct, out files, out run);

            using var pages = new PageFold(files.Files, run, _pools);
            while (pages.HasNext && run.GoesOn(report))
            {
                try { pages.ReadNext(); }
                catch (Exception fault) when (SpanSegment.IsReadFault(fault))
                {
                    report.Missed(_store.Met(pages.Reading!, fault) ? TraceReadGaps.Unreadable : TraceReadGaps.Retry);
                }
            }
            run.ThrowIfFailed();
            if (run.Copies.IsFull) report.Missed(TraceReadGaps.Limit);
        }
        finally
        {
            run?.Dispose();
            files?.LetGo();
        }
    }

    /// <summary>
    /// Shows the spans no file has yet. A method of its own, for what it knows of them has to go when it returns: they are in a
    /// file soon, and nobody's then, while a long window may have a thousand pages to be read yet.
    /// </summary>
    /// <param name="files">The files there were at the same moment, held until the caller lets them go.</param>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void FoldUnflushed(
        SpanFold fold, SpanServiceScope services, SpanTake take, TraceReadReport report, CancellationToken ct, out SegmentList files, out SpanFoldRun run)
    {
        var view = TakeView();
        files    = view.List;

        long traces = view.Runs.Flushing.Length + view.Runs.Hot.Length;
        foreach (var file in files.Files) traces += file.CutTraces;
        run = new SpanFoldRun(fold, services, take, traces, ct) { PageRead = _pageReadForTest, Copies = _copiesForTest ?? new SpanCopies() };
        _searchSnapshotTakenForTest?.Invoke(ct);

        var hot = new HotScan(view.Runs.Flushing, view.Runs.FlushingStarts, view.Runs.Hot, view.Runs.HotStarts, fold.FromNano, fold.ToNano);
        try
        {
            while (hot.TryPeek(fold.ToNano, out _) && run.GoesOn(report)) hot.ReadNext(run, fromItsEnd: true);
        }
        finally { hot.Return(); }
    }
}
