using Ameto.Columnar;
using Ameto.Tracing.Storage.Segments;
using Ameto.Tracing.TraceQL;

namespace Ameto.Tracing.Storage;

// ── Many traces by id (Д5) ───────────────────────────────────────────────────────
//
// A scan meets a trace by some of its spans: those above its floor. A page's row built from those alone
// said of a trace what the page had seen of it — half its spans, no error when the error lay below — and
// the next page met the same trace again. This read takes the traces a page met and hands over every
// span of them the filter selects, wherever in the window it lies.

public sealed partial class TraceStorageEngine
{
    /// <summary>
    /// <see cref="ITraceProvider.ReadTracesAsync"/>: every selected span of the traces, each once.
    ///
    /// <para><b>The unflushed spans first, then the files</b>, the newest first; of a span met twice the first copy
    /// is kept. Of a file only the pages are read that its directory names for the traces.</para>
    ///
    /// <para><b>What it could not read</b> is said of the traces the page was to be read for — of every trace, when
    /// it was the directory. A store still loading is not said here, as the scan does not say it: the
    /// caller asks <see cref="Availability"/>, before its scan (<see cref="TraceQLPager"/> does).</para>
    /// </summary>
    public IAsyncEnumerable<SpanRecord> ReadTracesAsync(TraceRead read, TraceReadReport report, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(read);
        ArgumentNullException.ThrowIfNull(report);
        ArgumentNullException.ThrowIfNull(read.TraceIds);
        ArgumentNullException.ThrowIfNull(read.Predicate);
        ArgumentOutOfRangeException.ThrowIfLessThan(read.MaxSpansPerTrace, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(read.MaxSpans, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(read.MaxRows, 1);
        return ReadTracesIterator(read, report, ct);
    }

    /// <summary>
    /// Spans are handed over as they are read, a page at a time: the engine is not left before the last of them is
    /// taken, or the caller has given up.
    /// </summary>
    private async IAsyncEnumerable<SpanRecord> ReadTracesIterator(
        TraceRead read, TraceReadReport report, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        if (!TryEnterEngine())
        {
            report.Missed(TraceReadGaps.Retry);
            yield break;
        }
        try
        {
            foreach (var s in ReadTracesCore(read, report, ct)) yield return s;
        }
        finally { ExitEngine(); }
        await Task.CompletedTask.ConfigureAwait(false);   // an iterator whose every step completes at once
    }

    private IEnumerable<SpanRecord> ReadTracesCore(TraceRead read, TraceReadReport report, CancellationToken ct)
    {
        if (read.FromNano > read.ToNano || read.TraceIds.Count == 0) yield break;
        if (read.Stop.IsCancellationRequested) { report.WasStopped(); yield break; }
        var services = SpanServiceScope.Of(read.Predicate);
        if (services.IsNone) yield break;   // no service can answer it: nothing to read

        var lost = _unreadable.Capture();
        var run  = new TraceBatchRun(read, services, report, ct) { PageRead = _pageReadForTest };
        var (unflushed, files) = TakeAll();
        try
        {
            _searchSnapshotTakenForTest?.Invoke(ct);
            foreach (var some in TakeUnflushed(unflushed, run))
            {
                foreach (var s in some) yield return s;
                some.Clear();
            }

            using var pages = new TraceBatchPages(files.Files, run, _pools, (file, fault, ids) =>
            {
                var gap = _store.Met(file, fault) ? TraceReadGaps.Unreadable : TraceReadGaps.Retry;
                if (ids is null) report.Missed(gap);
                else foreach (var id in ids) report.Missed(id, gap);
            });
            while (!run.Exhausted && pages.HasNext())
            {
                if (read.Stop.IsCancellationRequested) { report.WasStopped(); yield break; }
                ct.ThrowIfCancellationRequested();
                pages.ReadNext();
                foreach (var s in run.Taken) yield return s;
                run.Taken.Clear();
            }
        }
        finally { files.LetGo(); }

        // What the store knows it cannot read, where a trace was — by the spans the filter selected of it, which is
        // all this read knows of its time. A loss elsewhere in the window is the scan's to say, of the window.
        for (int t = 0; t < run.Ids.Length; t++)
            if (run.TryExtent(t, out long first, out long last) && lost.Overlaps(first, Math.Min(last, read.ToNano)))
                report.Missed(run.Ids[t], TraceReadGaps.Unreadable);
    }

    /// <summary>The spans in memory and the files of one moment: these held, for the caller to let go.</summary>
    private (UnflushedRuns Unflushed, SegmentList Files) TakeAll()
    {
        var view = TakeView();
        return (view.Runs, view.List);
    }

    /// <summary>
    /// The traces' unflushed spans, some at a time and each time in the same list, which the caller clears: they are copies, and all of
    /// them at once may be more than they take in memory themselves.
    /// </summary>
    private static IEnumerable<List<SpanRecord>> TakeUnflushed(UnflushedRuns unflushed, TraceBatchRun run)
    {
        const int MostSpans = 512, MostBytes = 1 << 20;
        using var draft = new SpanDraft();
        using var found = new Pooled<int>();
        long bytes = 0;
        for (int i = 0; i < 2 * run.Ids.Length; i++)
        {
            // The live tier first: a span in both is the same span, met again.
            var tier = i % 2 == 0 ? unflushed.Hot : unflushed.Flushing;
            tier.Find(run.Ids[i / 2], found);
            for (int k = 0; k < found.Count; k++)
            {
                int count = run.Taken.Count;
                OfferHot(tier.Spans, found[k], run, draft);
                if (run.Taken.Count == count) continue;
                bytes += run.Taken[count].AttributesBytes.Length;
                if (count + 1 < MostSpans && bytes < MostBytes) continue;
                yield return run.Taken;
                bytes = 0;
            }
        }
        yield return run.Taken;
    }
}
