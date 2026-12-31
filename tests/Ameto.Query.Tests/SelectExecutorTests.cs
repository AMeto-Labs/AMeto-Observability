using System.Runtime.CompilerServices;
using System.Text.Json;
using Ameto.Core;
using Ameto.Query.Filtering;

namespace Ameto.Query.Tests;

/// <summary>
/// The table a query of fields answers with: its values, its order, and what it says when rows are
/// missing. Driven through a stub scan, as the branches that matter are ones a corpus rarely reaches.
/// </summary>
public sealed class SelectExecutorTests
{
    /// <summary>The scan's contract: filtered, in the order asked for, never more than <c>Count</c>.</summary>
    private sealed class StubExecutor(IReadOnlyList<LogEvent> events, int cancelAfter = int.MaxValue) : IQueryExecutor
    {
        public int Read { get; private set; }

        public async IAsyncEnumerable<LogEvent> ExecuteAsync(
            QueryRequest request, [EnumeratorCancellation] CancellationToken ct = default)
        {
            var filter  = CompiledFilter.Compile(request.Filter);
            var ordered = request.Direction == QueryDirection.Forward
                ? events.OrderBy(e => e.Timestamp) : events.OrderByDescending(e => e.Timestamp);
            int count = 0;
            foreach (var ev in ordered)
            {
                if (count >= request.Count) yield break;
                if (!filter.Matches(ev)) continue;
                if (Read == cancelAfter) throw new OperationCanceledException();
                Read++;
                yield return ev;
                count++;
                await Task.Yield();
            }
        }
    }

    private static LogEvent Event(uint seq, params (string Key, object? Value)[] props) => new()
    {
        Id              = new EventId(0u, seq),
        Timestamp       = new DateTimeOffset(2026, 8, 24, 12, 0, 0, TimeSpan.Zero).AddSeconds(seq),
        Level           = LogLevel.Information,
        MessageTemplate = "evt " + seq,
        ServiceName     = "gateway",
        Properties      = props.ToDictionary(p => p.Key, p => p.Value),
    };

    private static SelectQuery Q(string text) => AggregationParser.ParseStatement(text).Rows!;

    private static Task<SelectResult> RunAsync(
        string query, IReadOnlyList<LogEvent> events, int scan = 1000, long bytes = 1 << 20) =>
        new SelectExecutor(new StubExecutor(events), scan, bytes).ExecuteAsync(Q(query), null, null);

    private static string Text(object? cell) => cell switch
    {
        null             => "null",
        JsonElement json => json.GetRawText(),
        _                => Convert.ToString(cell, System.Globalization.CultureInfo.InvariantCulture)!,
    };

    private static string[] Column(SelectResult result, int column = 0) => [.. result.Rows.Select(r => Text(r[column]))];

    // ── What the budget counts ────────────────────────────────────────────────

    private static LogEvent[] Big(int count, Func<int, string> text) =>
        [.. Enumerable.Range(1, count).Select(i => Event((uint)i, ("N", (long)i), ("Big", text(i))))];

    [Fact]
    public async Task The_text_the_rows_are_ordered_by_counts_whether_it_is_shown_or_not()
    {
        var events = Big(100, static i => i.ToString("d4") + new string('x', 1000));

        var hidden = await RunAsync("select N from events order by Big", events, bytes: 50_000);
        Assert.Contains("the rows take more than", hidden.PartialReason);
        Assert.Equal(Enumerable.Range(1, hidden.Rows.Count).Select(static i => i.ToString()), Column(hidden));
        Assert.InRange(hidden.Rows.Count, 10, 25);

        // The column and the key are one string, and counted once.
        var shown = await RunAsync("select Big from events order by Big", events, bytes: 50_000);
        Assert.InRange(shown.Rows.Count, hidden.Rows.Count - 1, hidden.Rows.Count + 1);
        var star = await RunAsync("select * from events order by Big", events, bytes: 50_000);
        Assert.InRange(star.Rows.Count, hidden.Rows.Count - 5, hidden.Rows.Count + 5);
    }

    /// <summary>What a row takes beside its values: it is what bounds how many of them a list of short ones has.</summary>
    [Fact]
    public async Task A_row_takes_so_much_beside_its_values()
    {
        var events = Big(101, static _ => new string('x', 100));
        foreach (var (text, one) in new[]
        {
            ("select Big from events limit 100",              64 + 8 + 224),
            ("select Big, N from events limit 100",           64 + 16 + 224 + 24),
            ("select Big from events order by N limit 100",   64 + 8 + 224 + 48),
        })
        {
            var whole = await RunAsync(text, events, bytes: 100 * one);
            Assert.Equal((100, null), (whole.Rows.Count, whole.PartialReason));
            var cut = await RunAsync(text, events, bytes: 100 * one - 1);
            Assert.Equal(99, cut.Rows.Count);
            Assert.Contains("the rows take more than", cut.PartialReason);
        }
    }

    /// <summary>A copy of a piece of JSON keeps a record of each token, and an array of ones is all tokens.</summary>
    [Fact]
    public async Task A_piece_of_a_document_counts_with_its_tokens()
    {
        string array  = "{\"a\":[" + string.Join(",", Enumerable.Repeat("1", 1000)) + "]}";   // 2 KB of text, 12 KB of tokens
        var    events = Big(100, _ => array);
        var    result = await RunAsync("select fromJson(Big).a from events", events, bytes: 140_000);
        Assert.InRange(result.Rows.Count, 7, 10);
        Assert.Contains("the rows take more than", result.PartialReason);

        // A comma inside a text is no token.
        string words = "{\"a\":{\"t\":\"" + new string(',', 2000) + "\"}}";
        result = await RunAsync("select fromJson(Big).a from events", Big(100, _ => words), bytes: 140_000);
        Assert.InRange(result.Rows.Count, 50, 70);
    }

    // ── Values ────────────────────────────────────────────────────────────────

    private const string Reply =
        "<Reply><ErrorCode>00</ErrorCode><Limits><Min>10.00</Min><Max>50.00</Max></Limits><Item id=\"7\"/><Item id=\"8\"/></Reply>";

    [Theory]
    [InlineData("fromXml(Body, '/Reply/ErrorCode')",        "00")]
    [InlineData("fromXml(Body, '/Reply/Item/@id')",         "7")]
    [InlineData("fromXml(Body, 'count(/Reply/Item)')",      "2")]
    [InlineData("fromXml(Body, '/Reply/Limits')",           "<Limits><Min>10.00</Min><Max>50.00</Max></Limits>")]
    [InlineData("fromXml(Body, '/Reply/Missing')",          "null")]
    [InlineData("fromXml(NotXml, '/Reply')",                "null")]
    [InlineData("fromXml(Absent, '/Reply')",                "null")]
    [InlineData("fromJson(Payload).order.id",               "42")]
    [InlineData("fromJson(Payload).order.price",            "10.50")]
    [InlineData("fromJson(Payload).order.items",            "[ {\"sku\":\"a\"} , {\"sku\":\"b\"} ]")]
    [InlineData("fromJson(Payload).order.items[1].sku",     "b")]
    [InlineData("fromJson(Payload).order.paid",             "True")]
    [InlineData("fromJson(Payload).order.note",             "null")]
    [InlineData("fromJson(Payload).order.missing",          "null")]
    [InlineData("fromJson(NotXml).a",                       "null")]
    [InlineData("fromJson(Broken).a",                       "null")]
    [InlineData("['1'].Order.Amount",                       "10.000000")]
    [InlineData("@service",                                 "gateway")]
    [InlineData("@l",                                       "Information")]
    [InlineData("@id",                                      "3")]
    public async Task A_field_has_the_value_a_predicate_reads(string field, string expected)
    {
        var ev = Event(3,
            ("Body",    Reply),
            ("NotXml",  "plain words"),
            ("Broken",  "{\"a\":"),
            ("Payload", "{\"order\":{\"id\":42,\"price\":10.50,\"paid\":true,\"note\":null,\"items\":[ {\"sku\":\"a\"} , {\"sku\":\"b\"} ]}}"),
            ("1",       new Dictionary<string, object?> { ["Order"] = new Dictionary<string, object?> { ["Amount"] = "10.000000" } }));

        var result = await RunAsync($"select {field} from events", [ev]);

        Assert.Equal(expected, Assert.Single(Column(result)));
        Assert.False(result.Partial);
    }

    /// <summary>
    /// A body kept as it came may start with a line break or a byte order mark. It is the same document, for a column and for
    /// a filter alike.
    /// </summary>
    [Theory]
    [InlineData("\n{\"a\":13}",                                        "fromJson(Body).a")]
    [InlineData(" \t\r\n {\"a\":13}",                                 "fromJson(Body).a")]
    [InlineData("\r\n<?xml version=\"1.0\"?>\n<R><Code>13</Code></R>", "fromXml(Body, '/R/Code')")]
    [InlineData("\uFEFF<?xml version=\"1.0\"?><R><Code>13</Code></R>",  "fromXml(Body, '/R/Code')")]
    [InlineData("\n<R><Code>13</Code></R>",                            "fromXml(Body, '/R/Code')")]
    public async Task A_document_may_have_white_space_before_it(string body, string field)
    {
        var ev = Event(1, ("Body", body));

        Assert.Equal("13", Assert.Single(Column(await RunAsync($"select {field} from events", [ev]))));
        Assert.True(CompiledFilter.Compile($"{field} = 13").Matches(ev));
    }

    [Theory]
    [InlineData("")]
    [InlineData(" \n ")]
    [InlineData("\uFEFF")]
    public async Task White_space_alone_is_no_document(string body)
    {
        var ev = Event(1, ("Body", body));

        Assert.Equal(["null"], Column(await RunAsync("select fromJson(Body).a from events", [ev])));
        Assert.Equal(["null"], Column(await RunAsync("select fromXml(Body, '/R') from events", [ev])));
        Assert.False(CompiledFilter.Compile("fromJson(Body).a = 13").Matches(ev));
    }

    [Fact]
    public async Task Several_columns_read_one_document_and_several_events_their_own()
    {
        var events = Enumerable.Range(1, 3).Select(i => Event((uint)i,
            ("P", $"{{\"a\":{i},\"b\":\"b{i}\"}}"), ("X", $"<r><a>{i}</a><b>b{i}</b></r>"))).ToList();

        var result = await RunAsync(
            "select fromJson(P).a, fromJson(P).b, fromXml(X, '/r/a'), fromXml(X, '/r/b') from events order by @t", events);

        Assert.Equal(["1|b1|1|b1", "2|b2|2|b2", "3|b3|3|b3"], result.Rows.Select(r => string.Join("|", r.Select(Text))));
    }

    [Fact]
    public async Task An_array_of_documents_answers_with_the_first_that_has_the_place()
    {
        var ev = Event(1, ("P", new object[] { "words", "{\"b\":1}", "{\"a\":2}", "{\"a\":3}" }));
        Assert.Equal("2", Assert.Single(Column(await RunAsync("select fromJson(P).a from events", [ev]))));
    }

    [Fact]
    public async Task Cells_outlive_the_event_they_were_read_from()
    {
        // The documents are pooled and go back with the next event: a cell that pointed into one
        // would show another row's text, or throw.
        var events = Enumerable.Range(0, 50).Select(i => Event((uint)i, ("P", $"{{\"o\":{{\"n\":{i}}}}}"))).ToList();
        var result = await RunAsync("select fromJson(P).o from events order by @t", events);
        Assert.Equal(Enumerable.Range(0, 50).Select(i => $"{{\"n\":{i}}}"), Column(result));
    }

    // ── select * ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task A_star_has_a_column_for_every_property_its_rows_have()
    {
        var result = await RunAsync("select * from events order by @t",
            [Event(1, ("A", 1L)), Event(2, ("B", "b"), ("A", 2L)), Event(3)]);

        Assert.Equal(["@t", "@l", "@service", "@mt", "A", "B"], result.Columns);
        Assert.Equal(["1", "2", "null"], Column(result, 4));
        Assert.Equal(["null", "b", "null"], Column(result, 5));
        Assert.All(result.Rows, r => Assert.Equal(result.Columns.Count, r.Length));
    }

    [Fact]
    public async Task A_star_counts_the_properties_it_leaves_out()
    {
        var props  = Enumerable.Range(0, SelectExecutor.MaxStarProperties + 3).Select(i => ("P" + i, (object?)(long)i)).ToArray();
        var result = await RunAsync("from events", [Event(1, props), Event(2, props)]);

        Assert.Equal(4 + SelectExecutor.MaxStarProperties, result.Columns.Count);
        Assert.Equal(3, result.OmittedColumns);
    }

    // ── Order ─────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("",                  "5,4,3")]
    [InlineData("order by @t desc",  "5,4,3")]
    [InlineData("order by @t",       "1,2,3")]
    [InlineData("order by Timestamp asc", "1,2,3")]
    public async Task By_time_the_scan_stops_at_the_limit(string order, string expected)
    {
        var stub   = new StubExecutor([.. Enumerable.Range(1, 5).Select(i => Event((uint)i, ("N", (long)i)))]);
        var result = await new SelectExecutor(stub).ExecuteAsync(Q($"select N from events {order} limit 3"), null, null);

        Assert.Equal(expected, string.Join(",", Column(result)));
        Assert.Equal(3, result.Scanned);
        Assert.True(result.More);
        Assert.False(result.Partial);
        Assert.Equal(4, stub.Read);      // the one past the limit is what says there are more
    }

    [Fact]
    public async Task A_window_with_no_more_rows_than_the_limit_says_so()
    {
        var result = await RunAsync("select @t from events limit 3", [Event(1), Event(2), Event(3)]);
        Assert.False(result.More);
    }

    [Theory]
    [InlineData("order by V",      "-1|2|9.50|10.000000|abc|Zed|null")]
    [InlineData("order by V desc", "Zed|abc|10.000000|9.50|2|-1|null")]
    public async Task Numbers_are_ordered_as_numbers_however_they_were_logged(string order, string expected)
    {
        object?[] values = ["10.000000", null, "Zed", 2L, "9.50", "abc", -1d];
        var events = values.Select((v, i) => Event((uint)i, ("V", v))).ToList();

        Assert.Equal(expected, string.Join("|", Column(await RunAsync($"select V from events {order}", events))));
    }

    [Fact]
    public async Task Integers_past_what_a_double_holds_keep_their_order()
    {
        long[] ids = [9007199254740993, 9007199254740992, 9007199254740995, 9007199254740994];
        var events = ids.Select((v, i) => Event((uint)i, ("V", (object?)v))).ToList();
        Assert.Equal(ids.Order().Select(v => v.ToString()), Column(await RunAsync("select V from events order by V", events)));
    }

    [Fact]
    public async Task Levels_are_ordered_by_severity()
    {
        LogLevel[] levels = [LogLevel.Error, LogLevel.Debug, LogLevel.Fatal, LogLevel.Information, LogLevel.Warning];
        var events = levels.Select((l, i) => new LogEvent
        {
            Id = new EventId(0u, (uint)i), Timestamp = DateTimeOffset.UnixEpoch.AddSeconds(i), Level = l, MessageTemplate = "m",
        }).ToList();
        Assert.Equal(["Fatal", "Error", "Warning", "Information", "Debug"],
                     Column(await RunAsync("select @l from events order by @l desc", events)));
    }

    [Fact]
    public async Task The_first_rows_are_those_of_a_full_sort_whatever_the_limit()
    {
        var random = new Random(7);
        var events = Enumerable.Range(0, 400)
            .Select(i => Event((uint)i, ("A", (long)random.Next(12)), ("B", "b" + random.Next(5)), ("N", (long)i))).ToList();
        string[] full = Column(await RunAsync("select N from events order by A desc, B limit 1000", events));

        // Ties go to the newer event: the order the scan delivers in.
        var expected = events.OrderByDescending(e => (long)e.Properties!["A"]!)
            .ThenBy(e => (string)e.Properties!["B"]!, StringComparer.Ordinal).ThenByDescending(e => e.Timestamp)
            .Select(e => e.Properties!["N"]!.ToString());
        Assert.Equal(expected, full);

        foreach (int limit in new[] { 1, 2, 17, 399 })
        {
            var some = await RunAsync($"select N from events order by A desc, B limit {limit}", events);
            Assert.Equal(full.Take(limit), Column(some));
            Assert.Equal((400L, true, false), (some.Scanned, some.More, some.Partial));
        }
    }

    // ── What is missing is said ───────────────────────────────────────────────

    [Fact]
    public async Task A_sort_that_could_not_read_every_match_is_partial()
    {
        var events = Enumerable.Range(0, 30).Select(i => Event((uint)i, ("N", (long)i))).ToList();

        var cut = await RunAsync("select N from events order by N limit 2", events, scan: 10);
        Assert.Equal(["20", "21"], Column(cut));
        Assert.Contains("more than 10 events matched", cut.PartialReason);

        var exact = await RunAsync("select N from events order by N limit 2", events[..10], scan: 10);
        Assert.False(exact.Partial);
    }

    [Theory]
    [InlineData("")]
    [InlineData("order by N")]
    public async Task Rows_past_the_memory_budget_are_left_off_the_end(string order)
    {
        string big = new('x', 1000);     // about 2 KB a row
        var events = Enumerable.Range(0, 40).Select(i => Event((uint)i, ("N", (long)i), ("Big", big))).ToList();

        var full = await RunAsync($"select N, Big from events {order}", events);
        var cut  = await RunAsync($"select N, Big from events {order}", events, bytes: 20_000);

        Assert.False(full.Partial);
        Assert.InRange(cut.Rows.Count, 5, 10);
        Assert.Equal(Column(full).Take(cut.Rows.Count), Column(cut));
        Assert.Contains("take more than", cut.PartialReason);
        Assert.True(cut.More);
    }

    [Fact]
    public async Task A_small_row_does_not_slip_in_past_a_large_one_that_was_left_off()
    {
        // Newest first the scan meets 1..5 big, then 6 small. 6 fits, and shown it would stand right
        // after a gap nobody can see.
        string big = new('x', 4000);
        var events = Enumerable.Range(1, 6)
            .Select(i => Event((uint)(100 - i), ("N", (long)i), ("Big", i == 6 ? "s" : big))).ToList();

        var cut = await RunAsync("select N, Big from events order by N", events, bytes: 20_000);

        Assert.Equal(["1", "2"], Column(cut));
        Assert.True(cut.Partial);
    }

    [Fact]
    public async Task One_row_larger_than_the_budget_is_still_shown()
    {
        var result = await RunAsync("select Big from events", [Event(1, ("Big", new string('x', 9000)))], bytes: 1000);
        Assert.Single(result.Rows);
        Assert.False(result.Partial);
    }

    [Theory]
    [InlineData("", "ran out of time")]
    [InlineData("order by N", "only 4 events were put in order")]
    public async Task A_query_out_of_time_answers_with_what_it_read(string order, string reason)
    {
        var events = Enumerable.Range(0, 9).Select(i => Event((uint)i, ("N", (long)i))).ToList();
        var result = await new SelectExecutor(new StubExecutor(events, cancelAfter: 4))
            .ExecuteAsync(Q($"select N from events {order}"), null, null);

        Assert.Equal(4, result.Rows.Count);
        Assert.Contains(reason, result.PartialReason);
    }
}
