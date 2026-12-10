using System.Buffers;
using System.Runtime.CompilerServices;

namespace Ameto.Tracing.TraceQL;

/// <summary>
/// The span scan of a provider with nothing better (<see cref="ITraceProvider.ScanSpansAsync"/>'s default): its
/// search, asked with the filter's hints over the milliseconds that cover the window, and the filter after — the
/// search's own floors carried as they are. Its limit counts what the hints let through, not what the filter
/// selects: the store's own scan (<c>TraceStorageEngine.ScanSpansAsync</c>) is the one whose limit counts selected
/// spans only.
///
/// <para><b>One more than the limit.</b> A search that fills its limit may say the height of the OLDEST span it
/// kept — a span it hands over, but at the floor, not above it — so asked for the limit it would answer for one
/// span fewer. Asked for one more, its floor falls at or below the limit's last span, and the scan cuts at the
/// limit itself: the newest <see cref="SpanScan.Limit"/>, the rest of the last one's instant with them, the floor
/// at the first span left out.</para>
/// </summary>
internal static class SpanScanOverSearch
{
    /// <summary>The selected spans are held in a pooled array of this size at first, doubled as it fills.</summary>
    private const int FirstHold = 256;

    internal static async IAsyncEnumerable<SpanRecord> ScanAsync(
        ITraceProvider provider, SpanScan scan, SpanScanFloor floor, [EnumeratorCancellation] CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentNullException.ThrowIfNull(scan);
        ArgumentNullException.ThrowIfNull(floor);
        ArgumentOutOfRangeException.ThrowIfLessThan(scan.Limit, 1);

        if (scan.Stop.IsCancellationRequested)
        {
            floor.StoppedAbove(scan.ToNano, SpanScanStop.Time);
            floor.Counted(0, 0);
            yield break;
        }
        if (scan.FromNano > scan.ToNano) { floor.Counted(0, 0); yield break; }

        var hints     = TraceQLExecutor.ExtractHints(scan.Predicate);
        var evaluator = scan.Evaluator ?? new SpanPredicateEvaluator(scan.Predicate);

        // The search's bounds are milliseconds, its top the FIRST nanosecond of one: the millisecond after the
        // window's top is asked so that its last nanoseconds are in — the window itself is applied below.
        var from = DateTimeOffset.FromUnixTimeMilliseconds(Math.DivRem(scan.FromNano, 1_000_000L, out long fr) - (fr < 0 ? 1 : 0));
        var to   = DateTimeOffset.FromUnixTimeMilliseconds(Math.DivRem(scan.ToNano,   1_000_000L, out long tr) + (tr > 0 ? 1 : 0));

        // A selected span is a reference in a rented array: a growing list would allocate as the spans come.
        var  held     = ArrayPool<SpanRecord>.Shared.Rent(FirstHold);
        int  count    = 0;
        long examined = 0;
        try
        {
            bool stopped = false;
            await foreach (var s in provider.SearchSpansAsync(
                from, to,
                serviceName      : hints.ServiceName,
                status           : hints.Status,
                minDurationNanos : hints.MinDurationNanos,
                maxDurationNanos : hints.MaxDurationNanos,
                httpStatusCode   : hints.HttpStatusCode,
                limit            : scan.Limit < int.MaxValue ? scan.Limit + 1 : int.MaxValue,
                attrHints        : hints.AttrHints,
                rootOnly         : hints.RootOnly,
                scanFloor        : floor,
                ct               : ct).ConfigureAwait(false))
            {
                if (scan.Stop.IsCancellationRequested) { stopped = true; break; }
                long ts = s.StartTimeUnixNano;
                if (ts < scan.FromNano || ts > scan.ToNano) continue;
                examined++;
                ct.ThrowIfCancellationRequested();
                // ONLY TRUE SELECTS (#74): unknown is no match.
                if (evaluator.Evaluate(s) != true) continue;
                if (count == held.Length) held = Grown(held, count);
                held[count++] = s;
            }

            // Stopped part-way through a search that is newest-first only within each source: it answers for none
            // of the window.
            if (stopped) floor.StoppedAbove(scan.ToNano, SpanScanStop.Time);

            int keep = Settle(held, count, scan.Limit, floor);
            floor.Counted(examined, keep);
            for (int i = 0; i < keep; i++) yield return held[i];
        }
        finally
        {
            ArrayPool<SpanRecord>.Shared.Return(held, clearArray: true);
        }
    }

    /// <summary>
    /// The selected spans, newest first, cut to what the reading answers for: none at or below the scan's own
    /// floor — the reading is of <c>(StopFloorNano, to]</c> — and no more than the limit and the rest of its last
    /// span's instant, the floor then at the first span left out. Returns how many are kept, at the front.
    /// </summary>
    private static int Settle(SpanRecord[] held, int count, int limit, SpanScanFloor floor)
    {
        var spans = held.AsSpan(0, count);
        spans.Sort(static (a, b) => b.StartTimeUnixNano.CompareTo(a.StartTimeUnixNano));

        int  keep = count;
        long stop = floor.StopFloorNano;
        if (stop != long.MinValue)
            while (keep > 0 && spans[keep - 1].StartTimeUnixNano <= stop) keep--;

        if (keep > limit)
        {
            long last = spans[limit - 1].StartTimeUnixNano;
            int  cut  = limit;
            while (cut < keep && spans[cut].StartTimeUnixNano == last) cut++;
            if (cut < keep)
            {
                floor.StoppedAbove(spans[cut].StartTimeUnixNano, SpanScanStop.Limit);
                keep = cut;
            }
        }
        return keep;
    }

    /// <summary>A rented array twice the size, the <paramref name="count"/> spans held copied over, the old one returned.</summary>
    private static SpanRecord[] Grown(SpanRecord[] held, int count)
    {
        var grown = ArrayPool<SpanRecord>.Shared.Rent(count * 2);
        held.AsSpan(0, count).CopyTo(grown);
        ArrayPool<SpanRecord>.Shared.Return(held, clearArray: true);
        return grown;
    }
}
