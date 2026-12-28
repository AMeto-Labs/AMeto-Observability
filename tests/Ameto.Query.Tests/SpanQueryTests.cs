using System.Buffers;
using System.Runtime.CompilerServices;
using MessagePack;
using Ameto.Core;
using Ameto.Query.Filtering;
using Ameto.Testing;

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

    /// <summary>
    /// Shows a table its spans as a store of many files does: in no order, and through one row that is filled again for each, its
    /// bytes written over.
    /// </summary>
    /// <param name="after">How many it shows before <paramref name="time"/> is over; it ends there without a word.</param>
    private sealed class Shown(IReadOnlyList<SpanEvent> spans, string? lacks = null, int seed = 7, CancellationTokenSource? time = null, int after = 0) : ISpanSource
    {
        public int Folds { get; private set; }
        public int Rows  { get; private set; }

        public IAsyncEnumerable<SpanEvent> ScanAsync(
            CompiledFilter filter, IReadOnlyCollection<string>? reads, DateTimeOffset? fromUtc, DateTimeOffset? toUtc, int count,
            SpanScanReport report, CancellationToken ct) => new Spans(spans, lacks).ScanAsync(filter, reads, fromUtc, toUtc, count, report, ct);

        public async ValueTask FoldAsync(
            CompiledFilter filter, IReadOnlyCollection<string>? reads, DateTimeOffset? fromUtc, DateTimeOffset? toUtc,
            Func<SpanEvent, bool> take, SpanScanReport report, CancellationToken ct)
        {
            Folds++;
            var found = new List<SpanEvent>();
            await foreach (var span in ScanAsync(filter, reads, fromUtc, toUtc, int.MaxValue, report, default)) found.Add(span);
            SpanEvent[] order = [.. found];
            new Random(seed).Shuffle(order);

            var row   = new SpanEvent();
            var bytes = new byte[Math.Max(4096, order.Length == 0 ? 0 : order.Max(static s => s.RawProperties.Length))];
            foreach (var span in order)
            {
                if (ct.IsCancellationRequested) return;
                Array.Clear(bytes);
                span.RawProperties.CopyTo(bytes);
                row.Fill(
                    span.TraceIdHi, span.TraceIdLo, span.SpanId, span.ParentSpanId, (span.Timestamp - DateTimeOffset.UnixEpoch).Ticks * 100,
                    span.DurationNanos, span.MessageTemplate, span.ServiceName ?? "", span.Status, span.Kind, bytes.AsMemory(0, span.RawProperties.Length));
                Rows++;
                if (!take(row)) return;
                if (Rows == after) time?.Cancel();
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

    /// <summary>The table, which is one and the same whether its spans are found newest first or shown in no order.</summary>
    private static async Task<QueryTable> RunAsync(string text, SpanEvent[]? spans = null, string? lacks = null, int seed = 7)
    {
        var statement = AggregationParser.ParseStatement(text);
        var table     = await RunAsync(statement, new Spans(spans ?? AllSpans, lacks));
        var shown     = await RunAsync(statement, new Shown(spans ?? AllSpans, lacks, seed));
        Assert.Equal(Rows(table), Rows(shown));
        Assert.Equal((table.PartialReason, table.More, table.Scanned), (shown.PartialReason, shown.More, shown.Scanned));
        return table;
    }

    private static Task<QueryTable> RunAsync(QueryStatement statement, ISpanSource spans, CancellationToken ct = default) =>
        new StatementExecutor(new Events(AllEvents), spans: spans).ExecuteAsync(statement, null, null, ct);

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
    [InlineData("@duration = '12.25'",                       "GET /orders")]
    [InlineData("@duration > http.status_code",              "POST /orders")]
    [InlineData("@duration <> http.status_code",             "GET /health,GET /orders,INSERT,POST /orders")]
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
    [InlineData("http.status_code = '500'",                  "POST /orders")]
    [InlineData("http.status_code in [200, 201]",            "GET /orders")]
    [InlineData("db.system in ['mssql', 'PostgreSQL']",      "INSERT")]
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
        var table = await RunAsync(text, lacks: "a file of the traces could not be read");
        Assert.Equal("a file of the traces could not be read", table.PartialReason);
        Assert.NotEmpty(table.Rows);
    }

    // ── In whatever order the spans are shown ─────────────────────────────────

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task A_table_does_not_depend_on_the_order_its_spans_are_shown_in(int seed)
    {
        var rng = new Random(seed);
        // Few instants for many spans, an id that spans of three traces have, some of them at one instant, numbers no double has exactly, and values of
        // every kind under one name.
        SpanEvent[] spans = [.. Enumerable.Range(0, 400).Select(i => Span(
            rng.Next(2) == 0 ? i / 3 % 40 : rng.Next(40), (ulong)(i % 30) + 1, "n" + rng.Next(6), rng.Next(1, 900_000_000) / 1e6, new[] { "Unset", "Ok", "Error" }[rng.Next(3)], id: (ulong)(i / 3) + 1,
            parent: (ulong)rng.Next(3), service: new[] { "shop", "gate", "" }[rng.Next(3)], attributes:
            [
                ("http.route", "/" + rng.Next(5)),
                ("v", new object[] { rng.Next(50), rng.Next(50) + 0.1, "" + rng.Next(50), "text" + rng.Next(5), rng.Next(2) == 0 }[rng.Next(5)]),
                ("nought", new[] { 0.0, -0.0 }[rng.Next(2)]),
                .. rng.Next(3) == 0 ? [] : new (string, object)[] { ("n", rng.Next(1000)) },
                .. rng.Next(3) == 0 ? [] : new (string, object)[] { ("left", new string('x', rng.Next(4))) },
                .. rng.Next(3) == 0 ? [] : new (string, object)[] { ("right", new string('x', rng.Next(4))) },
            ]))];

        foreach (string text in new[]
        {
            "select count(*) from spans",
            "select @service, count(*), p95(@duration), max(@duration), min(@duration), sum(@duration), avg(n) from spans group by @service",
            "select @name, p50(n), p90(v), min(v), max(v), sum(v), count(v) from spans group by @name order by p50(n) desc",
            "select v, count(*) from spans group by v limit 200",
            "select http.route, n, count(*) from spans where n < 100 group by http.route, n limit 500",
            "select @tr, first(@name), last(@name), first(v where @status = 'Error'), last(@sp) from spans group by @tr limit 100",
            "select @status, list(@sp where n > 900) as slow from spans group by @status",
            "select sum(@duration), avg(@duration), sum(v), avg(v), sum(n), p50(nought), max(nought) from spans",
            "select @service, p90(nought), min(nought) from spans where n < 200 group by @service",
            "select left, right, count(*) from spans where n < 400 group by left, right limit 100",
            "select count(*), left, right, @parent from spans group by left, right, @parent order by left limit 100",
            "select count(left), count(right), count(@parent), count(n where right != null) from spans where has(left) or @parent = null",
            "select @service, count(where @duration > 450), count(where v = 'text1') from spans group by @service order by @service",
            "select @name, @sp, v, n from spans order by v limit 50",
            "select * from spans order by n desc, @t limit 30",
            "select @sp from spans order by @duration desc, @name limit 400",
            "select @t, @sp from spans order by @t limit 100",
        })
            for (int order = 0; order < 4; order++) Assert.NotEmpty((await RunAsync(text, spans, seed: rng.Next())).Rows);
    }

    /// <summary>Spans of two traces may have the same id, and some have none. What a table picks among those of one instant is not by the order they are shown in.</summary>
    [Theory]
    [InlineData("select first(@name), last(@name), list(@name) from spans", "a|b|[a,b]")]
    [InlineData("select @name from spans order by @kind",                   "b;a")]
    [InlineData("select @name from spans order by @kind limit 1",           "b")]
    public async Task Two_spans_of_one_instant_and_one_id_stand_in_one_order(string text, string rows)
    {
        SpanEvent a = Span(1, 1, "a", 1, id: 7), b = Span(1, 2, "b", 2, id: 7);
        for (int seed = 0; seed < 4; seed++)
        {
            Assert.Equal(rows.Split(';'), Rows(await RunAsync(text, [a, b], seed: seed)));
            Assert.Equal(rows.Split(';'), Rows(await RunAsync(text, [b, a], seed: seed)));
        }
    }

    /// <summary>
    /// Most keys are read off a span's bytes, those too long for it or of another kind by way of an object. Whichever road a part takes, keys are one group
    /// when the texts of their parts are the same, and when they only read the same one after the other they are not.
    /// </summary>
    [Fact]
    public async Task Keys_off_the_bytes_are_one_group_only_when_each_part_is_the_same()
    {
        object?[] parts =
        [
            null, "", "\0", "\0\0", "\u0001", "\u0002", "\0\u0002", "\u0001\u0001", "a", "a\u0001", "\u0001a", "\u0002a", "a\0\u0001a", "ż", "日本",
            7, "7", 7.0, -7, "-7", 0.5, "0.5", true, "true", "True", int.MaxValue,
        ];
        // As long as the key's first room, as what is read off the bytes, as one character can count, and a little more: each twice, with another last character.
        string[] texts = [.. new[] { 120, 250, 256, 260, 511, 512, 513, 65_533, 65_534, 65_535, 70_000 }.SelectMany(static n => new[] { new string('a', n), new string('a', n - 1) + "b" })];
        (object? G, object? H)[] pairs = [.. from g in parts from h in parts select (g, h), .. texts.Select(static t => ((object?)t, (object?)"b")), .. texts.Select(static t => ((object?)"a", (object?)t))];

        var spans = Enumerable.Range(0, 2 * pairs.Length).Select(i =>
        {
            var (g, h) = pairs[i % pairs.Length];
            return Span(i, 1, "n", 1, id: (ulong)i + 1, attributes: [.. g is null ? [] : new[] { ("G", g) }, .. h is null ? [] : new[] { ("H", h) }]);
        }).ToArray();
        var table = await RunAsync("select G, H, count(*) from spans group by G, H limit 1000", spans);

        Assert.Null(table.PartialReason);
        Assert.Equal(
            pairs.GroupBy(static p => (FilterScan.TextOf(p.G), FilterScan.TextOf(p.H))).ToDictionary(static g => g.Key, static g => 2L * g.Count()),
            table.Rows.ToDictionary(static r => ((string?)r[0], (string?)r[1]), static r => (long)r[2]!));
    }

    [Theory]
    [InlineData("select count(*) from spans",                             1)]
    [InlineData("select @name, count(*) from spans group by @name",       1)]
    [InlineData("select @name from spans order by @duration",             1)]
    [InlineData("select @name from spans",                                0)]     // the newest first, and no more of them than are asked for
    [InlineData("select @name, @l from events, spans order by @duration", 0)]
    [InlineData("select count(*) from events, spans",                     0)]
    [InlineData("select count(*) from events",                            0)]
    public async Task What_asks_for_no_order_is_shown_its_spans(string text, int folds)
    {
        var spans = new Shown(AllSpans);
        await RunAsync(AggregationParser.ParseStatement(text), spans);
        Assert.Equal(folds, spans.Folds);
    }

    [Theory]
    [InlineData("select count(*) from spans",                       "the query ran out of time — narrow the window or the filter",                                       "3")]
    [InlineData("select @tr, count(*) from spans group by @tr",     "the query ran out of time — narrow the window or the filter",                                       null)]
    [InlineData("select @duration from spans order by @duration",   "the query ran out of time, and only 3 spans were put in order — narrow the window or the filter", null)]
    public async Task What_was_shown_before_the_time_was_over_is_part_of_an_answer(string text, string reason, string? only)
    {
        using var time = new CancellationTokenSource();
        var spans = new Shown(AllSpans, time: time, after: 3);
        var table = await RunAsync(AggregationParser.ParseStatement(text), spans, time.Token);
        Assert.Equal((reason, 3), (table.PartialReason, spans.Rows));
        Assert.NotEmpty(table.Rows);
        if (only is not null) Assert.Equal([only], Rows(table));
    }

    [Fact]
    public async Task No_more_is_shown_than_a_query_may_read()
    {
        var table = AggregationParser.ParseStatement("select count(*) from spans").Groups!;
        var spans = new Shown(AllSpans);
        var scan  = await FilterScan.PrepareAsync(new Events([]), null, null, null, default, source: QuerySource.Spans, spans: spans);
        var count = await new GroupExecutor(scan, 3).ExecuteAsync(table, null, null);
        Assert.Equal((3L, 4), (count.Scanned, spans.Rows));
        Assert.Contains("more than 3 spans matched", count.PartialReason);

        var order = AggregationParser.ParseStatement("select @name from spans order by @duration").Rows!;
        spans = new Shown(AllSpans);
        scan  = await FilterScan.PrepareAsync(new Events([]), null, null, null, default, source: QuerySource.Spans, spans: spans);
        var rows = await new SelectExecutor(scan, 2).ExecuteAsync(order, null, null);
        Assert.Equal((2, 3), (rows.Rows.Count, spans.Rows));
        Assert.True(rows.Partial);

        // What a subquery finds to be nothing has no spans to show.
        spans = new Shown(AllSpans);
        scan  = await FilterScan.PrepareAsync(
            new Events([]), "@tr in (select @tr from events where A = 1)", null, null, default, source: QuerySource.Spans, spans: spans);
        Assert.Equal(0, (await new GroupExecutor(scan).ExecuteAsync(table, null, null)).Scanned);
        Assert.Equal(0, spans.Folds);
    }

    /// <summary>A table of a million spans keeps a few groups and makes nothing for each span: no text of its key, no box of its number.</summary>
    [Theory]
    [InlineData("select count(*) from spans")]
    [InlineData("select @service, count(*), p95(@duration), sum(@duration), avg(@duration), min(@duration), max(@duration) from spans group by @service")]
    [InlineData("select http.route, http.status_code, count(*), avg(size), p50(size), max(size), min(http.size) from spans group by http.route, http.status_code")]
    [InlineData("select plain, count(*) from spans group by plain")]
    [InlineData("select even, count(http.route), count(@parent), count(@name), count(size), count(missing) from spans group by even")]
    [InlineData("select count(* where @parent = null), count(* where has(http.route) and http.route != null and missing = null) from spans where has(@name) or has(@parent)")]
    [InlineData("select @name, @status, @kind, count(where @duration > 5 and @status != 'Error' and size < 100) from spans group by @name, @status, @kind")]
    [InlineData("select @name, @duration from spans order by @duration desc limit 3")]
    [InlineData("select @name from spans order by size, http.size desc limit 3")]
    public void A_span_of_a_known_group_allocates_nothing(string text)
    {
        SpanEvent[] spans = [.. Enumerable.Range(0, 40).Select(static i => Span(
            i, (ulong)i, "n" + i % 3, i + 0.25, i % 2 == 0 ? "Ok" : "Error", parent: (ulong)i % 3, service: i % 4 == 0 ? "" : "shop", attributes:
            [
                ("http.route", "/orders/" + i % 5), ("http.status_code", 200 + i % 3), ("size", i * 1.5), ("http.size", 100 + i),
                ("plain", new string('p', 40 + i % 2)), ("even", i % 2 == 0),
            ]))];
        var statement = AggregationParser.ParseStatement(text);
        var source    = new Again(spans);
        var scan      = FilterScan.PrepareAsync(new Events([]), null, null, null, default, source: QuerySource.Spans, spans: source).AsTask().GetAwaiter().GetResult();
        long Run(int times)
        {
            source.Times = times;
            Task run = statement.Groups is { } groups
                ? new GroupExecutor(scan).ExecuteAsync(groups, null, null)
                : new SelectExecutor(scan).ExecuteAsync(statement.Rows!, null, null);
            Assert.True(run.IsCompletedSuccessfully);
            return run is Task<GroupResult> grouped ? grouped.Result.Scanned : ((Task<SelectResult>)run).Result.Scanned;
        }

        // A run has its groups and its table to make, whatever it reads. What is asked is what more spans add to that.
        const int Few = 100, Many = 1_100, More = (Many - Few) * 40;
        Assert.Equal((40 * Few, 40 * Many), (Run(Few), Run(Many)));
        long few  = AllocationWindows.Measure(0, _ => Run(Few)).Fewest;
        var  many = AllocationWindows.Measure(few + More, _ => Run(Many));     // a byte a span; a box is 24
        Assert.True(many.Fewest < few + More, $"{many} for {40 * Many:N0} spans, {few:N0} B for {40 * Few:N0}");
    }

    /// <summary>Shows the same spans again and again, at once.</summary>
    private sealed class Again(SpanEvent[] spans) : ISpanSource
    {
        private readonly SpanEvent _row = new();

        public int Times { get; set; }

        public IAsyncEnumerable<SpanEvent> ScanAsync(
            CompiledFilter filter, IReadOnlyCollection<string>? reads, DateTimeOffset? fromUtc, DateTimeOffset? toUtc, int count,
            SpanScanReport report, CancellationToken ct) => throw new NotSupportedException();

        public ValueTask FoldAsync(
            CompiledFilter filter, IReadOnlyCollection<string>? reads, DateTimeOffset? fromUtc, DateTimeOffset? toUtc,
            Func<SpanEvent, bool> take, SpanScanReport report, CancellationToken ct)
        {
            for (int i = 0; i < Times; i++)
                foreach (var span in spans)
                    if (!take(_row.Fill(
                        span.TraceIdHi, span.TraceIdLo, span.SpanId, span.ParentSpanId, (span.Timestamp - DateTimeOffset.UnixEpoch).Ticks * 100,
                        span.DurationNanos, span.MessageTemplate, span.ServiceName ?? "", span.Status, span.Kind, span.RawProperties)))
                        return default;
            return default;
        }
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

    /// <summary>What a source does for a fold when it has nothing better than a scan: it too ends when the reader has enough.</summary>
    [Fact]
    public async Task A_fold_made_of_a_scan_ends_when_the_reader_has_enough()
    {
        int seen = 0;
        ISpanSource source = new Spans(AllSpans);
        await source.FoldAsync(CompiledFilter.Compile(null), null, null, null, _ => ++seen < 2, new SpanScanReport(), default);
        Assert.Equal(2, seen);
    }

    /// <summary>A table that has no room for another group goes on counting into those it has.</summary>
    [Fact]
    public async Task Spans_past_the_last_group_there_is_room_for_are_still_counted_in_the_others()
    {
        const int Most = AggregationParser.MaxGroups;
        SpanEvent[] spans = [.. Enumerable.Range(0, Most + 1).Select(static i => Span(1, 1, "n" + i, 1, id: (ulong)i + 1)), Span(1, 1, "n0", 1, id: Most + 2)];
        var table = await RunAsync(AggregationParser.ParseStatement("select @name, count(*) as calls from spans group by @name order by calls desc"),
                                   new Again(spans) { Times = 1 });
        Assert.Equal("n0|2", Rows(table)[0]);
        Assert.Contains("distinct groups", table.PartialReason);
    }

    /// <summary>Of two groups whose newest spans are of one time the one with the greater id is first, whichever of its spans came first.</summary>
    [Fact]
    public async Task The_newest_span_of_a_group_is_not_the_first_one_met()
    {
        SpanEvent[] spans = [Span(1, 1, "a", 1, id: 1), Span(1, 1, "b", 1, id: 3), Span(1, 1, "a", 1, id: 4), Span(1, 1, "b", 1, id: 2)];
        var table = await RunAsync(AggregationParser.ParseStatement("select @name, count(*) from spans group by @name"), new Again(spans) { Times = 1 });
        Assert.Equal(["a|2", "b|2"], Rows(table));
    }

    /// <summary>What is added up is the value, not what it would be put in order by: a level is no number.</summary>
    [Fact]
    public async Task A_sum_is_not_of_what_a_value_is_ordered_by() =>
        Assert.Equal(["null|null"], Rows(await RunAsync("select sum(@l), avg(@l) from events")));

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
