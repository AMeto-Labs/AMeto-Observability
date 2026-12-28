namespace Ameto.Metrics;

/// <summary>
/// What a gauge point that stands for several samples carries, and how two of them become one.
///
/// <para><b>The shape.</b> <c>Value</c> is the average, <c>Count</c> the number of samples, <c>Sum</c> their total,
/// and <c>BucketCounts</c> — which a gauge has no other use for — the minimum and the maximum, as the bits of two
/// doubles. It is absent when both equal the average, so a gauge that did not move costs nothing more. A sample as
/// it arrived has <c>Count</c> 0: it is one sample, and its value is its average, its minimum and its maximum.
/// So is a point an earlier version rolled up, which kept the average alone.</para>
///
/// <para>The shape is the one the <c>.mts</c> format already writes for a histogram point, so the files need no new
/// version, and an earlier version reads them: it sees the average and ignores the rest.</para>
/// </summary>
internal static class GaugePoint
{
    public static long   Samples(in MetricDataPoint p) => p.Count > 0 ? p.Count : 1;
    public static double Total(in MetricDataPoint p)   => p.Count > 0 ? p.Sum : p.Value;
    public static double Min(in MetricDataPoint p)     => p.BucketCounts is { Length: 2 } b ? BitConverter.Int64BitsToDouble(b[0]) : p.Value;
    public static double Max(in MetricDataPoint p)     => p.BucketCounts is { Length: 2 } b ? BitConverter.Int64BitsToDouble(b[1]) : p.Value;

    /// <summary>The point standing for <paramref name="samples"/> finite samples.</summary>
    public static MetricDataPoint Of(long at, long samples, double total, double min, double max)
    {
        if (samples == 1) return new MetricDataPoint { TimestampUnixNano = at, Value = total };
        double average = total / samples;
        return new MetricDataPoint
        {
            TimestampUnixNano = at,
            Value             = average,
            Count             = samples,
            Sum               = total,
            BucketCounts      = min == average && max == average
                                    ? null
                                    : [BitConverter.DoubleToInt64Bits(min), BitConverter.DoubleToInt64Bits(max)],
        };
    }

    /// <summary>
    /// Two points of one series at one bucket, as one. A bucket is stored in two parts when a flush or a rollup
    /// pass cuts through it, and both parts are wanted. The same part met twice — a file beside the merge that
    /// replaced it — is not counted twice. A part with no finite value adds nothing.
    /// </summary>
    public static MetricDataPoint Combine(in MetricDataPoint a, in MetricDataPoint b)
    {
        if (!double.IsFinite(b.Value)) return a;
        if (!double.IsFinite(a.Value)) return b;
        if (a.Count == b.Count && a.Value.Equals(b.Value) && a.Sum.Equals(b.Sum)
            && Min(a).Equals(Min(b)) && Max(a).Equals(Max(b)))
            return a;
        return Of(a.TimestampUnixNano, Samples(a) + Samples(b), Total(a) + Total(b),
                  Math.Min(Min(a), Min(b)), Math.Max(Max(a), Max(b)));
    }
}
