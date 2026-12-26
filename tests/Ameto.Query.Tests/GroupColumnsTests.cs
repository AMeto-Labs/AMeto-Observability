using System.Globalization;
using Ameto.Core;
using Ameto.Query.Filtering;
using Ameto.Storage;

namespace Ameto.Query.Tests;

/// <summary>
/// A table of groups that take values of their events (<see cref="GroupExecutor"/>) and a table of
/// events put in order (<see cref="SelectExecutor"/>) are answered off the columns of the pages where
/// those speak for a row. Whatever is answered that way is what events give: every query here is run
/// twice over the store of <see cref="AggregationColumnsTests"/>, once through a wrapper that has a
/// stream of events and nothing else, and the tables are compared cell for cell.
///
/// <para>The counters are process-wide, so this depends on the assembly's <c>DisableTestParallelization</c>.</para>
/// </summary>
public sealed class GroupColumnsTests(AggregationColumnsTests.Store store) : IClassFixture<AggregationColumnsTests.Store>
{
    private const int Cold = PageFilterTests.Rows, Hot = 300, All = Cold + Hot;

    private readonly IQueryExecutor _columns = store.Rows.Query, _events = new AggregationColumnsTests.EventsOnly(store.Rows.Query);

    private static readonly string[] Groups =
    [
        // ── The least and the greatest: numbers, text where there is no number, flags, a level by its severity, a time.
        "select min(Elapsed), max(Elapsed), min(Path), max(Path), min(Ok), max(Ok) from events",
        "select Path, min(Elapsed), max(Elapsed), min(RequestId), max(RequestId) from events group by Path",
        "select min(@l), max(@l), min(@service), max(@service), min(@mt), max(@mt) from events group by Ok",
        "select min(@t), max(@t), min(@tr), max(@sp), min(@id), max(@id) from events group by @l",
        "select min(Odd), max(Odd), min(Wide), max(Wide), min(Note), max(Note) from events group by @l",
        "select min(Missing), max(Tags), min(['http.status']), max(http.status) from events group by @service",

        // ── Percentiles, sums and averages, of numbers and of what reads as one.
        "select p50(Elapsed), p90(Elapsed), p95(Elapsed), p99(Elapsed), count(*) from events group by Path",
        "select p50(Row), p99(Row), sum(Row), avg(Row) from events where Elapsed > 1000",
        "select p50(Odd), sum(Odd), avg(Odd), p99(Ok), sum(Ok), p50(Wide), p50(@id), sum(@id) from events group by @l",

        // ── A value of one event: the earliest and the latest that has one, and all of them.
        "select first(RequestId), last(RequestId), first(Row), last(Row) from events",
        "select first(Path), last(Path), first(Elapsed), last(Elapsed), first(Ok), last(Note) from events group by @service",
        "select @tr, first(@t), last(@t), first(@id), last(@mt), last(@l), first(@service), first(@sp) from events group by @tr",
        "select first(Tags), last(Tags), first(Missing), last(http.status) from events group by @l",
        "select RequestId, list(Row), list(Path) from events where Row < 60 group by RequestId limit 200",
        "select list(Elapsed), list(@l) from events where Row < 90 group by Path",
        "select list(Row) from events group by @l",

        // ── A condition of one column, which the page answers, for some rows or for all.
        "select count(* where Elapsed > 3000), count(*), max(Row where Path = '/health') from events group by @l",
        "select count(* where Elapsed > 3000), max(Elapsed where Elapsed > 3000), p50(Row where Elapsed > 3000) from events group by Path",
        "select first(RequestId where @l = 'Error'), last(RequestId where not (@l = 'Error')), list(Row where Row < 30) from events group by @service",
        "select count(* where Tags = 'alpha'), count(* where has(Tags)), count(* where Missing = 1) from events group by Ok",
        "select count(* where request), min(Row where contains(RequestId, 'ff')) from events group by @service",

        // ── Keys: ids, a time, a value the page does not hand out; and the order asked for.
        "select @tr, @sp, count(*), max(Row) from events group by @tr, @sp order by @tr, @sp",
        "select @t, max(Row) from events group by @t order by @t desc limit 20",
        "select @id, min(Row) from events where Row > 5900 group by @id limit 1000",
        "select Elapsed, min(Row), max(Row) from events group by Elapsed order by min(Row) limit 10000",
        "select @l, max(Row) from events group by @l order by @l",
        "select Tags, Odd, Wide, min(Row) from events group by Tags, Odd, Wide",
        "select Path, max(Elapsed) from events where Elapsed > 100 and request group by Path",
        "select Path, last(Row) from events where Elapsed > 5900 or request group by Path order by last(Row) desc",
        "select first(Tags[0]), min(Elapsed.ms) from events group by @l",
    ];

    private static readonly string[] Sorted =
    [
        "select Row, Elapsed from events order by Elapsed desc limit 10",
        "select Row, Elapsed from events order by Elapsed limit 10",
        "select Row, Elapsed, Path from events order by Path, Elapsed desc limit 50",
        "select Row, Path from events order by Path desc limit 2000",
        "select Row, RequestId from events order by RequestId limit 25",
        "select Row, RequestId from events order by RequestId desc limit 25",
        "select Row from events order by Missing limit 30",
        "select Row, Ok from events order by Ok desc limit 1500",
        "select Row, Note, Odd, Wide from events order by Wide desc, Odd, Note limit 700",
        "select Row, Tags from events order by Tags limit 700",
        "select Row, @l from events order by @l desc, @service limit 60",
        "select Row, @tr, @sp from events order by @tr desc, @sp, @t limit 90",
        "select Row from events order by @t, Row limit 12",
        "select Row, @id from events order by @id desc limit 12",
        "select Row, http.status from events order by http.status desc, @mt limit 80",
        "select * from events order by Elapsed desc limit 15",
        "select Row, Elapsed from events where Path = '/health' order by Elapsed desc limit 10",
        "select Row, Elapsed from events where Elapsed > 100 and request order by Elapsed limit 10",
        "select Row, Elapsed from events where request order by Elapsed limit 10",
        "select Row from events order by Row limit 10000",
        "select Row from events order by Tags[0], Row limit 10",
        "select Row from events where Row in (select Row where Row > 5000 and Row < 5200) order by RequestId desc limit 15",
    ];

    private static TheoryData<string> Of(params ReadOnlySpan<string[]> lists)
    {
        var data = new TheoryData<string>();
        foreach (string[] list in lists)
            foreach (string query in list) data.Add(query);
        return data;
    }

    public static TheoryData<string> AllQueries()   => Of(Groups, Sorted);
    public static TheoryData<string> GroupQueries() => Of(Groups);

    private static Task<QueryTable> RunAsync(IQueryExecutor executor, string text, DateTimeOffset? from = null, DateTimeOffset? to = null) =>
        new StatementExecutor(executor).ExecuteAsync(AggregationParser.ParseStatement(text), from, to);

    [Theory]
    [MemberData(nameof(AllQueries))]
    public async Task TheTableIsTheOneEventsGive(string text)
    {
        AggregationColumnsTests.AssertSame(await RunAsync(_events, text), await RunAsync(_columns, text));

        var from = new DateTimeOffset(PageFilterTests.BaseTicks + 700 * TimeSpan.TicksPerSecond, TimeSpan.Zero);
        var to   = new DateTimeOffset(PageFilterTests.BaseTicks + 6100 * TimeSpan.TicksPerSecond, TimeSpan.Zero);
        AggregationColumnsTests.AssertSame(await RunAsync(_events, text, from, to), await RunAsync(_columns, text, from, to));
    }

    /// <summary>The premise of the theory above: every table has rows and is one of its kind, and most of the rows were never built.</summary>
    [Fact]
    public async Task MostRowsAreReadOffColumns()
    {
        foreach (string text in Groups) Assert.NotNull(AggregationParser.ParseStatement(text).Groups);
        foreach (string text in Sorted) Assert.NotNull(AggregationParser.ParseStatement(text).Rows);

        foreach (string[] list in new[] { Groups, Sorted })
        {
            long made = SegmentReader.RowsMaterialised, offColumns = SegmentReader.RowsTakenOffColumns;
            foreach (string text in list) Assert.NotEmpty((await RunAsync(_columns, text)).Rows);
            made       = SegmentReader.RowsMaterialised - made;
            offColumns = SegmentReader.RowsTakenOffColumns - offColumns;
            Assert.True(offColumns > made, $"{offColumns:N0} rows off columns, {made:N0} built");
        }
    }

    [Theory]
    [InlineData("select min(Row), max(RequestId), p95(Row), first(@mt), last(@t) from events group by @service, @l", Cold, 0)]
    [InlineData("select @tr, list(Row), count(* where Row > 3000 and @l = 'Error') from events group by @tr", Cold, 0)]
    [InlineData("select max(Row), count(* where request) from events group by @l", 0, Cold)]
    [InlineData("select max(Row), first(Tags[0]) from events group by @l", 0, Cold)]
    public async Task ARowIsBuiltOnlyWhereTheColumnsDoNotAnswer(string text, int offColumns, int built)
    {
        long made = SegmentReader.RowsMaterialised, off = SegmentReader.RowsTakenOffColumns;
        Assert.Equal(All, (await RunAsync(_columns, text)).Scanned);
        Assert.Equal(offColumns, SegmentReader.RowsTakenOffColumns - off);
        Assert.Equal(built, SegmentReader.RowsMaterialised - made);
    }

    /// <summary>Of a table of events in an order of their own, few more are built than it shows; all are counted.</summary>
    [Theory]
    [InlineData("select Row from events order by RequestId desc limit 10")]
    [InlineData("select Row from events order by RequestId limit 10")]
    [InlineData("select Row from events order by @l desc, Row limit 10")]
    public async Task ASortedTableBuildsFewOfItsEvents(string text)
    {
        long made = SegmentReader.RowsMaterialised;
        var table = await RunAsync(_columns, text);
        Assert.Equal(All, table.Scanned);
        Assert.True(table.More);
        // Read newest first, the rows of an ascending key are met from the last one on: each page has rows before all of the pages
        // read so far. Of a descending one the hot tier has the first ten already.
        Assert.InRange(SegmentReader.RowsMaterialised - made, 0, Cold / 4);
    }

    /// <summary>What a caller tells apart, takes the row of, and lets a column have is asked of the same values and gives the same table.</summary>
    [Theory]
    [MemberData(nameof(GroupQueries))]
    public async Task ACallerIsAskedAboutTheSameValues(string text)
    {
        var plain = AggregationParser.ParseStatement(text).Groups!;

        async Task<(GroupResult Result, List<string> Told, Dictionary<string, int> Admitted)> RunAsync(IQueryExecutor executor)
        {
            var told     = new List<string>();
            var admitted = new Dictionary<string, int>(StringComparer.Ordinal);
            var query    = new GroupQuery
            {
                Keys      = [.. plain.Keys.Select(static key => Rowed(key))],
                Values    = [.. plain.Values.Select(static v => new GroupValue { Kind = v.Kind, Field = v.Field is null ? null : Rowed(v.Field), Where = v.Where, Alias = v.Alias })],
                Columns   = plain.Columns, FilterText = plain.FilterText, OrderBy = plain.OrderBy, Limit = plain.Limit,
                TiesByKey = false,
                Apart     = (key, part, ofSpan, service) =>
                {
                    told.Add($"{key.Property}|{part}|{ofSpan}|{service}");
                    return part.Length % 3 == 0 ? service ?? "none" : null;
                },
                Admits = (column, value) =>
                {
                    string what = $"{column.Alias}: {value.GetType().Name} {Convert.ToString(value, CultureInfo.InvariantCulture)}";
                    admitted[what] = admitted.GetValueOrDefault(what) + 1;
                    return value is not string { Length: 5 };
                },
            };
            return (await new GroupExecutor(executor).ExecuteAsync(query, null, null), told, admitted);
        }

        var (fromEvents, told, admitted)            = await RunAsync(_events);
        var (fromColumns, toldOfRows, admittedRows) = await RunAsync(_columns);

        Assert.Equal(told.Order(StringComparer.Ordinal), toldOfRows.Order(StringComparer.Ordinal));
        Assert.Equal(admitted.OrderBy(static p => p.Key, StringComparer.Ordinal), admittedRows.OrderBy(static p => p.Key, StringComparer.Ordinal));
        Assert.Equal(fromEvents.Scanned, fromColumns.Scanned);
        Assert.Equal(fromEvents.GroupsFound, fromColumns.GroupsFound);
        Assert.Equal(fromEvents.PartialReason, fromColumns.PartialReason);
        Assert.Equal(fromEvents.Rows.Count, fromColumns.Rows.Count);
        for (int r = 0; r < fromEvents.Rows.Count; r++)
            for (int c = 0; c < plain.Columns.Count; c++)
            {
                object? expected = fromEvents.Rows[r][c], actual = fromColumns.Rows[r][c];
                // A key nothing tells apart names a service of any of its rows.
                if (plain.Columns[c].IsKey && expected is FromRow { Value: string part } && part.Length % 3 != 0)
                    (expected, actual) = (part, (actual as FromRow)?.Value);
                Assert.Equal(Plain(expected), Plain(actual));
            }

        // A record compares a list or a map in it by reference; apart from it they are compared by what is in them.
        static object? Plain(object? cell) => cell switch
        {
            FromRow row   => new object?[] { row.Value, row.OfSpan, row.Service },
            object?[] all => all.Select(Plain).ToArray(),
            _             => cell,
        };

        static SelectColumn Rowed(SelectColumn c) =>
            new() { Kind = c.Kind, Property = c.Property, JsonPath = c.JsonPath, XPath = c.XPath, Alias = c.Alias, WithRow = true };
    }

    // ── The budgets ──────────────────────────────────────────────────────────

    [Theory]
    [InlineData("select count(*), max(RequestId) from events group by @l")]
    [InlineData("select count(*), max(Elapsed) from events group by Path")]
    [InlineData("select count(*), max(Row), count(* where request) from events group by @l")]
    public async Task ABudgetIsOneWhicheverWayARowIsRead(string text)
    {
        var query = AggregationParser.ParseStatement(text).Groups!;
        int at    = Enumerable.Range(0, query.Columns.Count).First(c => query.Columns[c] == new GroupColumn(IsKey: false, 0));
        foreach (int budget in new[] { 1, 450, 5000, All - 1 })
        {
            var starved = await new GroupExecutor(_columns, scanBudget: budget).ExecuteAsync(query, null, null);
            Assert.Equal(budget, starved.Scanned);
            Assert.Contains(string.Create(CultureInfo.InvariantCulture, $"more than {budget:N0} events matched"), starved.PartialReason);
            Assert.Equal(budget, starved.Rows.Sum(r => (long)r[at]!));
        }
        var whole = await new GroupExecutor(_columns, scanBudget: All).ExecuteAsync(query, null, null);
        Assert.Equal(All, whole.Scanned);
        Assert.False(whole.Partial);
    }

    [Fact]
    public async Task GroupsPastTheirMemoryEndTheRead()
    {
        var  query = AggregationParser.ParseStatement("select RequestId, first(Row) from events group by RequestId").Groups!;
        long made  = SegmentReader.RowsMaterialised, off = SegmentReader.RowsTakenOffColumns;
        var  ended = await new GroupExecutor(_columns, stateBudget: 200_000).ExecuteAsync(query, null, null);
        Assert.Contains("the groups take more than", ended.PartialReason);
        Assert.InRange(ended.Scanned, 301, Cold / 2);      // past the hot tier, and not to the end
        Assert.InRange(SegmentReader.RowsMaterialised - made + SegmentReader.RowsTakenOffColumns - off, 1, Cold / 2);
    }

    [Theory]
    [InlineData("select Row from events order by RequestId desc limit 10")]
    [InlineData("select Row from events order by Elapsed limit 40")]
    public async Task ASortedTableKeepsItsBudget(string text)
    {
        var query = AggregationParser.ParseStatement(text).Rows!;
        foreach (int budget in new[] { 1, 450, 5000, All - 1 })
        {
            var starved = await new SelectExecutor(_columns, scanBudget: budget).ExecuteAsync(query, null, null);
            Assert.Equal(budget, starved.Scanned);
            Assert.True(starved.More);
            Assert.Contains(string.Create(CultureInfo.InvariantCulture, $"more than {budget:N0} events matched"), starved.PartialReason);
        }
        var whole = await new SelectExecutor(_columns, scanBudget: All).ExecuteAsync(query, null, null);
        Assert.Equal(All, whole.Scanned);
        Assert.False(whole.Partial);
    }

    /// <summary>
    /// A read cut short has read some of the events, and shows the first of those: a row a page left for its event is shown even
    /// where the budget is spent before the event comes, for others were counted and forgotten on the strength of it.
    /// </summary>
    [Theory]
    [InlineData("select Row from events order by Row limit 40", 450)]
    [InlineData("select Row from events order by Row limit 40", 340)]
    [InlineData("select Row from events order by Row limit 40", 3000)]
    [InlineData("select Row from events where Row < 6000 order by Row desc limit 25", 700)]
    [InlineData("select Row from events where Row < 6000 order by RequestId limit 25", 200)]
    [InlineData("select Row from events where Row < 6000 order by Missing limit 30", 31)]
    public async Task ASortedTableCutShortHasTheFirstOfWhatWasRead(string text, int budget)
    {
        var query = AggregationParser.ParseStatement(text).Rows!;
        var seen  = new Watched(store.Rows.Query);
        var cut   = await new SelectExecutor(seen, scanBudget: budget).ExecuteAsync(query, null, null);
        Assert.Contains("matched, and only that many were put in order", cut.PartialReason);
        Assert.Equal(budget, cut.Scanned);

        // The rows of storage are read a page at a time, in the order they lie in it; the ones in memory before all of them.
        long[] read = [.. (text.Contains("where") ? [] : Enumerable.Range(Cold, Hot).Select(static r => (long)r)), .. seen.Rows];
        var    all  = await new SelectExecutor(_events).ExecuteAsync(new SelectQuery
        {
            Columns = query.Columns, FilterText = query.FilterText, OrderBy = query.OrderBy, Limit = 10_000,
        }, null, null);
        var among = read.Take(budget).ToHashSet();
        Assert.Equal(budget, among.Count);
        Assert.Equal(all.Rows.Select(static r => (long)r[0]!).Where(among.Contains).Take(query.Limit), cut.Rows.Select(static r => (long)r[0]!));
    }

    /// <summary>
    /// Past the budget no page is opened: the read ends with the rows of those open then, one for each file being read, and does not
    /// go through the rest of a file for a row that waits in another.
    /// </summary>
    [Theory]
    [InlineData("select Row from events order by Row limit 40", 1)]
    [InlineData("select Row from events where Elapsed > 100 and request order by Row limit 40", 2)]    // half the rows match, and as events
    public async Task ASortedTableCutShortOpensNoMorePages(string text, int pagesOfAFile)
    {
        var rows = new PageFilterTests.Store();
        await rows.InitializeAsync();
        try
        {
            for (int i = Cold; i < 5 * Cold; i++) rows.WriteRow(i);
            await rows.Engine.FlushHotTierAsync();
            int files = rows.Engine.ListSegments().Count;
            var query = AggregationParser.ParseStatement(text).Rows!;

            long opened = SegmentReader.PagesOpened;
            Assert.False((await new SelectExecutor(rows.Query).ExecuteAsync(query, null, null)).Partial);
            long all = SegmentReader.PagesOpened - opened;

            opened = SegmentReader.PagesOpened;
            var cut = await new SelectExecutor(rows.Query, scanBudget: 1500).ExecuteAsync(query, null, null);
            opened = SegmentReader.PagesOpened - opened;
            Assert.Equal((1500L, 40), (cut.Scanned, cut.Rows.Count));
            Assert.True(opened <= pagesOfAFile * files && all > 10 * files, $"{opened} pages opened of {all}, in {files} files");
        }
        finally { await rows.DisposeAsync(); }
    }

    /// <summary>The executor with an ear at what its pages offer: the numbers of the rows, page after page.</summary>
    private sealed class Watched(IQueryExecutor inner) : IColumnScan
    {
        public List<long> Rows { get; } = [];

        public bool OffersColumns => true;

        public IAsyncEnumerable<LogEvent> ExecuteAsync(QueryRequest request, CancellationToken ct = default) => inner.ExecuteAsync(request, ct);

        public IAsyncEnumerable<LogEvent> ExecuteAsync(QueryRequest request, PageRowSink? sink, CancellationToken ct = default) =>
            ((IColumnScan)inner).ExecuteAsync(request, sink is null ? null : new Ear(this, sink), ct);

        private sealed class Ear(Watched of, PageRowSink sink) : PageRowSink
        {
            private readonly ColumnSource _row = ColumnSource.TryCreate("Row")!;

            public override bool Full          => sink.Full;
            public override bool WantsRowsLeft => sink.WantsRowsLeft;
            public override bool Pause()       => sink.Pause();

            public override void Take(PageColumns page, Span<ulong> rows)
            {
                _row.Open(page);
                // A row the columns do not hand out comes as an event, after its page and before the next one; its second is its number.
                foreach (bool readable in new[] { true, false })
                    for (int r = 0; r < page.RowCount; r++)
                        if ((rows[r >> 6] >> (r & 63) & 1) != 0 && _row.Readable(r) == readable)
                            of.Rows.Add((page.Timestamps[r] - PageFilterTests.BaseTicks) / TimeSpan.TicksPerSecond);
                sink.Take(page, rows);
            }
        }
    }

    /// <summary>Where the rows take more than an answer may, they are the first ones by the order all the same.</summary>
    [Theory]
    [InlineData("select RequestId, pad from events order by RequestId desc limit 2000")]
    [InlineData("select Row, pad from events order by Elapsed limit 2000")]
    public async Task ASortedTablePastItsMemoryHasTheFirstRows(string text)
    {
        var query = AggregationParser.ParseStatement(text).Rows!;
        var whole = await new SelectExecutor(_events).ExecuteAsync(query, null, null);
        var ended = await new SelectExecutor(_columns, answerBudget: 60_000).ExecuteAsync(query, null, null);
        Assert.Contains("the rows take more than", ended.PartialReason);
        Assert.Equal(whole.Scanned, ended.Scanned);
        Assert.InRange(ended.Rows.Count, 10, 1000);
        for (int r = 0; r < ended.Rows.Count; r++) Assert.Equal(whole.Rows[r], ended.Rows[r]);
    }
}
