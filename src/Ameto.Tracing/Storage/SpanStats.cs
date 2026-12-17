using System.Runtime.InteropServices;

namespace Ameto.Tracing.Storage;

/// <summary>
/// Histogram boundaries (upper-exclusive) in nanoseconds — 18 bounds = 19 buckets (<see cref="Count"/>).
/// Bucket 18, the last, catches everything ≥ 1800 s.
/// </summary>
public static class HistogramBuckets
{
    /// <summary>
    /// Upper-exclusive bounds in nanoseconds, as a span over ONE static array.
    ///
    /// <para>NOT <c>=&gt; new long[] { ... }</c>, which it used to be. The compiler lowers that to
    /// <c>RuntimeHelpers.CreateSpan</c>, and only an optimizing JIT expands the intrinsic: code
    /// compiled unoptimized — every Debug build, which is where CI runs the allocation probes —
    /// takes the managed fallback and allocates on every access (measured: 72 B per
    /// <see cref="IndexOf"/> and per <see cref="Percentile"/> in Debug, 0 B in Release). A span over
    /// a static array costs nothing in either, so no probe measures a cost production never pays
    /// and no caller has to cache the bounds to stay off it.</para>
    /// </summary>
    internal static ReadOnlySpan<long> Bounds => s_bounds;

    private static readonly long[] s_bounds =
    [
              1_000_000L, //  1 ms
              5_000_000L, //  5 ms
             10_000_000L, // 10 ms
             25_000_000L, // 25 ms
             50_000_000L, // 50 ms
            100_000_000L, // 100 ms
            250_000_000L, // 250 ms
            500_000_000L, // 500 ms
          1_000_000_000L, //   1 s
          2_500_000_000L, // 2.5 s
          5_000_000_000L, //   5 s
         10_000_000_000L, //  10 s
         30_000_000_000L, //  30 s
         60_000_000_000L, //   1 min
        120_000_000_000L, //   2 min
        300_000_000_000L, //   5 min
        600_000_000_000L, //  10 min
      1_800_000_000_000L, //  30 min
    ];

    public const int Count = 19; // buckets = Bounds.Length + 1

    public static int IndexOf(long durationNanos)
    {
        var bounds = Bounds;
        for (int i = 0; i < bounds.Length; i++)
            if (durationNanos < bounds[i]) return i;
        return bounds.Length; // last bucket
    }

    /// <summary>
    /// A percentile (0–1) of the durations counted in <paramref name="buckets"/>, in ms: the one of its rank
    /// is in a bucket, and is placed there by its rank between the bucket's edges — drawn in to the shortest
    /// and the longest duration counted (<see cref="EdgesMs(int, long, long)"/>), so a percentile never lies
    /// outside [min, max]. A hundred spans of 6 ms gave a p95 of 9.75 ms, above their own longest.
    /// 0 when nothing was counted.
    /// </summary>
    public static double Percentile(ReadOnlySpan<uint> buckets, double p, long minNanos, long maxNanos)
    {
        long total = 0;
        foreach (var b in buckets) total += b;
        if (total == 0) return 0;

        long rank = Math.Clamp((long)Math.Ceiling(p * total), 1, total);
        long before = 0;
        int  i = 0;
        while (before + buckets[i] < rank) before += buckets[i++];

        var (low, high) = EdgesMs(i, minNanos, maxNanos);
        return Math.Min(low + (high - low) * ((rank - before) / (double)buckets[i]), high);
    }

    /// <summary>
    /// A bucket's edges in ms. The last one has no upper bound: it is taken to reach twice its lower one.
    /// </summary>
    public static (double Low, double High) EdgesMs(int bucket)
    {
        var bounds = Bounds;
        return (bucket == 0 ? 0 : bounds[bucket - 1] / 1_000_000.0,
                bucket < bounds.Length ? bounds[bucket] / 1_000_000.0 : bounds[^1] / 1_000_000.0 * 2);
    }

    /// <summary>
    /// The part of a bucket the durations counted can lie in: its edges, drawn in to the shortest and the
    /// longest of them where these fall inside it. One that falls outside says nothing of this bucket and
    /// leaves its edge — as a limit nobody measured does, given as 0 or <c>long.MaxValue</c>.
    ///
    /// <para>THE LAST BUCKET REACHES TWICE ITS LOWER EDGE, the shortest duration where that is in it, AND NO
    /// FURTHER THAN THE LONGEST. Not the longest itself: one call of a day among nine of half an hour would
    /// put their p50 at twelve hours.</para>
    /// </summary>
    public static (double Low, double High) EdgesMs(int bucket, long minNanos, long maxNanos)
    {
        var (low, high) = EdgesMs(bucket);
        double min = minNanos / 1_000_000.0, max = maxNanos / 1_000_000.0;
        bool open = bucket == Count - 1;
        if (min > low && min <= (open ? max : high))
        {
            low = min;
            if (open) high = low * 2;
        }
        if (max >= low && max < high) high = max;
        return (low, high);
    }

    /// <summary>
    /// What the buckets alone say of the shortest and the longest duration counted: the shortest the first
    /// bucket that holds one can hold, and the longest the last can — which has no longest of its own when it
    /// is the open one, and is taken to reach as far as <see cref="EdgesMs(int)"/> takes it.
    /// </summary>
    internal static (long MinNanos, long MaxNanos) Limits(ReadOnlySpan<uint> buckets)
    {
        int first = 0, last = buckets.Length - 1;
        while (first < buckets.Length && buckets[first] == 0) first++;
        while (last > first && buckets[last] == 0) last--;
        var bounds = Bounds;
        return (first == 0 || first > bounds.Length ? 0 : bounds[first - 1],
                last < bounds.Length ? bounds[last] - 1 : bounds[^1] * 2);
    }
}

/// <summary>Per-service aggregate stats for a single segment, used by the stats endpoint.</summary>
public sealed class ServiceSegmentStats
{
    public string ServiceName       { get; init; } = string.Empty;
    public uint   SpanCount         { get; init; }
    public uint   ErrorCount        { get; init; }
    public long   MinDurationNanos  { get; init; }
    public long   MaxDurationNanos  { get; init; }

    /// <summary>Duration histogram, <see cref="HistogramBuckets.Count"/> buckets (see <see cref="HistogramBuckets"/>).</summary>
    public uint[] Buckets           { get; init; } = new uint[HistogramBuckets.Count];

    /// <summary>
    /// How many of <see cref="SpanCount"/> may have started outside the window asked for — spans of a
    /// segment or block counted whole across a window edge. 0 when each was placed by its own start.
    /// </summary>
    public uint   OutsideAtMost     { get; init; }

    /// <summary>
    /// The sum of the durations counted, in nanoseconds; null when part of the count came from a
    /// sidecar that carries no sums (written before they existed). 128-bit: a million spans of the
    /// longest duration a span can carry do not fit in 64.
    /// </summary>
    public Int128? DurationSumNanos { get; init; }
}
