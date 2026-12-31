using System.Buffers;

namespace Ameto.Tracing.Storage;

// ── The unflushed spans of a scan (#94) ────────────────────────────────────────
//
// A pager goes backwards through a window, and every page of it used to walk EVERY unflushed span — inside
// the engine's read lock, which the drainer's write holds queue behind. The pieces here read the two runs a
// view has, after the lock is gone, with the start index (SpanStartIndex) beside each: the newest of them
// first, and no further down than the scan goes.

public sealed partial class TraceStorageEngine
{
    /// <summary>
    /// The unflushed spans as items of the walk, newest first: the blocks of each run's start index by their
    /// largest start, each run's outliers by their own. A run captured without its index is one item that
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

            _n  = AddBlocks(_blocks, 0,  run: 0, flushing.Length, flushingStarts, fromNano, toNano);
            _n  = AddBlocks(_blocks, _n, run: 1, hot.Length,      hotStarts,      fromNano, toNano);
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
        /// <param name="fromItsEnd">The span that came last first: for a reader that keeps what it meets first, and puts nothing in order.</param>
        public void ReadNext(SpanScanRun run, bool fromItsEnd = false)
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

            // The outliers in it are read as items of their own, if they start in the window.
            int skip = block.OutFrom, skipTo = skip;
            while (skipTo < starts.Outliers && starts.OutlierPosition(skipTo) < block.To) skipTo++;
            for (int left = block.To - block.From; left > 0; left--)
            {
                int i = fromItsEnd ? block.From + left - 1 : block.To - left;
                if (skip < skipTo && i == starts.OutlierPosition(fromItsEnd ? skipTo - 1 : skip))
                {
                    if (fromItsEnd) skipTo--; else skip++;
                    continue;
                }
                OfferHot(spans[i], run);
            }
        }

        /// <summary>Whether the next item is an outlier — and whose: the live tier's at a tie.</summary>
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
        run.Selected++;
        // Kept as it is: an unflushed record is never changed.
        if (run.Judge(s.TraceId, s.SpanId, ts) == SpanScanRun.Verdict.Keep) run.Add(s);
    }

    /// <summary>
    /// One block of a run the walk may have to read: the largest start in it — the key the walk
    /// orders blocks by and stops on — and its span range. The smallest start is consulted once,
    /// to leave out a block that misses the window, and is not carried.
    ///
    /// <para>An index block's OUTLIERS (#127) are not in its range: each is a <see cref="HotOutlier"/>
    /// of its own, and <see cref="OutFrom"/> is the first of the run's outliers at or after
    /// <see cref="From"/> — positions ascend, so reading the block skips them without needing to know
    /// where they end. Every span is read through exactly one of the two. 24 bytes, as before #127:
    /// the walk's pooled buffer of these stays the size of the tier's block count.</para>
    /// </summary>
    private struct HotBlock
    {
        public long Max;
        public int  Run;      // 0 = the detached flush snapshot, 1 = the live tier
        public int  From;     // first span, inclusive
        public int  To;       // last span, exclusive
        public int  OutFrom;  // the run's first outlier at or after From: read as a HotOutlier
    }

    /// <summary>
    /// One outlier of a run (#127): a block of one span whose largest start is its exact start.
    /// Kept apart from the <see cref="HotBlock"/>s, in a buffer per run of that run's outliers in the
    /// WINDOW, 16 bytes each (#128 review F2). A run lists at most its cap, 4 096, so no buffer passes
    /// 64 KB, under the large-object threshold: as one-span <see cref="HotBlock"/>s of 32 bytes in the
    /// blocks' own buffer, sized by every outlier the runs held, 1 960 of them rented 128 KB, a list at
    /// its cap 256 KB, and both runs at theirs 512 KB.
    /// </summary>
    private struct HotOutlier
    {
        public long Start;
        public int  Run;
        public int  Position;
    }

    /// <summary>One run's outliers newest first; a run's positions are unique, so the order is total.</summary>
    private static readonly Comparison<HotOutlier> NewestOutlierFirst = static (a, b) =>
        a.Start != b.Start ? b.Start.CompareTo(a.Start) : b.Position.CompareTo(a.Position);

    /// <summary>
    /// The outlier comes before the block in the newest-first walk: the order one list sorted by
    /// largest start, then run, then first position, gave the two when it held both.
    /// </summary>
    private static bool ComesFirst(in HotOutlier o, in HotBlock b) =>
        o.Start != b.Max ? o.Start > b.Max
      : o.Run   != b.Run ? o.Run > b.Run
      :                    o.Position > b.From;

    /// <summary>Blocks a run contributes at most: its index's, or one for a run read unindexed.</summary>
    private static int BlockCount(int spans, SpanStartView starts) =>
        spans == 0 ? 0 : starts.IsIndexed ? starts.Blocks : 1;

    /// <summary>
    /// Appends the blocks of one run whose start range meets <c>[fromNano, toNano]</c>. An unindexed run is one
    /// block that may hold anything — read whole, and never the reason the walk stops.
    /// </summary>
    private static int AddBlocks(HotBlock[] blocks, int n, int run, int spans, SpanStartView starts, long fromNano, long toNano)
    {
        if (spans == 0) return n;
        if (!starts.IsIndexed)
        {
            blocks[n++] = new HotBlock { Max = long.MaxValue, Run = run, From = 0, To = spans };
            return n;
        }

        int k = 0, outliers = starts.Outliers;
        for (int b = 0, from = 0; from < spans; b++, from += SpanStartIndex.BlockSize)
        {
            int to = Math.Min(from + SpanStartIndex.BlockSize, spans), outFrom = k;
            while (k < outliers && starts.OutlierPosition(k) < to) k++;
            if (!starts.Overlaps(b, fromNano, toNano)) continue;
            blocks[n++] = new HotBlock { Max = starts.MaxOf(b), Run = run, From = from, To = to, OutFrom = outFrom };
        }
        return n;
    }

    /// <summary>How many of one run's outliers start inside <c>[fromNano, toNano]</c>.</summary>
    private static int OutliersIn(SpanStartView starts, long fromNano, long toNano)
    {
        int count = 0;
        for (int k = 0; k < starts.Outliers; k++)
        {
            long start = starts.OutlierStart(k);
            if (start >= fromNano && start <= toNano) count++;
        }
        return count;
    }

    /// <summary>
    /// Fills <paramref name="outliers"/> with one run's outliers that start inside <c>[fromNano, toNano]</c> (#127), each with its
    /// exact start: one from a clock running ahead is read when the walk reaches ITS start, not its
    /// block's.
    /// </summary>
    private static int AddOutliers(HotOutlier[] outliers, int run, SpanStartView starts, long fromNano, long toNano)
    {
        int m = 0;
        for (int k = 0; k < starts.Outliers; k++)
        {
            long start = starts.OutlierStart(k);
            if (start < fromNano || start > toNano) continue;
            outliers[m++] = new HotOutlier { Start = start, Run = run, Position = starts.OutlierPosition(k) };
        }
        return m;
    }
}
