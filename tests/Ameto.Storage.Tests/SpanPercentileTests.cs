using Ameto.Tracing.Storage;

namespace Ameto.Storage.Tests;

/// <summary>
/// A PERCENTILE LIES BETWEEN THE SHORTEST AND THE LONGEST DURATION (#213).
///
/// <para><c>HistogramBuckets.Percentile</c> placed a rank within its bucket between the bucket's edges,
/// whatever the bucket held: a hundred spans of 6 ms had a p95 of 9.75 ms, above the Max tile beside it,
/// and an alert on <c>p95 &gt; 8 ms</c> fired with no span that long.</para>
/// </summary>
public sealed class SpanPercentileTests
{
    private const long Ms = 1_000_000L, Minute = 60_000 * Ms;

    private static readonly double[] Ranks = [0.001, 0.05, 0.50, 0.95, 0.99, 0.999, 1.0];

    private static uint[] Counted(params long[] durations)
    {
        var buckets = new uint[HistogramBuckets.Count];
        foreach (long d in durations) buckets[HistogramBuckets.IndexOf(d)]++;
        return buckets;
    }

    private static double Of(double p, params long[] durations) =>
        HistogramBuckets.Percentile(Counted(durations), p, durations.Min(), durations.Max());

    [Theory]
    [InlineData(0L)]
    [InlineData(1L)]
    [InlineData(6 * Ms)]
    [InlineData(5 * Ms)]               // on a bucket's lower edge
    [InlineData(5 * Ms - 1)]           // just under its upper one
    [InlineData(31 * Minute)]          // in the last bucket, which has no upper one
    [InlineData(300 * Minute)]         // and past the hour it was taken to reach
    public void Spans_of_one_length_have_it_as_every_percentile(long nanos)
    {
        long[] spans = [.. Enumerable.Repeat(nanos, 100)];
        foreach (double p in Ranks) Assert.Equal((p, nanos / 1e6), (p, Of(p, spans)));
    }

    /// <summary>
    /// The last bucket counts everything from half an hour on and was taken to end at an hour, whatever it
    /// held. It reaches twice the shortest span in it now, and no further than the longest.
    /// </summary>
    [Fact]
    public void The_last_bucket_reaches_twice_its_shortest_span_and_no_further_than_the_longest()
    {
        Assert.Equal(40, Of(1.0, 31 * Minute, 40 * Minute) / 60_000, 9);
        Assert.Equal(62, Of(1.0, 31 * Minute, 90 * Minute) / 60_000, 9);
        Assert.Equal(31 + 31 * 0.5, Of(0.5, 31 * Minute, 90 * Minute) / 60_000, 9);   // the first of the two: half the way up
        Assert.Equal(60, Of(1.0, 2 * Ms, 90 * Minute) / 60_000, 9);                   // the shortest is elsewhere: from half an hour
    }

    /// <summary>
    /// ONE SPAN OF A DAY DOES NOT MOVE THE OTHERS: nine of 31 to 40 minutes beside it have a p50 of less than
    /// an hour. Reverted (the bucket reaching the longest span): twelve hours, and a rule on `p50 > 2h` fires.
    /// </summary>
    [Fact]
    public void One_span_of_a_day_does_not_carry_the_median_of_the_rest_away()
    {
        long[] spans = [.. Enumerable.Range(0, 9).Select(i => (31 + i) * Minute), 24 * 60 * Minute];
        Assert.Equal(31 + 31 * 0.5, Of(0.50, spans) / 60_000, 9);
        Assert.Equal(62, Of(1.0, spans) / 60_000, 9);
    }

    /// <summary>Spans all longer than the hour the bucket was taken to end at: between their shortest and twice that.</summary>
    [Fact]
    public void Spans_all_past_the_hour_have_percentiles_past_it()
    {
        long[] spans = [.. Enumerable.Range(1, 12).Select(i => i * 120 * Minute)];   // 2 to 24 hours
        foreach (double p in Ranks)
            Assert.InRange(Of(p, spans) / 60_000, 120, 240);
        Assert.Equal(240, Of(1.0, spans) / 60_000, 9);
        Assert.Equal(180, Of(0.5, spans) / 60_000, 9);
    }

    /// <summary>A limit is drawn only into the bucket it falls in: the buckets between are placed in as before.</summary>
    [Fact]
    public void A_bucket_that_holds_neither_end_is_interpolated_between_its_own_edges()
    {
        long[] spans = [2 * Ms, .. Enumerable.Repeat(6 * Ms, 98), 400 * Ms];
        Assert.Equal(5 + 5 * (49.0 / 98), Of(0.50, spans), 9);
        Assert.Equal(400, Of(1.0, spans), 9);
        Assert.Equal(5, Of(0.01, spans), 9);      // the one span of [1, 5): its bucket's end, which is below the rest
    }

    /// <summary>
    /// Limits nobody measured — 0 and <c>long.MaxValue</c> — leave the bucket's edges, as does one that
    /// falls outside the bucket: a row of statistics filled without its limits is not read as 0.
    /// </summary>
    [Theory]
    [InlineData(0L, long.MaxValue)]
    [InlineData(0L, 0L)]
    [InlineData(20 * Ms, 2 * Ms)]
    public void A_limit_that_says_nothing_of_the_bucket_leaves_its_edge(long min, long max) =>
        Assert.Equal(5 + 5 * 0.95, HistogramBuckets.Percentile(Counted([.. Enumerable.Repeat(6 * Ms, 100)]), 0.95, min, max), 9);

    /// <summary>The open bucket too: a shortest span longer than the longest is not taken for its lower edge.</summary>
    [Fact]
    public void In_the_last_bucket_a_shortest_past_the_longest_leaves_its_edge() =>
        Assert.Equal((30 * Minute / 1e6, 40 * Minute / 1e6), HistogramBuckets.EdgesMs(HistogramBuckets.Count - 1, 90 * Minute, 40 * Minute));

    [Fact]
    public void Unmeasured_the_last_bucket_still_ends_at_an_hour() =>
        Assert.Equal(60, HistogramBuckets.Percentile(Counted(31 * Minute), 1.0, 0, long.MaxValue) / 60_000, 9);

    [Fact]
    public void Nothing_counted_is_0() =>
        Assert.Equal(0, HistogramBuckets.Percentile(new uint[HistogramBuckets.Count], 0.95, long.MaxValue, 0));

    /// <summary>
    /// Any spans at all: every percentile is within [min, max], in the bucket of the span of its rank, and
    /// no less than the percentile before it.
    /// </summary>
    [Fact]
    public void Of_any_spans_a_percentile_is_within_them_and_in_the_bucket_of_its_rank()
    {
        var random = new Random(213);
        for (int round = 0; round < 2_000; round++)
        {
            var spans = new long[random.Next(1, 60)];
            // Spread over the buckets: a length is drawn by its magnitude, from a nanosecond to a few hours.
            double top = random.Next(1, 14);
            for (int i = 0; i < spans.Length; i++) spans[i] = random.Next(20) == 0 ? 0 : (long)Math.Pow(10, random.NextDouble() * top);
            Array.Sort(spans);

            double before = 0;
            foreach (double p in Ranks)
            {
                double value = Of(p, spans);
                long   rank  = spans[Math.Max((int)Math.Ceiling(p * spans.Length), 1) - 1];
                var    edges = HistogramBuckets.EdgesMs(HistogramBuckets.IndexOf(rank));
                string told  = $"round {round}, p{p * 100} of [{string.Join(", ", spans)}] is {value}";
                Assert.True(value >= spans[0] / 1e6 && value <= spans[^1] / 1e6, told);
                Assert.True(value >= edges.Low && (value <= edges.High || HistogramBuckets.IndexOf(rank) == HistogramBuckets.Count - 1), told);
                Assert.True(value >= before, told);
                before = value;
            }
        }
    }

    [Fact]
    public void The_buckets_alone_say_what_the_first_and_the_last_that_hold_a_span_can_hold()
    {
        Assert.Equal((5 * Ms, 10 * Ms - 1),      HistogramBuckets.Limits(Counted(6 * Ms)));
        Assert.Equal((0L, 500 * Ms - 1),         HistogramBuckets.Limits(Counted(0, 6 * Ms, 300 * Ms)));
        Assert.Equal((30 * Minute, 60 * Minute), HistogramBuckets.Limits(Counted(45 * Minute)));
    }
}
