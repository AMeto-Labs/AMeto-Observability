using System.Buffers;
using MessagePack;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Ameto.Core;
using Ameto.Indexing;
using Ameto.Query.Filtering;
using Ameto.Storage;

namespace Ameto.Query.Tests;

/// <summary>
/// <c>in (select …)</c> over a real store, both tiers. The corpus is the one the feature is for: an
/// operation is a trace of four events — a command, the request it sends, the response, the command's
/// result — and what one asks for is on one of them while what one wants to see is on the others.
/// </summary>
public sealed class SubqueryTests : IDisposable
{
    private static readonly DateTimeOffset Base = new(2026, 8, 24, 9, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset From = Base.AddMinutes(-1);
    private static readonly DateTimeOffset To   = Base.AddHours(6);

    private const int Operations = 300;

    private readonly string            _dir = Path.Combine(Path.GetTempPath(), "ameto-subq-" + Guid.NewGuid().ToString("N"));
    private readonly StorageEngine     _engine;
    private readonly QueryExecutor     _query;
    private readonly StatementExecutor _run;

    public SubqueryTests()
    {
        Directory.CreateDirectory(_dir);
        var opts = new ServerOptions { DataDirectory = _dir };
        _engine = new StorageEngine(
            Options.Create(opts), new RetentionStore(opts, NullLogger<RetentionStore>.Instance), NullLogger<StorageEngine>.Instance);
        _engine.IndexSinkFactory = static () => new PageIndexBuilder();
        _query = new QueryExecutor(_engine, NullLogger<QueryExecutor>.Instance);
        _run   = new StatementExecutor(_query, _engine);

        for (int i = 0; i < 200; i++) Operation(i);
        _engine.FlushHotTierAsync().GetAwaiter().GetResult();   // cold tier, and one operation torn across the two
        for (int i = 200; i < Operations; i++) Operation(i);
    }

    public void Dispose()
    {
        try { _engine.DisposeAsync().AsTask().GetAwaiter().GetResult(); } catch { }
        QuerySegmentFixtures.DeleteDataDirectory(_dir);
    }

    // ── The corpus ────────────────────────────────────────────────────────────

    /// <summary>Services 0..9, and 77 on every second operation.</summary>
    private static int    ServiceOf(int i) => i % 2 == 0 ? 77 : i / 2 % 10;
    private static string TraceOf(int i)   => $"{i + 1:x16}{0xABCDEF00L + i:x16}";
    private static string CodeOf(int i)    => i % 5 == 0 ? "13" : "00";

    private void Operation(int i)
    {
        long at = Base.UtcTicks + i * TimeSpan.TicksPerMinute;
        // Operations overlap: the last event of one is logged after the first of the next.
        Write(at, i, "Command {0} handling; Request: {@1}", w =>
        {
            w.WriteMapHeader(2);
            w.Write("0"); w.Write("PlaceOrder");
            w.Write("1"); w.WriteMapHeader(2);
            w.Write("ServiceId"); w.Write(ServiceOf(i));
            w.Write("Tags"); w.WriteArrayHeader(2); w.Write("t" + i); w.Write("t" + (i + 1));
        });
        Write(at + 10, i, "HTTP Request {Url} {Body}", w =>
        {
            w.WriteMapHeader(2);
            w.Write("Url");  w.Write("https://gateway.example/inquiry");
            w.Write("Body"); w.Write($"<Inquiry Version=\"2.0\"><Account>acc-{i}</Account></Inquiry>");
        });
        Write(at + TimeSpan.TicksPerSecond, i, "HTTP Response {Status} {duration}ms {Body}", w =>
        {
            w.WriteMapHeader(3);
            w.Write("Status");   w.Write("OK");
            w.Write("duration"); w.Write(100 + i);
            w.Write("Body");     w.Write($"<Reply><ErrorCode>{CodeOf(i)}</ErrorCode></Reply>");
        });
        Write(at + TimeSpan.TicksPerMinute + 5, i, "Command {0} handled; Response: {@1}", w =>
        {
            w.WriteMapHeader(2);
            w.Write("0"); w.Write("PlaceOrder");
            w.Write("1"); w.WriteMapHeader(1);
            w.Write("Order"); w.WriteMapHeader(1);
            w.Write("Amount"); w.Write($"{i}.500000");
        });
        // Beside them, an event of no trace at all.
        Write(at + 20, -1, "heartbeat", static w => { w.WriteMapHeader(1); w.Write("Body"); w.Write("alive"); });
    }

    private delegate void Properties(ref MessagePackWriter writer);

    private void Write(long ticks, int operation, string template, Action<Pack> properties)
    {
        var buffer = new ArrayBufferWriter<byte>(256);
        var pack   = new Pack(buffer);
        properties(pack);
        Assert.True(_engine.TryWrite(new LogEventHeader
        {
            TimestampUtcTicks        = ticks,
            Level                    = LogLevel.Information,
            TraceIdHi                = operation < 0 ? 0 : (ulong)(operation + 1),
            TraceIdLo                = operation < 0 ? 0 : (ulong)(0xABCDEF00L + operation),
            MessageTemplatePoolIndex = _engine.TemplatePool.Intern(template),
            ServiceNamePoolIndex     = _engine.TemplatePool.Intern("Gateway.API"),
        }, buffer.WrittenSpan.ToArray()));
    }

    /// <summary>MessagePackWriter as a class, so that a lambda can be handed one.</summary>
    private sealed class Pack(ArrayBufferWriter<byte> buffer)
    {
        private void Do(Properties write) { var w = new MessagePackWriter(buffer); write(ref w); w.Flush(); }
        public void WriteMapHeader(int n)   => Do((ref MessagePackWriter w) => w.WriteMapHeader(n));
        public void WriteArrayHeader(int n) => Do((ref MessagePackWriter w) => w.WriteArrayHeader(n));
        public void Write(string s)         => Do((ref MessagePackWriter w) => w.Write(s));
        public void Write(int n)            => Do((ref MessagePackWriter w) => w.Write(n));
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    private async Task<List<LogEvent>> ReadAsync(
        IQueryExecutor executor, string? filter, int count = 1_000_000, QueryDirection direction = QueryDirection.Backward,
        LogEvent? after = null, HashSet<LogLevel>? levels = null)
    {
        var events = new List<LogEvent>();
        await foreach (var ev in executor.ExecuteAsync(new QueryRequest
        {
            Filter = filter, FromUtc = From, ToUtc = To, Count = count, Direction = direction, Levels = levels,
            AfterEventId = after?.Id, AfterTimestampTicks = after?.Timestamp.UtcTicks,
        }))
            events.Add(ev);
        return events;
    }

    private static string? Trace(LogEvent ev) => FilterEvaluator.ReadProperty(ev, "@tr") as string;

    private static int? Service(LogEvent ev) =>
        FilterEvaluator.ReadProperty(ev, "1" + PropertyPath.Separator + "ServiceId") is { } id ? Convert.ToInt32(id) : null;

    private Task<QueryTable> QueryAsync(string text) =>
        _run.ExecuteAsync(AggregationParser.ParseStatement(text), From, To);

    private static string Row(object?[] cells) => string.Join(" | ", cells.Select(static c => c switch
    {
        null           => "null",
        object?[] list => "[" + string.Join(",", list) + "]",
        _              => Convert.ToString(c, System.Globalization.CultureInfo.InvariantCulture),
    }));

    // ── A search ──────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("@tr in (select @tr where ['1'].ServiceId = 3)", 3)]
    [InlineData("@tr in (select @tr from events where ['1'].ServiceId = 3)", 3)]
    [InlineData("from events where @tr in (select @tr where ['1'].ServiceId = 3)", 3)]
    [InlineData("@tr in (SELECT @tr WHERE ['1'].ServiceId = 77)", 77)]
    public async Task A_search_finds_every_event_of_the_traces_the_subquery_names(string filter, int service)
    {
        var all      = await ReadAsync(_query, null);
        var traces   = all.Where(e => Service(e) == service).Select(Trace).ToHashSet();
        var expected = all.Where(e => Trace(e) is { } t && traces.Contains(t)).Select(e => e.Id).ToList();
        Assert.Equal(4 * Enumerable.Range(0, Operations).Count(i => ServiceOf(i) == service), expected.Count);

        var scan = await FilterScan.PrepareAsync(_query, filter, From, To);

        Assert.Null(scan.PartialReason);
        Assert.Equal(expected, (await ReadAsync(scan, filter)).Select(e => e.Id));

        // Every page, both ways, from where the last one ended: what the page of a search asks for.
        foreach (var direction in new[] { QueryDirection.Backward, QueryDirection.Forward })
            foreach (int count in new[] { 1, 7, 500 })
            {
                var pages = new List<EventId>();
                for (LogEvent? last = null; ;)
                {
                    var page = await ReadAsync(scan, filter, count, direction, last);
                    pages.AddRange(page.Select(e => e.Id));
                    if (page.Count < count || pages.Count > 60) break;
                    last = page[^1];
                }
                var wanted = direction == QueryDirection.Backward ? expected : Enumerable.Reverse(expected);
                Assert.Equal(wanted.Take(pages.Count), pages);
                Assert.True(pages.Count >= Math.Min(expected.Count, 60), $"{direction} by {count}: {pages.Count} events");
            }
    }

    [Fact]
    public async Task The_events_shown_may_be_narrowed_beside_the_subquery()
    {
        const string Filter = "@tr in (select @tr where ['1'].ServiceId = 3) and has(Url)";
        var scan = await FilterScan.PrepareAsync(_query, Filter, From, To);
        var urls = await ReadAsync(scan, Filter);

        Assert.Equal(Enumerable.Range(0, Operations).Where(i => ServiceOf(i) == 3).Select(TraceOf).Reverse(), urls.Select(Trace));
        Assert.Empty(await ReadAsync(scan, Filter, levels: [LogLevel.Error]));
    }

    [Fact]
    public async Task Not_in_an_or_and_a_subquery_inside_a_subquery()
    {
        var all = await ReadAsync(_query, null);
        async Task Agrees(string filter, Func<LogEvent, bool> expected)
        {
            var scan = await FilterScan.PrepareAsync(_query, filter, From, To);
            Assert.Equal(all.Where(expected).Select(e => e.Id), (await ReadAsync(scan, filter)).Select(e => e.Id));
            Assert.Null(scan.PartialReason);
        }
        int? Op(LogEvent e) => e.TraceIdHi == 0 ? null : (int)e.TraceIdHi - 1;

        await Agrees("@tr not in (select @tr where ['1'].ServiceId = 3)", e => Op(e) is not { } i || ServiceOf(i) != 3);
        await Agrees("not (@tr in (select @tr where ['1'].ServiceId = 3))", e => Op(e) is not { } i || ServiceOf(i) != 3);
        await Agrees("has(Url) or @tr in (select @tr where ['1'].ServiceId = 3)",
                     e => e.MessageTemplate.StartsWith("HTTP Request") || Op(e) is { } i && ServiceOf(i) == 3);
        await Agrees("@tr in (select @tr where fromXml(Body, '/Reply/ErrorCode') = '13' and @tr in (select @tr where ['1'].ServiceId = 5))",
                     e => Op(e) is { } i && ServiceOf(i) == 5 && CodeOf(i) == "13");
        await Agrees("@tr in (select @tr where ['1'].ServiceId = 5) and @tr in (select @tr where ['1'].ServiceId = 6)", _ => false);
        await Agrees("@tr in (select @tr where ['1'].ServiceId = 12345)", _ => false);
        await Agrees("@tr not in (select @tr where ['1'].ServiceId = 12345)", _ => true);
    }

    [Fact]
    public async Task An_event_with_several_of_the_values_is_found_once()
    {
        // Every command has two tags and shares each with a neighbour.
        const string Filter = "['1'].Tags in (select ['1'].Tags where ['1'].ServiceId = 4)";
        var scan = await FilterScan.PrepareAsync(_query, Filter, From, To);
        var all  = await ReadAsync(_query, null);

        string[] Tags(LogEvent e) => FilterEvaluator.ReadProperty(e, "1" + PropertyPath.Separator + "Tags") is object[] t ? [.. t.Cast<string>()] : [];
        var values   = all.Where(e => Service(e) == 4).SelectMany(Tags).ToHashSet();
        var expected = all.Where(e => Tags(e).Any(values.Contains)).Select(e => e.Id).ToList();

        Assert.NotEmpty(expected);
        Assert.Equal(expected, (await ReadAsync(scan, Filter, 1000)).Select(e => e.Id));
    }

    [Theory]
    [InlineData("@tr in (select @tr where ['1'].Order.Amount = '42.500000')", 4)]
    [InlineData("['1'].Tags in (select ['1'].Tags where ['1'].Order.Amount = '42.500000')", 0)]   // no tags on it
    [InlineData("['1'].ServiceId in (select ['1'].ServiceId where ['1'].Tags = 't0')", Operations / 2)]
    [InlineData("not (@tr in (select @tr where ['1'].Order.Amount = '42.500000'))", 5 * Operations - 4)]
    public async Task One_value_is_an_equality_the_index_can_answer(string filter, int expected)
    {
        var scan = await FilterScan.PrepareAsync(_query, filter, From, To);
        Assert.Equal(expected, (await ReadAsync(scan, filter)).Count);
        if (filter.StartsWith("@tr")) Assert.True(scan.Filter.TryGetIndexHint(out _, out _));
    }

    // ── A query ───────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(3)]
    [InlineData(77)]
    public async Task A_row_of_a_trace_takes_its_values_from_whichever_event_has_them(int service)
    {
        var table = await QueryAsync($$"""
            select @tr as trace,
                   first(['1'].Order.Amount)                as amount,
                   first(Body where has(Url))               as request,
                   first(fromXml(Body, '/Reply/ErrorCode')) as code,
                   max(duration)                            as ms,
                   count(*)                                 as events
            from events
            where @tr in (select @tr where ['1'].ServiceId = {{service}})
            group by @tr
            limit 1000
            """);

        Assert.Equal(["trace", "amount", "request", "code", "ms", "events"], table.Columns.Select(c => c.Name));
        Assert.Equal(TableColumnRole.Key, table.Columns[0].Role);
        Assert.All(table.Columns.Skip(1), c => Assert.Equal(TableColumnRole.Value, c.Role));
        Assert.Null(table.PartialReason);
        Assert.False(table.More);
        Assert.Equal(
            Enumerable.Range(0, Operations).Reverse().Where(i => ServiceOf(i) == service).Select(i =>
                $"{TraceOf(i)} | {i}.500000 | <Inquiry Version=\"2.0\"><Account>acc-{i}</Account></Inquiry> | {CodeOf(i)} | {100 + i} | 4"),
            table.Rows.Select(Row));
    }

    [Fact]
    public async Task The_limit_takes_the_newest_groups_and_says_there_are_more()
    {
        var table = await QueryAsync(
            "select @tr, first(Url) from events where @tr in (select @tr where ['1'].ServiceId = 3) group by @tr limit 2");
        Assert.Equal(Enumerable.Range(0, Operations).Reverse().Where(i => ServiceOf(i) == 3).Take(2).Select(TraceOf), table.Rows.Select(r => r[0]));
        Assert.True(table.More);
        Assert.Equal(Enumerable.Range(0, Operations).Count(i => ServiceOf(i) == 3), table.GroupsFound);
    }

    [Fact]
    public async Task Fields_and_plain_aggregates_take_a_subquery_too()
    {
        int operations = Enumerable.Range(0, Operations).Count(i => ServiceOf(i) == 3);

        var rows = await QueryAsync(
            "select fromXml(Body, '//Account') as account from events " +
            "where @tr in (select @tr where ['1'].ServiceId = 3) and has(Url) order by @t limit 3");
        Assert.Equal(Enumerable.Range(0, Operations).Where(i => ServiceOf(i) == 3).Take(3).Select(i => "acc-" + i), rows.Rows.Select(r => r[0]));
        Assert.True(rows.More);

        var sorted = await QueryAsync(
            "select duration from events where @tr in (select @tr where ['1'].ServiceId = 3) order by duration desc limit 1");
        Assert.Equal(100 + Enumerable.Range(0, Operations).Last(i => ServiceOf(i) == 3), Convert.ToInt32(sorted.Rows[0][0]));

        var counted = await QueryAsync("select count(*) from events where @tr in (select @tr where ['1'].ServiceId = 3)");
        Assert.Equal((double)(4 * operations), counted.Rows[0][0]);
    }

    /// <summary>
    /// Two roads lead to a table of groups, and the narrower one reads its least and greatest off
    /// numbers alone. Which one is taken must not show.
    /// </summary>
    [Theory]
    [InlineData("max(@t) as v",                    "@service")]
    [InlineData("min(Status) as v, count(*) as n", "@service")]
    [InlineData("max(duration) as v",              "@l")]
    [InlineData("min(duration) as v",              "Status")]
    public async Task The_least_and_the_greatest_do_not_depend_on_an_order(string select, string key)
    {
        string query = $"select {key}, {select} from events group by {key}";
        var plain  = await QueryAsync(query);
        var sorted = await QueryAsync(query + " order by v desc");

        Assert.Contains(plain.Rows, r => r[1] is not null);
        Assert.Equal(sorted.Rows.Select(Row).Order(), plain.Rows.Select(Row).Order());
    }

    [Fact]
    public async Task A_plain_aggregation_has_its_columns_as_they_were_written()
    {
        var table = await QueryAsync("select count(*) as n, Status, avg(duration) as ms, @service from events where has(Status) group by @service, Status");
        Assert.Equal(["n:Value", "Status:Key", "ms:Value", "@service:Key"], table.Columns.Select(c => c.Name + ":" + c.Role));
        var row = Assert.Single(table.Rows);
        Assert.Equal((double)Operations, row[0]);
        Assert.Equal("OK", row[1]);
        Assert.Equal(100 + (Operations - 1) / 2d, row[2]);
        Assert.IsType<string>(row[3]);

        // A key the list leaves out stands first.
        Assert.Equal(["Status", "n"], (await QueryAsync("select count(*) as n from events group by Status")).Columns.Select(c => c.Name));
    }

    // ── What is missing is said ───────────────────────────────────────────────

    [Fact]
    public async Task A_subquery_with_too_many_values_uses_the_newest_and_says_so()
    {
        const string Filter = "@tr in (select @tr where ['1'].ServiceId = 3)";
        var scan = await FilterScan.PrepareAsync(_query, Filter, From, To, maxValues: 2);

        Assert.Contains("more than 2 values", scan.PartialReason);
        Assert.Equal(Enumerable.Range(0, Operations).Where(i => ServiceOf(i) == 3).TakeLast(2).Select(TraceOf),
                     (await ReadAsync(scan, Filter)).Select(Trace).Distinct().Order());

        int exact = Enumerable.Range(0, Operations).Count(i => ServiceOf(i) == 3);
        Assert.Null((await FilterScan.PrepareAsync(_query, Filter, From, To, maxValues: exact)).PartialReason);
        Assert.Contains("events matched the subquery",
                        (await FilterScan.PrepareAsync(_query, Filter, From, To, scanBudget: exact - 1)).PartialReason);
        Assert.Null((await FilterScan.PrepareAsync(_query, Filter, From, To, scanBudget: exact)).PartialReason);

        // One without a condition is held to the same: it reads all there is, up to as much.
        const string Bare = "@tr in (select @tr from events)";
        int all = Operations * 5;
        Assert.Contains("events matched the subquery", (await FilterScan.PrepareAsync(_query, Bare, From, To, scanBudget: all - 1)).PartialReason);
        Assert.Null((await FilterScan.PrepareAsync(_query, Bare, From, To, scanBudget: all)).PartialReason);
        Assert.Contains("more than 2 values", (await FilterScan.PrepareAsync(_query, Bare, From, To, maxValues: 2)).PartialReason);
        var without = await FilterScan.PrepareAsync(_query, "@tr not in (select @tr from events)", From, To, maxValues: 2);
        Assert.Empty(await ReadAsync(without, "@tr not in (select @tr from events)"));
    }

    /// <summary>A count alone lets ten thousand bodies of a megabyte be held at once.</summary>
    [Fact]
    public async Task The_values_are_held_to_a_size_the_subqueries_of_a_filter_share()
    {
        const string One = "Body in (select Body where has(Url))";
        const string Two = One + " or Url in (select Url where has(Url))";   // one address, on every request
        long all = (await ReadAsync(_query, "has(Url)", 1000)).Sum(e => 80 + 2L * ((string)e.Properties!["Body"]!).Length);
        long url = 80 + 2L * "https://gateway.example/inquiry".Length;

        Assert.Null((await FilterScan.PrepareAsync(_query, One, From, To, valueBudget: all)).PartialReason);
        Assert.Null((await FilterScan.PrepareAsync(_query, Two, From, To, valueBudget: all + url)).PartialReason);
        Assert.Contains("the values of the subquery take more than", (await FilterScan.PrepareAsync(_query, Two, From, To, valueBudget: all + url - 1)).PartialReason);

        var cut = await FilterScan.PrepareAsync(_query, One, From, To, valueBudget: all / 2);
        Assert.Contains("only the newest of them were used", cut.PartialReason);
        var shown = await ReadAsync(cut, One, 1000);
        Assert.InRange(shown.Count, Operations / 3, 2 * Operations / 3);
        Assert.Equal((await ReadAsync(_query, "has(Url)", 1000)).Take(shown.Count).Select(e => e.Id), shown.Select(e => e.Id));

        var none = await FilterScan.PrepareAsync(_query, "Body not in (select Body where has(Url))", From, To, valueBudget: all / 2);
        Assert.Empty(await ReadAsync(none, "Body not in (select Body where has(Url))"));
    }

    [Fact]
    public async Task Without_all_the_values_not_in_shows_nothing_rather_than_what_it_should_leave_out()
    {
        const string Filter = "@tr not in (select @tr where ['1'].ServiceId = 3)";
        var scan = await FilterScan.PrepareAsync(_query, Filter, From, To, maxValues: 2);

        Assert.NotNull(scan.PartialReason);
        Assert.Empty(await ReadAsync(scan, Filter));
    }

    [Fact]
    public async Task A_subquery_out_of_time_says_so()
    {
        using var expired = new CancellationTokenSource();
        expired.Cancel();
        var scan = await FilterScan.PrepareAsync(_query, "@tr in (select @tr where ['1'].ServiceId = 3)", From, To, expired.Token);
        Assert.Contains("ran out of time in its subquery", scan.PartialReason);
    }

    [Fact]
    public async Task Without_a_where_a_subquery_takes_the_values_of_all_there_is()
    {
        var all   = await ReadAsync(_query, null);
        var found = await FilterScan.PrepareAsync(_query, "Status = 'OK' and @tr in (select @tr from events)", From, To);
        Assert.Null(found.PartialReason);
        Assert.Equal(Operations, (await ReadAsync(found, found.Filter.Expression)).Count);

        var none = await FilterScan.PrepareAsync(_query, "Body = 'alive' and Url not in (select Body from events)", From, To);
        Assert.Equal(Operations, (await ReadAsync(none, none.Filter.Expression)).Count);
        Assert.Equal(all.Count(static e => Trace(e) is not null), (await _run.ExecuteAsync(
            AggregationParser.ParseStatement("select count(where @tr != '') from events where @tr in (select @tr from events)"), From, To)).Scanned);
    }

    // ── The grammar ───────────────────────────────────────────────────────────

    [Theory]
    [InlineData("@tr in (select @tr where A = 1", "Expected ')' at the end of 'in (select …)'")]
    [InlineData("@tr in (select @tr where )", "'where' needs a filter expression")]
    [InlineData("@tr in (select @tr) and A = 1", "Expected 'where' at pos 18")]
    [InlineData("@tr in (select @tr from events limit 5) and A = 1", "Expected 'where' at pos 31")]
    [InlineData("@tr in (select @tr from events where )", "'where' needs a filter expression")]
    [InlineData("@tr in (select @tr from metrics where A = 1)", "cannot be queried yet")]
    [InlineData("@tr in (select @tr from logs where A = 1)", "Unknown source 'logs'")]
    [InlineData("@tr in (select Items[%].id where A = 1)", "[%]")]
    [InlineData("Items[%].id in (select @tr where A = 1)", "without [%]")]
    [InlineData("'x' in (select @tr where A = 1)", "'in' needs a property on its left")]
    [InlineData("@tr in (select @tr where some words", "Expected ')'")]
    public void A_malformed_subquery_says_what_is_wrong(string filter, string expected) =>
        Assert.Contains(expected, Assert.Throws<FormatException>(() => FilterParser.ParseWithSubqueries(filter)).Message);

    [Fact]
    public void A_filter_has_a_bound_on_its_subqueries()
    {
        string Many(int n) => string.Join(" or ", Enumerable.Repeat("A in (select A where B = 1)", n));
        FilterParser.ParseWithSubqueries(Many(8));
        Assert.Contains("at most 8 subqueries", Assert.Throws<FormatException>(() => FilterParser.ParseWithSubqueries(Many(9))).Message);
    }

    [Theory]
    [InlineData("@tr in (select @tr where A = 1)")]
    [InlineData("@tr in (select @tr where has(A))")]
    [InlineData("@tr in (select @tr where timeout)")]
    [InlineData("@tr in (select @tr from events)")]
    public void Where_a_filter_is_asked_of_one_event_at_a_time_a_subquery_is_refused(string filter)
    {
        Assert.Contains("needs a query of its own", Assert.Throws<FormatException>(() => CompiledFilter.Compile(filter)).Message);
        Assert.Contains("a subquery",
                        Assert.Throws<FormatException>(() => AggregationParser.Parse("select count(*) where " + filter)).Message);
        Assert.True(FilterScan.HasSubquery(filter));
        Assert.NotNull(AggregationParser.ParseStatement("select count(*) where " + filter).Aggregation);
    }

    [Theory]
    [InlineData("error in (select statement)")]
    [InlineData("failed in (selecting where)")]
    [InlineData("a in (select b from c)")]
    public void Words_that_look_like_one_are_searched_for(string text)
    {
        CompiledFilter.Compile(text);
        Assert.False(FilterScan.HasSubquery(text));
    }

    /// <summary>A whole query is no search box: there words in the place of a subquery would find nothing, and say so as an answer.</summary>
    [Theory]
    [InlineData("@tr in (select @tr)",                    "Expected 'where' at pos 46")]
    [InlineData("error in (select statement)",            "Expected 'where'")]
    [InlineData("@tr in (select @tr from table)",         "Unknown source 'table'")]
    [InlineData("@tr in (select @tr from events limit 5)", "Expected 'where'")]
    public void In_a_whole_query_a_subquery_not_finished_is_refused(string where, string expected) =>
        Assert.Contains(expected, Assert.Throws<FormatException>(() => AggregationParser.ParseStatement("select @t from events where " + where)).Message);
}
