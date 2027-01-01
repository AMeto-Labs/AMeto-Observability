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
        "select @l, max(fromJson(Elapsed)), first(fromJson(Elapsed)), last(Elapsed) from events group by @l",
        "select fromJson(Elapsed), count(*), max(Row) from events group by fromJson(Elapsed) limit 1000",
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
        "select Row, Elapsed from events order by fromJson(Elapsed) desc, Row limit 20",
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
    [InlineData("select Row from events order by RequestId desc limit 10", 0)]        // the first ten are in the hot tier
    [InlineData("select Row from events order by RequestId limit 10", 300)]
    [InlineData("select Row from events where Row < 6000 order by Row desc limit 10", 60)]   // a page has its first ones at its end
    public async Task ASortedTableBuildsFewOfItsEvents(string text, int built)
    {
        long made = SegmentReader.RowsMaterialised;
        var table = await RunAsync(_columns, text);
        Assert.InRange(table.Scanned, Cold - 200, All);       // an event with no properties has no number
        Assert.True(table.More);
        // Read newest first, the rows of an ascending key are met from the last one on: each page has rows before all of the pages
        // read so far, and no more than ten of them are built.
        long rows = SegmentReader.RowsMaterialised - made;
        Assert.True(rows <= built, $"{rows} rows built, {built} at most");
    }

    /// <summary>What a caller tells apart, takes the row of, and lets a column have is asked of the same values and gives the same table.</summary>
    [Theory]
    [MemberData(nameof(GroupQueries))]
    public async Task ACallerIsAskedAboutTheSameValues(string text)
    {
        // The newest events are in memory, and what they have is not read off columns: so of the stored ones alone too.
        await AskedAlikeAsync(text, toldApart: true,  to: null);
        await AskedAlikeAsync(text, toldApart: true,  to: Stored);
        await AskedAlikeAsync(text, toldApart: false, to: Stored);
    }

    private static readonly DateTimeOffset Stored = new(PageFilterTests.BaseTicks + (Cold - 1) * TimeSpan.TicksPerSecond, TimeSpan.Zero);

    private async Task AskedAlikeAsync(string text, bool toldApart, DateTimeOffset? to)
    {
        var plain = AggregationParser.ParseStatement(text).Groups!;

        async Task<(GroupResult Result, List<string> Told, Dictionary<string, int> Admitted)> RunAsync(IQueryExecutor executor)
        {
            var told     = new List<string>();
            var admitted = new Dictionary<string, int>(StringComparer.Ordinal);
            var query    = new GroupQuery
            {
                Keys      = toldApart ? [.. plain.Keys.Select(static key => Rowed(key))] : plain.Keys,
                Values    = [.. plain.Values.Select(static v => new GroupValue { Kind = v.Kind, Field = v.Field is null ? null : Rowed(v.Field), Where = v.Where, Alias = v.Alias })],
                Columns   = plain.Columns, FilterText = plain.FilterText, OrderBy = plain.OrderBy, Limit = plain.Limit,
                TiesByKey = false,
                Apart     = !toldApart ? null : (key, part, ofSpan, service) =>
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
            return (await new GroupExecutor(executor).ExecuteAsync(query, null, to), told, admitted);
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

    /// <summary>The least and the greatest flag are the numbers a flag counts as, whether or not the caller asks what row a value is of.</summary>
    [Fact]
    public async Task AFlagIsMeasuredAsANumber()
    {
        foreach (var executor in new[] { _events, _columns })
            foreach (bool withRow in new[] { false, true })
            {
                var field = new SelectColumn { Kind = SelectColumnKind.Property, Property = "Ok", Alias = "Ok", WithRow = withRow };
                var query = new GroupQuery
                {
                    Keys    = [], Values = [new() { Kind = GroupValueKind.Min, Field = field, Alias = "min" }, new() { Kind = GroupValueKind.Max, Field = field, Alias = "max" }],
                    Columns = [new GroupColumn(IsKey: false, 0), new GroupColumn(IsKey: false, 1)], FilterText = "Row = 6 or Row = 7",
                };
                Assert.Equal([0.0, 1.0], Assert.Single((await new GroupExecutor(executor).ExecuteAsync(query, null, null)).Rows));
            }
    }

    /// <summary>A key is told apart by whether its row is a span as well as by the service, and is asked about once for each.</summary>
    [Fact]
    public void AKeyOfASpanIsNotTheOneOfAnEvent()
    {
        var asked  = new List<(string, bool, string?)>();
        var groups = new GroupTable<object>(1, (_, text, ofSpan, service) => { asked.Add((text, ofSpan, service)); return ofSpan ? "span" : null; }, static (_, _, _) => new object());
        object Of(string text, bool ofSpan, string? service)
        {
            groups.Key.Begin();
            groups.Key.Part(text);
            return groups.Of(ofSpan, service)!;
        }

        object ofEvent = Of("a", false, "s");
        Assert.NotSame(ofEvent, Of("a", true, "s"));
        Assert.Same(ofEvent, Of("a", false, "s"));
        Assert.Same(ofEvent, Of("a", false, null));
        Assert.Same(Of("a", true, "s"), Of("a", true, null));
        Assert.Equal([("a", false, "s"), ("a", true, "s"), ("a", false, null), ("a", true, null)], asked);
    }

    /// <summary>A list takes the memory of the values it has, however many were in it before them.</summary>
    [Fact]
    public async Task AValueThatLeavesAListGivesItsMemoryBack()
    {
        // Every row of the four files and of memory, met in an order that is not the one of time: thousands of values leave the list.
        var query = AggregationParser.ParseStatement("select list(Row), count(*) from events").Groups!;
        foreach (var executor in new[] { _events, _columns })
        {
            var table = await new GroupExecutor(executor, stateBudget: 20_000).ExecuteAsync(query, null, null);
            Assert.DoesNotContain("the groups take more than", table.PartialReason);
            Assert.Equal((long)All, table.Rows[0][1]);
            Assert.Equal(100, Assert.IsType<object?[]>(table.Rows[0][0]).Length);
        }
    }

    /// <summary>And the values that are in it do take it: a list alone may be more than a table has room for.</summary>
    [Fact]
    public async Task TheValuesOfAListAreCountedAgainstTheMemory()
    {
        var query = AggregationParser.ParseStatement("select list(Row) from events").Groups!;
        foreach (var executor in new[] { _events, _columns })
        {
            var table = await new GroupExecutor(executor, stateBudget: 2_000).ExecuteAsync(query, null, null);
            Assert.Contains("the groups take more than", table.PartialReason);
        }
    }

    /// <summary>A list that has room for the last value there is, is whole, however many events without one come after it.</summary>
    [Fact]
    public async Task AListIsCutOnlyByAnotherValue()
    {
        int whole = 0, cut = 0;
        for (int from = 0; from < 20; from++)
        for (int below = from + 104; below < from + 116; below++)      // about a hundred that have one, of the pages read last
        {
            string text = $"select list(RequestId), count(RequestId), count(*) from events where Row >= {from} and Row < {below}";
            var table = await RunAsync(_columns, text);
            AggregationColumnsTests.AssertSame(await RunAsync(_events, text), table);
            bool more = (long)table.Rows[0][1]! > 100;
            Assert.Equal(more, table.PartialReason is not null);
            if (more) cut++; else whole++;
        }
        Assert.True(whole > 20 && cut > 20, $"{whole} whole, {cut} cut");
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
    /// Whatever a read cut short has counted, the table is the one of exactly those events: every query above and as many made up,
    /// at budgets that fall in the memory, in the middle of a page and past several. Off columns and from events alike. A row that a
    /// page left for its event is in the table even where the budget is spent before the event comes: others were passed over for it.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(31)]
    [InlineData(330)]
    [InlineData(1100)]
    [InlineData(3700)]
    public async Task ATableCutShortIsTheOneOfTheEventsCounted(int budget)
    {
        var random = new Random(budget);
        int cut = 0, ofPages = 0;
        foreach (string text in (string[])[.. Groups, .. Sorted, .. Enumerable.Range(0, 100).Select(_ => MadeUp(random))])
            foreach (bool columns in new[] { true, false })
            {
                var statement = AggregationParser.ParseStatement(text);
                var counted   = new Counted(store.Rows.Query, budget, columns, statement.Rows?.OrderBy);
                var scan      = await FilterScan.PrepareAsync(counted, statement.FilterText, null, null, CancellationToken.None);
                counted.Forget();        // what a subquery read
                var those     = new Only(_events, counted.Ids);
                var ofThose   = await FilterScan.PrepareAsync(those, statement.FilterText, null, null, CancellationToken.None);
                those.On      = true;

                (IReadOnlyList<object?[]> Rows, long Scanned, bool More, string? Reason) table, expected;
                if (statement.Rows is { } rows)
                {
                    var r = await new SelectExecutor(scan, scanBudget: budget).ExecuteAsync(rows, null, null);
                    var e = await new SelectExecutor(ofThose).ExecuteAsync(rows, null, null);
                    (table, expected) = ((r.Rows, r.Scanned, r.More, r.PartialReason), (e.Rows, e.Scanned, e.More, e.PartialReason));
                }
                else if (statement.Aggregation is { } plain)
                {
                    var r = await new AggregationExecutor(scan, scanBudget: budget).ExecuteAsync(plain, null, null);
                    var e = await new AggregationExecutor(ofThose).ExecuteAsync(plain, null, null);
                    (table, expected) = ((Cells(r), r.Scanned, r.Partial, r.PartialReason), (Cells(e), e.Scanned, e.Partial, e.PartialReason));
                }
                else
                {
                    var r = await new GroupExecutor(scan, scanBudget: budget).ExecuteAsync(statement.Groups!, null, null);
                    var e = await new GroupExecutor(ofThose).ExecuteAsync(statement.Groups!, null, null);
                    (table, expected) = ((r.Rows, r.Scanned, r.Partial, r.PartialReason), (e.Rows, e.Scanned, e.Partial, e.PartialReason));
                }

                string what = $"{text}, {(columns ? "columns" : "events")}";
                Assert.True(expected.Scanned == table.Scanned && counted.Ids.Count == table.Scanned, $"{what}: {table.Scanned} counted, {counted.Ids.Count} met, {expected.Scanned} expected");
                if (counted.HadMore)
                {
                    cut++;
                    if (counted.OfPages > 0) ofPages++;
                    Assert.True(table.More && table.Reason is { } said && said.Contains(string.Create(CultureInfo.InvariantCulture, $"more than {budget:N0} events matched")), $"{what}: {table.Reason}");
                    Assert.Equal(budget, table.Scanned);
                }
                else Assert.Equal((expected.More, expected.Reason), (table.More, table.Reason));

                Assert.True(expected.Rows.Count == table.Rows.Count, $"{what}: {table.Rows.Count} rows for {expected.Rows.Count}");
                for (int r = 0; r < table.Rows.Count; r++)
                    try { Assert.Equal(expected.Rows[r], table.Rows[r]); }
                    catch (Exception e) { Assert.Fail($"{what}, row {r}: {e.Message}"); }
            }
        Assert.True(cut > 150 && (budget < 1000 || ofPages > 50), $"{cut} cut short, {ofPages} of them past a page");

        static object?[][] Cells(AggregationResult table) => [.. table.Rows.Select(static r => (object?[])[.. r.Key, .. r.Values.Cast<object?>()])];
    }

    private static string MadeUp(Random random)
    {
        string[] fields = ["Row", "Elapsed", "RequestId", "Path", "Ok", "Note", "Odd", "Wide", "@l", "@service", "@mt", "@t", "@tr", "@sp", "Missing", "Tags"];
        string   Of(params string[] from) => from[random.Next(from.Length)];
        string   Test() => Of($"Elapsed > {random.Next(6000)}", $"Row < {random.Next(6300)}", $"Path = '{Of("/health", "/api/a")}'", "@l = 'Error'", "request", "has(Note)", $"RequestId > 'req-{random.Next(6000):x8}'");
        string   where = random.Next(2) == 0 ? "" : " where " + Test() + (random.Next(3) == 0 ? $" {Of("and", "or")} {Test()}" : "");
        if (random.Next(2) == 0)
        {
            string order = string.Join(", ", Enumerable.Range(0, random.Next(1, 4)).Select(_ => Of(fields)).Distinct().Select(f => f + Of("", " desc")));
            return $"select Row, {Of(fields)} from events{where} order by {order}, Row limit {Of("1", "7", "40", "400", "3000")}";
        }
        string by    = Of("@l", "@service", "Path", "Ok", "@tr", "Odd", "@l, @service");
        string picks = string.Join(", ", Enumerable.Range(0, random.Next(1, 4)).Select(_ =>
            $"{Of("min", "max", "first", "last", "sum", "avg", "p50", "p99", "count", "list")}({Of(fields)}{(random.Next(4) == 0 ? " where " + Test() : "")})"));
        return $"select {by}, {picks} from events{where} group by {by}";
    }

    /// <summary>The executor, keeping the ids of the events a read of so many counts: rows its pages answer for, and events.</summary>
    private sealed class Counted(IQueryExecutor inner, int budget, bool columns, IReadOnlyList<OrderKeySpec>? order) : IColumnScan
    {
        public HashSet<ulong> Ids { get; } = [];
        public int  OfPages { get; private set; }
        public bool HadMore { get; private set; }

        public void Forget() { Ids.Clear(); OfPages = 0; HadMore = false; }

        public bool OffersColumns => columns;

        public IAsyncEnumerable<LogEvent> ExecuteAsync(QueryRequest request, CancellationToken ct = default) => Heard(inner.ExecuteAsync(request, ct));

        public IAsyncEnumerable<LogEvent> ExecuteAsync(QueryRequest request, PageRowSink? sink, CancellationToken ct = default) =>
            Heard(((IColumnScan)inner).ExecuteAsync(request, sink is null ? null : new Ear(this, sink), ct));

        private async IAsyncEnumerable<LogEvent> Heard(IAsyncEnumerable<LogEvent> events)
        {
            await foreach (var ev in events)
            {
                Count(ev.Id.RawValue);
                yield return ev;
            }
        }

        private bool Count(ulong id)
        {
            if (Ids.Contains(id)) return true;
            if (Ids.Count == budget) { HadMore = true; return false; }
            return Ids.Add(id);
        }

        private sealed class Ear(Counted of, PageRowSink sink) : PageRowSink
        {
            private readonly ColumnSource[]? _keys = of.OrderOf();
            private ulong[] _offered = [];

            public override bool Full          => sink.Full;
            public override bool WantsRowsLeft => sink.WantsRowsLeft;
            public override bool Pause()       => sink.Pause();

            public override void Take(PageColumns page, Span<ulong> rows)
            {
                _offered = rows.ToArray();
                sink.Take(page, rows);
                foreach (var key in _keys ?? []) key.Open(page);
                for (int r = 0; r < page.RowCount; r++)
                {
                    if ((_offered[r >> 6] >> (r & 63) & 1) == 0) continue;
                    // A table in an order counts every row whose keys the page has; a table of groups the rows it takes.
                    bool answered = _keys is null ? (rows[r >> 6] >> (r & 63) & 1) == 0 : _keys.All(key => key.Readable(r));
                    if (answered && of.Count((ulong)page.Ids[r])) of.OfPages++;
                }
                if (sink.Full) of.HadMore = true;
            }
        }

        private ColumnSource[]? OrderOf() => order is null ? null : [.. order.Select(static o => ColumnSource.TryCreate(o.Column.Property)!)];
    }

    /// <summary>The events with these ids and no others.</summary>
    private sealed class Only(IQueryExecutor inner, HashSet<ulong> ids) : IQueryExecutor
    {
        public bool On { get; set; }

        public async IAsyncEnumerable<LogEvent> ExecuteAsync(QueryRequest request, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
        {
            await foreach (var ev in inner.ExecuteAsync(request, ct))
                if (!On || ids.Contains(ev.Id.RawValue)) yield return ev;
        }
    }

    /// <summary>
    /// Past the budget no page is opened: the read ends with the rows of those open then, and does not go through the rest of a file
    /// for a row that waits in another. A page here has some three hundred rows, and the events of the budget are in as many as said.
    /// </summary>
    [Theory]
    [InlineData("select Row from events order by Row limit 40", 7)]
    [InlineData("select Row from events where Elapsed > 100 or request order by Row limit 40", 7)]     // some of the rows only as events
    [InlineData("select Row from events where Elapsed > 100 and request order by Row limit 40", 12)]   // half the rows match, all as events
    public async Task ASortedTableCutShortOpensNoMorePages(string text, int pages)
    {
        var rows = new PageFilterTests.Store();
        await rows.InitializeAsync();
        try
        {
            for (int i = Cold; i < 5 * Cold; i++) rows.WriteRow(i);
            await rows.Engine.FlushHotTierAsync();
            var query = AggregationParser.ParseStatement(text).Rows!;

            long opened = SegmentReader.PagesOpened;
            Assert.False((await new SelectExecutor(rows.Query).ExecuteAsync(query, null, null)).Partial);
            long all = SegmentReader.PagesOpened - opened;

            opened = SegmentReader.PagesOpened;
            var cut = await new SelectExecutor(rows.Query, scanBudget: 1500).ExecuteAsync(query, null, null);
            opened = SegmentReader.PagesOpened - opened;
            Assert.Equal((1500L, 40), (cut.Scanned, cut.Rows.Count));
            Assert.True(opened <= pages && all > 80, $"{opened} pages opened of {all}");
        }
        finally { await rows.DisposeAsync(); }
    }

    /// <summary>
    /// And none of a file that is read row by row, because some of its rows are not to be shown: with a condition or without, it
    /// ends where another file of the same time filled the budget, and does not go through its pages for one more row it may show.
    /// </summary>
    [Theory]
    [InlineData("select Row from events order by Row limit 40")]
    [InlineData("select Row from events where Elapsed >= 0 order by Row limit 40")]
    public async Task AFileBehindAVeilIsReadNoFurtherThanTheBudgetEither(string text)
    {
        var rows = new PageFilterTests.Store();
        await rows.InitializeAsync();
        try
        {
            long shownFrom = long.MinValue;
            var before = rows.Engine.ListSegments().Select(static s => s.FilePath).ToHashSet();
            for (int i = Cold; i < 5 * Cold; i += 2) rows.WriteRow(i);
            await rows.Engine.FlushHotTierAsync();
            var veiled = rows.Engine.ListSegments().Select(static s => s.FilePath).Where(p => !before.Contains(p)).ToHashSet();
            for (int i = Cold + 1; i < 5 * Cold; i += 2) rows.WriteRow(i);
            await rows.Engine.FlushHotTierAsync();
            var query    = AggregationParser.ParseStatement(text).Rows!;
            var executor = new QueryExecutor(new Veiled(rows.Engine, s => veiled.Contains(s.FilePath), () => shownFrom), Microsoft.Extensions.Logging.Abstractions.NullLogger<QueryExecutor>.Instance);

            long opened = SegmentReader.PagesOpened;
            Assert.False((await new SelectExecutor(executor).ExecuteAsync(query, null, null)).Partial);
            long all = SegmentReader.PagesOpened - opened, most = 0;

            // The budget is spent when a page of the other file is asked, and the rows that page left are still to come. The veiled
            // file has rows to show past that point, and none further back: looked through for the next, it would be read to its end.
            for (int shown = 1200; shown <= 1800; shown += 100)
            {
                shownFrom = PageFilterTests.BaseTicks + (5L * Cold - shown) * TimeSpan.TicksPerSecond;
                opened = SegmentReader.PagesOpened;
                Assert.True((await new SelectExecutor(executor, scanBudget: 1500).ExecuteAsync(query, null, null)).Partial);
                most = Math.Max(most, SegmentReader.PagesOpened - opened);
            }
            Assert.True(most <= 20 && all > 80, $"{most} pages opened of {all}");
        }
        finally { await rows.DisposeAsync(); }
    }

    /// <summary>An event that is not to be shown is not one a pattern left undecided: an answer without it is whole.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AHiddenEventDoesNotMakeAnAnswerAPart(bool hidden)
    {
        var rows = new PageFilterTests.Store();
        await rows.InitializeAsync();
        try
        {
            var executor = new QueryExecutor(new Veiled(rows.Engine, _ => hidden, () => long.MaxValue), Microsoft.Extensions.Logging.Abstractions.NullLogger<QueryExecutor>.Instance);
            var filter   = CompiledFilter.Compile("regexMatch(@mt, '(?=.)request')");
            filter.Tries!.RunsOutForTest = static (_, _) => true;

            await foreach (var ev in executor.ExecuteAsync(new QueryRequest { Filter = filter.Expression, Prepared = filter, Count = 10_000 }))
                Assert.Fail("shown: " + ev.MessageTemplate);
            Assert.Equal(!hidden, filter.PartialReason is not null);
        }
        finally { await rows.DisposeAsync(); }
    }

    /// <summary>The store with some of its files shown from an instant on alone.</summary>
    private sealed class Veiled(ISegmentProvider inner, Func<SegmentInfo, bool> hidden, Func<long> shownFrom) : ISegmentProvider
    {
        public IReadOnlyList<SegmentInfo> GetSegments(DateTimeOffset? from, DateTimeOffset? to) => inner.GetSegments(from, to);
        public IHotTierReader OpenHotTierReader() => inner.OpenHotTierReader();
        public EventVeil?[] VeilsOf(IReadOnlyList<SegmentInfo> segments) => [.. segments.Select(s => hidden(s) ? new Before(shownFrom()) : null)];

        private sealed class Before(long ticks) : EventVeil { public override bool Hides(LogEvent ev) => ev.Timestamp.UtcTicks < ticks; }
    }

    /// <summary>In the order of time a read ends at the row there is no room for, which is not counted among those read.</summary>
    [Fact]
    public async Task ATableInTheOrderOfTimeCountsTheRowsItHas()
    {
        var query = AggregationParser.ParseStatement("select RequestId, Row from events limit 2000").Rows!;
        foreach (var executor in new[] { _events, _columns })
        {
            var ended = await new SelectExecutor(executor, answerBudget: 20_000).ExecuteAsync(query, null, null);
            Assert.Contains("the rows take more than", ended.PartialReason);
            Assert.InRange(ended.Rows.Count, 10, 1000);
            Assert.Equal(ended.Rows.Count, ended.Scanned);
            Assert.True(ended.More);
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
