using System.Buffers;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MessagePack;
using Microsoft.Extensions.DependencyInjection;
using Ameto.Core;
using Ameto.Ingestion;
using Ameto.Query;
using Ameto.Server.Auth;
using Ameto.Storage;
using Ameto.Tracing;
using Ameto.Tracing.Storage;
using LogLevel = Ameto.Core.LogLevel;

namespace Ameto.Integration.Tests;

/// <summary>
/// <c>GET /api/query</c>: one address and one shape for every kind of query, and a search that takes a
/// subquery. The language itself is covered where it lives, in Ameto.Query.Tests; here is the wire.
/// </summary>
public sealed class QueryEndpointTests : IClassFixture<AmetoWebAppFactory>
{
    private readonly AmetoWebAppFactory _factory;
    private readonly HttpClient _client;

    public QueryEndpointTests(AmetoWebAppFactory factory)
    {
        _factory = factory;
        _client  = factory.CreateClient();
        Seed();
    }

    private static bool _seeded;
    private static readonly Lock SeedLock = new();

    /// <summary>Twelve operations of two events each: the request, and the reply on the same trace.</summary>
    private void Seed()
    {
        lock (SeedLock)
        {
            if (_seeded) return;
            _seeded = true;

            var engine = _factory.Services.GetRequiredService<StorageEngine>();
            var buffer = new ArrayBufferWriter<byte>(256);
            for (int i = 0; i < 12; i++)
            {
                Write(i, 0, "query-ep request", $"{{\"op\":{i % 3},\"price\":1.50,\"tags\":[\"a\", \"b\"]}}");
                Write(i, 1, "query-ep reply", $"<r><code>0{i % 2}</code></r>");
            }

            void Write(int i, int part, string template, string body)
            {
                buffer.ResetWrittenCount();
                var w = new MessagePackWriter(buffer);
                w.WriteMapHeader(2);
                w.Write("QBody"); w.Write(body);
                w.Write("QMap");  w.WriteMapHeader(1); w.Write("n"); w.Write(i);
                w.Flush();
                Assert.True(engine.TryWrite(new LogEventHeader
                {
                    TimestampUtcTicks        = DateTimeOffset.UtcNow.UtcTicks - (60 - 2 * i - part) * TimeSpan.TicksPerSecond,
                    Level                    = part == 0 ? LogLevel.Information : LogLevel.Warning,
                    TraceIdHi                = 0x51,
                    TraceIdLo                = (ulong)(i + 1),
                    MessageTemplatePoolIndex = engine.TemplatePool.Intern(template),
                    ServiceNamePoolIndex     = engine.TemplatePool.Intern("query-ep"),
                }, buffer.WrittenSpan, template));
            }
        }
    }

    private static bool _spansSeeded;

    /// <summary>A span for each operation, on its trace: every third failed, and the slower the later.</summary>
    private void SeedSpans()
    {
        lock (SeedLock)
        {
            if (_spansSeeded) return;
            _spansSeeded = true;

            var traces = _factory.Services.GetRequiredService<TraceStorageEngine>();
            long now   = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * 1_000_000L;
            for (int i = 0; i < 12; i++)
            {
                var buffer = new ArrayBufferWriter<byte>(64);
                var w      = new MessagePackWriter(buffer);
                w.WriteMapHeader(2);
                w.Write("http.route"); w.Write("/op/" + i % 3);
                w.Write("QSpanBody");  w.Write($"{{\"op\":{i % 3}}}");
                w.Flush();
                traces.WriteSpan(new SpanIngestItem
                {
                    TraceId = new TraceId(0x51, (ulong)(i + 1)), SpanId = new SpanId((ulong)(0x900 + i)),
                    StartTimeUnixNano = now - (60 - 2 * i) * 1_000_000_000L, DurationNanos = (i + 1) * 10_500_000L,
                    Name = "query-ep op", ServiceName = "query-ep", Kind = SpanKind.Server,
                    Status = i % 3 == 0 ? SpanStatusCode.Error : SpanStatusCode.Ok, AttributesBytes = buffer.WrittenSpan.ToArray(),
                });
            }
        }
    }

    private async Task<JsonElement> QueryAsync(string query, HttpStatusCode expected = HttpStatusCode.OK)
    {
        var response = await _client.GetAsync("/api/query?q=" + Uri.EscapeDataString(query));
        string body  = await response.Content.ReadAsStringAsync();
        Assert.True(expected == response.StatusCode, $"{(int)response.StatusCode}: {body}");
        return JsonDocument.Parse(body).RootElement;
    }

    private static string Columns(JsonElement table) =>
        string.Join(",", table.GetProperty("columns").EnumerateArray().Select(c => c.GetProperty("name").GetString() + ":" + c.GetProperty("role").GetString()));

    private static string[] Rows(JsonElement table) => [.. table.GetProperty("rows").EnumerateArray().Select(r => r.GetRawText())];

    [Fact]
    public async Task Fields_come_back_as_rows_with_their_values_as_they_are()
    {
        var table = await QueryAsync(
            "select fromJson(QBody).op as op, fromJson(QBody).price as price, fromJson(QBody).tags, QMap, fromXml(QBody, '//code') as code " +
            "from events where @mt = 'query-ep request' order by @t limit 2");

        Assert.Equal("rows", table.GetProperty("kind").GetString());
        Assert.Equal("op:field,price:field,fromJson(QBody).tags:field,QMap:field,code:field", Columns(table));
        // A number keeps its digits, and a document its own spacing.
        Assert.Equal(["[0,1.50,[\"a\", \"b\"],{\"n\":0},null]", "[1,1.50,[\"a\", \"b\"],{\"n\":1},null]"], Rows(table));
        Assert.Equal((2L, true, false),
                     (table.GetProperty("scanned").GetInt64(), table.GetProperty("more").GetBoolean(), table.GetProperty("partial").GetBoolean()));
        Assert.False(table.TryGetProperty("groupsFound", out _));
    }

    [Fact]
    public async Task A_star_has_the_fields_of_its_events()
    {
        var table = await QueryAsync("from events where @service = 'query-ep' limit 1");
        Assert.Equal("@t:field,@l:field,@service:field,@mt:field,@tr:field,QBody:field,QMap:field", Columns(table));
    }

    [Fact]
    public async Task An_aggregation_has_the_same_shape()
    {
        var table = await QueryAsync("select @l as level, count(*) as n from events where @service = 'query-ep' group by @l");
        Assert.Equal("groups", table.GetProperty("kind").GetString());
        Assert.Equal("level:key,n:value", Columns(table));
        Assert.Equal(["[\"Information\",12]", "[\"Warning\",12]"], Rows(table));
        Assert.Equal(2, table.GetProperty("groupsFound").GetInt32());
    }

    [Fact]
    public async Task A_trace_shows_values_of_its_other_events()
    {
        var table = await QueryAsync(
            "select @tr, first(fromXml(QBody, '//code')) as code, first(QBody where @mt = 'query-ep request') as request, list(QMap) as maps " +
            "from events where @tr in (select @tr where fromJson(QBody).op = 1) group by @tr limit 1");

        Assert.Equal("@tr:key,code:value,request:value,maps:value", Columns(table));
        var row = JsonDocument.Parse(Assert.Single(Rows(table))).RootElement;
        Assert.Equal("000000000000005100000000" + "0000000b", row[0].GetString());     // the eleventh: op 1, code 00
        Assert.Equal("00", row[1].GetString());
        Assert.Contains("\"op\":1", row[2].GetString());
        Assert.Equal("[{\"n\":10},{\"n\":10}]", row[3].GetRawText());
        Assert.True(table.GetProperty("more").GetBoolean());
        Assert.Equal(4, table.GetProperty("groupsFound").GetInt32());
    }

    [Theory]
    [InlineData("",                                 "Expected a query")]
    [InlineData("@l = 'Error'",                     "starts with 'select' or 'from'")]
    [InlineData("select count(*) from metrics",     "'metrics' at pos 21 cannot be queried yet")]
    [InlineData("select @l from spans",             "a span has no level")]
    [InlineData("select A from events where B =",   "Invalid query")]
    public async Task What_cannot_be_read_is_a_400_that_says_why(string query, string expected) =>
        Assert.Contains(expected, (await QueryAsync(query, HttpStatusCode.BadRequest)).GetProperty("error").GetString());

    [Fact]
    public async Task A_window_backwards_is_refused()
    {
        var response = await _client.GetAsync("/api/query?q=from%20events&from=2026-01-02T00:00:00Z&to=2026-01-01T00:00:00Z");
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    /// <summary>More than is gathered before it is sent: every row still arrives, in one document.</summary>
    [Fact]
    public async Task A_large_answer_arrives_whole()
    {
        for (int i = 0; i < 12; i++)
        {
            int n = i;
            Write("query-ep-large", (ref MessagePackWriter w) =>
            {
                w.WriteMapHeader(1);
                w.Write("QPad"); w.Write(n + new string('ю', 20_000));
            });
        }

        var table = await QueryAsync("select QPad from events where @service = 'query-ep-large' order by QPad limit 100");
        Assert.Equal(Enumerable.Range(0, 12).Select(i => i + new string('ю', 20_000)).Order(StringComparer.Ordinal),
                     table.GetProperty("rows").EnumerateArray().Select(r => r[0].GetString()).Order(StringComparer.Ordinal));
        Assert.False(table.GetProperty("partial").GetBoolean());
    }

    [Fact]
    public async Task Who_may_not_see_the_logs_may_not_query_them()
    {
        // The key every test client carries may read everything, and the log addresses take a key.
        string metricsOnly = _factory.Services.GetRequiredService<AuthStore>()
            .CreateApiKey("query-ep-metrics", "", ApiKeyPermissions.ReadMetrics, "query-ep").Key;
        _factory.Services.GetRequiredService<ApiKeyCache>().Invalidate();

        foreach (var (key, expected) in new[] { (null, HttpStatusCode.Unauthorized), (metricsOnly, HttpStatusCode.Forbidden) })
        {
            using var client = _factory.CreateClient();
            client.DefaultRequestHeaders.Remove("X-Seq-ApiKey");
            if (key is not null) client.DefaultRequestHeaders.Add("X-Seq-ApiKey", key);
            Assert.Equal(expected, (await client.GetAsync("/api/query?q=from%20events")).StatusCode);
            Assert.Equal(expected, (await client.GetAsync("/api/query/fields")).StatusCode);
        }
    }

    // ── Spans ─────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Spans_are_a_table_like_any_other()
    {
        SeedSpans();
        var table = await QueryAsync("select @name, @duration, @status, http.route, fromJson(QSpanBody).op as op from spans where @service = 'query-ep' order by @duration desc limit 2");
        Assert.Equal("@name:field,@duration:field,@status:field,http.route:field,op:field", Columns(table));
        Assert.Equal(["[\"query-ep op\",126,\"Ok\",\"/op/2\",2]", "[\"query-ep op\",115.5,\"Ok\",\"/op/1\",1]"], Rows(table));

        table = await QueryAsync(
            "select http.route, count(*) as calls, p95(@duration) as p95, count(where @status = 'Error') as errors from spans " +
            "where @service = 'query-ep' group by http.route order by p95 desc");
        Assert.Equal(["[\"/op/2\",4,126,0]", "[\"/op/1\",4,115.5,0]", "[\"/op/0\",4,105,4]"], Rows(table));
    }

    [Fact]
    public async Task A_trace_is_a_row_of_its_spans_and_its_events()
    {
        SeedSpans();
        var table = await QueryAsync(
            "select @tr, max(@duration) as ms, first(QBody where @mt = 'query-ep request') as request, count(where @l = 'Warning') as warnings " +
            "from events, spans where @tr in (select @tr from spans where @status = 'Error' and @duration > 50) group by @tr order by ms desc");
        Assert.Equal(2, table.GetProperty("rows").GetArrayLength());
        var row = table.GetProperty("rows")[0];
        Assert.Equal(("0000000000000051000000000000000a", 105.0, 1), (row[0].GetString(), row[1].GetDouble(), row[3].GetInt32()));
        Assert.Contains("\"op\":0", row[2].GetString());
        Assert.False(table.GetProperty("partial").GetBoolean());
    }

    [Fact]
    public async Task A_search_takes_a_subquery_of_the_spans()
    {
        SeedSpans();
        string stream = await _client.GetStringAsync(
            "/api/events?filter=" + Uri.EscapeDataString("@tr in (select @tr from spans where @duration > 110) and @service = 'query-ep'"));
        Assert.Equal(4, stream.Split('\n').Count(static l => l.StartsWith("data: {\"@t\"")));
        Assert.Contains("event: done", stream);
    }

    private const string OfEvents = "from events limit 1", OfSpans = "from spans limit 1", OfBoth = "from events, spans limit 1",
                         EventsBySpans = "from events where @tr in (select @tr from spans where @name = 'a') limit 1",
                         SpansByEvents = "from spans where @tr in (select @tr from events where @l = 'Error') limit 1";

    [Theory]
    [InlineData(OfEvents,      true,  false)]
    [InlineData(OfSpans,       false, true)]
    [InlineData(OfBoth,        true,  true)]
    [InlineData(EventsBySpans, true,  true)]
    [InlineData(SpansByEvents, true,  true)]
    public async Task A_query_takes_the_right_to_all_that_it_reads(string query, bool logs, bool traces)
    {
        foreach (var rights in new[] { ViewPermissions.Logs, ViewPermissions.Traces, ViewPermissions.Logs | ViewPermissions.Traces, ViewPermissions.Metrics | ViewPermissions.Stats })
        {
            using var client = WithKey(rights);
            bool may      = (!logs || rights.HasFlag(ViewPermissions.Logs)) && (!traces || rights.HasFlag(ViewPermissions.Traces));
            var  response = await client.GetAsync("/api/query?q=" + Uri.EscapeDataString(query));
            Assert.Equal((rights, may ? HttpStatusCode.OK : HttpStatusCode.Forbidden), (rights, response.StatusCode));
            if (may || rights == (ViewPermissions.Metrics | ViewPermissions.Stats)) continue;
            string error = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString()!;
            Assert.Contains(rights == ViewPermissions.Logs ? "you have no access to the traces" : "you have no access to the logs", error);
        }
    }

    [Fact]
    public async Task What_goes_with_a_query_takes_the_right_to_either()
    {
        foreach (var (rights, fields, spanFields, saved) in new[]
                 {
                     (ViewPermissions.Logs,    true,  false, true),
                     (ViewPermissions.Traces,  false, true,  true),
                     (ViewPermissions.Metrics, false, false, false),
                 })
        {
            using var key  = WithKey(rights);
            using var user = WithRights(rights);
            foreach (var (client, address, may) in new[] { (key, "/api/query/fields", fields), (key, "/api/query/fields?source=spans", spanFields), (user, "/api/query/saved", saved) })
                Assert.Equal((rights, address, may ? HttpStatusCode.OK : HttpStatusCode.Forbidden), (rights, address, (await client.GetAsync(address)).StatusCode));
        }
    }

    [Fact]
    public async Task A_search_of_the_events_by_the_spans_takes_the_right_to_the_traces()
    {
        string filter = Uri.EscapeDataString("@tr in (select @tr from spans where @name = 'a')");
        using var logs = WithKey(ViewPermissions.Logs);
        foreach (string address in new[] { "/api/events?filter=", "/api/events/validate?filter=" })
        {
            var refused = await logs.GetAsync(address + filter);
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
            Assert.Contains("you have no access to the traces", await refused.Content.ReadAsStringAsync());
            Assert.Equal(HttpStatusCode.OK, (await _client.GetAsync(address + filter)).StatusCode);
        }
    }

    /// <summary>A client with a key that may read these: what the query addresses take beside a signed-in user.</summary>
    private HttpClient WithKey(ViewPermissions rights)
    {
        var may = (rights.HasFlag(ViewPermissions.Logs)    ? ApiKeyPermissions.ReadLogs    : 0)
                | (rights.HasFlag(ViewPermissions.Traces)  ? ApiKeyPermissions.ReadTraces  : 0)
                | (rights.HasFlag(ViewPermissions.Metrics) ? ApiKeyPermissions.ReadMetrics : 0);
        string key = _factory.Services.GetRequiredService<AuthStore>().CreateApiKey("query-ep-" + Guid.NewGuid().ToString("N"), "", may, "query-ep").Key;
        _factory.Services.GetRequiredService<ApiKeyCache>().Invalidate();
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Remove("X-Seq-ApiKey");
        client.DefaultRequestHeaders.Add("X-Seq-ApiKey", key);
        return client;
    }

    /// <summary>A client signed in as a user with these rights.</summary>
    private HttpClient WithRights(ViewPermissions rights)
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Remove("X-Seq-ApiKey");
        client.DefaultRequestHeaders.Add(TestAuthHandler.RoleHeader, "viewer");
        client.DefaultRequestHeaders.Add(TestAuthHandler.PermHeader, ((int)rights).ToString());
        return client;
    }

    [Fact]
    public async Task The_attributes_of_the_spans_are_fields_to_ask_for()
    {
        SeedSpans();
        var answer = await _client.GetFromJsonAsync<JsonElement>("/api/query/fields?source=Spans");
        Assert.True(answer.GetProperty("events").GetInt32() >= 12);
        var fields = answer.GetProperty("fields").EnumerateArray().ToDictionary(f => f.GetProperty("path").GetString()!);
        Assert.Equal("text", fields["http.route"].GetProperty("type").GetString());      // as everyone writes it, without the brackets
        Assert.Equal("json", fields["QSpanBody"].GetProperty("document").GetString());
        Assert.Equal(12, (await QueryAsync("select http.route from spans where http.route is not null and @service = 'query-ep'")).GetProperty("rows").GetArrayLength());

        Assert.Equal(HttpStatusCode.BadRequest, (await _client.GetAsync("/api/query/fields?source=metrics")).StatusCode);
    }

    [Fact]
    public async Task The_fields_there_are_to_ask_for_come_with_what_they_hold()
    {
        var answer = await _client.GetFromJsonAsync<JsonElement>("/api/query/fields");
        Assert.True(answer.GetProperty("events").GetInt32() >= 24);

        var fields = answer.GetProperty("fields").EnumerateArray().ToDictionary(f => f.GetProperty("path").GetString()!);
        Assert.Equal("number", fields["QMap.n"].GetProperty("type").GetString());
        Assert.InRange(fields["QMap.n"].GetProperty("share").GetDouble(), 0.0001, 1);
        Assert.Equal(JsonValueKind.Null, fields["QMap.n"].GetProperty("document").ValueKind);
        Assert.Equal("text", fields["QBody"].GetProperty("type").GetString());
        // Whatever the samples are, a query reads the field they are of.
        Assert.NotEqual(0, (await QueryAsync($"select {fields["QMap.n"].GetProperty("path").GetString()} from events where QMap.n is not null")).GetProperty("rows").GetArrayLength());
    }

    private delegate void WriteProperties(ref MessagePackWriter writer);

    private void Write(string service, WriteProperties properties)
    {
        var engine = _factory.Services.GetRequiredService<StorageEngine>();
        var buffer = new ArrayBufferWriter<byte>(256);
        var w      = new MessagePackWriter(buffer);
        properties(ref w);
        w.Flush();
        Assert.True(engine.TryWrite(new LogEventHeader
        {
            TimestampUtcTicks        = DateTimeOffset.UtcNow.UtcTicks - 90 * TimeSpan.TicksPerSecond,
            Level                    = LogLevel.Information,
            MessageTemplatePoolIndex = engine.TemplatePool.Intern(service),
            ServiceNamePoolIndex     = engine.TemplatePool.Intern(service),
        }, buffer.WrittenSpan, service));
    }

    // ── A search with a subquery ──────────────────────────────────────────────

    private const string Subquery = "@tr in (select @tr where fromJson(QBody).op = 2)";

    [Fact]
    public async Task A_search_takes_a_subquery()
    {
        string stream = await _client.GetStringAsync("/api/events?count=100&filter=" + Uri.EscapeDataString(Subquery));
        var events = stream.Split('\n').Where(l => l.StartsWith("data: {\"@t\"")).ToList();

        Assert.Equal(8, events.Count);                                       // four operations, both events of each
        Assert.Equal(4, events.Count(e => e.Contains("query-ep reply")));    // where the filter alone finds none
        Assert.Contains("event: done", stream);
    }

    /// <summary>The events come first and then why they are not all: an error where a whole answer says it is done.</summary>
    [Fact]
    public async Task A_search_whose_subquery_was_cut_says_so_after_its_events()
    {
        Write("query-ep-many", (ref MessagePackWriter w) =>
        {
            w.WriteMapHeader(1);
            w.Write("QMany"); w.WriteArrayHeader(FilterScan.MaxValues + 1);
            for (int i = 0; i <= FilterScan.MaxValues; i++) w.Write("m" + i);
        });

        foreach (string filter in new[] { "QMany in (select QMany where has(QMany))", "QMany in (select QMany from events)" })
        {
            string stream = await _client.GetStringAsync("/api/events?filter=" + Uri.EscapeDataString(filter));
            Assert.Contains("query-ep-many", stream);
            Assert.Contains("event: query-error", stream);
            Assert.Contains("Results shown are partial: the subquery has more than 10,000 values", stream);
            Assert.DoesNotContain("event: done", stream);
        }
    }

    [Fact]
    public async Task What_reads_one_event_at_a_time_refuses_it()
    {
        string filter = Uri.EscapeDataString(Subquery);
        Assert.Equal(HttpStatusCode.OK, (await _client.GetAsync("/api/events/validate?filter=" + filter)).StatusCode);

        foreach (string address in new[] { "/api/events/validate?live=true&filter=" + filter, "/api/events/live?filter=" + filter })
            Assert.Contains("needs a query of its own", await RefusalAsync(address));
    }

    /// <summary>The search box sends a table there, and one with a subquery is refused with the place that answers it.</summary>
    [Fact]
    public async Task What_the_aggregation_address_does_not_answer_it_sends_to_the_query_page()
    {
        foreach (string query in new[]
                 {
                     "select count(*) where " + Subquery,
                     "select @tr, first(Body where has(Url)) as request, first(fromXml(Body, '/Reply/ErrorCode')) as code from events where "
                         + Subquery + " group by @tr limit 100",
                     "select first(Body) from events group by @tr",
                     "select @t, @mt from events",
                 })
            foreach (string address in new[] { "/api/events/aggregate?filter=", "/api/events/validate?filter=" })
            {
                if (address.Contains("validate") && query.StartsWith("select count", StringComparison.Ordinal)) continue;
                string refusal = await RefusalAsync(address + Uri.EscapeDataString(query));
                Assert.Contains("The Query page answers it (GET /api/query).", refusal);
            }
    }

    private async Task<string> RefusalAsync(string address)
    {
        var refused = await _client.GetAsync(address);
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        return (await refused.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString()!;
    }

    [Fact]
    public async Task The_older_addresses_send_a_table_of_fields_here()
    {
        foreach (string address in new[] { "/api/events?filter=", "/api/events/aggregate?filter=" })
        {
            var refused = await _client.GetAsync(address + Uri.EscapeDataString("select A from events"));
            Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
            Assert.Contains("GET /api/query", await refused.Content.ReadAsStringAsync());
        }
    }
}

/// <summary>With tracing off there is no trace store: the events are queried as ever, and a query of the spans says why not.</summary>
public sealed class QueryWithoutTracingTests(QueryWithoutTracingTests.Host host) : IClassFixture<QueryWithoutTracingTests.Host>
{
    public sealed class Host : AmetoWebAppFactory
    {
        protected override void ConfigureWebHost(Microsoft.AspNetCore.Hosting.IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.UseSetting("Ameto:Tracing:Enabled", "false");
        }
    }

    [Fact]
    public async Task Spans_are_refused_and_events_are_not()
    {
        var client = host.CreateClient();
        string bySpans = Uri.EscapeDataString("@tr in (select @tr from spans where @name = 'a')");
        foreach (string address in new[]
                 {
                     "/api/query?q=from%20spans", "/api/query?q=" + Uri.EscapeDataString("from events where ") + bySpans,
                     "/api/query/fields?source=spans", "/api/events?filter=" + bySpans, "/api/events/validate?filter=" + bySpans,
                 })
        {
            var refused = await client.GetAsync(address);
            Assert.Equal((address, HttpStatusCode.BadRequest), (address, refused.StatusCode));
            Assert.Contains("tracing is turned off", await refused.Content.ReadAsStringAsync());
        }
        foreach (string address in new[] { "/api/query?q=from%20events", "/api/query/fields", "/api/events/validate?filter=a" })
            Assert.Equal((address, HttpStatusCode.OK), (address, (await client.GetAsync(address)).StatusCode));
    }
}
