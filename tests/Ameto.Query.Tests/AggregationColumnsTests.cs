using System.Globalization;
using Ameto.Core;
using Ameto.Indexing;
using Ameto.Query.Filtering;
using Ameto.Storage;

namespace Ameto.Query.Tests;

/// <summary>
/// An aggregation over this server's own executor counts the rows a page vouches for off the
/// page's columns, with no event built (<c>AggregationExecutor.ColumnRows</c>). Whatever it
/// answers that way is what it answers from events.
///
/// <para>ANSWERS: every query here is run twice over the same store — by the executor itself, and
/// through a wrapper that is only an <see cref="IQueryExecutor"/>, for which there is nothing but
/// the stream of events — and the two tables are compared cell for cell. The store is
/// <see cref="PageFilterTests"/>'s fixture, whose properties are everything a property can be,
/// with three hundred rows more left in the hot tier, so that one answer is put together from
/// columns, from rows the columns do not speak for, and from events that were never in a page.
/// Every number the fixture holds is a multiple of a half, so a sum is the same in any order.</para>
///
/// <para>COUNTS, off <see cref="SegmentReader.RowsMaterialised"/> and
/// <see cref="SegmentReader.RowsTakenOffColumns"/>: the rows counted off columns were not built.
/// Process-wide counters, so this depends on the assembly's <c>DisableTestParallelization</c>.</para>
/// </summary>
public sealed class AggregationColumnsTests(AggregationColumnsTests.Store store) : IClassFixture<AggregationColumnsTests.Store>
{
    private const int Cold = PageFilterTests.Rows, Hot = 300, All = Cold + Hot;

    private readonly PageFilterTests.Store _rows = store.Rows;
    private readonly AggregationExecutor _columns = new(store.Rows.Query), _events = new(new EventsOnly(store.Rows.Query));

    /// <summary>The executor as any other <see cref="IQueryExecutor"/>: it has a stream of events and nothing else.</summary>
    internal sealed class EventsOnly(IQueryExecutor inner) : IQueryExecutor
    {
        public IAsyncEnumerable<LogEvent> ExecuteAsync(QueryRequest request, CancellationToken ct = default) =>
            inner.ExecuteAsync(request, ct);
    }

    /// <summary>The rows of <see cref="PageFilterTests"/>, flushed, and <see cref="Hot"/> more after them in the hot tier; written once.</summary>
    public sealed class Store : IAsyncLifetime
    {
        internal readonly PageFilterTests.Store Rows = new();

        public async Task InitializeAsync()
        {
            await Rows.InitializeAsync();
            for (int i = Cold; i < All; i++) Rows.WriteRow(i);
        }

        public Task DisposeAsync() => Rows.DisposeAsync();
    }

    private static readonly string[] Queries =
    [
        // ── Counts, with and without a filter the columns answer.
        "select count(*)",
        "select count(*) where Elapsed > 3000",
        "select count(*) where not (Elapsed > 3000)",
        "select count(*) where Path = '/api/a' or Path = '/health'",
        "select count(*) where @l = 'Error' and @service = 'Svc.Api'",
        "select count(*) where @t >= '2026-07-30T01:00:00Z'",
        "select count(*) where Missing = 5",

        // ── A key every row has: the level, the service (and the rows with none), the template.
        "select count(*) group by @l",
        "select count(*) group by @service",
        "select count(*) group by @mt",
        "select count(*) group by @service, @l, @mt",
        "select count(*) where Elapsed > 3000 group by @service",
        "select count(*) where @l != 'Error' group by @l",

        // ── A property as a key: text, a number, a bool, nil, not there, a list, a map, the name twice.
        "select count(*) group by Path",
        "select count(*) group by Ok",
        "select count(*) group by Elapsed limit 10000",
        "select count(*) group by Note",
        "select count(*) group by Tags",
        "select count(*) group by Big",
        "select count(*) group by Missing",
        "select count(*) group by RequestId limit 7",
        "select count(*) group by Path, Ok",
        "select count(*) group by Ok, @l, Path limit 1000",
        "select count(*) where Path != '/api/a' group by Path",

        // ── A dotted name: one key where there is nothing to walk into, a walk where there is.
        "select count(*) group by ['http.status']",
        "select count(*) group by http.status",
        "select count(*) group by http.method",
        "select count(*), max(http.status) where http.status > 200 group by @l",

        // ── Values: numbers of both kinds, text that reads as a number, bools, what is no number.
        "select count(*), count(Elapsed), sum(Elapsed), min(Elapsed), max(Elapsed), avg(Elapsed)",
        "select count(Elapsed), sum(Elapsed), min(Elapsed), max(Elapsed), avg(Elapsed) group by @l",
        "select sum(Elapsed), avg(Elapsed) where Elapsed > 1000 and Elapsed < 4000 group by Path",
        "select count(Path), sum(Path), min(Path), max(Path) group by @service",
        "select count(Ok), sum(Ok), avg(Ok) group by Path",
        "select count(Note), sum(Note), count(Tags), sum(Tags), count(Missing), sum(Missing)",
        "select count(@service), count(@l), count(@mt), sum(@l) group by Ok",
        "select sum(Row), max(Row), min(Row) group by Elapsed limit 10000",
        "select avg(Elapsed) group by Elapsed limit 10000",
        "select max(['http.status']), min(['http.status']), count(['http.status']) group by Path",
        // What is not a number, the infinities, minus zero, text that reads as a number.
        "select count(Odd), sum(Odd), min(Odd), max(Odd), avg(Odd)",
        "select count(Odd), sum(Odd), min(Odd), max(Odd), avg(Odd) group by @l",
        "select count(*) group by Odd",
        // Numbers past what a double holds exactly, as keys and as values that are not summed.
        "select count(Wide), min(Wide), max(Wide) group by @service",
        "select count(*) group by Wide",

        // ── A filter the columns answer in part, and one they do not answer at all.
        "select count(*), sum(Elapsed) where Elapsed > 5900 or request group by Path",
        "select count(*), sum(Elapsed) where Elapsed > 100 and request group by @l",
        "select count(*) where request group by Path",
        "select count(*) where Tags = 'alpha' group by @service",
        "select count(*) where not (Tags = 'beta') group by Ok",

        // ── A field of the exception, which no row of this store has (ExceptionOnColumnsTests is the store that has).
        "select count(@x) group by @l",
        "select count(*) group by @x.type, @x.exists",

        // ── The time and the ids, which are in columns of their own and texts in an event.
        "select count(*) group by @t limit 5",
        "select count(@tr), count(@sp), count(@id), count(@t) group by @l",
        "select count(*), sum(@tr), sum(@sp) group by @tr, @sp",
        "select count(*), sum(@t) group by @id limit 20",

        // ── A key or a value no column holds: read from events, all of it.
        "select count(*) group by Tags[0]",
        "select count(*), sum(@id) group by @l",
        "select count(*) group by Elapsed.ms",
    ];

    public static TheoryData<string> AllQueries()
    {
        var data = new TheoryData<string>();
        foreach (string query in Queries) data.Add(query);
        return data;
    }

    /// <summary>Those that are an <see cref="AggregationQuery"/> as a statement too: of one, a least or a greatest value may be a text.</summary>
    public static TheoryData<string> QueriesOfNumbers()
    {
        var data = new TheoryData<string>();
        foreach (string query in Queries)
            if (!query.Contains("min(", StringComparison.Ordinal) && !query.Contains("max(", StringComparison.Ordinal)) data.Add(query);
        return data;
    }

    internal static void AssertSame(AggregationResult expected, AggregationResult actual)
    {
        Assert.Equal(expected.KeyColumns, actual.KeyColumns);
        Assert.Equal(expected.ValueColumns, actual.ValueColumns);
        Assert.Equal(expected.Scanned, actual.Scanned);
        Assert.Equal(expected.GroupsFound, actual.GroupsFound);
        Assert.Equal(expected.Partial, actual.Partial);
        Assert.Equal(expected.PartialReason, actual.PartialReason);

        Assert.Equal(expected.Rows.Count, actual.Rows.Count);
        for (int r = 0; r < expected.Rows.Count; r++)
        {
            string where = $"row {r}, [{string.Join(", ", expected.Rows[r].Key.Select(static k => k ?? "(none)"))}]";
            Assert.True(expected.Rows[r].Key.SequenceEqual(actual.Rows[r].Key),
                        $"{where}: [{string.Join(", ", actual.Rows[r].Key.Select(static k => k ?? "(none)"))}]");
            Assert.True(expected.Rows[r].Values.SequenceEqual(actual.Rows[r].Values),
                        $"{where}: {string.Join(", ", expected.Rows[r].Values)} from events, {string.Join(", ", actual.Rows[r].Values)} from columns");
        }
    }

    [Theory]
    [MemberData(nameof(AllQueries))]
    public async Task TheTableIsTheOneEventsGive(string text)
    {
        var query = AggregationParser.Parse(text);

        var fromEvents  = await _events.ExecuteAsync(query, null, null);
        var fromColumns = await _columns.ExecuteAsync(query, null, null);
        AssertSame(fromEvents, fromColumns);
        Assert.False(fromEvents.Partial);

        // A window: the read's own bound, which no filter and no page knows of.
        var from = new DateTimeOffset(PageFilterTests.BaseTicks + 700 * TimeSpan.TicksPerSecond, TimeSpan.Zero);
        var to   = new DateTimeOffset(PageFilterTests.BaseTicks + 6100 * TimeSpan.TicksPerSecond, TimeSpan.Zero);
        AssertSame(await _events.ExecuteAsync(query, from, to), await _columns.ExecuteAsync(query, from, to));
    }

    /// <summary>
    /// The premise of the theory above: the tables are not empty ones, and the rows behind them
    /// did come as columns. Over all the queries most of the cold rows read were never built.
    /// </summary>
    [Fact]
    public async Task MostRowsAreCountedOffColumns()
    {
        long made = SegmentReader.RowsMaterialised, offColumns = SegmentReader.RowsTakenOffColumns;
        int empty = 0;
        foreach (string text in Queries)
        {
            var result = await _columns.ExecuteAsync(AggregationParser.Parse(text), null, null);
            if (result.Rows.Count == 0 || result.Rows.All(static r => r.Values.All(static v => v is null or 0))) empty++;
        }
        made       = SegmentReader.RowsMaterialised - made;
        offColumns = SegmentReader.RowsTakenOffColumns - offColumns;

        Assert.True(empty <= 2, $"{empty} of the queries answer with nothing");
        Assert.True(offColumns > made * 2, $"{offColumns:N0} rows off columns, {made:N0} built");
    }

    /// <summary>Nothing is built for a table whose keys and values every row holds as one value.</summary>
    [Theory]
    [InlineData("select count(*)")]
    [InlineData("select count(*) group by @service, @l")]
    [InlineData("select count(*), count(RequestId) group by @mt")]
    [InlineData("select count(*), sum(Row), count(Ok) group by Ok")]
    [InlineData("select count(*) group by @t limit 5")]
    [InlineData("select count(@tr), count(@sp), count(@id) group by @l")]
    [InlineData("select count(*), max(@t), sum(@tr) group by @tr, @sp")]
    public async Task NoRowIsBuiltWhereTheColumnsHoldEverythingAsked(string text)
    {
        long made = SegmentReader.RowsMaterialised, offColumns = SegmentReader.RowsTakenOffColumns;
        var result = await _columns.ExecuteAsync(AggregationParser.Parse(text), null, null);

        Assert.Equal(All, result.Scanned);
        Assert.Equal(0, SegmentReader.RowsMaterialised - made);
        Assert.Equal(Cold, SegmentReader.RowsTakenOffColumns - offColumns);
    }

    /// <summary>
    /// Keys a caller tells apart by the service of their row (<see cref="AggregationQuery.Apart"/>)
    /// are counted off columns like any others, for the service is one of them; and a group names
    /// the service of a row it was made for.
    /// </summary>
    [Fact]
    public async Task KeysToldApartByTheServiceAreCountedOffColumns()
    {
        var plain = AggregationParser.Parse("select count(*) group by @l");
        AggregationQuery Asking(Func<GroupKeySpec, string, string?, string?>? apart) =>
            new() { Aggregates = plain.Aggregates, Keys = plain.Keys, Apart = apart };

        long made = SegmentReader.RowsMaterialised, offColumns = SegmentReader.RowsTakenOffColumns;
        var untold = await _columns.ExecuteAsync(Asking(null), null, null);
        Assert.Equal(0, SegmentReader.RowsMaterialised - made);
        Assert.Equal(Cold, SegmentReader.RowsTakenOffColumns - offColumns);
        Assert.All(untold.Rows, static r => Assert.Null(r.Service));

        var telling = Asking(static (_, _, service) => service);
        made = SegmentReader.RowsMaterialised; offColumns = SegmentReader.RowsTakenOffColumns;
        var told = await _columns.ExecuteAsync(telling, null, null);
        Assert.Equal(0, SegmentReader.RowsMaterialised - made);
        Assert.Equal(Cold, SegmentReader.RowsTakenOffColumns - offColumns);

        // A level of two services is two groups, each with its service: the table of both keys.
        var both = await _columns.ExecuteAsync(AggregationParser.Parse("select count(*) group by @l, @service"), null, null);
        Assert.True(both.GroupsFound > untold.GroupsFound, $"{both.GroupsFound} groups by level and service, {untold.GroupsFound} by level");
        Assert.Equal(both.GroupsFound, told.GroupsFound);
        Assert.Equal(both.Rows.Select(static r => $"{r.Key[0]}|{r.Key[1]}|{r.Values[0]}").Order(StringComparer.Ordinal),
                     told.Rows.Select(static r => $"{r.Key[0]}|{r.Service}|{r.Values[0]}").Order(StringComparer.Ordinal));

        var fromEvents = await _events.ExecuteAsync(telling, null, null);
        AssertSame(fromEvents, told);
        Assert.Equal(fromEvents.Rows.Select(static r => r.Service), told.Rows.Select(static r => r.Service));
    }

    /// <summary>
    /// The table of keys told apart is the one events give, for every query above: some keys are
    /// told apart by the service, some by whether there is one, some by nothing. Rows that are
    /// alike in what they are ordered by may come in another order, and a group may name another
    /// of the services nothing tells apart: so the tables are compared as sets, with what the
    /// named service answers in place of its name.
    /// </summary>
    [Theory]
    [MemberData(nameof(AllQueries))]
    public async Task TheTableOfKeysToldApartIsTheOneEventsGive(string text)
    {
        static string? Tell(GroupKeySpec key, string part, string? service) => (part.Length % 3) switch
        {
            0 => service,
            1 => service is null ? "none" : null,
            _ => null,
        };

        var plain   = AggregationParser.Parse(text);
        var asked   = new List<(string, string, string?)>();
        var telling = new AggregationQuery
        {
            Aggregates = plain.Aggregates, Keys = plain.Keys, FilterText = plain.FilterText, Limit = AggregationParser.MaxGroups,
            Apart = (key, part, service) => { asked.Add((key.Property, part, service)); return Tell(key, part, service); },
        };

        var fromEvents = await _events.ExecuteAsync(telling, null, null);
        int of = asked.Count;
        asked.Clear();
        var fromColumns = await _columns.ExecuteAsync(telling, null, null);

        Assert.Equal(fromEvents.Scanned, fromColumns.Scanned);
        Assert.Equal(fromEvents.GroupsFound, fromColumns.GroupsFound);
        Assert.Equal(fromEvents.PartialReason, fromColumns.PartialReason);
        Assert.Equal(Table(fromEvents), Table(fromColumns));
        Assert.Equal(of, asked.Count);
        if (plain.Keys.Count == 1) Assert.Equal(asked.Count, asked.Distinct().Count());

        IEnumerable<string> Table(AggregationResult result) => result.Rows
            .Select(r => string.Join(" | ", r.Key.Select((part, k) => part is null ? "(none)" : $"'{part}' {Tell(plain.Keys[k], part, r.Service)}"))
                         + ": " + string.Join(", ", r.Values.Select(static v => v?.ToString("R", CultureInfo.InvariantCulture) ?? "-")))
            .Order(StringComparer.Ordinal);
    }

    /// <summary>The budget is one for keys told apart too, whichever way a row is counted.</summary>
    [Fact]
    public async Task ABudgetIsKeptForKeysToldApart()
    {
        var plain   = AggregationParser.Parse("select count(*) group by Path");
        var starved = await new AggregationExecutor(_rows.Query, scanBudget: 450).ExecuteAsync(
            new AggregationQuery { Aggregates = plain.Aggregates, Keys = plain.Keys, Apart = static (_, _, service) => service }, null, null);
        Assert.Equal(450, starved.Scanned);
        Assert.Contains("more than 450 events matched", starved.PartialReason);
        Assert.Equal(450d, starved.Rows.Sum(static r => r.Values[0]!.Value));
    }

    /// <summary>
    /// A row whose key or value the columns do not hand out as one value is built, and no other:
    /// a list, a nested map, a float of four bytes, the name twice.
    /// </summary>
    [Fact]
    public async Task OnlyTheRowsWithAValueTheColumnsDoNotHandOutAreBuilt()
    {
        int left = Enumerable.Range(0, Cold).Count(static i => !PageFilterTests.PageAnswersForElapsed(i) || !PageFilterTests.PageAnswersForPath(i));
        Assert.InRange(left, 100, Cold / 2);

        long made = SegmentReader.RowsMaterialised, offColumns = SegmentReader.RowsTakenOffColumns;
        var result = await _columns.ExecuteAsync(AggregationParser.Parse("select sum(Elapsed) group by Path"), null, null);

        Assert.Equal(All, result.Scanned);
        Assert.Equal(left, SegmentReader.RowsMaterialised - made);
        Assert.Equal(Cold - left, SegmentReader.RowsTakenOffColumns - offColumns);
    }

    /// <summary>What the columns cannot be asked by at all is read from events: nothing is taken off a column.</summary>
    [Theory]
    [InlineData("select count(*) where request group by Path")]
    [InlineData("select count(*) group by Tags[0]")]
    [InlineData("select sum(@id) group by @l")]
    public async Task AQueryTheColumnsCannotAnswerReadsEvents(string text)
    {
        long offColumns = SegmentReader.RowsTakenOffColumns;
        await _columns.ExecuteAsync(AggregationParser.Parse(text), null, null);
        Assert.Equal(0, SegmentReader.RowsTakenOffColumns - offColumns);
    }

    /// <summary>An executor that is only an <see cref="IQueryExecutor"/> is asked for events and nothing else.</summary>
    [Fact]
    public async Task AnotherExecutorIsOnlyAskedForEvents()
    {
        long offColumns = SegmentReader.RowsTakenOffColumns;
        var result = await _events.ExecuteAsync(AggregationParser.Parse("select count(*) group by @service"), null, null);
        Assert.Equal(All, result.Scanned);
        Assert.Equal(0, SegmentReader.RowsTakenOffColumns - offColumns);
    }

    // ── As a statement ───────────────────────────────────────────────────────

    /// <summary>
    /// A query as the Query page and <c>logs_query</c> run it (<see cref="StatementExecutor"/>) puts
    /// its filter to a scan of its own, which passes the columns through: the table is the one
    /// events give, and what is read off columns directly is read off them there.
    /// </summary>
    [Theory]
    [MemberData(nameof(QueriesOfNumbers))]
    public async Task AStatementIsAnsweredOffTheSameColumns(string text)
    {
        var statement = AggregationParser.ParseStatement(text);
        Assert.NotNull(statement.Aggregation);

        long direct = SegmentReader.RowsTakenOffColumns;
        await _columns.ExecuteAsync(AggregationParser.Parse(text), null, null);
        direct = SegmentReader.RowsTakenOffColumns - direct;

        long offColumns = SegmentReader.RowsTakenOffColumns;
        var fromColumns = await new StatementExecutor(_rows.Query).ExecuteAsync(statement, null, null);
        Assert.Equal(direct, SegmentReader.RowsTakenOffColumns - offColumns);

        offColumns = SegmentReader.RowsTakenOffColumns;
        AssertSame(await new StatementExecutor(new EventsOnly(_rows.Query)).ExecuteAsync(statement, null, null), fromColumns);
        Assert.Equal(0, SegmentReader.RowsTakenOffColumns - offColumns);
    }

    /// <summary>
    /// A subquery is answered first and stands in the filter as what it found. One value the columns
    /// are asked by; of several the event says whether it is one of them; none is no scan at all.
    /// </summary>
    [Theory]
    [InlineData("select count(*), sum(Row) from events where RequestId in (select RequestId where Row = 100) group by Path", 1, true)]
    [InlineData("select count(*), sum(Row) from events where Path in (select Path where Row < 40) group by @l, Path",        -1, false)]
    [InlineData("select count(*) from events where Path in (select Path where Missing = 1) group by @l",                      0, false)]
    [InlineData("select count(*) from events where Path in (select Path where Missing = 1)",                                  0, false)]
    public async Task ASubqueryIsAnsweredBeforeTheColumnsAreAsked(string text, int matches, bool offColumns)
    {
        var statement = AggregationParser.ParseStatement(text);
        var expected  = await new StatementExecutor(new EventsOnly(_rows.Query)).ExecuteAsync(statement, null, null);
        long before   = SegmentReader.RowsTakenOffColumns;
        var actual    = await new StatementExecutor(_rows.Query).ExecuteAsync(statement, null, null);
        AssertSame(expected, actual);
        Assert.Equal(offColumns, SegmentReader.RowsTakenOffColumns > before);
        if (matches >= 0) Assert.Equal(matches, actual.Scanned);
        else              Assert.InRange(actual.Scanned, 1_000, All);
    }

    /// <summary>
    /// The filter is the scan's own, whatever the query put to it says; and one whose subquery was cut
    /// short under a <c>not</c> finds nothing, though the columns could be asked by what is left of it.
    /// </summary>
    [Fact]
    public async Task TheFilterOfAScanIsItsOwn()
    {
        var count = AggregationParser.Parse("select count(*)");
        long offColumns = SegmentReader.RowsTakenOffColumns;
        var scan     = await FilterScan.PrepareAsync(_rows.Query, "Row < 100", null, null);
        var narrowed = await new AggregationExecutor(scan).ExecuteAsync(count, null, null);
        long taken   = SegmentReader.RowsTakenOffColumns - offColumns;
        AssertSame(await _events.ExecuteAsync(AggregationParser.Parse("select count(*) where Row < 100"), null, null), narrowed);
        Assert.InRange(narrowed.Scanned, 50, 100);     // some rows have no properties at all
        Assert.InRange(taken, 50, 100);

        var cut = await FilterScan.PrepareAsync(_rows.Query, "Path not in (select Path where Row < 40)", null, null, maxValues: 1);
        Assert.True(cut.MatchesNothing);
        Assert.NotNull(cut.PartialReason);
        offColumns = SegmentReader.RowsTakenOffColumns;
        var none = await new AggregationExecutor(cut).ExecuteAsync(count, null, null);
        Assert.Equal(0d, none.Rows[0].Values[0]);
        Assert.Equal(0, none.Scanned);
        Assert.Equal(0, SegmentReader.RowsTakenOffColumns - offColumns);
    }

    /// <summary>Columns are of the events: a table of spans, or of both, is read as a stream, each row of it once.</summary>
    [Theory]
    [InlineData("spans", 3)]
    [InlineData("events, spans", All + 3)]
    public async Task ATableWithSpansIsReadAsAStream(string source, int rows)
    {
        var read = source == "spans" ? QuerySource.Spans : QuerySource.Events | QuerySource.Spans;
        long offColumns = SegmentReader.RowsTakenOffColumns;
        var scan  = await FilterScan.PrepareAsync(_rows.Query, null, null, null, source: read, spans: new ThreeSpans());
        var table = await new AggregationExecutor(scan).ExecuteAsync(AggregationParser.Parse("select count(*)"), null, null);
        Assert.Equal(rows, table.Scanned);
        Assert.Equal(rows, table.Rows[0].Values[0]);
        Assert.Equal(0, SegmentReader.RowsTakenOffColumns - offColumns);
    }

    private sealed class ThreeSpans : ISpanSource
    {
        public async IAsyncEnumerable<SpanEvent> ScanAsync(
            CompiledFilter filter, IReadOnlyCollection<string>? reads, DateTimeOffset? fromUtc, DateTimeOffset? toUtc, int limit, SpanScanReport report,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            await Task.CompletedTask;
            for (int i = 3; i > 0; i--)
                yield return new SpanEvent
                {
                    Id = new EventId(0u, (uint)i), Timestamp = new DateTimeOffset(PageFilterTests.BaseTicks + i, TimeSpan.Zero),
                    Level = LogLevel.Information, MessageTemplate = "span",
                };
        }
    }

    internal static void AssertSame(QueryTable expected, QueryTable actual)
    {
        Assert.Equal(expected.Columns, actual.Columns);
        Assert.Equal(expected.Scanned, actual.Scanned);
        Assert.Equal(expected.GroupsFound, actual.GroupsFound);
        Assert.Equal(expected.More, actual.More);
        Assert.Equal(expected.PartialReason, actual.PartialReason);
        Assert.Equal(expected.Rows.Count, actual.Rows.Count);
        for (int r = 0; r < expected.Rows.Count; r++) Assert.Equal(expected.Rows[r], actual.Rows[r]);
    }

    // ── The order of rows alike ──────────────────────────────────────────────

    /// <summary>
    /// Where the keys may not order rows that are alike (<see cref="AggregationQuery.TiesByKey"/>),
    /// the newest event of each group does, which is the same whichever way the group was met.
    /// </summary>
    [Theory]
    [MemberData(nameof(AllQueries))]
    public async Task RowsAlikeComeInOneOrderWhicheverWayTheyAreRead(string text)
    {
        var plain = AggregationParser.Parse(text);
        foreach (bool told in new[] { false, true })
        {
            var query = new AggregationQuery
            {
                Aggregates = plain.Aggregates, Keys = plain.Keys, FilterText = plain.FilterText, Limit = plain.Limit,
                TiesByKey  = false, Apart = told ? static (_, _, service) => service : null,
            };
            AssertSame(await _events.ExecuteAsync(query, null, null), await _columns.ExecuteAsync(query, null, null));
        }
    }

    // ── The budget ───────────────────────────────────────────────────────────

    /// <summary>
    /// The budget is one, whichever way a row is counted: a scan that runs out of it has read
    /// exactly that many events, says so, and stops opening pages.
    /// </summary>
    [Theory]
    [InlineData("select count(*)")]
    [InlineData("select count(*) group by @l")]
    [InlineData("select count(*), sum(Elapsed) group by Path")]
    [InlineData("select count(*) where Elapsed > 50 or request group by @service")]
    public async Task ABudgetShortOfTheMatchesIsReportedAndKept(string text)
    {
        var query = AggregationParser.Parse(text);
        foreach (int budget in new[] { 1, 50, 450, 5000 })
        {
            long made = SegmentReader.RowsMaterialised, offColumns = SegmentReader.RowsTakenOffColumns;
            var starved = await new AggregationExecutor(_rows.Query, scanBudget: budget).ExecuteAsync(query, null, null);
            long touched = SegmentReader.RowsMaterialised - made + SegmentReader.RowsTakenOffColumns - offColumns;

            Assert.True(starved.Partial, $"a budget of {budget}");
            Assert.Equal(budget, starved.Scanned);
            Assert.Contains(string.Create(System.Globalization.CultureInfo.InvariantCulture, $"more than {budget:N0} events matched"), starved.PartialReason);
            Assert.Equal((double)budget, starved.Rows.Sum(static r => r.Values[0]!.Value));

            var fromEvents = await new AggregationExecutor(new EventsOnly(_rows.Query), scanBudget: budget).ExecuteAsync(query, null, null);
            Assert.Equal(fromEvents.Partial, starved.Partial);
            Assert.Equal(fromEvents.Scanned, starved.Scanned);
            Assert.Equal(fromEvents.PartialReason, starved.PartialReason);

            // A scan that stops at its budget does not go on through the store: a few pages past it at most.
            if (budget <= 450) Assert.True(touched < Cold / 2, $"a budget of {budget} read {touched:N0} cold rows");
        }
    }

    /// <summary>A budget the matches fit in exactly is not a partial answer; one short of it is.</summary>
    [Theory]
    [InlineData("select count(*) group by @service", All)]
    [InlineData("select count(*), sum(Elapsed) where has(Elapsed) group by Path", -1)]
    public async Task ABudgetTheMatchesFitInIsAWholeAnswer(string text, int matches)
    {
        var query = AggregationParser.Parse(text);
        var whole = await _events.ExecuteAsync(query, null, null);
        if (matches < 0) matches = (int)whole.Scanned;
        Assert.Equal(matches, whole.Scanned);

        AssertSame(whole, await new AggregationExecutor(_rows.Query, scanBudget: matches).ExecuteAsync(query, null, null));

        var short1 = await new AggregationExecutor(_rows.Query, scanBudget: matches - 1).ExecuteAsync(query, null, null);
        Assert.True(short1.Partial);
        Assert.Equal(matches - 1, short1.Scanned);
    }

    // ── The values an aggregate is allowed ───────────────────────────────────

    /// <summary>
    /// <see cref="AggregationQuery.Admits"/> is asked of the same values, as the same objects,
    /// whichever way the row came: a text as a string, an integer as a long, a float as a double,
    /// a bool as a bool — and never of a value that is not there, or for a count.
    /// </summary>
    [Theory]
    [InlineData("select sum(Elapsed), count(Elapsed), max(Path), avg(Ok), min(Note) group by @l")]
    [InlineData("select sum(Path), sum(['http.status']), sum(@service) where Elapsed > 2000 group by Ok")]
    public async Task TheSameValuesAreAskedAbout(string text)
    {
        var parsed = AggregationParser.Parse(text);

        async Task<(AggregationResult Result, Dictionary<string, int> Asked)> RunAsync(AggregationExecutor executor)
        {
            var asked = new Dictionary<string, int>(StringComparer.Ordinal);
            var query = new AggregationQuery
            {
                Aggregates = parsed.Aggregates,
                Keys       = parsed.Keys,
                FilterText = parsed.FilterText,
                Limit      = parsed.Limit,
                Admits     = (aggregate, value) =>
                {
                    string what = $"{aggregate.Alias}: {value.GetType().Name} {Convert.ToString(value, CultureInfo.InvariantCulture)}";
                    asked[what] = asked.GetValueOrDefault(what) + 1;
                    // Text is let through for one aggregate in two, so that both answers are seen to matter.
                    return value is not string || aggregate.Alias.Length % 2 == 0;
                },
            };
            return (await executor.ExecuteAsync(query, null, null), asked);
        }

        var (fromEvents, askedOfEvents)   = await RunAsync(_events);
        var (fromColumns, askedOfColumns) = await RunAsync(_columns);

        AssertSame(fromEvents, fromColumns);
        Assert.Equal(askedOfEvents.OrderBy(static p => p.Key, StringComparer.Ordinal), askedOfColumns.OrderBy(static p => p.Key, StringComparer.Ordinal));
        Assert.Contains(askedOfEvents.Keys, static k => k.Contains(": String "));
        Assert.Contains(askedOfEvents.Keys, static k => k.Contains(": Int64 "));
        Assert.Contains(askedOfEvents.Keys, static k => k.Contains(": Double ") || k.Contains(": Boolean "));
        Assert.DoesNotContain(askedOfEvents.Keys, static k => k.StartsWith("count(", StringComparison.Ordinal));
    }

    // ── A number as a key ────────────────────────────────────────────────────

    /// <summary>
    /// A number that is a group key is written off the column as
    /// <see cref="IndexValueForms.WritePlainText(double, Span{char})"/> writes it, and from an event
    /// as the runtime's invariant text of the boxed value. This is the two being one text, for the
    /// numbers a log does hold and for the ones it should not.
    /// </summary>
    [Fact]
    public void ANumbersTextAsAKeyIsOneText()
    {
        Span<char> text = stackalloc char[IndexValueForms.MaxNumberTextChars];
        void Same(double d, Span<char> text) =>
            Assert.Equal(((IFormattable)d).ToString(null, CultureInfo.InvariantCulture), new string(text[..IndexValueForms.WritePlainText(d, text)]));
        void SameInteger(long l, Span<char> text) =>
            Assert.Equal(((IFormattable)l).ToString(null, CultureInfo.InvariantCulture), new string(text[..IndexValueForms.WritePlainText(l, text)]));

        foreach (double d in new[]
                 {
                     0.0, -0.0, 0.5, -0.5, 1e3, 1e15, 1e16, 1e21, 1e300, -1e300, 1e-5, 1e-7, 0.1 + 0.2, 0.3, 123456789.125, 4.999999999999999,
                     9007199254740992.0, 9.223372036854775807e18, double.NaN, double.PositiveInfinity, double.NegativeInfinity,
                     double.Epsilon, double.MaxValue, double.MinValue, Math.PI, 1.0 / 3,
                 })
            Same(d, text);
        foreach (long l in new[] { 0L, 1, -1, 404, long.MaxValue, long.MinValue, 9007199254740993 }) SameInteger(l, text);

        var rng = new Random(20261218);
        for (int i = 0; i < 20_000; i++)
        {
            Same(BitConverter.Int64BitsToDouble(rng.NextInt64(long.MinValue, long.MaxValue)), text);
            Same(Math.Round(rng.NextDouble() * 100_000, rng.Next(0, 6)), text);
            SameInteger(rng.NextInt64(long.MinValue, long.MaxValue), text);
        }
    }
}
