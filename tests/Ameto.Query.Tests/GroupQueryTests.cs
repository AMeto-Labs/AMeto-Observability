using System.Runtime.CompilerServices;
using Ameto.Core;
using Ameto.Query.Filtering;

namespace Ameto.Query.Tests;

/// <summary>
/// <c>first</c>, <c>last</c>, <c>list</c>, an aggregate over some of a group's events, and the order of
/// a grouped table.
/// </summary>
public sealed class GroupQueryTests
{
    private sealed class StubExecutor(IReadOnlyList<LogEvent> events, bool cancel = false) : IQueryExecutor
    {
        public async IAsyncEnumerable<LogEvent> ExecuteAsync(QueryRequest request, [EnumeratorCancellation] CancellationToken ct = default)
        {
            var filter = CompiledFilter.Compile(request.Filter);
            foreach (var ev in events.Where(filter.Matches).Take(request.Count))
            {
                yield return ev;
                await Task.Yield();
            }
            if (cancel) throw new OperationCanceledException();
        }
    }

    private static LogEvent Event(uint seq, params (string Key, object? Value)[] props) => new()
    {
        Id              = new EventId(0u, seq),
        Timestamp       = new DateTimeOffset(2026, 8, 24, 12, 0, 0, TimeSpan.Zero).AddSeconds(seq),
        Level           = seq % 2 == 0 ? LogLevel.Information : LogLevel.Error,
        MessageTemplate = "evt",
        Properties      = props.ToDictionary(p => p.Key, p => p.Value),
    };

    private static GroupQuery Q(string text) =>
        AggregationParser.ParseStatement(text).Groups ?? throw new Xunit.Sdk.XunitException("not a grouped query: " + text);

    private static async Task<GroupResult> RunAsync(string text, IReadOnlyList<LogEvent> events, int scan = 1000, long bytes = 1 << 20) =>
        await new GroupExecutor(new StubExecutor(events), scan, bytes).ExecuteAsync(Q(text), null, null);

    private static string[] Rows(GroupResult result) => [.. result.Rows.Select(r => string.Join("|", r.Select(Text)))];

    private static string Text(object? cell) => cell switch
    {
        null                               => "null",
        object?[] list                     => "[" + string.Join(",", list.Select(Text)) + "]",
        System.Text.Json.JsonElement json  => json.GetRawText(),
        _                                  => Convert.ToString(cell, System.Globalization.CultureInfo.InvariantCulture)!,
    };

    // ── What a column takes ───────────────────────────────────────────────────

    private static readonly LogEvent[] Group =
    [
        Event(1, ("G", "a"), ("V", null),        ("D", "n/a")),
        Event(2, ("G", "a"), ("V", "one"),       ("D", "9.50")),
        Event(3, ("G", "a"), ("V", 2L),          ("D", 100L), ("Url", "u")),
        Event(4, ("G", "a"), ("V", "three"),     ("D", "10.000000")),
        Event(5, ("G", "a"),                     ("F", true)),
    ];

    [Theory]
    [InlineData("first(V)",                        "one")]
    [InlineData("last(V)",                         "three")]
    [InlineData("list(V)",                         "[one,2,three]")]
    [InlineData("first(V where has(Url))",         "2")]
    [InlineData("last(V where not V = 'three')",  "2")]
    [InlineData("list(V where @l = 'Information')","[one,three]")]
    [InlineData("list(V where V = 'none')",        "null")]
    [InlineData("first(Missing)",                  "null")]
    [InlineData("count(* where @l = 'Error')",     "3")]
    [InlineData("count(where @l = 'Error')",       "3")]
    [InlineData("count(V where @l = 'Error')",     "1")]
    [InlineData("min(D where has(D))",             "9.5")]
    [InlineData("max(D where has(D))",             "100")]
    [InlineData("max(D where D = 'n/a')",          "n/a")]
    [InlineData("max(Missing where has(G))",       "null")]
    [InlineData("sum(D where @t != '')",           "119.5")]
    [InlineData("avg(D where not has(Url))",       "9.75")]
    [InlineData("sum(F where has(F))",             "1")]
    [InlineData("first(@l)",                       "Error")]
    [InlineData("max(@l where has(G))",            "Error")]
    [InlineData("min(@t where has(G))",            "2026-08-24T12:00:01.0000000+00:00")]
    public async Task A_column_has_its_value_whatever_order_the_events_come_in(string column, string expected)
    {
        foreach (var events in new[] { Group, [.. Group.Reverse()], [Group[2], Group[4], Group[0], Group[3], Group[1]] })
        {
            var result = await RunAsync($"select {column}, first(G) from events group by G", events);
            Assert.Equal($"a|{expected}|a", Assert.Single(Rows(result)));
            Assert.False(result.Partial);
        }
    }

    [Fact]
    public async Task A_column_reads_documents_and_a_query_may_group_by_one()
    {
        LogEvent[] events =
        [
            Event(1, ("P", "{\"op\":7,\"amount\":10.50}")),
            Event(2, ("P", "{\"op\":7}"), ("X", "<r><code>00</code></r>")),
            Event(3, ("P", "{\"op\":8,\"amount\":2}")),
        ];
        var result = await RunAsync(
            "select fromJson(P).op as op, sum(fromJson(P).amount) as total, first(fromXml(X, '//code')) as code " +
            "from events group by op", events);
        Assert.Equal(["8|2|null", "7|10.5|00"], Rows(result));
    }

    [Fact]
    public async Task Without_a_key_there_is_one_row_even_of_nothing()
    {
        Assert.Equal(["3|1"], Rows(await RunAsync("select last(V where V = 3), first(V) from events",
            [Event(1, ("V", 1L)), Event(2, ("V", 3L)), Event(3, ("V", 2L))])));
        Assert.Equal(["null|0"], Rows(await RunAsync("select first(V), count(*) from events", [])));
    }

    // ── The table ─────────────────────────────────────────────────────────────

    [Fact]
    public void Columns_stand_as_written_and_a_key_left_out_comes_first()
    {
        string[] Names(string text) { var q = Q(text); return [.. q.Columns.Select(q.NameOf)]; }

        Assert.Equal(["first(A)", "g", "n"], Names("select first(A), G as g, count(*) as n from events group by g"));
        Assert.Equal(["H", "first(A)", "G"], Names("select first(A), G from events group by G, H"));
        Assert.Equal(["first(A where B = 1)", "list(fromJson(P).a)"],
                     Names("select first(A where B = 1), list(fromJson(P).a) from events"));
    }

    /// <summary>What a group takes with each of its values: it is what bounds how many of them a table has.</summary>
    [Fact]
    public async Task A_group_takes_so_much_with_each_of_its_values()
    {
        // Every event is a group of its own, by a key of one letter: 200 and 12 bytes, and here 96 and 24 of its first number.
        var events = Enumerable.Range(0, 20).Select(static i => Event((uint)i, ("K", ((char)('a' + i)).ToString()), ("N", (long)i))).ToArray();
        foreach (var (values, take) in new[] { ("sum(N)", 96), ("sum(N), avg(N), max(N)", 3 * 96 + 24), ("list(N)", 96 + 40 + 24) })
        {
            string text  = $"select K, first(N), {values} from events group by K limit 100";
            var    whole = await RunAsync(text, events, bytes: 20 * (212 + 120 + take));
            Assert.Equal((20, null), (whole.Rows.Count, whole.PartialReason));
            var    cut   = await RunAsync(text, events, bytes: 20 * (212 + 120 + take) - 1);
            Assert.Contains("the groups take more than", cut.PartialReason);
        }
    }

    private static readonly LogEvent[] Three =
    [
        Event(1, ("G", "a"), ("N", 5L)), Event(2, ("G", "b"), ("N", 50L)), Event(3, ("G", "b"), ("N", 1L)),
        Event(4, ("G", "c")),            Event(5, ("G", "a"), ("N", 6L)),
    ];

    [Theory]
    [InlineData("select G, first(N) from events group by G",                          "a|5;c|null;b|50")]
    [InlineData("select G, max(N where N > 0) from events group by G",                "b|50;a|6;c|null")]
    [InlineData("select G, max(N) as m from events group by G order by m",            "a|6;b|50;c|null")]
    [InlineData("select G, max(N) from events group by G order by max(N) desc",       "b|50;a|6;c|null")]
    [InlineData("select G, count(*) as n from events group by G order by n, G desc",  "c|1;b|2;a|2")]
    [InlineData("select G as g, count(*) from events group by G order by G desc",     "c|1;b|2;a|2")]
    [InlineData("select count(*), G as g from events group by G order by g limit 2",  "2|a;2|b")]
    public async Task Groups_come_in_the_order_asked_for(string text, string expected)
    {
        var result = await RunAsync(text, Three);
        Assert.Equal(expected, string.Join(";", Rows(result)));
        Assert.Equal(3, result.GroupsFound);
    }

    /// <summary>For a caller that does not show the keys as they are stored: their order would tell of them.</summary>
    [Fact]
    public async Task Rows_alike_come_newest_first_when_the_keys_may_not_order_them()
    {
        LogEvent[] events = [.. "dbca".Select((g, i) => Event((uint)(9 - i), ("G", g.ToString()), ("N", 1L)))];   // as a scan gives them
        async Task<string> Order(string text, bool byKey)
        {
            var q = Q(text);
            var result = await new GroupExecutor(new StubExecutor(events), 1000, 1 << 20).ExecuteAsync(
                new GroupQuery { Keys = q.Keys, Values = q.Values, Columns = q.Columns, OrderBy = q.OrderBy, Limit = q.Limit, TiesByKey = byKey }, null, null);
            return string.Concat(result.Rows.Select(static r => r[0]));
        }
        Assert.Equal("abcd", await Order("select G, max(N where N > 0) from events group by G", byKey: true));
        Assert.Equal("dbca", await Order("select G, max(N where N > 0) from events group by G", byKey: false));
        Assert.Equal("dbca", await Order("select G, max(N) as m from events group by G order by m", byKey: false));
        Assert.Equal("db",   await Order("select G, max(N where N > 0) from events group by G limit 2", byKey: false));

        var plain = AggregationParser.Parse("select count(*) group by G");
        async Task<string> Counted(bool byKey) => string.Concat((await new AggregationExecutor(new StubExecutor(events), 1000).ExecuteAsync(new AggregationQuery
        {
            Aggregates = plain.Aggregates, Keys = plain.Keys, TiesByKey = byKey,
        }, null, null)).Rows.Select(static r => r.Key[0]));
        Assert.Equal("abcd", await Counted(byKey: true));
        Assert.Equal("dbca", await Counted(byKey: false));
    }

    /// <summary>
    /// The order of rows alike is one of the events, not of the way they were read: by the newest of each group, its time
    /// first and then its id, and where the keys may order them, by what they are and not only by how they read together.
    /// </summary>
    [Fact]
    public async Task Rows_alike_of_a_plain_aggregation_come_in_one_order_however_they_are_met()
    {
        LogEvent At(uint id, int second, string g, string h) => new()
        {
            Id = new EventId(0u, id), Timestamp = new DateTimeOffset(2026, 8, 24, 12, 0, second, TimeSpan.Zero), Level = LogLevel.Information, MessageTemplate = "evt",
            Properties = new Dictionary<string, object?> { ["G"] = g, ["H"] = h },
        };
        LogEvent[] events = [At(9, 1, "a", "bc"), At(1, 5, "ab", "c"), At(3, 4, "abc", ""), At(4, 4, "", "abc"), At(8, 1, "ab", "c"), At(2, 1, "a", "bc"), At(5, 4, "abc", ""), At(6, 2, "", "abc")];
        var plain = AggregationParser.Parse("select count(*) group by G, H");
        for (int seed = 0; seed < 20; seed++)
        {
            var met = events.ToArray();
            new Random(seed).Shuffle(met);
            async Task<string[]> Order(bool byKey) => [.. (await new AggregationExecutor(new StubExecutor(met), 1000).ExecuteAsync(new AggregationQuery
            {
                Aggregates = plain.Aggregates, Keys = plain.Keys, TiesByKey = byKey,
            }, null, null)).Rows.Select(static r => string.Join("|", r.Key))];
            Assert.Equal(["ab|c", "abc|", "|abc", "a|bc"], await Order(byKey: false));
            Assert.Equal(["|abc", "a|bc", "ab|c", "abc|"], await Order(byKey: true));
        }
    }

    /// <summary>
    /// Groups that nothing tells apart but their keys come in one order, whatever order their rows were read in: by the keys part by
    /// part when they are one text put together, and where the keys may not tell, by the newest row of each. At one time that is an
    /// event before a span, and of two of a kind the one with the greater id, then of the greater trace.
    /// </summary>
    [Fact]
    public async Task Rows_alike_come_in_one_order_whatever_order_they_are_read_in()
    {
        var rng = new Random(3);
        (string? G, string? H)[] keys = [(null, "abc"), ("", "abc"), ("a", "bc"), ("ab", "c"), ("abc", null), ("abc", "")];
        var at   = new DateTimeOffset(2026, 8, 24, 12, 0, 0, TimeSpan.Zero);
        async Task<string> Order(bool byKey, params int[] places)
        {
            // The first two of the places are of events, the others of spans; what a group had before does not matter.
            var events = new List<LogEvent>();
            for (int i = 0; i < keys.Length; i++)
            {
                var props = new Dictionary<string, object?> { ["G"] = keys[i].G, ["H"] = keys[i].H };
                events.Add(new LogEvent
                {
                    Id = new EventId((ulong)(900 + i)), Timestamp = at.AddTicks(-1 - rng.Next(5)), Level = LogLevel.Information, MessageTemplate = "before", Properties = props,
                });
                events.Add(places[i] < 2
                    ? new LogEvent { Id = new EventId((ulong)(10 - places[i])), Timestamp = at, Level = LogLevel.Information, MessageTemplate = "evt", Properties = props }
                    : new SpanEvent().Fill(1, (ulong)(20 - places[i]), places[i] < 4 ? 50UL : 40UL, 0, (at - DateTimeOffset.UnixEpoch).Ticks * 100, 1, "op", "api", "Ok", "Server", MessagePack.MessagePackSerializer.Serialize(props)));
            }
            var shuffled = events.ToArray();
            rng.Shuffle(shuffled);
            var q      = Q("select G, H, count(* where Absent = 1) from events, spans group by G, H");
            var result = await new GroupExecutor(new StubExecutor(shuffled), 1000, 1 << 20).ExecuteAsync(
                new GroupQuery { Keys = q.Keys, Values = q.Values, Columns = q.Columns, OrderBy = q.OrderBy, Limit = q.Limit, TiesByKey = byKey }, null, null);
            return string.Join(' ', result.Rows.Select(static r => $"{r[0] ?? "null"}/{r[1] ?? "null"}"));
        }

        int[] places = [0, 1, 2, 3, 4, 5];
        for (int i = 0; i < 20; i++)
        {
            Assert.Equal("null/abc /abc a/bc ab/c abc/null abc/", await Order(byKey: true, places));
            string newestFirst = string.Join(' ', Enumerable.Range(0, 6).Select(p => keys[Array.IndexOf(places, p)]).Select(static k => $"{k.G ?? "null"}/{k.H ?? "null"}"));
            Assert.Equal(newestFirst, await Order(byKey: false, places));
            rng.Shuffle(places);
        }
    }

    /// <summary>A sum is that of its numbers to the last digit, in whatever order they are added.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task A_sum_does_not_depend_on_the_order_of_its_numbers(int seed)
    {
        var rng     = new Random(seed);
        var numbers = Enumerable.Range(0, 5_000).Select(_ => rng.NextInt64(900_000_000) / 1e6 * (rng.Next(50) == 0 ? 1e6 : 1)).ToArray();
        decimal sum = numbers.Sum(static n => (decimal)n);
        for (int order = 0; order < 5; order++)
        {
            rng.Shuffle(numbers);
            var row = Assert.Single((await RunAsync("select sum(N where has(N)), avg(N where has(N)) from events", [.. numbers.Select(static (n, i) => Event((uint)i, ("N", n)))], scan: 10_000)).Rows);
            Assert.Equal((double)sum, row[0]);
            Assert.Equal((double)(sum / numbers.Length), row[1]);
        }
    }

    [Fact]
    public async Task A_caller_may_keep_a_value_out_of_a_measurement_and_of_nothing_else()
    {
        var q      = Q("select sum(D), avg(D), min(D), max(D), count(D), first(D), list(D) from events");
        var asked  = new List<GroupValueKind>();
        var result = await new GroupExecutor(new StubExecutor([Event(1, ("D", 5L)), Event(2, ("D", 100L)), Event(3, ("D", 7L))]), 1000, 1 << 20).ExecuteAsync(
            new GroupQuery
            {
                Keys = q.Keys, Values = q.Values, Columns = q.Columns, OrderBy = q.OrderBy, Limit = q.Limit,
                Admits = (column, value) => { asked.Add(column.Kind); return value is not 100L; },
            }, null, null);
        Assert.Equal(["12|6|5|7|3|5|[5,100,7]"], Rows(result));
        Assert.Equal([GroupValueKind.Sum, GroupValueKind.Avg, GroupValueKind.Min, GroupValueKind.Max], asked.Distinct());
    }

    /// <summary>For a caller that judges a value by where it stands, which an XPath need not say.</summary>
    [Theory]
    [InlineData("//Code",             "Reply/Item/Code",    "7",                              false)]
    [InlineData("//Code/text()",      "Reply/Item/Code",    "7",                              false)]
    [InlineData("//@*",               "Reply/Item/id",      "i1",                             false)]
    [InlineData("/*/*[1]",            "Reply/Item",         "<Item id=\"i1\"><Code>7</Code></Item>", true)]
    [InlineData("//*[local-name()=''Note'']", "Reply/Note", "n",                              false)]
    [InlineData("/",                  "Reply",              null,                             true)]
    public async Task What_an_XPath_finds_comes_with_its_place(string xpath, string path, string? text, bool isMarkup)
    {
        const string document = "<Reply><Item id=\"i1\"><Code>7</Code></Item><s:Note xmlns:s=\"urn:s\">n</s:Note></Reply>";
        var q      = Q($"select first(fromXml(X, '{xpath}')) from events");
        var field  = q.Values[0].Field!;
        var result = await new GroupExecutor(new StubExecutor([Event(1, ("X", document))]), 1000, 1 << 20).ExecuteAsync(
            new GroupQuery
            {
                Keys    = [], Columns = q.Columns, Limit = 1,
                Values  = [new GroupValue
                {
                    Kind = GroupValueKind.First, Alias = "x",
                    Field = new SelectColumn { Kind = field.Kind, Property = field.Property, XPath = field.XPath, Alias = "x", WithPlace = true },
                }],
            }, null, null);
        var found = Assert.IsType<FoundInXml>(result.Rows[0][0]);
        Assert.Equal((path, text ?? document, isMarkup), (string.Join('/', found.Path), found.Text, found.IsMarkup));
    }

    private static SelectColumn WithRow(string property) =>
        new() { Kind = SelectColumnKind.Property, Property = property, Alias = property, WithRow = true };

    private static LogEvent Of(string service, LogEvent ev) => new()
    {
        Id = ev.Id, Timestamp = ev.Timestamp, Level = ev.Level, MessageTemplate = ev.MessageTemplate, Properties = ev.Properties, ServiceName = service,
    };

    /// <summary>For a caller that judges a value by the row it is of, which a table does not say.</summary>
    [Theory]
    [InlineData("first", "b@one")]
    [InlineData("last",  "10@two")]
    [InlineData("list",  "b@one,a@two,9@one,10@two")]
    [InlineData("min",   "9")]                          // a number made of those of the group is of no row
    [InlineData("max",   "10")]
    [InlineData("sum",   "19")]
    [InlineData("count", "4")]
    public async Task A_value_comes_with_the_row_it_is_of(string pick, string expected)
    {
        LogEvent[] events = [Of("one", Event(1, ("V", "b"))), Of("two", Event(2, ("V", "a"))), Of("one", Event(3, ("V", 9L))), Of("two", Event(4, ("V", 10L)))];
        var q      = Q($"select {pick}(V), first(@t) from events");
        var result = await new GroupExecutor(new StubExecutor(events), 1000, 1 << 20).ExecuteAsync(
            new GroupQuery
            {
                Keys   = [], Columns = q.Columns, Limit = 1,
                Values = [new GroupValue { Kind = q.Values[0].Kind, Alias = "x", Field = WithRow("V") }, q.Values[1]],
            }, null, null);
        static string Said(object? cell) => cell is FromRow row ? $"{Text(row.Value)}@{row.Service}" : Text(cell);
        object? cell = result.Rows[0][0];
        Assert.Equal(expected, cell is object?[] list ? string.Join(",", list.Select(Said)) : Said(cell));
    }

    [Fact]
    public async Task The_least_text_is_of_a_row_as_a_number_is_not()
    {
        LogEvent[] events = [Of("one", Event(1, ("V", "b"))), Of("two", Event(2, ("V", "a"))), Of("one", Event(3, ("V", "c")))];
        foreach (var (kind, text, service) in new[] { (GroupValueKind.Min, "a", "two"), (GroupValueKind.Max, "c", "one") })
        {
            var result = await new GroupExecutor(new StubExecutor(events), 1000, 1 << 20).ExecuteAsync(
                new GroupQuery { Keys = [], Columns = [new GroupColumn(false, 0)], Limit = 1, Values = [new GroupValue { Kind = kind, Alias = "x", Field = WithRow("V") }] }, null, null);
            Assert.Equal(new FromRow(text, false, service), result.Rows[0][0]);
        }
    }

    /// <summary>Rows with one value of a key are two groups where the caller shows it in two ways, and one where it does not.</summary>
    [Fact]
    public async Task Rows_a_caller_tells_apart_are_no_one_group()
    {
        LogEvent[] events =
        [
            Of("one", Event(1, ("G", "a"), ("H", 1L))), Of("two", Event(2, ("G", "a"), ("H", 1L))), Of("one", Event(3, ("G", "a"), ("H", 1L))),
            Of("two", Event(4, ("G", "b"), ("H", 1L))), Of("one", Event(5, ("H", 1L))), Of("two", Event(6, ("H", 1L))),
        ];
        var plain  = Q("select G, H, count(* where H = 1) from events group by G, H");
        var asked  = new List<string>();
        var result = await new GroupExecutor(new StubExecutor(events), 1000, 1 << 20).ExecuteAsync(
            new GroupQuery
            {
                Keys = [WithRow("G"), plain.Keys[1]], Values = plain.Values, Columns = plain.Columns,
                Apart = (key, text, _, service) =>
                {
                    asked.Add(key.Property + text);
                    return key.Property == "G" && text == "a" && service == "two" ? "apart" : null;
                },
            }, null, null);
        Assert.Equal(["a@one|1|2", "a@two|1|1", "b@two|1|1", "null|1|2"],
            result.Rows.Select(r => string.Join("|", r.Select(c => c is FromRow row ? $"{row.Value}@{row.Service}" : Text(c)))).Order(StringComparer.Ordinal));
        Assert.Equal(["Ga", "Gb", "H1"], asked.Distinct().Order(StringComparer.Ordinal));   // of a row without the key there is nothing to ask
    }

    [Fact]
    public async Task Events_a_caller_tells_apart_are_no_one_group_of_a_plain_aggregation()
    {
        string far = new('x', 700);   // more than the first buffer of a key holds
        LogEvent[] events =
        [
            Of("one", Event(1, ("G", "a"), ("H", 1L))), Of("two", Event(2, ("G", "a"), ("H", 1L))), Of("one", Event(3, ("G", "a"), ("H", 1L))),
            Of("two", Event(4, ("G", "b"), ("H", 1L))), Of("one", Event(5, ("H", 1L))), Of("two", Event(6, ("H", 1L))),
        ];
        var plain = AggregationParser.Parse("select G, count(*), H group by G, H");
        var asked = new List<string>();
        AggregationQuery Asking(Func<GroupKeySpec, string, string?, string?>? apart) => new() { Aggregates = plain.Aggregates, Keys = plain.Keys, Apart = apart };
        var telling = Asking((key, text, service) =>
        {
            asked.Add(key.Property + text);
            return key.Property == "G" && text == "a" && service == "two" ? far : null;
        });

        var result = await new AggregationExecutor(new StubExecutor(events), 1000).ExecuteAsync(telling, null, null);
        Assert.Equal(["a|1@one|2", "a|1@two|1", "b|1@two|1", "null|1@one|2"],
            result.Rows.Select(static r => $"{r.Key[0] ?? "null"}|{r.Key[1]}@{r.Service}|{r.Values[0]}").Order(StringComparer.Ordinal));
        Assert.Equal(["Ga", "Gb", "H1"], asked.Distinct().Order(StringComparer.Ordinal));

        // Two keys that are each told apart by nothing are not told apart by which of them it is.
        var either = await new AggregationExecutor(new StubExecutor([Of("one", Event(1, ("G", "a"), ("H", "a"))), Of("two", Event(2, ("G", "a"), ("H", "a")))]), 1000)
            .ExecuteAsync(Asking(static (key, _, service) => (key.Property == "G") == (service == "one") ? "form" : null), null, null);
        Assert.Equal(2, either.GroupsFound);

        // A table says of each key which event it is of, and of a query that tells nothing apart it says none.
        var table = await new StatementExecutor(new StubExecutor(events)).ExecuteAsync(
            QueryStatement.Of(telling, [new GroupColumn(true, 0), new GroupColumn(false, 0), new GroupColumn(true, 1)]), null, null);
        Assert.Equal(["a@one|2|1@one", "a@two|1|1@two", "b@two|1|1@two", "null|2|1@one"],
            table.Rows.Select(static r => string.Join("|", r.Select(static c => c is FromRow row ? $"{row.Value}@{row.Service}" : Text(c)))).Order(StringComparer.Ordinal));
        table = await new StatementExecutor(new StubExecutor(events)).ExecuteAsync(
            QueryStatement.Of(Asking(null), [new GroupColumn(true, 0), new GroupColumn(false, 0), new GroupColumn(true, 1)]), null, null);
        Assert.Equal(["a|3|1", "b|1|1", "null|2|1"], table.Rows.Select(static r => string.Join("|", r.Select(Text))).Order(StringComparer.Ordinal));
        Assert.All((await new AggregationExecutor(new StubExecutor(events), 1000).ExecuteAsync(Asking(null), null, null)).Rows, static r => Assert.Null(r.Service));
    }

    /// <summary>
    /// What tells keys apart is asked of a key and the service of its row, once for each two of them, however many rows have
    /// them; and no key and service are taken for another two, whatever either is called.
    /// </summary>
    [Fact]
    public async Task What_tells_keys_apart_is_asked_once_of_a_key_and_a_service()
    {
        (string? Service, string? Key)[] rows =
            [("bc", "a"), ("c", "ab"), ("", "abc"), (null, "abc"), ("abc", ""), ("abc", null), ("c", "a"), ("\u0002c", "a"), ("c", "a\u0002"), ("\0", "a"), ("", "a\0"), ("abc", "\u0002"), ("", "\0\0"), ("abc", "\0\0"), (new string('s', 300), "a")];
        var events = Enumerable.Range(0, 3 * rows.Length).Select(i => rows[i % rows.Length] switch
        {
            (null, { } key)        => Event((uint)i, ("G", key)),
            ({ } service, { } key) => Of(service, Event((uint)i, ("G", key))),
            var (service, _)       => Of(service!, Event((uint)i)),
        }).ToArray();

        var plain  = AggregationParser.Parse("select count(*) group by G limit 100");
        var asked  = new List<(string, string?)>();
        var result = await new AggregationExecutor(new StubExecutor(events), 1000).ExecuteAsync(
            new AggregationQuery
            {
                Aggregates = plain.Aggregates, Keys = plain.Keys, Limit = plain.Limit,
                Apart = (_, text, service) => { asked.Add((text, service)); return service is null ? "no service" : "of " + service; },
            }, null, null);

        Assert.Equal(rows.Select(static r => (r.Service, r.Key, (double?)3)).ToHashSet(), result.Rows.Select(static r => (r.Service, r.Key[0], r.Values[0])).ToHashSet());
        Assert.Equal(rows.Length, result.GroupsFound);
        Assert.Equal(rows.Where(static r => r.Key is not null).Select(static r => (r.Key!, r.Service)).ToHashSet(), asked.ToHashSet());
        Assert.Equal(rows.Length - 1, asked.Count);   // of a row without the key there is nothing to ask
    }

    /// <summary>
    /// A value may hold any character, one that stands for a border or for no value elsewhere in a query too: keys are the
    /// same group when each of their parts is the same, and not when they read the same one after the other.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Keys_are_one_group_only_when_each_part_is_the_same(bool toldApart)
    {
        string?[] parts = [null, "", "\0", "\0\0", "\u0001", "\u0002", "\0\u0002", "\u0001\u0001", "\u0001\u0002", "\u0002\u0001", "a", "a\u0001", "\u0001a", "a\u0001a", "a\u0002", "\u0002a", "\0\u0002a"];
        string    many  = new('a', 65_534);      // with its length in two characters, 65 536: a length is more than one of them
        (string? G, string? H)[] pairs = [.. from g in parts from h in parts select (g, h), ("", many + "\0\u0001"), ("\0\u0001" + many, ""), ("a\0\u0001b", "c"), ("a", "b\0\u0001c")];
        var events = Enumerable.Range(0, 2 * pairs.Length).Select(i =>
        {
            var (g, h) = pairs[i % pairs.Length];
            var fields = new List<(string, object?)>();
            if (g is not null) fields.Add(("G", g));
            if (h is not null) fields.Add(("H", h));
            return Of("one", Event((uint)i, [.. fields]));
        }).ToArray();

        var plain  = AggregationParser.Parse("select count(*) group by G, H limit 1000");
        var result = await new AggregationExecutor(new StubExecutor(events), 10_000).ExecuteAsync(
            toldApart ? new AggregationQuery { Aggregates = plain.Aggregates, Keys = plain.Keys, Limit = plain.Limit, Apart = static (_, text, _) => text } : plain, null, null);

        Assert.Equal(pairs.Length, result.GroupsFound);
        Assert.Equal(pairs.ToHashSet(), result.Rows.Select(static r => (r.Key[0], r.Key[1])).ToHashSet());
        Assert.All(result.Rows, static r => Assert.Equal(2, r.Values[0]));

        // A table that takes more than numbers has the same groups.
        var q       = Q("select G, H, count(* where not has(Missing)) from events group by G, H limit 1000");
        var grouped = await new GroupExecutor(new StubExecutor(events), 10_000, 1 << 26).ExecuteAsync(new GroupQuery
        {
            Keys = q.Keys, Values = q.Values, Columns = q.Columns, Limit = q.Limit, Apart = toldApart ? static (_, text, _, _) => text : null,
        }, null, null);
        Assert.Equal(pairs.Length, grouped.GroupsFound);
        Assert.Equal(pairs.ToHashSet(), grouped.Rows.Select(static r => ((string?)r[0], (string?)r[1])).ToHashSet());
        Assert.All(grouped.Rows, static r => Assert.Equal(2L, r[2]));
    }

    /// <summary>Of keys past what is remembered each row is asked again, and the table is the same.</summary>
    [Fact]
    public async Task Keys_too_long_to_remember_are_asked_about_again()
    {
        string[] keys = [.. Enumerable.Range(0, 4).Select(static i => new string((char)('a' + i), 700_000))];
        var events = Enumerable.Range(0, 16).Select(i => Of(i % 8 < 4 ? "one" : "two", Event((uint)i, ("G", keys[i % 4])))).ToArray();

        var plain  = AggregationParser.Parse("select count(*) group by G");
        int asked  = 0;
        var result = await new AggregationExecutor(new StubExecutor(events), 1000).ExecuteAsync(
            new AggregationQuery { Aggregates = plain.Aggregates, Keys = plain.Keys, Apart = (_, text, service) => { asked++; return text[0] == 'a' ? service : null; } }, null, null);

        Assert.Equal(["a@one|2", "a@two|2", "b|4", "c|4", "d|4"],
            result.Rows.Select(static r => $"{r.Key[0]![0]}{(r.Key[0]![0] == 'a' ? "@" + r.Service : "")}|{r.Values[0]}").Order(StringComparer.Ordinal));
        Assert.InRange(asked, 9, 15);   // eight pairs, two of which are remembered: neither all of them nor none
    }

    /// <summary>
    /// The cap is on groups, not on what is asked: past it a key that would be a group of its own is in none, and one that is
    /// told apart by nothing is still counted into the group another service made.
    /// </summary>
    [Fact]
    public async Task Past_the_cap_on_groups_a_key_of_another_service_is_counted_where_its_group_is()
    {
        var events = Enumerable.Range(0, AggregationParser.MaxGroups).Select(static i => Of("one", Event((uint)i, ("G", (long)i)))).ToList();
        for (uint i = 0; i < 2; i++)
            events.AddRange([Of("two", Event(20_000 + i, ("G", 7L))), Of("two", Event(20_100 + i, ("G", 8L))), Of("one", Event(20_200 + i, ("G", -1L)))]);

        var plain  = AggregationParser.Parse("select count(*) group by G limit 3");
        int asked  = 0;
        var result = await new AggregationExecutor(new StubExecutor([.. events]), 100_000).ExecuteAsync(
            new AggregationQuery { Aggregates = plain.Aggregates, Keys = plain.Keys, Limit = 3, Apart = (_, text, service) => { asked++; return text == "8" ? service : null; } }, null, null);

        Assert.Equal(AggregationParser.MaxGroups, result.GroupsFound);
        Assert.Contains("distinct groups", result.PartialReason);
        Assert.Equal(["7|3"], result.Rows.Where(static r => r.Values[0] > 1).Select(static r => $"{r.Key[0]}|{r.Values[0]}"));
        Assert.Equal(events.Count, result.Scanned);
        Assert.Equal(AggregationParser.MaxGroups + 3, asked);   // of a key that is in no group once, too
    }

    [Fact]
    public async Task A_key_that_is_a_level_is_ordered_by_severity() =>
        Assert.Equal(["Information|2", "Error|3"], Rows(await RunAsync("select @l, count(*) from events group by @l order by @l", Three)));

    [Theory]
    [InlineData("select G, first(A) from events group by G order by H",       "'H' at pos 51 is not a column of this table")]
    [InlineData("select G, first(A) from events group by G order by first(B)", "'first(B)' at pos 51 is not a column")]
    [InlineData("select G, first(A) from events",                             "neither an aggregate nor a property the query groups by. first(…)")]
    [InlineData("select first() from events",                                 "first() needs a property to work on")]
    [InlineData("select first(where A = 1) from events",                      "first() needs a property to work on")]
    [InlineData("select first(A where ) from events",                         "'where' inside first() needs a filter")]
    [InlineData("select first(A where B = ) from events",                     "")]
    [InlineData("select first(A where B = 1 from events",                     "")]
    [InlineData("select first(A where B in (select B where C = 1)) from events", "needs a query of its own")]
    [InlineData("select first(A * 2) from events",                            "")]
    [InlineData("select median(A) from events",                               "Expected count, sum, min, max or avg")]
    public void A_malformed_query_says_what_is_wrong(string text, string expected) =>
        Assert.Contains(expected, Assert.Throws<FormatException>(() => AggregationParser.ParseStatement(text)).Message);

    [Theory]
    [InlineData("select first(A) from events group by G")]
    [InlineData("select count(* where A = 1) group by G")]
    [InlineData("select count(*) group by G order by G")]
    [InlineData("select count(*) group by fromJson(P).a")]
    public void What_only_the_console_answers_is_refused_elsewhere_by_name(string text)
    {
        Assert.Contains("GET /api/query", Assert.Throws<FormatException>(() => AggregationParser.Parse(text)).Message);
        Assert.Contains("GET /api/query", Assert.Throws<FormatException>(() => AggregationParser.TryParse(text, out _)).Message);
    }

    [Fact]
    public void A_plain_aggregation_stays_one() =>
        Assert.NotNull(AggregationParser.ParseStatement("select @service, count(*), sum(A) from events group by @service").Aggregation);

    /// <summary>The narrower road has the least and the greatest of numbers alone, and a table has them of texts and times too.</summary>
    [Fact]
    public void One_with_a_least_or_a_greatest_is_a_table_of_groups()
    {
        const string Text = "select @service, count(*), max(A) from events group by @service";
        Assert.NotNull(AggregationParser.ParseStatement(Text).Groups);
        Assert.Equal(2, AggregationParser.Parse(Text).Aggregates.Count);   // an alert's and a chart's, as before
    }

    // ── What is missing is said ───────────────────────────────────────────────

    [Fact]
    public async Task A_long_list_shows_its_first_values_and_says_so()
    {
        var events = Enumerable.Range(1, GroupExecutor.MaxListed + 20).Select(i => Event((uint)i, ("V", (long)i))).ToList();
        foreach (var order in new[] { events, Enumerable.Reverse(events).ToList() })
        {
            var result = await RunAsync("select list(V) from events", order);
            Assert.Equal(Enumerable.Range(1, GroupExecutor.MaxListed).Select(i => (object)(long)i), (object?[])result.Rows[0][0]!);
            Assert.Contains("first 100 values", result.PartialReason);
        }
        Assert.False((await RunAsync("select list(V) from events", events[..GroupExecutor.MaxListed])).Partial);
    }

    [Fact]
    public async Task Budgets_and_time_are_reported()
    {
        string big = new('x', 2000);
        var events = Enumerable.Range(1, 50).Select(i => Event((uint)i, ("G", "g" + i), ("V", big))).ToList();

        Assert.Contains("more than 10 events matched", (await RunAsync("select first(V) from events group by G", events, scan: 10)).PartialReason);
        Assert.Null((await RunAsync("select first(V) from events group by G", events, scan: 50)).PartialReason);

        var full = await RunAsync("select first(V) from events group by G", events, bytes: 50_000);
        Assert.Contains("the groups take more than", full.PartialReason);
        Assert.InRange(full.GroupsFound, 5, 20);

        // A value that comes with its row is measured as itself, and what says the row beside it.
        var q    = Q("select first(V) from events group by G");
        var rows = await new GroupExecutor(new StubExecutor(events), 1000, 50_000).ExecuteAsync(
            new GroupQuery { Keys = q.Keys, Columns = q.Columns, Values = [new GroupValue { Kind = GroupValueKind.First, Alias = "x", Field = WithRow("V") }] }, null, null);
        Assert.InRange(rows.GroupsFound, 5, full.GroupsFound);

        var late = await new GroupExecutor(new StubExecutor(events, cancel: true))
            .ExecuteAsync(Q("select first(V) from events group by G"), null, null);
        Assert.Contains("ran out of time", late.PartialReason);
        Assert.Equal(50, late.Rows.Count);
    }

    [Fact]
    public async Task A_value_replaced_by_an_earlier_one_gives_its_memory_back()
    {
        // Newest first, `first` takes every event's value in turn and keeps one.
        string big = new('x', 2000);
        var events = Enumerable.Range(1, 200).Reverse().Select(i => Event((uint)i, ("V", i + big))).ToList();
        var result = await RunAsync("select first(V) from events", events, bytes: 20_000);
        Assert.False(result.Partial);
        Assert.StartsWith("1x", (string)result.Rows[0][0]!);
    }

    [Fact]
    public async Task A_value_that_falls_off_a_list_gives_its_memory_back()
    {
        // Newest first, every event past the hundredth takes the place of the last one listed.
        var events = Enumerable.Range(1, 900).Reverse().Select(i => Event((uint)i, ("V", (long)i))).ToList();
        var result = await RunAsync("select list(V), count(*) from events", events, bytes: 20_000);
        Assert.Equal(Enumerable.Range(1, GroupExecutor.MaxListed).Select(static i => (object)(long)i), (object?[])result.Rows[0][0]!);
        Assert.Equal(900L, result.Rows[0][1]);
        Assert.Contains("first 100 values", result.PartialReason);
    }
}
