using Ameto.Core;
using Ameto.Query.Filtering;
using Ameto.Storage;
using Ameto.Testing;
using Microsoft.Extensions.Logging.Abstractions;

namespace Ameto.Query.Tests;

/// <summary>
/// An event past its service's own term is not shown from the moment the term runs out — though
/// the file still holds it until the pass that writes the file again, which no test here runs.
/// Search, the Groups view and both charts must give the answer they will give after that pass.
///
/// <para>The store is <see cref="AggregationColumnsTests"/>'s: six thousand flushed rows a second
/// apart in four files (one a level), three hundred more in the hot tier. The clock is set a day
/// and three quarters of an hour after the first row, and <c>Svc.Api</c> keeps Information and
/// Error for a day: its rows of those levels in the first forty-five minutes are past their term,
/// everything else is not. The oracle is the same query with no terms in force, and the rule
/// applied to its events here.</para>
/// </summary>
public sealed class ServiceTermVeilTests : IClassFixture<AggregationColumnsTests.Store>, IDisposable
{
    private const int Cold = PageFilterTests.Rows, Hot = 300, All = Cold + Hot;

    private static readonly DateTimeOffset First = new(PageFilterTests.BaseTicks, TimeSpan.Zero);
    private static readonly DateTimeOffset Last  = First.AddSeconds(All - 1);
    private static readonly DateTimeOffset Now   = First.AddDays(1).AddMinutes(45);
    private const string Service = "Svc.Api";

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ameto-veil-" + Guid.NewGuid().ToString("N"));
    private readonly StorageEngine _engine;
    private readonly QueryExecutor _query;

    public ServiceTermVeilTests(AggregationColumnsTests.Store store)
    {
        _engine = store.Rows.Engine;
        _query  = store.Rows.Query;
        Directory.CreateDirectory(_dir);
    }

    /// <summary>The store is other classes' too: it is left as it was found.</summary>
    public void Dispose()
    {
        _engine.ServiceTermsStore = null;
        _engine._veilNow          = static () => DateTimeOffset.UtcNow;
        TestDataDirectory.Delete(_dir);
    }

    private void Keep(params ServiceTermsRow[] rows)
    {
        var terms = new ServiceTermsStore(new ServerOptions { DataDirectory = _dir }, NullLogger<ServiceTermsStore>.Instance);
        terms.Set(rows);
        _engine.ServiceTermsStore = terms;
        _engine._veilNow          = static () => Now;
    }

    private void KeepADay() => Keep(new ServiceTermsRow(Service, InformationDays: 1, ErrorDays: 1));

    /// <summary>The rule, as the terms say it: an event of the service at a level it keeps a day for, in a quarter-hour wholly past that day.</summary>
    private static bool PastItsTerm(LogEvent ev) =>
        ev.ServiceName == Service
        && ev.Level is LogLevel.Information or LogLevel.Error
        && SegmentCountsSummary.SlotOf(ev.Timestamp.UtcTicks) < SegmentCountsSummary.SlotOf(Now.AddDays(-1).UtcTicks);

    /// <summary>What the query answers with no terms in force.</summary>
    private async Task<List<LogEvent>> EveryMatchAsync(string? filter, bool forward = false)
    {
        var terms = _engine.ServiceTermsStore;
        _engine.ServiceTermsStore = null;
        try { return await QuerySegmentFixtures.RunAsync(_query, filter, int.MaxValue, First, Last, forward); }
        finally { _engine.ServiceTermsStore = terms; }
    }

    public static TheoryData<string?> Filters => new()
    {
        null,
        "@service = 'Svc.Api'",
        "@l = 'Error'",
        "@l = 'Warning' and @service = 'Svc.Api'",   // a level the service has no term for: nothing of it is hidden
        "Elapsed > 3000",
        "not (Elapsed > 3000)",
        "Path = '/api/a' or Path = '/health'",
        "@service = 'Svc.Web'",                      // another service's rows, in the same files
    };

    // ── Search ───────────────────────────────────────────────────────────────

    [Theory]
    [MemberData(nameof(Filters))]
    public async Task A_search_shows_no_event_past_its_services_term(string? filter)
    {
        KeepADay();
        foreach (bool forward in new[] { false, true })
        {
            var every    = await EveryMatchAsync(filter, forward);
            var expected = every.Where(static ev => !PastItsTerm(ev)).Select(static ev => ev.Id).ToList();

            var shown = await QuerySegmentFixtures.RunAsync(_query, filter, int.MaxValue, First, Last, forward);

            Assert.Equal(expected, shown.Select(static ev => ev.Id));
        }
    }

    [Fact]
    public async Task The_rule_hides_some_of_the_fixture_and_not_all_of_the_service()
    {
        // The tests above are only as good as this: the term cuts through the service's rows.
        KeepADay();
        var every = await EveryMatchAsync("@service = 'Svc.Api'");
        int past  = every.Count(PastItsTerm);

        Assert.InRange(past, 100, every.Count - 100);
        Assert.Contains(every, static ev => ev.Level == LogLevel.Warning && ev.Timestamp < First.AddMinutes(30));   // kept: no term of its own there
        var shown = await QuerySegmentFixtures.RunAsync(_query, "@service = 'Svc.Api'", int.MaxValue, First, Last);
        Assert.Equal(every.Count - past, shown.Count);
    }

    [Fact]
    public async Task Pages_of_a_search_meet_with_no_event_twice_and_none_lost()
    {
        KeepADay();
        var expected = (await EveryMatchAsync(null)).Where(static ev => !PastItsTerm(ev)).Select(static ev => ev.Id).ToList();

        var  pages   = new List<Ameto.Core.EventId>();
        long? afterTs = null;
        Ameto.Core.EventId? afterId = null;
        while (true)
        {
            var page = new List<LogEvent>();
            await foreach (var ev in _query.ExecuteAsync(new QueryRequest
            {
                Count = 700, FromUtc = First, ToUtc = Last, AfterTimestampTicks = afterTs, AfterEventId = afterId,
            }))
                page.Add(ev);
            if (page.Count == 0) break;
            pages.AddRange(page.Select(static ev => ev.Id));
            afterTs = page[^1].Timestamp.UtcTicks;
            afterId = page[^1].Id;
        }

        Assert.Equal(expected, pages);
    }

    [Fact]
    public async Task With_no_terms_or_terms_that_cannot_be_read_every_event_is_shown()
    {
        Assert.Equal(All, (await QuerySegmentFixtures.RunAsync(_query, null, int.MaxValue, First, Last)).Count);

        // A table that names the service and gives it no days hides nothing either.
        Keep(new ServiceTermsRow(Service));
        Assert.Equal(All, (await QuerySegmentFixtures.RunAsync(_query, null, int.MaxValue, First, Last)).Count);
    }

    /// <summary>Of the four files one holds something past a term: the veil is asked of that file's rows, and of no other's.</summary>
    [Fact]
    public async Task A_veil_is_asked_of_the_rows_of_its_own_file()
    {
        Keep(new ServiceTermsRow(Service, ErrorDays: 1));
        _engine.MeasureServices(_engine.ServiceTermsStore!.Get());   // what each file holds is known: three of them, nothing to hide
        var files = _engine.GetSegments(First, Last);
        Assert.Equal(4, files.Count);
        Assert.Single(_engine.ServiceTermVeilsOf(files, Now)!, static v => v is not null);

        static bool Past(LogEvent ev) =>
            ev.ServiceName == Service && ev.Level == LogLevel.Error
            && SegmentCountsSummary.SlotOf(ev.Timestamp.UtcTicks) < SegmentCountsSummary.SlotOf(Now.AddDays(-1).UtcTicks);
        foreach (bool forward in new[] { false, true })
        {
            var every = await EveryMatchAsync(null, forward);
            Assert.Contains(every, Past);

            var shown = await QuerySegmentFixtures.RunAsync(_query, null, int.MaxValue, First, Last, forward);

            Assert.Equal(every.Where(static ev => !Past(ev)).Select(static ev => ev.Id), shown.Select(static ev => ev.Id));
        }
    }

    // ── Groups ───────────────────────────────────────────────────────────────

    [Theory]
    [MemberData(nameof(Filters))]
    public async Task The_groups_count_no_event_past_its_services_term(string? filter)
    {
        KeepADay();
        var expected = (await EveryMatchAsync(filter)).Where(static ev => !PastItsTerm(ev))
            .GroupBy(static ev => ev.MessageTemplate, StringComparer.Ordinal)
            .ToDictionary(static g => g.Key, static g => (long)g.Count(), StringComparer.Ordinal);

        var scan = new LogGroupScan(_query, filter, CompiledFilter.Compile(filter), First, Last);
        await scan.RunAsync(CancellationToken.None);

        Assert.Equal(expected.OrderBy(static g => g.Key, StringComparer.Ordinal),
                     scan.Groups.ToDictionary(static g => g.Template, static g => g.Count, StringComparer.Ordinal)
                         .OrderBy(static g => g.Key, StringComparer.Ordinal));
        Assert.Equal(expected.Values.Sum(), scan.Total);
    }

    // ── The chart ────────────────────────────────────────────────────────────

    [Theory]
    [MemberData(nameof(Filters))]
    public async Task The_chart_of_a_filter_counts_no_event_past_its_services_term(string? filter)
    {
        KeepADay();
        var expected = (await EveryMatchAsync(filter)).Where(static ev => !PastItsTerm(ev)).ToList();
        long min     = First.ToUnixTimeSeconds() / 900;
        int  buckets = (int)(Last.ToUnixTimeSeconds() / 900 - min + 1);

        var scan = new LogVolumeScan(_query, filter, CompiledFilter.Compile(filter), min, 900, buckets);
        Assert.True(await scan.CountAsync(First, Last, CancellationToken.None));

        Assert.Equal(expected.Count, scan.Total);
        foreach (var level in new[] { LogLevel.Debug, LogLevel.Information, LogLevel.Warning, LogLevel.Error })
            Assert.Equal(expected.Count(ev => ev.Level == level), scan.LevelTotal(level));
    }

    /// <summary>What the engine counts with no terms in force.</summary>
    private async Task<LogVolumeCounts> PlainCountsAsync(long min, int seconds, int buckets, string? service, bool totalsOnly)
    {
        var terms = _engine.ServiceTermsStore;
        _engine.ServiceTermsStore = null;
        try { return await _engine.AggregateLogVolumeAsync(First, Last, min, seconds, buckets, service, CancellationToken.None, totalsOnly); }
        finally { _engine.ServiceTermsStore = terms; }
    }

    [Theory]
    [InlineData(900, false)]     // the grid a segment's summary answers
    [InlineData(3600, false)]    // a coarser one its summary answers too
    [InlineData(60, false)]      // one only the rows' headers answer
    [InlineData(900, true)]      // one number: a whole file's count from the catalog
    public async Task The_chart_of_everything_counts_no_event_past_its_services_term(int seconds, bool totalsOnly)
    {
        long min     = First.ToUnixTimeSeconds() / seconds;
        int  buckets = (int)(Last.ToUnixTimeSeconds() / seconds - min + 1);
        // Asked with no terms first: whatever that leaves behind — a file's counts kept for the next ask — is not a veiled file's answer.
        var plain = await PlainCountsAsync(min, seconds, buckets, null, totalsOnly);
        KeepADay();
        var past  = (await EveryMatchAsync(null)).Where(PastItsTerm).ToList();
        Assert.Equal(All, plain.Total);

        for (int ask = 0; ask < 2; ask++)
        {
            var counts = await _engine.AggregateLogVolumeAsync(
                First, Last, min, seconds, buckets, serviceFilter: null, CancellationToken.None, totalsOnly);

            Assert.Equal(All - past.Count, counts.Total);
            if (totalsOnly) continue;

            // Every other service as it was, bar for bar; the one with the term less what is past it.
            Assert.Equal(plain.Services.Select(static s => s.Name).Order(), counts.Services.Select(static s => s.Name).Order());
            foreach (var was in plain.Services)
            {
                var now = counts.Services.Single(s => s.Name == was.Name);
                if (was.Name != Service)
                {
                    Assert.Equal(was.Points, now.Points);
                    continue;
                }
                var want = (long[])was.Points.Clone();
                foreach (var ev in past) want[ev.Timestamp.ToUnixTimeSeconds() / seconds - min]--;
                Assert.Equal(want, now.Points);
                Assert.Equal(was.Count - past.Count, now.Count);
            }
            foreach (var was in plain.Levels)
                Assert.Equal(was.Count - past.Count(ev => ev.Level.ToSeqString() == was.Name), counts.Levels.Single(l => l.Name == was.Name).Count);
        }

        // And the service's own chart.
        var own = await _engine.AggregateLogVolumeAsync(First, Last, min, seconds, buckets, serviceFilter: Service);
        Assert.Equal((await PlainCountsAsync(min, seconds, buckets, Service, false)).Total - past.Count, own.Total);
    }

    [Fact]
    public async Task With_the_terms_taken_away_the_chart_counts_everything_again()
    {
        long min     = First.ToUnixTimeSeconds() / 900;
        int  buckets = (int)(Last.ToUnixTimeSeconds() / 900 - min + 1);
        KeepADay();
        Assert.True((await _engine.AggregateLogVolumeAsync(First, Last, min, 900, buckets, serviceFilter: null)).Total < All);

        _engine.ServiceTermsStore!.Set([]);

        Assert.Equal(All, (await _engine.AggregateLogVolumeAsync(First, Last, min, 900, buckets, serviceFilter: null)).Total);
        Assert.Equal(All, (await QuerySegmentFixtures.RunAsync(_query, null, int.MaxValue, First, Last)).Count);
    }

    // ── Aggregations ────────────────────────────────────────────────────────

    /// <summary>The executor as any other <see cref="IQueryExecutor"/>: a stream of events, no columns.</summary>
    private sealed class EventsOnly(IQueryExecutor inner) : IQueryExecutor
    {
        public IAsyncEnumerable<LogEvent> ExecuteAsync(QueryRequest request, CancellationToken ct = default) =>
            inner.ExecuteAsync(request, ct);
    }

    private static Dictionary<string, double?> ByKey(AggregationResult result) =>
        result.Rows.ToDictionary(static r => r.Key[0] ?? "(none)", static r => r.Values[0], StringComparer.Ordinal);

    /// <summary>
    /// An aggregation has three roads to a count: the rows off the columns, the stream of events,
    /// and the headers alone. Behind a veil all three count what a search shows.
    /// </summary>
    [Theory]
    [InlineData("select count(*) group by @service", null)]
    [InlineData("select count(*) group by @l", null)]
    [InlineData("select count(*) where @service = 'Svc.Api' group by @l", "@service = 'Svc.Api'")]
    public async Task An_aggregation_counts_no_event_past_its_services_term_by_any_road(string select, string? filter)
    {
        KeepADay();
        bool byService = select.EndsWith("@service", StringComparison.Ordinal);
        var  every     = await EveryMatchAsync(filter);
        var  expected  = every.Where(static ev => !PastItsTerm(ev))
            .GroupBy(ev => byService ? ev.ServiceName ?? "(none)" : ev.Level.ToSeqString(), StringComparer.Ordinal)
            .ToDictionary(static g => g.Key, static g => (double?)g.Count(), StringComparer.Ordinal);
        Assert.NotEqual(every.Count, expected.Values.Sum());   // the term hides some of what this counts

        var query = AggregationParser.Parse(select);
        var roads = new (string Name, AggregationExecutor Executor)[]
        {
            ("columns", new AggregationExecutor(_query)),
            ("events",  new AggregationExecutor(new EventsOnly(_query))),
            ("headers", new AggregationExecutor(_query, headerScan: _engine)),
        };
        foreach (var (name, executor) in roads)
        {
            var counted = ByKey(await executor.ExecuteAsync(query, First, Last));
            Assert.True(expected.OrderBy(static g => g.Key, StringComparer.Ordinal).SequenceEqual(counted.OrderBy(static g => g.Key, StringComparer.Ordinal)),
                        $"{name}: {string.Join(", ", counted.OrderBy(static g => g.Key, StringComparer.Ordinal))}");
        }
    }

    /// <summary>A sum is of the same rows as the count: off the columns and off the events it is one answer.</summary>
    [Fact]
    public async Task A_sum_behind_a_veil_is_the_same_off_the_columns_and_off_the_events()
    {
        var query = AggregationParser.Parse("select count(*), sum(Elapsed), max(Elapsed) group by Path");
        var plain = await new AggregationExecutor(_query).ExecuteAsync(query, First, Last);
        KeepADay();

        var columns = await new AggregationExecutor(_query).ExecuteAsync(query, First, Last);
        var events  = await new AggregationExecutor(new EventsOnly(_query)).ExecuteAsync(query, First, Last);

        Assert.Equal(events.Rows.Count, columns.Rows.Count);
        for (int r = 0; r < events.Rows.Count; r++)
        {
            Assert.Equal(events.Rows[r].Key, columns.Rows[r].Key);
            Assert.Equal(events.Rows[r].Values, columns.Rows[r].Values);
        }
        long past = (await EveryMatchAsync(null)).LongCount(PastItsTerm);
        Assert.Equal(plain.Rows.Sum(static r => r.Values[0]) - past, columns.Rows.Sum(static r => r.Values[0]));
    }
}
