using Ameto.Metrics;
using Ameto.Metrics.Storage;
using Ameto.Testing;

namespace Ameto.Storage.Tests;

/// <summary>
/// The packed form of a series' points between flushes (<see cref="PackedPoints"/>): what is read back is
/// bit for bit what was added, in the order the list it replaced gave, and it is small.
/// </summary>
public sealed class PackedPointsTests
{
    private const long T0 = 1_784_800_020_000_000_000L, Second = 1_000_000_000L;

    /// <summary>Every shape a point comes in, in random succession: each is written against whatever was before it.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void What_is_read_back_is_bit_for_bit_what_was_added(int seed)
    {
        var random = new Random(seed);
        var added  = new List<MetricDataPoint>();
        var packed = new PackedPoints();
        for (int i = 0; i < 3_000; i++)
        {
            var p = NextPoint(random, added);
            packed.Add(in p);
            added.Add(p);
            AssertSame(p, packed.Last);
        }
        Assert.Equal(added.Count, packed.Count);

        var expected = added.OrderBy(static p => p.TimestampUnixNano).ToList();   // stable, as the series' answer is
        AssertSame(expected, packed.AsView().Read(long.MinValue, long.MaxValue));

        var scratch = new PackedPoints.Scratch();
        AssertSame(expected, packed.AsView().Read(scratch).ToArray());
        AssertSame(expected, packed.AsView().Read(scratch).ToArray());            // over what the first read left there

        for (int i = 0; i < 40; i++)
        {
            long a = added[random.Next(added.Count)].TimestampUnixNano, b = added[random.Next(added.Count)].TimestampUnixNano;
            (long from, long to) = (Math.Min(a, b), Math.Max(a, b));
            AssertSame(expected.Where(p => p.TimestampUnixNano >= from && p.TimestampUnixNano <= to).ToList(), packed.AsView().Read(from, to));
        }
    }

    [Theory]
    [InlineData(0, 4, 5)]
    [InlineData(3, 4, 2)]
    [InlineData(-5, -1, 0)]
    [InlineData(5, 9, 0)]
    [InlineData(2, 2, 1)]
    [InlineData(4, 1, 0)]
    public void A_range_is_inclusive_at_both_ends(int fromSecond, int toSecond, int expected)
    {
        var packed = new PackedPoints();
        for (int i = 0; i < 5; i++) packed.Add(new MetricDataPoint { TimestampUnixNano = T0 + i * Second, Value = i });
        var read = packed.AsView().Read(T0 + fromSecond * Second, T0 + toSecond * Second);
        Assert.Equal(expected, read.Count);
        if (expected > 0) Assert.Equal(fromSecond, read[0].Value);
    }

    /// <summary>A reader holds a view and no lock while the exporters go on adding.</summary>
    [Fact]
    public void A_view_is_what_it_was_when_taken_whatever_is_added_after()
    {
        var random = new Random(9);
        var added  = new List<MetricDataPoint>();
        var packed = new PackedPoints();
        var views  = new List<(PackedPoints.View View, int Count)>();
        for (int i = 0; i < 600; i++)
        {
            if (i % 20 == 0) views.Add((packed.AsView(), i));
            var p = new MetricDataPoint { TimestampUnixNano = T0 + i * 15 * Second, Value = random.NextDouble(), Count = i, Sum = i * 0.5, BucketCounts = [i, random.Next(5), 7] };
            packed.Add(in p);
            added.Add(p);
        }
        foreach (var (view, count) in views)
            AssertSame(added.Take(count).ToList(), view.Read(long.MinValue, long.MaxValue));
    }

    /// <summary>
    /// Counts are read back eight at a time while each difference is one byte, and one by one otherwise: every
    /// difference a byte holds, and those next to it that it does not, at every place of every number of buckets.
    /// </summary>
    [Fact]
    public void Every_difference_of_bucket_counts_is_read_back_at_every_place()
    {
        for (int buckets = 1; buckets <= 26; buckets++)
        {
            var packed = new PackedPoints();
            var added  = new List<MetricDataPoint>();
            var counts = new long[buckets];
            void Add()
            {
                var p = new MetricDataPoint { TimestampUnixNano = T0 + added.Count * Second, Count = added.Count, BucketCounts = [.. counts] };
                packed.Add(in p);
                added.Add(p);
            }
            Add();
            for (int difference = -66; difference <= 66; difference++)
            {
                for (int i = 0; i < buckets; i++) counts[i] += difference + i % 3 - 1;      // neighbours unlike each other, across the edge of a byte
                Add();
            }
            for (int place = 0; place < buckets; place++) { counts[place] += 1L << (place * 2 + 5); Add(); counts[place]--; Add(); }
            AssertSame(added, packed.AsView().Read(long.MinValue, long.MaxValue));
        }
    }

    /// <summary>An alert reads the last five minutes of a tier that holds an hour: it pays for what it gets.</summary>
    [Theory]
    [InlineData(4_980, 20)]
    [InlineData(5_000, 0)]
    public void A_short_window_makes_a_short_list(int fromSecond, int points)
    {
        var packed = new PackedPoints();
        for (int i = 0; i < 5_000; i++) packed.Add(new MetricDataPoint { TimestampUnixNano = i * 1_000_000_000L, Value = i, Count = 1 });
        var view = packed.AsView();
        int read = -1;
        long allocated = AllocationWindows.Measure(8 * 1024, _ => read = view.Read(fromSecond * 1_000_000_000L, long.MaxValue).Count).Fewest;
        Assert.Equal(points, read);
        Assert.InRange(allocated, 0, 8 * 1024);      // all 5 000 would be 200 KB
    }

    [Fact]
    public void Points_whose_buckets_did_not_change_share_one_array()
    {
        var packed = new PackedPoints();
        for (int i = 0; i < 4; i++)
            packed.Add(new MetricDataPoint { TimestampUnixNano = T0 + i * Second, Count = i / 2, BucketCounts = [i / 2, 0, 3] });
        var read = packed.AsView().Read(long.MinValue, long.MaxValue);
        Assert.Same(read[0].BucketCounts, read[1].BucketCounts);
        Assert.NotSame(read[1].BucketCounts, read[2].BucketCounts);
        Assert.Same(read[2].BucketCounts, read[3].BucketCounts);
        Assert.Equal([0L, 0, 3], read[0].BucketCounts!);
        Assert.Equal([1L, 0, 3], read[3].BucketCounts!);
    }

    /// <summary>
    /// What it is for. An hour of a 15-second export: a counter, a gauge of fractions, a histogram of
    /// fifteen buckets in use and one nothing happens to. In a list these were 40 bytes a point and
    /// 184 for the histograms, before what doubling sets aside.
    /// </summary>
    [Theory]
    [InlineData("counter", 8)]
    [InlineData("gauge", 14)]
    [InlineData("busy histogram", 34)]
    [InlineData("idle histogram", 7)]
    public void A_point_takes_a_few_bytes(string kind, int most)
    {
        var random = new Random(3);
        var packed = new PackedPoints();
        var counts = new long[15];
        double sum = 0;
        for (int i = 0; i < 240; i++)
        {
            long at = T0 + i * 15 * Second + random.Next(2_000_000);   // an exporter's timer is off by up to some milliseconds
            if (kind == "busy histogram")
                for (int n = 0; n < 40; n++) { counts[random.Next(15)]++; sum += random.NextDouble(); }
            packed.Add(kind switch
            {
                "counter" => new MetricDataPoint { TimestampUnixNano = at, Value = i * 120 + random.Next(20) },
                "gauge"   => new MetricDataPoint { TimestampUnixNano = at, Value = random.NextDouble() },
                _         => new MetricDataPoint { TimestampUnixNano = at, Count = counts.Sum(), Sum = sum, BucketCounts = (long[])counts.Clone() },
            });
        }
        Assert.True(packed.Length <= most * packed.Count, $"a point of the {kind} takes {packed.Length / (double)packed.Count:F1} bytes");
    }

    private static MetricDataPoint NextPoint(Random random, List<MetricDataPoint> before)
    {
        var p = before.Count > 0 && random.Next(3) > 0 ? before[^1] : default;
        p.TimestampUnixNano = random.Next(20) switch
        {
            0 => before.Count > 0 ? before[random.Next(before.Count)].TimestampUnixNano : 0,      // one it has, or an old one
            1 => random.NextInt64(long.MinValue, long.MaxValue),
            _ => (before.Count > 0 ? before[^1].TimestampUnixNano : T0) + 15 * Second + random.Next(5_000_000),
        };
        if (random.Next(2) == 0) p.Value = Number(random);
        if (random.Next(3) == 0) p.Sum   = Number(random);
        if (random.Next(3) == 0) p.Count = random.Next(4) == 0 ? random.NextInt64(long.MinValue, long.MaxValue) : p.Count + random.Next(50);
        if (random.Next(3) == 0)
            p.BucketCounts = random.Next(6) switch
            {
                0 => null,
                1 => [],
                2 => new long[random.Next(1, 20)],
                3 => Enumerable.Range(0, random.Next(1, 300)).Select(_ => random.NextInt64(long.MinValue, long.MaxValue)).ToArray(),
                _ => p.BucketCounts?.Select(c => unchecked(c + random.Next(3))).ToArray(),
            };
        return p;
    }

    private static double Number(Random random) => random.Next(10) switch
    {
        0 => 0.0,
        1 => -0.0,
        2 => double.NaN,
        3 => BitConverter.Int64BitsToDouble(0x7FF8_0000_0000_1234),   // another NaN
        4 => random.Next(2) == 0 ? double.PositiveInfinity : double.NegativeInfinity,
        5 => random.Next(2) == 0 ? double.MaxValue : double.Epsilon,
        6 => random.Next(2) == 0 ? 9.2233720368547758E18 : -9.2233720368547758E18,
        7 => random.NextDouble() * 1000,
        _ => random.Next(-100_000, 100_000),
    };

    private static void AssertSame(IReadOnlyList<MetricDataPoint> expected, IReadOnlyList<MetricDataPoint> actual)
    {
        Assert.Equal(expected.Count, actual.Count);
        for (int i = 0; i < expected.Count; i++) AssertSame(expected[i], actual[i]);
    }

    private static void AssertSame(MetricDataPoint expected, MetricDataPoint actual)
    {
        Assert.Equal(expected.TimestampUnixNano, actual.TimestampUnixNano);
        Assert.Equal(BitConverter.DoubleToInt64Bits(expected.Value), BitConverter.DoubleToInt64Bits(actual.Value));
        Assert.Equal(expected.Count, actual.Count);
        Assert.Equal(BitConverter.DoubleToInt64Bits(expected.Sum), BitConverter.DoubleToInt64Bits(actual.Sum));
        Assert.Equal(expected.BucketCounts is null, actual.BucketCounts is null);
        Assert.Equal(expected.BucketCounts ?? [], actual.BucketCounts ?? []);
    }
}
