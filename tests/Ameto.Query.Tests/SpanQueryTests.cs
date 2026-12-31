using System.Buffers;
using System.Runtime.CompilerServices;
using MessagePack;
using Ameto.Core;
using Ameto.Query.Filtering;

namespace Ameto.Query.Tests;

/// <summary>
/// <c>from spans</c> and <c>from events, spans</c>: the fields of a span, one table of the two sources, and subqueries from one
/// into the other. The stores are lists; what the trace store makes of a filter is tested where it is read.
/// </summary>
public sealed class SpanQueryTests
{
    private static readonly DateTimeOffset Noon = new(2026, 8, 24, 12, 0, 0, TimeSpan.Zero);

    // ── The two sources ───────────────────────────────────────────────────────

    private sealed class Events(IReadOnlyList<LogEvent> events) : IQueryExecutor
    {
        public int Scans { get; private set; }

        public async IAsyncEnumerable<LogEvent> ExecuteAsync(QueryRequest request, [EnumeratorCancellation] CancellationToken ct = default)
        {
            Scans++;
            var filter = request.Prepared as CompiledFilter ?? CompiledFilter.Compile(request.Filter);
            var found  = events.Where(filter.Matches).OrderByDescending(static e => e.Timestamp);
            foreach (var ev in (request.Direction == QueryDirection.Forward ? found.Reverse() : found).Take(request.Count))
            {
                if (ct.IsCancellationRequested) yield break;
                yield return ev;
                await Task.Yield();
            }
        }
    }

    /// <summary>Hands over no more of a span than it has to: of its attributes those the filter, and then the reader, said they look at.</summary>
    private sealed class Spans(IReadOnlyList<SpanEvent> spans, string? lacks = null) : ISpanSource
    {
        public int Scans { get; private set; }

        public async IAsyncEnumerable<SpanEvent> ScanAsync(
            CompiledFilter filter, IReadOnlyCollection<string>? reads, DateTimeOffset? fromUtc, DateTimeOffset? toUtc, int count,
            SpanScanReport report, [EnumeratorCancellation] CancellationToken ct)
        {
            Scans++;
            if (lacks is not null) report.Lacks(lacks);
            foreach (var span in spans.Where(s => filter.Matches(NarrowedSpan.To(s, filter.PropertiesRead))).OrderByDescending(static s => s.Timestamp).Take(count))
            {
                if (ct.IsCancellationRequested) yield break;
                yield return NarrowedSpan.To(span, reads);
                await Task.Yield();
            }
        }
    }

    private static LogEvent Event(int second, ulong trace, LogLevel level, params (string Key, object? Value)[] props) => new()
    {
        Id              = new EventId(0u, (uint)second),
        Timestamp       = Noon.AddSeconds(second),
        Level           = level,
        MessageTemplate = "Handled {Url}",
        TraceIdLo       = trace,
        ServiceName     = "gate",
        Properties      = props.ToDictionary(static p => p.Key, static p => p.Value),
    };

    private static SpanEvent Span(
        double second, ulong trace, string name, double ms, string status = "Unset", ulong id = 0, ulong parent = 0,
        string service = "shop", string kind = "Server", params (string Key, object Value)[] attributes)
    {
        var buffer = new ArrayBufferWriter<byte>();
        var w      = new MessagePackWriter(buffer);
        w.WriteMapHeader(attributes.Length);
        foreach (var (key, value) in attributes)
        {
            w.Write(key);
            switch (value)
            {
                case string s: w.Write(s); break;
                case int n:    w.Write(n); break;
                case double d: w.Write(d); break;
                case bool b:   w.Write(b); break;
                default:       throw new ArgumentException(key);
            }
        }
        w.Flush();
        return new SpanEvent().Fill(
            0, trace, id == 0 ? (ulong)(second * 1000) + trace : id, parent, (Noon.AddSeconds(second) - DateTimeOffset.UnixEpoch).Ticks * 100,
            (long)Math.Round(ms * 1e6), name, service, status, kind, buffer.WrittenMemory);
    }

    /// <summary>Three traces: a slow one that failed, a fast one, and one whose events nobody sent.</summary>
    private static readonly SpanEvent[] AllSpans =
    [
        Span(1.0, 1, "POST /orders", 1500,  "Error", 11, attributes: [("http.route", "/orders"), ("http.status_code", 500)]),
        Span(1.1, 1, "INSERT",       1200.5, id: 12, parent: 11, kind: "Client", attributes: [("db.system", "postgresql")]),
        Span(3.0, 2, "GET /orders",  12.25, "Ok", 21, attributes: [("http.route", "/orders"), ("http.status_code", 200)]),
        Span(5.0, 3, "GET /health",  0.5,   id: 31, service: "", attributes: [("http.route", "/health")]),
    ];

    private static readonly LogEvent[] AllEvents =
    [
        Event(1, 1, LogLevel.Information, ("Url", "/orders"), ("Body", "{\"sum\":10}"), ("Elapsed", 1500L)),
        Event(2, 1, LogLevel.Error,       ("Reason", "timeout")),
        Event(3, 2, LogLevel.Information, ("Url", "/orders"), ("Body", "{\"sum\":20}"), ("Elapsed", 12L)),
        Event(4, 0, LogLevel.Error,       ("Reason", "disk")),
    ];

    private static Task<QueryTable> RunAsync(string text, SpanEvent[]? spans = null, CancellationToken ct = default) =>
        new StatementExecutor(new Events(AllEvents), spans: new Spans(spans ?? AllSpans)).ExecuteAsync(AggregationParser.ParseStatement(text), null, null, ct);

    private static string[] Rows(QueryTable table) => [.. table.Rows.Select(static row => string.Join("|", row.Select(Text)))];

    private static string Text(object? cell) => cell switch
    {
        null           => "null",
        object?[] list => "[" + string.Join(",", list.Select(Text)) + "]",
        _              => Convert.ToString(cell, System.Globalization.CultureInfo.InvariantCulture)!,
    };

    private static string Error(string text) => Assert.Throws<FormatException>(() => AggregationParser.ParseStatement(text)).Message;

    private static string T(ulong trace) => $"{0:x16}{trace:x16}";

    // ── The fields of a span ──────────────────────────────────────────────────

    [Fact]
    public async Task A_span_has_its_fields_and_its_attributes()
    {
        var table = await RunAsync("select @t, @tr, @sp, @parent, @service, @name, @duration, @status, @kind, http.route, http.status_code, db.system from spans");
        Assert.Equal(
        [
            $"2026-08-24T12:00:05.0000000+00:00|{T(3)}|000000000000001f|null|null|GET /health|0.5|Unset|Server|/health|null|null",
            $"2026-08-24T12:00:03.0000000+00:00|{T(2)}|0000000000000015|null|shop|GET /orders|12.25|Ok|Server|/orders|200|null",
            $"2026-08-24T12:00:01.1000000+00:00|{T(1)}|000000000000000c|000000000000000b|shop|INSERT|1200.5|Unset|Client|null|null|postgresql",
            $"2026-08-24T12:00:01.0000000+00:00|{T(1)}|000000000000000b|null|shop|POST /orders|1500|Error|Server|/orders|500|null",
        ], Rows(table));
        Assert.Null(table.PartialReason);
    }

    [Theory]
    [InlineData("@status = 'Error'",                         "POST /orders")]
    [InlineData("@status = 'error'",                         "POST /orders")]
    [InlineData("@status != 'Unset'",                        "GET /orders,POST /orders")]
    [InlineData("@status in ['Ok', 'Error']",                "GET /orders,POST /orders")]
    [InlineData("@duration > 1000",                          "INSERT,POST /orders")]
    [InlineData("@duration >= 12.25 and @duration < 1500",   "GET /orders,INSERT")]
    [InlineData("@duration = 0.5",                           "GET /health")]
    [InlineData("round(@duration, 0) = 1201",                "INSERT")]
    [InlineData("@name = 'insert'",                          "INSERT")]
    [InlineData("@name like 'GET %'",                        "GET /health,GET /orders")]
    [InlineData("startsWith(@name, 'POST')",                 "POST /orders")]
    [InlineData("ci_contains(@name, 'orders')",              "GET /orders,POST /orders")]
    [InlineData("length(@name) = 6",                         "INSERT")]
    [InlineData("regexMatch(@name, '^(GET|POST) /o')",       "GET /orders,POST /orders")]
    [InlineData("@kind = 'Client'",                          "INSERT")]
    [InlineData("@parent = null",                            "GET /health,GET /orders,POST /orders")]
    [InlineData("@parent is not null",                       "INSERT")]
    [InlineData("@parent = '000000000000000b'",              "INSERT")]
    [InlineData("has(@parent)",                              "INSERT")]
    [InlineData("has(@name) and not has(@service)",          "GET /health")]
    [InlineData("@service = 'shop' and @duration < 100",     "GET /orders")]
    [InlineData("@sp = '000000000000000b'",                  "POST /orders")]
    [InlineData("@tr = '00000000000000000000000000000001'",  "INSERT,POST /orders")]
    [InlineData("@t < '2026-08-24T12:00:01.05Z'",            "POST /orders")]
    [InlineData("http.status_code >= 500",                   "POST /orders")]
    [InlineData("http.route = '/orders'",                    "GET /orders,POST /orders")]
    [InlineData("['http.route'] = '/health'",                "GET /health")]
    [InlineData("@Properties['http.route'] = '/health'",     "GET /health")]
    [InlineData("has(db.system)",                            "INSERT")]
    [InlineData("health",                                    "GET /health")]          // plain words are looked for in the name
    [InlineData("insert and @duration > 1",                  "INSERT")]
    [InlineData("Error",                                     "")]                     // one that is a level of events too
    [InlineData("not (@status = 'Error') and orders",        "GET /orders")]
    public async Task A_filter_asks_a_span_as_it_does_an_event(string filter, string names)
    {
        var table = await RunAsync($"select @name from spans where {filter}");
        Assert.Equal(names.Length == 0 ? [] : names.Split(','), Rows(table));
    }

    [Theory]
    [InlineData("select @l from spans",                              "@l at pos 7 is a field of the events, and a span has no level")]
    [InlineData("select Level from spans",                           "Level at pos 7 is a field of the events")]
    [InlineData("select @name, @mt from spans",                      "@mt at pos 14 is a field of the events, and a span has no message")]
    [InlineData("select @x.message from spans",                      "has no exception")]
    [InlineData("select @id from spans",                             "goes by its @sp")]
    [InlineData("select @nme from spans",                            "@nme at pos 7 is no field of a span, which has @t")]
    [InlineData("select @Name from spans",                           "is no field of a span")]
    [InlineData("select @Properties['@name'] from spans",            "is the span's own field: write @name alone")]
    [InlineData("select fromJson(@mt).a from spans",                 "has no message")]
    [InlineData("select fromXml(@mt, '/a') from spans",              "has no message")]
    [InlineData("select @name from spans where @l = 'Error'",        "has no level: its @status is")]
    [InlineData("from spans where has(@x)",                          "has no exception")]
    [InlineData("from spans where @l",                               "has no level")]
    [InlineData("from spans where timeout and @l = 'Error'",         "has no level")]
    [InlineData("select count(*) from spans group by @l",            "has no level")]
    [InlineData("select max(@l) from spans",                         "has no level")]
    [InlineData("select count(where @l = 'Error') from spans",       "has no level")]
    [InlineData("select @name from spans order by @l",               "has no level")]
    [InlineData("select @tr from events where @tr in (select @tr from spans where @l = 'Error')", "has no level")]
    [InlineData("select @tr from events where @tr in (select @id from spans where @name = 'a')",  "goes by its @sp")]
    [InlineData("select @tr from spans where @tr in (select @tr where @l = 'Error')",             "has no level")]   // the inner reads what the outer does
    public void A_field_a_span_does_not_have_is_refused_by_name(string text, string expected) =>
        Assert.Contains(expected, Error(text));

    [Theory]
    [InlineData("select @tr from spans where @tr in (select @tr from events where @l = 'Error') and @status = 'Ok'")]
    [InlineData("select @tr from events where @tr in (select @tr from spans where @status = 'Error') and @l = 'Error'")]
    [InlineData("select @l, @status from events, spans where @l = 'Error' or @status = 'Error'")]
    [InlineData("select @name from events")]
    public void And_is_read_where_the_source_has_it(string text) => AggregationParser.ParseStatement(text);

    // ── What a query reads ────────────────────────────────────────────────────

    [Theory]
    [InlineData("select @t from events",                                                             QuerySource.Events, QuerySource.Events)]
    [InlineData("select @t",                                                                         QuerySource.Events, QuerySource.Events)]
    [InlineData("select count(*) from events",                                                       QuerySource.Events, QuerySource.Events)]
    [InlineData("select count(*) from events where @tr in (select @tr from spans where @name = 'a')", QuerySource.Events, QuerySource.Events | QuerySource.Spans)]
    [InlineData("select @t from Spans",                                                              QuerySource.Spans,  QuerySource.Spans)]
    [InlineData("from spans",                                                                        QuerySource.Spans,  QuerySource.Spans)]
    [InlineData("from spans where @tr in (select @tr from events where @l = 'Error')",               QuerySource.Spans,  QuerySource.Events | QuerySource.Spans)]
    [InlineData("from spans where A in (select A from spans where B in (select B from events where C = 1))", QuerySource.Spans, QuerySource.Events | QuerySource.Spans)]
    [InlineData("select @t from events, spans",                                                      QuerySource.Events | QuerySource.Spans, QuerySource.Events | QuerySource.Spans)]
    [InlineData("select count(*) from spans, stream group by @tr",                                   QuerySource.Events | QuerySource.Spans, QuerySource.Events | QuerySource.Spans)]
    [InlineData("select first(@name) from spans group by @tr",                                       QuerySource.Spans,  QuerySource.Spans)]
    public void A_query_says_what_it_reads(string text, QuerySource source, QuerySource reads)
    {
        var statement = AggregationParser.ParseStatement(text);
        Assert.Equal((source, reads), (statement.Source, statement.Reads));
    }

    [Theory]
    [InlineData("select @t from",                   "'from' needs a source after it: events or spans")]
    [InlineData("select @t from events,",           "',' needs a source after it")]
    [InlineData("select @t from events, logs",      "Unknown source 'logs' at pos 23")]
    [InlineData("select @t from events, metrics",   "'metrics' at pos 23 cannot be queried yet")]
    [InlineData("select @t from events spans",      "spans")]
    public void A_wrong_source_is_named(string text, string expected) => Assert.Contains(expected, Error(text));

    [Theory]
    [InlineData("from spans where @name = 'a'",                     "a filter here is asked of the events alone")]
    [InlineData("from events, spans where A = 1",                   "'events, spans' at pos 5: a filter here is asked of the events alone")]
    [InlineData("select count(*) from spans",                       "An aggregation here is of the events alone")]
    [InlineData("select p95(Elapsed) from events",                  "a percentile")]
    public void Where_only_a_filter_is_taken_the_page_that_answers_is_named(string text, string expected)
    {
        string said = Assert.Throws<FormatException>(() => { if (!AggregationParser.TryParse(text, out _)) CompiledFilter.Compile(text); }).Message;
        Assert.Contains(expected, said);
        Assert.Contains("GET /api/query", said);
    }

    [Theory]
    [InlineData("from where did it come")]
    [InlineData("from spans")]
    [InlineData("from events, spans")]
    [InlineData("from spans to traces")]
    [InlineData("from events, where timeout")]
    [InlineData("from events, spans, where timeout")]
    [InlineData("from spans,")]
    public void Ordinary_words_stay_a_search(string text) => CompiledFilter.Compile(text);

    // ── One table of the two ──────────────────────────────────────────────────

    [Fact]
    public async Task Two_sources_are_one_table_newest_first()
    {
        var table = await RunAsync("select @t, @l, @name, @service from events, spans");
        Assert.Equal(
        [
            "2026-08-24T12:00:05.0000000+00:00|null|GET /health|null",
            "2026-08-24T12:00:04.0000000+00:00|Error|null|gate",
            "2026-08-24T12:00:03.0000000+00:00|Information|null|gate",
            "2026-08-24T12:00:03.0000000+00:00|null|GET /orders|shop",
            "2026-08-24T12:00:02.0000000+00:00|Error|null|gate",
            "2026-08-24T12:00:01.1000000+00:00|null|INSERT|shop",
            "2026-08-24T12:00:01.0000000+00:00|Information|null|gate",
            "2026-08-24T12:00:01.0000000+00:00|null|POST /orders|shop",
        ], Rows(table));

        Assert.Equal(Rows(table)[..3], Rows(await RunAsync("select @t, @l, @name, @service from events, spans limit 3")));
        Assert.True((await RunAsync("select @t from events, spans limit 7")).More);
        Assert.False((await RunAsync("select @t from events, spans limit 8")).More);
    }

    [Fact]
    public async Task A_row_for_a_trace_has_values_of_both()
    {
        var table = await RunAsync(
            "select @tr, max(@duration) as ms, first(Body where has(Url)) as request, count(where @l = 'Error') as errors, count(*) as rows " +
            "from events, spans where @tr in (select @tr from spans where @duration > 10) group by @tr order by ms desc");
        Assert.Equal([$"{T(1)}|1500|{{\"sum\":10}}|1|4", $"{T(2)}|12.25|{{\"sum\":20}}|0|2"], Rows(table));
    }

    [Theory]
    // The level is not a field of a span: a test of one is of a value that is not there.
    [InlineData("@l = 'Error'",        2)]
    [InlineData("@l != 'Error'",       6)]
    [InlineData("not @l = 'Error'",    6)]
    [InlineData("@l = null",           4)]
    [InlineData("has(@l)",             4)]
    [InlineData("@mt = 'INSERT'",      0)]
    [InlineData("has(@mt)",            4)]
    [InlineData("@id != null",         4)]
    // However the text of a value is looked into.
    [InlineData("@l like '%o%'",             4)]
    [InlineData("@l like 'Info%'",           2)]
    [InlineData("startsWith(@l, 'Info')",    2)]
    [InlineData("contains(@l, 'nfo')",       2)]
    [InlineData("endsWith(@l, 'tion')",      2)]
    [InlineData("@l in ['Information']",     2)]
    [InlineData("@l not like 'Info%'",       6)]
    [InlineData("@mt like '%INS%'",          0)]
    [InlineData("startsWith(@mt, 'INS')",    0)]
    [InlineData("contains(@mt, 'NSE')",      0)]
    [InlineData("endsWith(@mt, 'ERT')",      0)]
    [InlineData("regexMatch(@mt, 'INSERT')", 0)]
    [InlineData("length(@mt) > 0",           4)]
    [InlineData("@id like '%1%'",            1)]
    [InlineData("@x like '%'",               0)]
    [InlineData("@x.exists = false",         4)]
    [InlineData("@name like 'INS%'",         1)]
    [InlineData("contains(@service, 'sho')", 3)]
    [InlineData("has(@name)",          4)]
    [InlineData("@duration = null",    4)]
    [InlineData("@service = 'gate' or @kind = 'Client'", 5)]
    public async Task What_a_source_does_not_have_is_absent_there(string filter, long rows) =>
        Assert.Equal($"{rows}", Assert.Single(Rows(await RunAsync($"select count(*), first(@t) from events, spans where {filter}"))).Split('|')[0]);

    [Fact]
    public async Task Everything_of_a_span_is_its_fields_and_attributes()
    {
        var spans = await RunAsync("from spans where @name = 'INSERT'");
        Assert.Equal(["@t", "@service", "@name", "@duration", "@status", "@kind", "@tr", "@sp", "@parent", "db.system"], spans.Columns.Select(static c => c.Name));

        // A column no row has a value for is left out, but for those every span is known by.
        var bare = await RunAsync("select * from spans", [Span(1, 0, "a", 1, service: "", kind: "Server")]);
        Assert.Equal(["@t", "@service", "@name", "@duration", "@status", "@kind", "@sp"], bare.Columns.Select(static c => c.Name));

        var both = await RunAsync("from events, spans where @tr = '00000000000000000000000000000001'");
        Assert.Equal(["@t", "@service", "@l", "@mt", "@name", "@duration", "@status", "@kind", "@tr", "@sp", "@parent"], both.Columns.Take(11).Select(static c => c.Name));
        Assert.Equal(4, both.Rows.Count);

        var events = await RunAsync("from events, spans where Reason = 'disk'");
        Assert.Equal(["@t", "@service", "@l", "@mt", "Reason"], events.Columns.Select(static c => c.Name));
    }

    [Fact]
    public async Task A_span_without_a_name_has_none() =>
        Assert.Equal(["2|1"], Rows(await RunAsync("select count(*), count(@name) from spans", [Span(1, 1, "", 1), Span(2, 1, "a", 1)])));

    /// <summary>A level is a word of its own in a search of the events, and spans have none.</summary>
    [Fact]
    public async Task A_word_that_is_a_level_is_looked_for_in_the_name() =>
        Assert.Equal(["on error"], Rows(await RunAsync("select @name from spans where error", [Span(1, 1, "on error", 1), Span(2, 1, "b", 1, "Error")])));

    /// <summary>A scan asks about every span through one row.</summary>
    [Fact]
    public void A_row_filled_again_keeps_nothing_of_the_last()
    {
        var row = Span(1, 1, "a", 1, attributes: [("A", 1), ("B", 2)]);
        Assert.Equal(2, row.Properties!.Count);     // decoded, and kept

        var next = Span(2, 2, "b", 2, attributes: [("A", 3)]);
        row.Fill(0, 2, 7, 0, 0, 5, "b", "", "Ok", "Client", next.RawProperties);
        Assert.Equal((3L, null), (Convert.ToInt64(FilterEvaluator.ReadProperty(row, "A")), FilterEvaluator.ReadProperty(row, "B")));
        Assert.Single(row.Properties!);
        Assert.Equal(("b", null, "Ok"), (row.MessageTemplate, row.ServiceName, row.Status));
    }

    // ── From one source into the other ────────────────────────────────────────

    [Theory]
    [InlineData("select Reason from events where @tr in (select @tr from spans where @status = 'Error') and has(Reason)",     "timeout")]
    [InlineData("select @name from spans where @tr in (select @tr from events where @l = 'Error')",                           "INSERT,POST /orders")]
    [InlineData("select @name from spans where @tr in (select @tr from events where @l = 'Fatal')",                           "")]
    [InlineData("select @name from spans where @sp in (select @parent from spans where @kind = 'Client')",                    "POST /orders")]
    [InlineData("select @name from spans where http.route in (select Url where @duration > 1000)",                            "")]
    [InlineData("select @name from spans where http.route in (select http.route where @duration > 1000)",                     "GET /orders,POST /orders")]
    [InlineData("select @name from spans where http.route in (select Url from events where Elapsed > 1000)",                  "GET /orders,POST /orders")]
    [InlineData("select @name from spans where @tr not in (select @tr from events where has(Url))",                           "GET /health")]
    [InlineData("select Elapsed from events where @tr in (select @tr from events, spans where @status = 'Ok' or Reason = 'timeout') and has(Url)", "12,1500")]
    public async Task A_subquery_reads_the_source_it_names(string text, string values) =>
        Assert.Equal(values.Length == 0 ? [] : values.Split(','), Rows(await RunAsync(text)));

    // ── Order ─────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("order by @t",                     "POST /orders,INSERT,GET /orders,GET /health")]
    [InlineData("order by @t desc",                "GET /health,GET /orders,INSERT,POST /orders")]
    [InlineData("order by @duration",              "GET /health,GET /orders,INSERT,POST /orders")]
    [InlineData("order by @duration desc limit 2", "POST /orders,INSERT")]
    [InlineData("order by @status, @t limit 2",    "POST /orders,GET /orders")]
    [InlineData("order by @t limit 1",             "POST /orders")]
    public async Task Spans_are_put_in_order(string order, string names) =>
        Assert.Equal(names.Split(','), Rows(await RunAsync("select @name from spans " + order)));

    [Fact]
    public async Task And_so_are_both_sources_oldest_first()
    {
        string[] newest = Rows(await RunAsync("select @t from events, spans")), oldest = Rows(await RunAsync("select @t from events, spans order by @t"));
        Assert.Equal(8, oldest.Length);
        Assert.Equal(newest.Reverse(), oldest);
        Assert.Equal(oldest[..3], Rows(await RunAsync("select @t from events, spans order by @t limit 3")));
    }

    // ── What is not all there ─────────────────────────────────────────────────

    [Theory]
    [InlineData("select @name from spans")]
    [InlineData("select @name from spans order by @duration")]
    [InlineData("select count(*) from spans")]
    [InlineData("select count(*), first(@name) from events, spans")]
    [InlineData("select Url from events where @tr in (select @tr from spans where @duration > 10)")]
    public async Task What_the_store_could_not_read_makes_the_answer_partial(string text)
    {
        var table = await new StatementExecutor(new Events(AllEvents), spans: new Spans(AllSpans, "a file of the traces could not be read"))
            .ExecuteAsync(AggregationParser.ParseStatement(text), null, null);
        Assert.Equal("a file of the traces could not be read", table.PartialReason);
        Assert.NotEmpty(table.Rows);
    }

    [Fact]
    public async Task One_source_out_of_time_does_not_leave_the_other_to_pass_for_the_whole()
    {
        // The spans end at the cancellation, after the newest; the events would go on.
        using var time = new CancellationTokenSource();
        var table = await new StatementExecutor(new Endless(AllEvents), spans: new Expiring(AllSpans, time))
            .ExecuteAsync(AggregationParser.ParseStatement("select @t from events, spans"), null, null, time.Token);
        Assert.Contains("ran out of time", table.PartialReason);
        Assert.Single(table.Rows);
    }

    private sealed class Endless(IReadOnlyList<LogEvent> events) : IQueryExecutor
    {
        public async IAsyncEnumerable<LogEvent> ExecuteAsync(QueryRequest request, [EnumeratorCancellation] CancellationToken ct = default)
        {
            foreach (var ev in events.OrderByDescending(static e => e.Timestamp)) { yield return ev; await Task.Yield(); }
        }
    }

    private sealed class Expiring(IReadOnlyList<SpanEvent> spans, CancellationTokenSource time) : ISpanSource
    {
        public async IAsyncEnumerable<SpanEvent> ScanAsync(
            CompiledFilter filter, IReadOnlyCollection<string>? reads, DateTimeOffset? fromUtc, DateTimeOffset? toUtc, int count,
            SpanScanReport report, [EnumeratorCancellation] CancellationToken ct)
        {
            yield return spans[^1];
            await time.CancelAsync();
        }
    }

    [Fact]
    public async Task Of_nothing_no_source_is_asked()
    {
        var events = new Events(AllEvents);
        var spans  = new Spans(AllSpans);
        var table  = await new StatementExecutor(events, spans: spans).ExecuteAsync(
            AggregationParser.ParseStatement("select @t from events, spans where @tr in (select @tr from spans where @name = 'none')"), null, null);
        Assert.Empty(table.Rows);
        Assert.Equal((0, 1), (events.Scans, spans.Scans));
    }

    // ── Percentiles ───────────────────────────────────────────────────────────

    [Fact]
    public async Task Percentiles_are_columns_of_a_group()
    {
        SpanEvent[] spans = [.. Enumerable.Range(1, 40).Select(static i => Span(i, 1, i <= 20 ? "a" : "b", i, i % 10 == 0 ? "Error" : "Ok"))];
        var table = await RunAsync(
            "select @name, count(*) as calls, p50(@duration), p90(@duration), p95(@duration) as p95, p99(@duration), " +
            "p50(@duration where @status = 'Ok') as ok, count(where @status = 'Error') as errors " +
            "from spans group by @name order by p95 desc", spans);
        Assert.Equal(["b|20|30|38|39|40|29|2", "a|20|10|18|19|20|9|2"], Rows(table));
        Assert.Equal(["@name", "calls", "p50(@duration)", "p90(@duration)", "p95", "p99(@duration)", "ok", "errors"], table.Columns.Select(static c => c.Name));
    }

    [Theory]
    [InlineData("p50(Elapsed)",                         "12")]
    [InlineData("p99(Elapsed)",                         "1500")]
    [InlineData("p95(Reason)",                          "null")]     // a text that is no number is not one
    [InlineData("p95(fromJson(Body).sum)",              "20")]
    [InlineData("P95(Elapsed where Elapsed < 100)",     "12")]
    [InlineData("p95(Missing)",                         "null")]
    public async Task Percentiles_are_of_the_numbers_of_events_too(string column, string expected) =>
        Assert.Equal([expected], Rows(await RunAsync($"select {column} from events")));

    [Fact]
    public async Task Percentiles_are_of_numbers_that_can_be_put_in_order()
    {
        SpanEvent[] spans = [.. new[] { 1, 2, double.NaN, double.PositiveInfinity, double.NegativeInfinity }.Select(static (v, i) => Span(i, 1, "a", 1, attributes: [("v", v)]))];
        Assert.Equal(["1|2|5"], Rows(await RunAsync("select p50(v), p99(v), count(v) from spans", spans)));
    }

    [Theory]
    [InlineData("select p95(*) from events",      "p95")]
    [InlineData("select p95() from events",       "p95")]
    [InlineData("select p75(Elapsed) from events", "p50, p90, p95 and p99 are percentiles")]
    public void A_wrong_percentile_is_named(string text, string expected) => Assert.Contains(expected, Error(text));

    [Fact]
    public async Task Percentiles_are_kept_within_the_bound_on_memory()
    {
        // Every group has numbers of its own, from a microsecond to a week.
        SpanEvent[] spans = [.. Enumerable.Range(0, 60_000).Select(static i => Span(i / 100.0, 1, "n" + i % 200, Math.Exp(i / 200 % 300 / 15.0)))];
        var query  = AggregationParser.ParseStatement("select @name, p95(@duration) from spans group by @name limit 200").Groups!;
        var scan   = await FilterScan.PrepareAsync(new Events([]), null, null, null, default, source: QuerySource.Spans, spans: new Spans(spans));

        var small = await new GroupExecutor(scan, 1_000_000, 500_000).ExecuteAsync(query, null, null);
        Assert.True(small.Partial);
        var whole = await new GroupExecutor(scan, 1_000_000, 64 << 20).ExecuteAsync(query, null, null);
        Assert.False(whole.Partial);
        Assert.Equal(200, whole.Rows.Count);
    }
}
