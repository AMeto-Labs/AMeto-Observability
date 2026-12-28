using Ameto.Core;
using Ameto.Metrics;
using Ameto.Metrics.Storage;
using Microsoft.Extensions.Logging.Abstractions;
using static Ameto.Storage.Tests.MetricGolden;

namespace Ameto.Storage.Tests;

/// <summary>
/// A rolled-up gauge keeps its extremes and the weight of its average, the two parts of a bucket cut by a file's
/// end are one bucket again, and each tier lasts as long as it is set to.
/// </summary>
public sealed class MetricGaugeRollupTests : IAsyncLifetime
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ameto-gauge-" + Guid.NewGuid().ToString("N"));
    private MetricStorageEngine? _engine;

    public Task InitializeAsync()
    {
        Directory.CreateDirectory(_dir);
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        if (_engine is not null) await _engine.DisposeAsync();
        Ameto.Testing.TestDataDirectory.Delete(_dir);
    }

    private const long Sec  = 1_000_000_000L;
    private const long Min  = 60 * Sec;
    private const long Hour = 60 * Min;
    private const long Day  = 24 * Hour;

    private static long Now() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * 1_000_000L;
    private static DateTimeOffset At(long nano) => DateTimeOffset.FromUnixTimeMilliseconds(nano / 1_000_000L);
    private static readonly TimeSpan FiveMinutes = TimeSpan.FromMinutes(5);

    private static List<MetricDataPoint> Down(params MetricDataPoint[] points) =>
        MetricStorageEngine.Downsample(points, FiveMinutes, MetricKind.Gauge);

    private MetricSegmentInfo Write(string metric, MetricKind kind, MetricGranularity granularity, params MetricDataPoint[] points) =>
        Assert.Single(MetricWriter.Write(_dir,
            [(new SeriesKey(metric, kind, "1", new LabelSet([new("host", "a")])), new HotSeries([.. points]))], granularity));

    private async Task<MetricStorageEngine> Engine(MetricsOptions? options = null)
    {
        _engine = new MetricStorageEngine(_dir, NullLogger<MetricStorageEngine>.Instance, options);
        await _engine.ColdLoadCompleted;
        return _engine;
    }

    private static async Task<IReadOnlyList<MetricDataPoint>> Ask(MetricStorageEngine engine, string metric, MetricAggregation how,
                                                                  long from, long to, TimeSpan? step = null)
    {
        var series = await new MetricAggregator(engine).QueryAsync(new MetricQueryRequest
        {
            Metric = metric, From = At(from), To = At(to), Step = step, Aggregation = how,
        });
        return Assert.Single(series).Points;
    }

    [Fact]
    public void A_spike_of_one_sample_survives_two_rollups()
    {
        long at = 1_784_800_800 * Sec;   // a whole hour
        var samples = Enumerable.Range(0, 20).Select(i => P(at + i * 15 * Sec, i == 7 ? 1000 : 10)).ToArray();

        var five = Assert.Single(Down(samples));
        var hour = Assert.Single(MetricStorageEngine.Downsample(
            [five, .. Down(P(at + 5 * Min, 10), P(at + 6 * Min, 10))], TimeSpan.FromHours(1), MetricKind.Gauge));

        Assert.Equal((59.5, 20L, 10.0, 1000.0), (five.Value, five.Count, GaugePoint.Min(five), GaugePoint.Max(five)));
        // Twenty samples against two: weighted by samples, not an average of the two averages.
        Assert.Equal((1210.0 / 22, 22L, 10.0, 1000.0), (hour.Value, hour.Count, GaugePoint.Min(hour), GaugePoint.Max(hour)));
    }

    [Fact]
    public void A_gauge_that_did_not_move_carries_no_extremes()
    {
        var only = Assert.Single(Down(P(0, 7), P(Sec, 7), P(2 * Sec, 7)));
        Assert.Equal((7.0, 3L), (only.Value, only.Count));
        Assert.Null(only.BucketCounts);
        Assert.Equal((7.0, 7.0), (GaugePoint.Min(only), GaugePoint.Max(only)));
    }

    [Fact]
    public void Two_parts_of_a_bucket_add_up_and_the_same_part_twice_does_not()
    {
        var early = Assert.Single(Down(P(0, 1), P(Sec, 3)));
        var late  = Assert.Single(Down(P(2 * Sec, 8)));

        var both = GaugePoint.Combine(early, late);
        Assert.Equal((4.0, 3L, 1.0, 8.0), (both.Value, both.Count, GaugePoint.Min(both), GaugePoint.Max(both)));
        Assert.Equal(2L, GaugePoint.Combine(early, early).Count);

        var nothing = P(0, double.NaN);
        Assert.Equal(2.0, GaugePoint.Combine(early, nothing).Value);
        Assert.Equal(2.0, GaugePoint.Combine(nothing, early).Value);
    }

    [Fact]
    public void A_merge_of_rolled_files_adds_gauge_parts_and_keeps_the_later_counter()
    {
        var gauge = MetricStorageEngine.MergeRolledPoints(
            [Assert.Single(Down(P(0, 2))), Assert.Single(Down(P(Sec, 4))), P(5 * Min, 9)], MetricKind.Gauge);
        Assert.Equal([(0L, 3.0, 2L), (5 * Min, 9.0, 0L)], gauge.Select(p => (p.TimestampUnixNano, p.Value, p.Count)));

        var counter = MetricStorageEngine.MergeRolledPoints([P(0, 100), P(0, 140), P(0, double.NaN)], MetricKind.Counter);
        Assert.Equal(140, Assert.Single(counter).Value);
    }

    [Fact]
    public async Task A_stepped_read_puts_together_a_bucket_that_two_files_cut()
    {
        long at = Now() / Hour * Hour - 3 * Hour;
        var engine = await Engine();
        // The later file is listed first, as a merge's output is listed after newer flushes.
        engine.AdoptColdSegmentsForTest([Write("cut.gauge", MetricKind.Gauge, MetricGranularity.Raw, P(at + 3 * Min, 8))]);
        engine.AdoptColdSegmentsForTest([Write("cut.gauge", MetricKind.Gauge, MetricGranularity.Raw, P(at + 1 * Min, 1), P(at + 2 * Min, 3))]);
        engine.AdoptColdSegmentsForTest([Write("cut.counter", MetricKind.Counter, MetricGranularity.Raw, P(at + 3 * Min, 30))]);
        engine.AdoptColdSegmentsForTest([Write("cut.counter", MetricKind.Counter, MetricGranularity.Raw, P(at + 1 * Min, 10))]);

        var average = Assert.Single(await Ask(engine, "cut.gauge", MetricAggregation.Avg, at, at + Hour, FiveMinutes));
        Assert.Equal((4.0, 3L), (average.Value, average.Count));
        Assert.Equal(8, Assert.Single(await Ask(engine, "cut.gauge", MetricAggregation.Max, at, at + Hour, FiveMinutes)).Value);
        Assert.Equal(1, Assert.Single(await Ask(engine, "cut.gauge", MetricAggregation.Min, at, at + Hour, FiveMinutes)).Value);
        Assert.Equal(30, Assert.Single(await Ask(engine, "cut.counter", MetricAggregation.None, at, at + Hour, FiveMinutes)).Value);
    }

    [Fact]
    public async Task A_stepped_read_puts_memory_after_the_files()
    {
        long at = Now() / Hour * Hour - Hour;
        Write("seam", MetricKind.Counter, MetricGranularity.Raw, P(at + Min, 10));
        var engine = await Engine();
        engine.Ingest([new MetricIngestItem
        {
            Name = "seam", Kind = MetricKind.Counter, Unit = "1", Labels = new LabelSet([new("host", "a")]),
            TimestampUnixNano = at + 2 * Min, ScalarValue = 20,
        }]);

        Assert.Equal(20, Assert.Single(await Ask(engine, "seam", MetricAggregation.None, at, at + Hour, FiveMinutes)).Value);
    }

    [Fact]
    public async Task A_rollup_writes_the_extremes_and_every_read_of_them_finds_them()
    {
        long at = Now() / Hour * Hour - 8 * Day;
        Write("peak", MetricKind.Gauge, MetricGranularity.Raw, P(at, 10), P(at + Min, 1000), P(at + 2 * Min, 4));
        var engine = await Engine();
        await engine.PerformRollupForTest();

        Assert.Equal(MetricGranularity.FiveMin, Assert.Single(engine.ColdSegmentsForTest).Granularity);
        // Without a step (an alert rule), with one, and grouped, where the store is asked for no histogram buckets.
        Assert.Equal(1000, Assert.Single(await Ask(engine, "peak", MetricAggregation.Max, at, at + Hour)).Value);
        Assert.Equal(4,    Assert.Single(await Ask(engine, "peak", MetricAggregation.Min, at, at + Hour, TimeSpan.FromHours(1))).Value);
        Assert.Equal(338,  Assert.Single(await Ask(engine, "peak", MetricAggregation.Avg, at, at + Hour)).Value);
        var grouped = await new MetricAggregator(engine).QueryAsync(new MetricQueryRequest
        {
            Metric = "peak", From = At(at), To = At(at + Hour), Aggregation = MetricAggregation.Max, GroupBy = ["host"],
        });
        Assert.Equal(1000, Assert.Single(Assert.Single(grouped).Points).Value);
    }

    [Fact]
    public async Task Each_tier_lasts_as_long_as_it_is_set_to()
    {
        long now = Now() / Hour * Hour;
        Write("age.recent", MetricKind.Gauge, MetricGranularity.Raw,     P(now - 3 * Hour, 1));
        Write("age.old",    MetricKind.Gauge, MetricGranularity.Raw,     P(now - 8 * Day, 1));
        Write("age.week",   MetricKind.Gauge, MetricGranularity.FiveMin, P(now - 10 * Day, 1));
        Write("age.month",  MetricKind.Gauge, MetricGranularity.FiveMin, P(now - 40 * Day, 1));
        var engine = await Engine();
        await engine.PerformRollupForTest();

        Assert.Equal(
            [("age.month", MetricGranularity.OneHour), ("age.old", MetricGranularity.FiveMin),
             ("age.recent", MetricGranularity.Raw), ("age.week", MetricGranularity.FiveMin)],
            engine.ColdSegmentsForTest.OrderBy(s => s.MetricName, StringComparer.Ordinal).Select(s => (s.MetricName, s.Granularity)));
    }

    [Fact]
    public async Task Ages_are_never_below_an_hour_or_out_of_order()
    {
        long now = Now() / Min * Min;
        Write("floor.raw",  MetricKind.Gauge, MetricGranularity.Raw,     P(now - 30 * Min, 1));
        Write("floor.five", MetricKind.Gauge, MetricGranularity.FiveMin, P(now - 30 * Min, 1));
        var engine = await Engine(new MetricsOptions { RawRetention = TimeSpan.Zero, FiveMinuteRetention = TimeSpan.Zero });
        await engine.PerformRollupForTest();

        Assert.All(engine.ColdSegmentsForTest, s => Assert.Equal(
            s.MetricName == "floor.raw" ? MetricGranularity.Raw : MetricGranularity.FiveMin, s.Granularity));
    }

    [Fact]
    public async Task Raw_files_are_compacted_hour_by_hour()
    {
        long hour = Now() / Hour * Hour - 5 * Hour;
        foreach (long at in new[] { hour + 5 * Min, hour + 20 * Min, hour + Hour + 5 * Min, hour + Hour + 20 * Min })
            Write("hours", MetricKind.Gauge, MetricGranularity.Raw, P(at, 1), P(at + Min, 2));
        var engine = await Engine();
        await engine.PerformRollupForTest();

        Assert.Equal([hour + 5 * Min, hour + Hour + 5 * Min],
                     engine.ColdSegmentsForTest.Select(s => s.MinNano).Order());
    }

    [Fact]
    public async Task A_bucket_rolled_up_in_two_passes_is_one_after_the_merge()
    {
        long at = Now() / Hour * Hour - 8 * Day;
        var engine = await Engine();
        foreach (var (minute, value) in new[] { (0, 2.0), (1, 4.0), (2, 6.0), (3, 8.0) })
        {
            // A pass after each file, as when the cutoff moves through a bucket.
            engine.AdoptColdSegmentsForTest([Write("passes", MetricKind.Gauge, MetricGranularity.Raw, P(at + minute * Min, value))]);
            await engine.PerformRollupForTest();
        }
        await engine.PerformRollupForTest();   // four 5-minute files: the merge is due

        var file   = Assert.Single(engine.ColdSegmentsForTest);
        var series = new List<MetricSeries>();
        await foreach (var s in MetricReader.ReadAsync(file.FilePath, "passes", long.MinValue, long.MaxValue, null, CancellationToken.None))
            series.Add(s);
        var point = Assert.Single(Assert.Single(series).Points);
        Assert.Equal((5.0, 4L, 2.0, 8.0), (point.Value, point.Count, GaugePoint.Min(point), GaugePoint.Max(point)));
    }
}
