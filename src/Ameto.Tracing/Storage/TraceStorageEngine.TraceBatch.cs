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
    /// <para><b>The unflushed spans first, then the segments</b>, the newest first — the order
    /// <see cref="GetTraceAsync(TraceId, CancellationToken)"/> takes them in and for its reason: a flush that lands in
    /// between puts its spans in both, never in neither, and the copy kept is the unflushed one.</para>
    ///
    /// <para><b>A segment is skipped, or read by its places, on the rule of the one-trace read</b>: only when the
    /// catalog says the index covers it, a run answered for it in this read's own lookups, and none failed to. Any
    /// other is read whole, within the window — which <see cref="TraceRead.MaxRows"/> bounds.</para>
    ///
    /// <para><b>What it could not read</b> is told as the one-trace read tells it, of the traces the index placed in
    /// the file — of every trace, when it could not say. A file replaced under the read is made good by reading what
    /// replaced it. The one difference: a store still loading is not said here, as the scan does not say it — the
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

    /// <summary>Test seam: the index of every cold block a read of many traces decodes. Per engine, as <see cref="_scanBlockDecodedForTest"/>.</summary>
    internal Action<uint>? _traceBlockDecodedForTest;

    /// <summary>A segment a read of many traces could not read, with the keys it was opened for; null — for every trace.</summary>
    private readonly record struct BatchFault(SpanSegmentInfo Segment, ColdReadFault Fault, List<SpanReader.KeyPlace>? Places);

    private IEnumerable<SpanRecord> ReadTracesCore(TraceRead read, TraceReadReport report, CancellationToken ct)
    {
        if (read.FromNano > read.ToNano || read.TraceIds.Count == 0) yield break;
        if (read.Stop.IsCancellationRequested) { report.WasStopped(); yield break; }
        var services = SpanServiceScope.Of(read.Predicate);
        if (services.IsNone) yield break;   // no service can answer it: nothing to read

        var unreadable = _unreadable.Capture();   // before the snapshot of the segments: see UnreadableRegionLog.Capture
        var run = new TraceBatchRun(read, services, report, ct) { BlockDecoded = _traceBlockDecodedForTest };

        TakeUnflushed(run);
        var segments = _coldSegments;
        _searchSnapshotTakenForTest?.Invoke(ct);
        foreach (var s in run.Taken) yield return s;
        run.Taken.Clear();

        var faults  = new List<BatchFault>();
        var buffers = new SpanReader.ScanBuffers();
        SpanReader.TraceSegmentRead? open = null;
        try
        {
            for (bool recovery = false; ; recovery = true)
            {
                var index = LookUpAll(run);
                for (int i = NextRelevant(segments, 0, read.FromNano, read.ToNano, services);
                     i < segments.Length && !run.Exhausted;
                     i = NextRelevant(segments, i + 1, read.FromNano, read.ToNano, services))
                {
                    var seg = segments[i];
                    if (!index.TryPlaces(seg.SegmentId, out var places)) continue;   // cleared: none of the traces is in it

                    open = OpenForTraces(seg, places, run, faults);
                    while (open is not null)
                    {
                        if (read.Stop.IsCancellationRequested) { report.WasStopped(); yield break; }
                        ct.ThrowIfCancellationRequested();
                        bool more = StepTraces(open, seg, places, run, buffers, faults);
                        foreach (var s in run.Taken) yield return s;
                        run.Taken.Clear();
                        if (more) continue;
                        open.Dispose();
                        open = null;
                    }
                }

                // As the one-trace read: a file that would not open may have been replaced, and what replaced it is
                // read once; what is still missing after that is said.
                if (faults.Count == 0) break;
                var now = _coldSegments;
                foreach (var f in faults)
                    Say(f, recovery ? (IsPermanentFault(f.Fault) ? TraceReadGaps.Unreadable : TraceReadGaps.Retry)
                                    : GapOf(f.Segment, f.Fault, now), run, report);
                if (recovery || run.Exhausted) break;
                segments = AppearedSince(segments, now);
                if (segments.Length == 0) break;
                faults.Clear();
            }
        }
        finally
        {
            open?.Dispose();
            buffers.Return();
        }

        // What the store knows it cannot read, where a trace was — by the spans the filter selected of it, which is
        // all this read knows of its time. A loss elsewhere in the window is the scan's to say, of the window.
        for (int t = 0; t < run.Ids.Length; t++)
            if (run.TryExtent(t, out long first, out long last) && LossOverlaps(unreadable, first, Math.Min(last, read.ToNano)))
                report.Missed(run.Ids[t], TraceReadGaps.Unreadable);
    }

    /// <summary>The traces' unflushed spans: both runs, captured under the read lock and walked after it.</summary>
    private void TakeUnflushed(TraceBatchRun run)
    {
        UnflushedRuns runs;
        _lock.EnterReadLock();
        try     { runs = UnflushedRunsLocked(); }
        finally { _lock.ExitReadLock(); }

        // The live tier first: a span in both is the same span, met again.
        foreach (var s in runs.Hot)
            if (run.Wants(s.TraceId)) OfferHot(s, run);
        foreach (var s in runs.Flushing)
            if (run.Wants(s.TraceId)) OfferHot(s, run);
    }

    private SpanReader.TraceSegmentRead? OpenForTraces(
        SpanSegmentInfo seg, List<SpanReader.KeyPlace>? places, TraceBatchRun run, List<BatchFault> faults)
    {
        _beforeColdSegmentRead?.Invoke(seg);
        try
        {
            _traceSegmentOpeningForTest?.Invoke(seg);
            return SpanReader.OpenForTraces(seg.FilePath, run, places, seg.SpanCount, trustOrder: !seg.HeaderRangeSuspect);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            faults.Add(new(seg, MeetTraceReadFault(seg, ex), places));
            return null;
        }
    }

    private bool StepTraces(
        SpanReader.TraceSegmentRead open, SpanSegmentInfo seg, List<SpanReader.KeyPlace>? places, TraceBatchRun run,
        SpanReader.ScanBuffers buffers, List<BatchFault> faults)
    {
        try { return open.Step(buffers); }
        catch (Exception ex) when (ex is not OperationCanceledException and not TraceQLException)
        {
            // Abandoned part-read: what it gave stays. The read's own end — cancelled, or its filter's fault — goes up.
            faults.Add(new(seg, MeetTraceReadFault(seg, ex), places));
            return false;
        }
    }

    private static void Say(BatchFault fault, TraceReadGaps gap, TraceBatchRun run, TraceReadReport report)
    {
        if (gap == TraceReadGaps.None) return;
        if (fault.Places is null) { report.Missed(gap); return; }
        foreach (var id in run.Ids)
        {
            int key = run.PlaceOfKey(TraceIndexFile.KeyOf(id));
            foreach (var p in fault.Places)
                if (p.Key == key) { report.Missed(id, gap); break; }
        }
    }

    private static SpanSegmentInfo[] AppearedSince(SpanSegmentInfo[] before, SpanSegmentInfo[] now)
    {
        var known = new HashSet<string>(before.Length, StringComparer.Ordinal);
        foreach (var s in before) known.Add(s.FilePath);
        var appeared = new List<SpanSegmentInfo>();
        foreach (var s in now)
            if (!known.Contains(s.FilePath)) appeared.Add(s);
        return [.. appeared];
    }

    // ── What the index says ──────────────────────────────────────────────────

    /// <summary>The index's answers for every key of a read, put together: where the keys are, and which segments they speak for.</summary>
    private sealed class BatchIndexAnswer
    {
        public IReadOnlySet<ulong>?  Covered;
        public HashSet<ulong>?       Unanswerable;
        public readonly List<HashSet<ulong>?> AnsweredFor = [];
        public readonly Dictionary<ulong, List<SpanReader.KeyPlace>> Places = [];

        /// <summary>
        /// Whether the segment is to be read; <paramref name="places"/> — where in it, or null when the index does
        /// not answer for it. The rule of <see cref="GetTraceCoreAsync"/>, held by every one of the lookups.
        /// </summary>
        public bool TryPlaces(ulong segmentId, out List<SpanReader.KeyPlace>? places)
        {
            places = null;
            if (Covered is null || segmentId == 0 || !Covered.Contains(segmentId)) return true;
            if (Unanswerable?.Contains(segmentId) == true) return true;
            foreach (var answered in AnsweredFor)
                if (answered?.Contains(segmentId) != true) return true;
            return Places.TryGetValue(segmentId, out places);
        }
    }

    private BatchIndexAnswer LookUpAll(TraceBatchRun run)
    {
        var all = new BatchIndexAnswer();
        if (!_index.HasRuns) return all;
        all.Covered = _manifest.CoverageSnapshot();   // BEFORE the lookups: see GetTraceCoreAsync
        _betweenCoverageAndLookupForTest?.Invoke();
        for (int key = 0; key < run.KeyTraces.Length; key++)
        {
            run.Ct.ThrowIfCancellationRequested();
            var answer = _index.Lookup(run.KeyTraces[key], rowsPerBlock: SpanWriter.BlockSize);
            // One shared set for as long as the open runs stay the same: kept once, not per lookup.
            if (all.AnsweredFor.Count == 0 || !ReferenceEquals(all.AnsweredFor[^1], answer.AnsweredFor))
                all.AnsweredFor.Add(answer.AnsweredFor);
            if (answer.Unanswerable is { } not)
                (all.Unanswerable ??= []).UnionWith(not);
            foreach (var hit in answer.Hits)
            {
                if (!all.Places.TryGetValue(hit.SegmentId, out var places))
                    all.Places[hit.SegmentId] = places = [];
                for (int i = 0; i < hit.Offsets.Length; i += 2)   // pairs, a block and the rows in it: see TraceIndexHit
                    places.Add(new(key, (int)hit.Offsets[i], (int)hit.Offsets[i + 1]));
            }
        }
        return all;
    }
}
