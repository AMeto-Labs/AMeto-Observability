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

    /// <summary>Compute a percentile (0–1) from merged histogram buckets.</summary>
    public static double Percentile(ReadOnlySpan<uint> buckets, double p)
    {
        long total = 0;
        foreach (var b in buckets) total += b;
        if (total == 0) return 0;

        long target = (long)Math.Ceiling(p * total);
        long cum = 0;
        var bounds = Bounds;

        for (int i = 0; i < buckets.Length; i++)
        {
            cum += buckets[i];
            if (cum >= target)
            {
                // Interpolate within bucket [lower, upper)
                double lower = i == 0              ? 0 : bounds[i - 1] / 1_000_000.0;
                double upper = i >= bounds.Length  ? bounds[^1] / 1_000_000.0 * 2
                                                   : bounds[i]  / 1_000_000.0;
                double prevCum = cum - buckets[i];
                double frac = buckets[i] == 0 ? 0 : (target - prevCum) / (double)buckets[i];
                return lower + (upper - lower) * frac;
            }
        }
        return bounds[^1] / 1_000_000.0;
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
