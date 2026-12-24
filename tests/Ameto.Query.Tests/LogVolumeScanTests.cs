using System.Runtime.CompilerServices;
using Ameto.Core;
using Ameto.Query.Filtering;
using Ameto.Storage;

namespace Ameto.Query.Tests;

/// <summary>
/// <see cref="LogVolumeScan"/> counts the events a filter matches by time bucket and level: the
/// chart above the log list. Whatever it counts off a page's columns is what a reader of every
/// event would have counted.
///
/// <para>ANSWERS: the store is <see cref="AggregationColumnsTests"/>'s — six thousand flushed rows
/// whose properties are everything a property can be, four levels, three hundred rows more in the
/// hot tier — and each count is compared, bucket by bucket and level by level, with one made here
/// from the plain stream of the same query. So one answer is put together from columns, from rows
/// the columns do not speak for, and from events that were never in a page.</para>
///
/// <para>COUNTS, off <see cref="SegmentReader.RowsMaterialised"/>: process-wide, so this depends on
/// the assembly's <c>DisableTestParallelization</c>.</para>
/// </summary>
public sealed class LogVolumeScanTests(AggregationColumnsTests.Store store) : IClassFixture<AggregationColumnsTests.Store>
{
    private const int Cold = PageFilterTests.Rows, Hot = 300, All = Cold + Hot;

    private static readonly DateTimeOffset First = new(PageFilterTests.BaseTicks, TimeSpan.Zero);
    private static readonly DateTimeOffset Last  = First.AddSeconds(All - 1);

    private readonly QueryExecutor _query = store.Rows.Query;

    /// <summary>The executor as any other <see cref="IQueryExecutor"/>: it has a stream of events and nothing else.</summary>
    private sealed class EventsOnly(IQueryExecutor inner) : IQueryExecutor
    {
        public IAsyncEnumerable<LogEvent> ExecuteAsync(QueryRequest request, CancellationToken ct = default) =>
            inner.ExecuteAsync(request, ct);
    }

    /// <summary>The axis of a test: buckets of <paramref name="seconds"/> from the one that holds the first row to the one that holds the last.</summary>
    private static (long MinBucket, int Buckets) Axis(int seconds, DateTimeOffset from, DateTimeOffset to)
    {
        long min = from.ToUnixTimeSeconds() / seconds, max = to.ToUnixTimeSeconds() / seconds;
        return (min, (int)(max - min + 1));
    }

    /// <summary>The count a reader of every event makes: the plain query, each event put in its bucket here.</summary>
    private async Task<long[][]> FromEventsAsync(string? filter, DateTimeOffset from, DateTimeOffset to, int seconds, long minBucket, int buckets)
    {
        var counts = new long[LogVolumeScan.LevelCount][];
        for (int l = 0; l < counts.Length; l++) counts[l] = new long[buckets];

        var request = new QueryRequest { Filter = filter, FromUtc = from, ToUtc = to, Count = int.MaxValue };
        await foreach (var ev in _query.ExecuteAsync(request))
        {
            long bucket = ev.Timestamp.ToUnixTimeSeconds() / seconds - minBucket;
            if (bucket >= 0 && bucket < buckets) counts[(int)ev.Level][bucket]++;
        }
        return counts;
    }

    private static void AssertSame(long[][] expected, LogVolumeScan scan)
    {
        long total = 0;
        for (int l = 0; l < LogVolumeScan.LevelCount; l++)
        {
            var level = (LogLevel)l;
            Assert.Equal(expected[l], scan.Points(level));
            Assert.Equal(expected[l].Sum(), scan.LevelTotal(level));
            total += expected[l].Sum();
        }
        Assert.Equal(total, scan.Total);
    }

    public static TheoryData<string?> Filters => new()
    {
        // ── What the headers alone would answer, counted here all the same.
        null,
        "@l = 'Error'",
        "@service = 'Svc.Api'",
        "@l = 'Warning' and @service = 'Svc.Web'",
        // ── What a page's columns answer.
        "Elapsed > 3000",
        "not (Elapsed > 3000)",
        "Path = '/api/a' or Path = '/health'",
        "http.status = 500",
        "@t >= '2026-07-30T01:00:00Z'",
        "Missing = 5",
        // ── What they answer for some rows and leave to the evaluator for the rest.
        "Ok = true",
        "Tags = 'alpha'",
        "contains(Big, 'needle')",
        "Note like 'a_b'",
        "Path[%] = '/x'",
        "@l in ['Warning', 'error'] and contains(@mt, 'miss')",
    };

    [Theory]
    [MemberData(nameof(Filters))]
    public async Task The_count_is_the_matches_of_the_filter_by_bucket_and_level(string? filter)
    {
        foreach (int seconds in new[] { 60, 900, 7 })
        {
            var (min, buckets) = Axis(seconds, First, Last);
            var expected = await FromEventsAsync(filter, First, Last, seconds, min, buckets);
            var compiled = CompiledFilter.Compile(filter);

            // Off columns where a page vouches, and from the stream alone: one answer.
            foreach (IQueryExecutor executor in new IQueryExecutor[] { _query, new EventsOnly(_query) })
            {
                var scan = new LogVolumeScan(executor, filter, compiled, min, seconds, buckets);
                Assert.True(await scan.CountAsync(First, Last, CancellationToken.None));
                AssertSame(expected, scan);
            }
        }
    }

    [Fact]
    public async Task Every_row_is_in_the_fixture_once()
    {
        // The oracle is only as good as the store: all of it, both tiers, four levels.
        var (min, buckets) = Axis(60, First, Last);
        var scan = new LogVolumeScan(_query, null, CompiledFilter.Compile(null), min, 60, buckets);
        Assert.True(await scan.CountAsync(First, Last, CancellationToken.None));

        Assert.Equal(All, scan.Total);
        Assert.Equal(All / 5 * 2, scan.LevelTotal(LogLevel.Information));
        Assert.Equal(All / 5, scan.LevelTotal(LogLevel.Warning));
        Assert.Equal(All / 5, scan.LevelTotal(LogLevel.Error));
        Assert.Equal(All / 5, scan.LevelTotal(LogLevel.Debug));
        Assert.Equal(0, scan.LevelTotal(LogLevel.Verbose));
        Assert.Equal(0, scan.LevelTotal(LogLevel.Fatal));
        // A row a second: a minute of the axis holds sixty of them, every level together.
        Assert.Equal(60, Enumerable.Range(0, LogVolumeScan.LevelCount).Sum(l => scan.Points((LogLevel)l)[0]));
    }

    /// <summary>
    /// A row the columns answer for is counted off them when it matches and ruled out when it does
    /// not; what is built is the rows they do not answer for, matching or not
    /// (<c>PageFilterTests.OnlyTheRowsTheColumnsDoNotAnswerForAreBuilt</c> says it of any sink).
    /// </summary>
    [Fact]
    public async Task Rows_a_page_vouches_for_are_counted_off_its_columns_and_never_built()
    {
        const string filter = "Elapsed > 3000";
        var compiled = CompiledFilter.Compile(filter);
        var cold = await QuerySegmentFixtures.RunAsync(_query, null, int.MaxValue, First, First.AddSeconds(Cold - 1), forward: true);
        Assert.Equal(Cold, cold.Count);

        int answered = 0, left = 0;
        for (int i = 0; i < Cold; i++)
        {
            if (!PageFilterTests.PageAnswersForElapsed(i)) left++;
            else if (compiled.Matches(cold[i])) answered++;
        }
        Assert.True(answered > 0 && left > 0);

        var (min, buckets) = Axis(60, First, Last);
        var scan = new LogVolumeScan(_query, filter, compiled, min, 60, buckets);

        long made = SegmentReader.RowsMaterialised, offColumns = SegmentReader.RowsTakenOffColumns;
        Assert.True(await scan.CountAsync(First, Last, CancellationToken.None));

        Assert.Equal(left, SegmentReader.RowsMaterialised - made);
        Assert.Equal(answered, SegmentReader.RowsTakenOffColumns - offColumns);
    }

    /// <summary>With no filter every cold row is a row a page vouches for: the count builds none of them.</summary>
    [Fact]
    public async Task A_count_of_everything_builds_no_cold_row()
    {
        var (min, buckets) = Axis(60, First, Last);
        var scan = new LogVolumeScan(_query, null, CompiledFilter.Compile(null), min, 60, buckets);

        long made = SegmentReader.RowsMaterialised, offColumns = SegmentReader.RowsTakenOffColumns;
        Assert.True(await scan.CountAsync(First, Last, CancellationToken.None));

        Assert.Equal(All, scan.Total);
        Assert.Equal(0, SegmentReader.RowsMaterialised - made);
        Assert.Equal(Cold, SegmentReader.RowsTakenOffColumns - offColumns);
    }

    [Fact]
    public async Task Slices_from_the_newest_end_add_up_to_the_window_and_each_is_whole_when_it_is_added()
    {
        const int seconds = 60, step = 9;
        const string filter = "Path = '/api/a' or Path = '/health'";
        // A window that starts and ends inside a bucket, as a request's does.
        DateTimeOffset from = First.AddSeconds(17), to = Last.AddSeconds(-23);
        var (min, buckets) = Axis(seconds, from, to);
        var expected = await FromEventsAsync(filter, from, to, seconds, min, buckets);

        var scan = new LogVolumeScan(_query, filter, CompiledFilter.Compile(filter), min, seconds, buckets);
        for (int hi = buckets - 1; hi >= 0; hi -= step)
        {
            int lo = Math.Max(0, hi - step + 1);
            var sliceFrom = DateTimeOffset.FromUnixTimeSeconds((min + lo) * seconds);
            var sliceTo   = DateTimeOffset.FromUnixTimeSeconds((min + hi + 1) * seconds).AddTicks(-1);
            if (sliceFrom < from) sliceFrom = from;
            if (sliceTo   > to)   sliceTo   = to;

            Assert.True(await scan.CountAsync(sliceFrom, sliceTo, CancellationToken.None));

            // From `lo` up the buckets are what they will be; below it nothing is counted yet.
            for (int l = 0; l < LogVolumeScan.LevelCount; l++)
            {
                var points = scan.Points((LogLevel)l);
                Assert.Equal(expected[l].AsSpan(lo).ToArray(), points.AsSpan(lo).ToArray());
                Assert.All(points.AsSpan(0, lo).ToArray(), static n => Assert.Equal(0, n));
            }
        }
        AssertSame(expected, scan);
    }

    [Fact]
    public async Task The_window_takes_both_of_its_ends_and_nothing_past_them()
    {
        var (min, buckets) = Axis(60, First, Last);
        var all = CompiledFilter.Compile(null);

        // Rows 100…200, a second apart: both ends are rows, and both are in.
        var scan = new LogVolumeScan(_query, null, all, min, 60, buckets);
        Assert.True(await scan.CountAsync(First.AddSeconds(100), First.AddSeconds(200), CancellationToken.None));
        Assert.Equal(101, scan.Total);

        // One tick inside each end leaves both rows out.
        scan = new LogVolumeScan(_query, null, all, min, 60, buckets);
        Assert.True(await scan.CountAsync(First.AddSeconds(100).AddTicks(1), First.AddSeconds(200).AddTicks(-1), CancellationToken.None));
        Assert.Equal(99, scan.Total);

        // Two windows that meet a tick apart count every row once, in the hot tier as in the cold.
        scan = new LogVolumeScan(_query, null, all, min, 60, buckets);
        var cut = First.AddSeconds(Cold + 100);
        Assert.True(await scan.CountAsync(cut, Last, CancellationToken.None));
        Assert.True(await scan.CountAsync(First, cut.AddTicks(-1), CancellationToken.None));
        Assert.Equal(All, scan.Total);
    }

    [Fact]
    public async Task An_event_off_the_axis_has_no_bucket_and_is_left_out()
    {
        // Ten buckets from the eleventh minute; the window asked for is the whole store.
        long min = First.ToUnixTimeSeconds() / 60 + 10;
        var scan = new LogVolumeScan(_query, null, CompiledFilter.Compile(null), min, 60, 10);
        Assert.True(await scan.CountAsync(First, Last, CancellationToken.None));

        Assert.Equal(600, scan.Total);
        for (int b = 0; b < 10; b++)
            Assert.Equal(60, Enumerable.Range(0, LogVolumeScan.LevelCount).Sum(l => scan.Points((LogLevel)l)[b]));
    }

    /// <summary>A level that is none of the six has no series: the event is left out, and nothing else with it.</summary>
    [Fact]
    public async Task An_event_of_no_known_level_is_left_out()
    {
        var (min, buckets) = Axis(60, First, Last);
        var scan = new LogVolumeScan(new OddLevels(_query), null, CompiledFilter.Compile(null), min, 60, buckets);

        Assert.True(await scan.CountAsync(First, First.AddSeconds(99), CancellationToken.None));
        Assert.Equal(90, scan.Total);   // every tenth of the hundred came with a level of nine
    }

    private sealed class OddLevels(IQueryExecutor inner) : IQueryExecutor
    {
        public async IAsyncEnumerable<LogEvent> ExecuteAsync(QueryRequest request, [EnumeratorCancellation] CancellationToken ct = default)
        {
            int n = 0;
            await foreach (var ev in inner.ExecuteAsync(request, ct))
                yield return n++ % 10 != 0 ? ev : new LogEvent
                {
                    Id = ev.Id, Timestamp = ev.Timestamp, Level = (LogLevel)9, MessageTemplate = ev.MessageTemplate,
                };
        }
    }

    /// <summary>
    /// A stream that is cut short after <paramref name="rows"/> events — quietly, as most of the
    /// executor ends on a cancelled token, or by throwing, as its prefilter does.
    /// </summary>
    private sealed class CutShort(IQueryExecutor inner, int rows, CancellationTokenSource cut, bool throws) : IQueryExecutor
    {
        public async IAsyncEnumerable<LogEvent> ExecuteAsync(QueryRequest request, [EnumeratorCancellation] CancellationToken ct = default)
        {
            int n = 0;
            await foreach (var ev in inner.ExecuteAsync(request, CancellationToken.None))
            {
                if (n++ == rows)
                {
                    cut.Cancel();
                    if (throws) ct.ThrowIfCancellationRequested();
                    yield break;
                }
                yield return ev;
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_window_cut_short_adds_nothing_and_leaves_nothing_behind(bool throws)
    {
        var (min, buckets) = Axis(60, First, Last);
        var all = CompiledFilter.Compile(null);
        var expected = await FromEventsAsync(null, First.AddSeconds(3000), Last, 60, min, buckets);

        using var cut = new CancellationTokenSource();
        var scan = new LogVolumeScan(new Switch(_query, new CutShort(_query, 500, cut, throws)), null, all, min, 60, buckets);

        // The newer half is read whole and stands.
        Assert.True(await scan.CountAsync(First.AddSeconds(3000), Last, CancellationToken.None));
        AssertSame(expected, scan);

        // The older half is cut after five hundred events: not one of them is in the totals.
        Assert.False(await scan.CountAsync(First, First.AddSeconds(3000).AddTicks(-1), cut.Token));
        AssertSame(expected, scan);

        // And the grid it was counted into is clean: the same half again, read whole, is exactly itself.
        Assert.True(await scan.CountAsync(First, First.AddSeconds(3000).AddTicks(-1), CancellationToken.None));
        AssertSame(await FromEventsAsync(null, First, Last, 60, min, buckets), scan);
    }

    /// <summary>
    /// The server's own executor — the road that takes rows off a page's columns — asked on a token
    /// that has already ended: nothing is added, the answer says so, and the next read is exact.
    /// </summary>
    [Theory]
    [InlineData(null)]
    [InlineData("Elapsed > 3000")]
    public async Task A_read_whose_time_is_already_up_adds_nothing_on_the_column_road_either(string? filter)
    {
        var (min, buckets) = Axis(60, First, Last);
        var scan = new LogVolumeScan(_query, filter, CompiledFilter.Compile(filter), min, 60, buckets);

        using var ended = new CancellationTokenSource();
        ended.Cancel();
        Assert.False(await scan.CountAsync(First, Last, ended.Token));
        Assert.Equal(0, scan.Total);

        Assert.True(await scan.CountAsync(First, Last, CancellationToken.None));
        AssertSame(await FromEventsAsync(filter, First, Last, 60, min, buckets), scan);
    }

    /// <summary>The second executor while a token that can be cancelled is in use, the first otherwise.</summary>
    private sealed class Switch(IQueryExecutor whole, IQueryExecutor cut) : IQueryExecutor
    {
        public IAsyncEnumerable<LogEvent> ExecuteAsync(QueryRequest request, CancellationToken ct = default) =>
            ct.CanBeCanceled ? cut.ExecuteAsync(request, ct) : whole.ExecuteAsync(request, ct);
    }

    [Fact]
    public async Task A_failed_read_leaves_nothing_behind_either()
    {
        var (min, buckets) = Axis(60, First, Last);
        var scan = new LogVolumeScan(new Switch(_query, new Fails(_query, 500)), null, CompiledFilter.Compile(null), min, 60, buckets);

        using var live = new CancellationTokenSource();
        await Assert.ThrowsAsync<InvalidDataException>(async () => await scan.CountAsync(First, Last, live.Token));
        Assert.Equal(0, scan.Total);

        Assert.True(await scan.CountAsync(First, Last, CancellationToken.None));
        Assert.Equal(All, scan.Total);
    }

    private sealed class Fails(IQueryExecutor inner, int rows) : IQueryExecutor
    {
        public async IAsyncEnumerable<LogEvent> ExecuteAsync(QueryRequest request, [EnumeratorCancellation] CancellationToken ct = default)
        {
            int n = 0;
            await foreach (var ev in inner.ExecuteAsync(request, CancellationToken.None))
            {
                if (n++ == rows) throw new InvalidDataException("a page that does not read");
                yield return ev;
            }
        }
    }
}
