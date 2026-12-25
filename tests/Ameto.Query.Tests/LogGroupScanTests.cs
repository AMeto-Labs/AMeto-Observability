using System.Runtime.CompilerServices;
using Ameto.Core;
using Ameto.Indexing;
using Ameto.Query.Filtering;
using Ameto.Storage;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Ameto.Query.Tests;

/// <summary>
/// <see cref="LogGroupScan"/> counts the events a filter matches by their message template: the
/// Groups view of the log list. Whatever it counts off a page's columns is what a reader of every
/// event would have counted.
///
/// <para>ANSWERS: the store is <see cref="AggregationColumnsTests"/>'s — six thousand flushed rows
/// of three templates, four levels and three services (and rows of none), three hundred rows more
/// in the hot tier — and each answer is compared, template by template, with one made here from the
/// plain stream of the same query. What that store has not — a template longer than an answer
/// shows, more services than a group names, levels that tie — is in a small store of this class's
/// own.</para>
///
/// <para>COUNTS, off <see cref="SegmentReader.RowsMaterialised"/>: process-wide, so this depends on
/// the assembly's <c>DisableTestParallelization</c>.</para>
/// </summary>
public sealed class LogGroupScanTests(AggregationColumnsTests.Store store) : IClassFixture<AggregationColumnsTests.Store>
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

    // ── The oracle ────────────────────────────────────────────────────────────────────

    /// <summary>What a reader of every event counts for one template.</summary>
    private sealed class Expected(int bars)
    {
        public long   Count;
        public long   First = long.MaxValue, Last = long.MinValue;
        public readonly long[] Trend  = new long[bars];
        public readonly long[] Levels = new long[LogVolumeScan.LevelCount];
        public readonly Dictionary<string, long> Services = new(StringComparer.Ordinal);

        public LogLevel Level
        {
            get
            {
                int best = 0;
                for (int l = 1; l < Levels.Length; l++)
                    if (Levels[l] >= Levels[best]) best = l;
                return (LogLevel)best;
            }
        }

        /// <summary>The services, the one with most events first; of two that have as many, by name.</summary>
        public string[] ServiceNames =>
            [.. Services.OrderByDescending(static s => s.Value).ThenBy(static s => s.Key, StringComparer.Ordinal).Select(static s => s.Key)];
    }

    /// <summary>The width of a bar: the range in whole ticks over the bars, rounded up, and never less than a tick.</summary>
    private static long BarTicks(DateTimeOffset from, DateTimeOffset to, int bars) =>
        Math.Max(1, (to.UtcTicks - from.UtcTicks + 1 + bars - 1) / bars);

    /// <summary>
    /// The count a reader of every event makes: the plain query, each event put to its template here.
    /// Only the events of bar <paramref name="fromBar"/> and later are counted — an answer that is
    /// not the whole range is those.
    /// </summary>
    private static async Task<Dictionary<string, Expected>> FromEventsAsync(
        IQueryExecutor query, string? filter, DateTimeOffset from, DateTimeOffset to, int bars, int fromBar = 0)
    {
        long bar = BarTicks(from, to, bars);
        var groups = new Dictionary<string, Expected>(StringComparer.Ordinal);

        var request = new QueryRequest { Filter = filter, FromUtc = from, ToUtc = to, Count = int.MaxValue };
        await foreach (var ev in query.ExecuteAsync(request))
        {
            int at = (int)((ev.Timestamp.UtcTicks - from.UtcTicks) / bar);
            if (at < fromBar) continue;

            if (!groups.TryGetValue(ev.MessageTemplate, out var group)) groups.Add(ev.MessageTemplate, group = new Expected(bars));
            group.Count++;
            group.Trend[at]++;
            group.First = Math.Min(group.First, ev.Timestamp.UtcTicks);
            group.Last  = Math.Max(group.Last, ev.Timestamp.UtcTicks);
            group.Levels[(int)ev.Level]++;
            if (!string.IsNullOrEmpty(ev.ServiceName))
                group.Services[ev.ServiceName] = group.Services.GetValueOrDefault(ev.ServiceName) + 1;
        }
        return groups;
    }

    private static void AssertSame(Dictionary<string, Expected> expected, LogGroupScan scan)
    {
        var groups = scan.Groups.ToDictionary(static g => g.Template, StringComparer.Ordinal);
        Assert.Equal(expected.Keys.Order(StringComparer.Ordinal), groups.Keys.Order(StringComparer.Ordinal));
        Assert.Equal(expected.Count, scan.GroupCount);

        var total = new long[scan.Bars];
        foreach (var (template, want) in expected)
        {
            var got = groups[template];
            Assert.Equal(want.Count, got.Count);
            Assert.Equal(want.Trend, got.Trend);
            Assert.Equal(want.First, got.FirstTicks);
            Assert.Equal(want.Last, got.LastTicks);
            Assert.Equal(want.Level, got.Level);
            Assert.Equal(want.ServiceNames, got.Services);
            Assert.False(got.MoreServices);
            Assert.False(got.TemplateCut);
            Assert.Equal(TemplateJournal.KeyOf(template.AsSpan()), got.Key);
            for (int b = 0; b < total.Length; b++) total[b] += want.Trend[b];
        }
        Assert.Equal(total, scan.Trend);
        Assert.Equal(total.Sum(), scan.Total);
        Assert.Equal(0, scan.OtherEvents);
    }

    // ── The answer ────────────────────────────────────────────────────────────────────

    public static TheoryData<string?> Filters => new()
    {
        // ── What the headers alone would answer.
        null,
        "@l = 'Error'",
        "@service = 'Svc.Api'",
        "@l = 'Warning' and @service = 'Svc.Web'",
        // ── What a page's columns answer.
        "Elapsed > 3000",
        "not (Elapsed > 3000)",
        "Path = '/api/a' or Path = '/health'",
        "@t >= '2026-07-30T01:00:00Z'",
        "@mt = 'Request {Row} FAILED'",
        "Missing = 5",
        // ── What they answer for some rows and leave to the evaluator for the rest.
        "Ok = true",
        "Tags = 'alpha'",
        "contains(Big, 'needle')",
        "@l in ['Warning', 'error'] and contains(@mt, 'miss')",
    };

    [Theory]
    [MemberData(nameof(Filters))]
    public async Task The_groups_are_the_matches_of_the_filter_by_template(string? filter)
    {
        var compiled = CompiledFilter.Compile(filter);
        foreach (int bars in new[] { LogGroupScan.DefaultBars, 7, 1 })
        {
            var expected = await FromEventsAsync(_query, filter, First, Last, bars);

            // Off columns where a page vouches, and from the stream alone: one answer.
            foreach (IQueryExecutor executor in new IQueryExecutor[] { _query, new EventsOnly(_query) })
            {
                var scan = new LogGroupScan(executor, filter, compiled, First, Last, bars);
                await scan.RunAsync(CancellationToken.None);

                Assert.Equal(0, scan.CountedFromBar);
                Assert.False(scan.HitScanLimit || scan.HitGroupLimit || scan.HitStateLimit);
                AssertSame(expected, scan);
            }
        }
    }

    [Fact]
    public async Task Every_row_is_in_the_fixture_once_under_one_of_its_three_templates()
    {
        // The oracle is only as good as the store: all of it, both tiers.
        var scan = new LogGroupScan(_query, null, CompiledFilter.Compile(null), First, Last);
        await scan.RunAsync(CancellationToken.None);

        Assert.Equal(All, scan.Total);
        Assert.Equal(3, scan.GroupCount);
        Assert.All(scan.Groups, static g => Assert.Equal(All / 3, g.Count));
        // Two rows of five are Information; a quarter of the rows have no service, the rest one of three.
        Assert.All(scan.Groups, static g => Assert.Equal(LogLevel.Information, g.Level));
        Assert.All(scan.Groups, static g => Assert.Equal(["Svc.Api", "Svc.Web", "svc.web"], g.Services));
        // The bars are the range's, the oldest first: together every row, and the first holds the first row.
        Assert.Equal(All, scan.Trend.Sum());
        Assert.Equal(First.UtcTicks, scan.Groups.Min(static g => g.FirstTicks));
        Assert.Equal(Last.UtcTicks, scan.Groups.Max(static g => g.LastTicks));
        Assert.Equal(First, scan.BarStart(0));
    }

    /// <summary>With no filter every cold row is a row a page vouches for: the groups build none of them.</summary>
    [Fact]
    public async Task Groups_of_everything_build_no_cold_row()
    {
        var scan = new LogGroupScan(_query, null, CompiledFilter.Compile(null), First, Last);

        long made = SegmentReader.RowsMaterialised, offColumns = SegmentReader.RowsTakenOffColumns;
        await scan.RunAsync(CancellationToken.None);

        Assert.Equal(All, scan.Total);
        Assert.Equal(0, SegmentReader.RowsMaterialised - made);
        Assert.Equal(Cold, SegmentReader.RowsTakenOffColumns - offColumns);
    }

    /// <summary>A row the columns answer for is counted off them when it matches; what is built is the rows they do not answer for.</summary>
    [Fact]
    public async Task Rows_a_page_vouches_for_are_grouped_off_its_columns_and_never_built()
    {
        const string filter = "Elapsed > 3000";
        var compiled = CompiledFilter.Compile(filter);
        var cold = await QuerySegmentFixtures.RunAsync(_query, null, int.MaxValue, First, First.AddSeconds(Cold - 1), forward: true);

        int answered = 0, left = 0;
        for (int i = 0; i < Cold; i++)
        {
            if (!PageFilterTests.PageAnswersForElapsed(i)) left++;
            else if (compiled.Matches(cold[i])) answered++;
        }
        Assert.True(answered > 0 && left > 0);

        var scan = new LogGroupScan(_query, filter, compiled, First, Last);
        long made = SegmentReader.RowsMaterialised, offColumns = SegmentReader.RowsTakenOffColumns;
        await scan.RunAsync(CancellationToken.None);

        Assert.Equal(left, SegmentReader.RowsMaterialised - made);
        Assert.Equal(answered, SegmentReader.RowsTakenOffColumns - offColumns);
    }

    [Fact]
    public async Task The_range_takes_both_of_its_ends_and_nothing_past_them()
    {
        var all = CompiledFilter.Compile(null);

        // Rows 100…200, a second apart: both ends are rows, and both are in.
        var scan = new LogGroupScan(_query, null, all, First.AddSeconds(100), First.AddSeconds(200));
        await scan.RunAsync(CancellationToken.None);
        Assert.Equal(101, scan.Total);

        // One tick inside each end leaves both rows out.
        scan = new LogGroupScan(_query, null, all, First.AddSeconds(100).AddTicks(1), First.AddSeconds(200).AddTicks(-1));
        await scan.RunAsync(CancellationToken.None);
        Assert.Equal(99, scan.Total);

        // A range that crosses from the cold rows to the hot ones counts every row once.
        var from = First.AddSeconds(Cold - 50);
        scan = new LogGroupScan(_query, null, all, from, Last);
        await scan.RunAsync(CancellationToken.None);
        Assert.Equal(Hot + 50, scan.Total);
        AssertSame(await FromEventsAsync(_query, null, from, Last, LogGroupScan.DefaultBars), scan);
    }

    /// <summary>A range of fewer ticks than bars: the bars past its end are empty, and the one instant is counted.</summary>
    [Fact]
    public async Task A_range_of_one_instant_is_one_bar_with_its_events()
    {
        var at   = First.AddSeconds(4321);
        var scan = new LogGroupScan(_query, null, CompiledFilter.Compile(null), at, at);
        await scan.RunAsync(CancellationToken.None);

        Assert.Equal(0, scan.CountedFromBar);
        Assert.Equal(1, scan.Total);
        var only = Assert.Single(scan.Groups);
        Assert.Equal(1, only.Trend[0]);
        Assert.Equal(1, only.Trend.Sum());
        Assert.Equal(at.UtcTicks, only.FirstTicks);
        Assert.Equal(at.UtcTicks, only.LastTicks);
    }

    [Fact]
    public async Task A_range_with_no_match_has_no_group()
    {
        const string filter = "Row = -1";
        var scan = new LogGroupScan(_query, filter, CompiledFilter.Compile(filter), First, Last);
        await scan.RunAsync(CancellationToken.None);

        Assert.Equal(0, scan.CountedFromBar);
        Assert.Equal(0, scan.Total);
        Assert.Empty(scan.Groups);
        Assert.Equal(0, scan.GroupCount);
    }

    // ── What stops a run ──────────────────────────────────────────────────────────────

    /// <summary>
    /// A stream that is cut short after <paramref name="rows"/> events of all its reads together —
    /// quietly, as most of the executor ends on a cancelled token, or by throwing, as its prefilter does.
    /// </summary>
    private sealed class CutShort(IQueryExecutor inner, int rows, CancellationTokenSource cut, bool throws) : IQueryExecutor
    {
        private int _seen;

        public async IAsyncEnumerable<LogEvent> ExecuteAsync(QueryRequest request, [EnumeratorCancellation] CancellationToken ct = default)
        {
            await foreach (var ev in inner.ExecuteAsync(request, CancellationToken.None))
            {
                if (_seen++ == rows)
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
    public async Task A_run_cut_short_keeps_the_bars_it_read_whole_and_nothing_of_the_one_it_was_reading(bool throws)
    {
        // A bar is a twenty-fourth of 6 300 rows; a thousand events end inside the fourth from the newest.
        using var cut = new CancellationTokenSource();
        var scan = new LogGroupScan(new CutShort(_query, 1000, cut, throws), null, CompiledFilter.Compile(null), First, Last);
        await scan.RunAsync(cut.Token);

        Assert.Equal(21, scan.CountedFromBar);
        Assert.False(scan.HitScanLimit);
        Assert.Equal(First.AddTicks(21 * BarTicks(First, Last, LogGroupScan.DefaultBars)), scan.BarStart(scan.CountedFromBar));

        // Exactly the three newest bars — and of the thousand events, only the ones in them.
        var expected = await FromEventsAsync(_query, null, First, Last, LogGroupScan.DefaultBars, fromBar: 21);
        AssertSame(expected, scan);
        Assert.True(scan.Total < 1000);
        Assert.All(scan.Groups, static g => Assert.All(g.Trend.AsSpan(0, 21).ToArray(), static n => Assert.Equal(0, n)));
    }

    /// <summary>The server's own executor — the road off a page's columns — asked on a token that has already ended.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData("Elapsed > 3000")]
    public async Task A_run_whose_time_is_already_up_has_counted_no_bar(string? filter)
    {
        var scan = new LogGroupScan(_query, filter, CompiledFilter.Compile(filter), First, Last);

        using var ended = new CancellationTokenSource();
        ended.Cancel();
        await scan.RunAsync(ended.Token);

        Assert.Equal(scan.Bars, scan.CountedFromBar);
        Assert.Equal(0, scan.Total);
        Assert.Empty(scan.Groups);
        Assert.Equal(0, scan.GroupCount);
        Assert.All(scan.Trend, static n => Assert.Equal(0, n));
    }

    private sealed class Fails(IQueryExecutor inner, int rows) : IQueryExecutor
    {
        private int _seen;

        public async IAsyncEnumerable<LogEvent> ExecuteAsync(QueryRequest request, [EnumeratorCancellation] CancellationToken ct = default)
        {
            await foreach (var ev in inner.ExecuteAsync(request, CancellationToken.None))
            {
                if (_seen++ == rows) throw new InvalidDataException("a page that does not read");
                yield return ev;
            }
        }
    }

    [Fact]
    public async Task A_failed_read_is_the_callers_and_leaves_the_bars_read_whole()
    {
        var scan = new LogGroupScan(new Fails(_query, 1000), null, CompiledFilter.Compile(null), First, Last);
        await Assert.ThrowsAsync<InvalidDataException>(async () => await scan.RunAsync(CancellationToken.None));

        Assert.Equal(21, scan.CountedFromBar);
        AssertSame(await FromEventsAsync(_query, null, First, Last, LogGroupScan.DefaultBars, fromBar: 21), scan);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task No_bar_is_begun_once_the_events_counted_reach_their_limit(bool columns)
    {
        // 262 or 263 rows a bar: the fourth bar from the newest takes the count past a thousand, and is finished.
        IQueryExecutor executor = columns ? _query : new EventsOnly(_query);
        var scan = new LogGroupScan(executor, null, CompiledFilter.Compile(null), First, Last, maxScanned: 1000);
        await scan.RunAsync(CancellationToken.None);

        Assert.True(scan.HitScanLimit);
        Assert.Equal(20, scan.CountedFromBar);
        Assert.InRange(scan.Total, 1000, 1000 + 263);
        AssertSame(await FromEventsAsync(_query, null, First, Last, LogGroupScan.DefaultBars, fromBar: 20), scan);
    }

    [Fact]
    public async Task A_limit_the_whole_range_stays_under_stops_nothing()
    {
        var scan = new LogGroupScan(_query, null, CompiledFilter.Compile(null), First, Last, maxScanned: All);
        await scan.RunAsync(CancellationToken.None);

        // The last bar begun is the oldest, with fewer than the limit counted before it.
        Assert.False(scan.HitScanLimit);
        Assert.Equal(0, scan.CountedFromBar);
        Assert.Equal(All, scan.Total);
    }

    // ── What an answer keeps apart ────────────────────────────────────────────────────

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Templates_past_the_most_an_answer_keeps_are_counted_together(bool columns)
    {
        IQueryExecutor executor = columns ? _query : new EventsOnly(_query);
        var expected = await FromEventsAsync(_query, null, First, Last, LogGroupScan.DefaultBars);

        var scan = new LogGroupScan(executor, null, CompiledFilter.Compile(null), First, Last, maxGroups: 2);
        await scan.RunAsync(CancellationToken.None);

        Assert.True(scan.HitGroupLimit);
        Assert.False(scan.HitStateLimit);
        Assert.Equal(0, scan.CountedFromBar);
        Assert.Equal(2, scan.GroupCount);
        // The two that are kept are whole, the third is all of the rest, and the total is the total.
        Assert.All(scan.Groups, g =>
        {
            Assert.Equal(expected[g.Template].Count, g.Count);
            Assert.Equal(expected[g.Template].Trend, g.Trend);
        });
        Assert.Equal(All, scan.Total);
        Assert.Equal(All - scan.Groups.Sum(static g => g.Count), scan.OtherEvents);
        Assert.Equal(All / 3, scan.OtherEvents);
        Assert.Equal(All, scan.Trend.Sum());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Templates_past_the_memory_an_answer_may_take_are_counted_together(bool columns)
    {
        // Room for one group and its text, and not for a second.
        IQueryExecutor executor = columns ? _query : new EventsOnly(_query);
        var scan = new LogGroupScan(executor, null, CompiledFilter.Compile(null), First, Last, stateBudget: 1000);
        await scan.RunAsync(CancellationToken.None);

        Assert.True(scan.HitStateLimit);
        Assert.False(scan.HitGroupLimit);
        var only = Assert.Single(scan.Groups);
        Assert.Equal(All / 3, only.Count);
        Assert.Equal(All, scan.Total);
        Assert.Equal(All - All / 3, scan.OtherEvents);
    }

    [Fact]
    public async Task A_budget_of_nothing_keeps_no_group_and_still_counts()
    {
        var scan = new LogGroupScan(_query, null, CompiledFilter.Compile(null), First, Last, stateBudget: 0);
        await scan.RunAsync(CancellationToken.None);

        Assert.True(scan.HitStateLimit);
        Assert.Empty(scan.Groups);
        Assert.Equal(All, scan.Total);
        Assert.Equal(All, scan.OtherEvents);
    }

    // ── A store of this class's own ───────────────────────────────────────────────────

    /// <summary>A store written by a test: the rows before <see cref="FlushAsync"/> are flushed, the ones after stay hot.</summary>
    private sealed class SmallStore : IAsyncDisposable
    {
        private readonly string _dir = Path.Combine(Path.GetTempPath(), "ameto-groupscan-" + Guid.NewGuid().ToString("N"));
        private readonly StorageEngine _engine;
        private uint _next;

        public SmallStore()
        {
            Directory.CreateDirectory(_dir);
            _engine = new StorageEngine(
                Options.Create(new ServerOptions { DataDirectory = _dir, HotTier = new HotTierOptions { MaxAge = TimeSpan.FromHours(6) } }),
                new RetentionStore(new ServerOptions { DataDirectory = _dir }, NullLogger<RetentionStore>.Instance),
                NullLogger<StorageEngine>.Instance);
            _engine.IndexSinkFactory = static () => new PageIndexBuilder();
            Query = new QueryExecutor(_engine, NullLogger<QueryExecutor>.Instance);
        }

        public QueryExecutor Query { get; }

        /// <summary>The instant of the row written <paramref name="i"/>th: a second after the one before it.</summary>
        public static DateTimeOffset At(int i) => First.AddSeconds(i);

        public void Write(string template, LogLevel level, string? service)
        {
            var header = new LogEventHeader
            {
                Id                       = new EventId(0u, _next).RawValue,
                TimestampUtcTicks        = At((int)_next).UtcTicks,
                Level                    = level,
                MessageTemplatePoolIndex = _engine.TemplatePool.Intern(template),
                ServiceNamePoolIndex     = service is null ? -1 : _engine.TemplatePool.Intern(service),
            };
            _next++;
            Assert.True(header.MessageTemplatePoolIndex >= 0);
            Assert.True(_engine.TryWrite(header, ReadOnlySpan<byte>.Empty));
        }

        public int Written => (int)_next;

        public Task FlushAsync() => _engine.FlushHotTierAsync();

        public async ValueTask DisposeAsync()
        {
            await _engine.DisposeAsync();
            Ameto.Testing.TestDataDirectory.Delete(_dir);
        }
    }

    /// <summary>The scan of all of <paramref name="small"/> off its columns and from its stream alone: both are returned.</summary>
    private static async Task<LogGroupScan[]> BothRoadsAsync(SmallStore small)
    {
        var scans = new[]
        {
            new LogGroupScan(small.Query, null, CompiledFilter.Compile(null), SmallStore.At(0), SmallStore.At(small.Written - 1)),
            new LogGroupScan(new EventsOnly(small.Query), null, CompiledFilter.Compile(null), SmallStore.At(0), SmallStore.At(small.Written - 1)),
        };
        foreach (var scan in scans) await scan.RunAsync(CancellationToken.None);
        return scans;
    }

    [Fact]
    public async Task A_group_names_eight_services_and_says_that_there_are_more()
    {
        await using var small = new SmallStore();
        // Ten services for one template, cold and hot; eight for another, which is all of its own.
        for (int round = 0; round < 2; round++)
        {
            for (int s = 0; s < 10; s++) small.Write("payment {Id} taken", LogLevel.Information, $"svc-{s}");
            for (int s = 0; s < 8; s++)
                for (int n = 0; n <= s; n++) small.Write("order {Id} placed", LogLevel.Information, $"svc-{s}");
            if (round == 0) await small.FlushAsync();
        }

        foreach (var scan in await BothRoadsAsync(small))
        {
            var groups = scan.Groups.ToDictionary(static g => g.Template);

            var many = groups["payment {Id} taken"];
            Assert.Equal(20, many.Count);
            Assert.True(many.MoreServices);
            Assert.Equal(LogGroupScan.MaxServices, many.Services.Count);
            Assert.Equal(many.Services.Count, many.Services.Distinct().Count());
            Assert.All(many.Services, static s => Assert.StartsWith("svc-", s));

            // Every one of the eight, the one with most events first.
            var eight = groups["order {Id} placed"];
            Assert.False(eight.MoreServices);
            Assert.Equal(["svc-7", "svc-6", "svc-5", "svc-4", "svc-3", "svc-2", "svc-1", "svc-0"], eight.Services);
        }
    }

    [Fact]
    public async Task Of_two_levels_with_as_many_events_a_group_has_the_more_severe()
    {
        await using var small = new SmallStore();
        foreach (var level in new[] { LogLevel.Warning, LogLevel.Error, LogLevel.Information })
            small.Write("retry {Attempt}", level, "a");
        await small.FlushAsync();
        foreach (var level in new[] { LogLevel.Error, LogLevel.Warning })
            small.Write("retry {Attempt}", level, "a");
        // And one level that leads alone, whatever its severity.
        small.Write("tick", LogLevel.Fatal, null);
        small.Write("tick", LogLevel.Debug, null);
        small.Write("tick", LogLevel.Debug, null);

        foreach (var scan in await BothRoadsAsync(small))
        {
            var groups = scan.Groups.ToDictionary(static g => g.Template);
            Assert.Equal(LogLevel.Error, groups["retry {Attempt}"].Level);
            Assert.Equal(LogLevel.Debug, groups["tick"].Level);
            Assert.Empty(groups["tick"].Services);
        }
    }

    [Fact]
    public async Task A_group_has_the_level_of_its_events_however_low_and_Information_when_none_is_one_the_server_knows()
    {
        await using var small = new SmallStore();
        small.Write("trace only", LogLevel.Verbose, null);
        small.Write("low tie", LogLevel.Verbose, null);
        small.Write("low tie", LogLevel.Debug, null);
        small.Write("of no known level", (LogLevel)9, null);
        await small.FlushAsync();
        small.Write("trace only", LogLevel.Verbose, null);
        small.Write("of no known level", (LogLevel)9, null);

        foreach (var scan in await BothRoadsAsync(small))
        {
            var groups = scan.Groups.ToDictionary(static g => g.Template);
            Assert.Equal(LogLevel.Verbose, groups["trace only"].Level);
            Assert.Equal(LogLevel.Debug, groups["low tie"].Level);
            Assert.Equal(LogLevel.Information, groups["of no known level"].Level);
            Assert.Equal(2, groups["of no known level"].Count);
        }
    }

    [Fact]
    public async Task A_long_template_is_shown_cut_between_two_characters_and_is_still_a_group_of_its_own()
    {
        // 2 047 letters, then a character of two units across the 2 048th place, then two endings.
        string head  = new('a', LogGroupScan.MaxTemplateChars - 1);
        string left  = head + "\U0001F642 — the first of two",
               right = head + "\U0001F642 — the second";
        string whole = new string('b', LogGroupScan.MaxTemplateChars - 2) + "é";   // exactly as long as an answer shows

        await using var small = new SmallStore();
        small.Write(left, LogLevel.Information, null);
        small.Write(right, LogLevel.Information, null);
        small.Write(whole, LogLevel.Information, null);
        await small.FlushAsync();
        small.Write(left, LogLevel.Information, null);
        small.Write("оплата {Id} принята \U0001F642", LogLevel.Information, null);

        foreach (var scan in await BothRoadsAsync(small))
        {
            Assert.Equal(4, scan.GroupCount);
            var cut = scan.Groups.Where(static g => g.TemplateCut).OrderBy(static g => g.Count).ToArray();
            Assert.Equal(2, cut.Length);
            // The two read the same and are two: the text is cut before the character that would be halved.
            Assert.All(cut, g => Assert.Equal(head, g.Template));
            Assert.Equal(TemplateJournal.KeyOf(right.AsSpan()), cut[0].Key);
            Assert.Equal(TemplateJournal.KeyOf(left.AsSpan()), cut[1].Key);
            Assert.Equal([1L, 2L], cut.Select(static g => g.Count));

            // One row of the cold tier and one of the hot are one group: a template has one key on either road.
            var kept = scan.Groups.Where(static g => !g.TemplateCut).ToDictionary(static g => g.Template);
            Assert.Equal(1, kept[whole].Count);
            Assert.Equal(1, kept["оплата {Id} принята \U0001F642"].Count);
        }
    }

    [Fact]
    public void A_range_that_begins_after_it_ends_is_refused()
    {
        Assert.Throws<ArgumentException>(() =>
            new LogGroupScan(_query, null, CompiledFilter.Compile(null), Last, First));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new LogGroupScan(_query, null, CompiledFilter.Compile(null), First, Last, bars: 0));
    }
}
