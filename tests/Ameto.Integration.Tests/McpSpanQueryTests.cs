using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ameto.Core;
using Ameto.Mcp;
using Ameto.Mcp.Masking;
using Ameto.Mcp.Tools;
using Ameto.Query;
using Ameto.Query.Filtering;
using Ameto.Storage;
using Ameto.Tracing;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using static Ameto.Integration.Tests.McpTraceTesting;

namespace Ameto.Integration.Tests;

/// <summary>
/// <c>logs_query</c> over spans, and over events and spans in one table: who may ask for them, what the tables hold, and
/// that nothing hidden by the rules of the logs or of the traces, or belonging to a service a profile does not see, comes
/// out by this road. What a made-up query may tell is asked in <see cref="McpSilenceTests"/>.
/// </summary>
public sealed class McpSpanQueryTests(AmetoWebAppFactory host) : IClassFixture<AmetoWebAppFactory>
{
    private static readonly string[] Both = ["logs_query", "traces_search"];

    private static async Task<string> Table(McpClient client, string query)
    {
        var (text, isError) = await Call(client, "logs_query", ("query", query));
        Assert.False(isError, text);
        return text;
    }

    private static async Task<string> Refusal(McpClient client, string query)
    {
        var (text, isError) = await Call(client, "logs_query", ("query", query));
        Assert.True(isError, $"{query}\n{text}");
        return text;
    }

    private async Task<McpClient> ReaderAsync(string[] services, string mode = "standard", string[]? tools = null)
    {
        var (_, key) = await ProfileAsync(host.CreateClient(), "spans " + Guid.NewGuid().ToString("N"), services, mode, tools ?? Both);
        return await McpTesting.ConnectAsync(host, key);
    }

    /// <summary>The lines of the rows: what stands under the header of a grid.</summary>
    private static string[] Rows(string table) =>
        [.. table[(table.IndexOf("\n\n", StringComparison.Ordinal) + 2)..].Split('\n', StringSplitOptions.RemoveEmptyEntries).Skip(1).Select(static l => l.TrimEnd())];

    private static string[] Cells(string row) => row.Split("  ", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private sealed record Shop(string Service, string Other, TraceId Paid, TraceId Failed, TraceId Foreign);

    /// <summary>Two traces of a service, each a request with a call under it and an event in it, and one of another service that calls into the first.</summary>
    private async Task<Shop> ShopAsync()
    {
        await ReadyAsync(host);
        var shop = new Shop(McpTesting.NewService(), McpTesting.NewService(), NewTraceId(), NewTraceId(), NewTraceId());
        long t0  = Ago(TimeSpan.FromMinutes(5));
        SpanId paid = NewSpanId(), failed = NewSpanId(), foreign = NewSpanId();
        Write(host,
            new Span(shop.Paid, paid, shop.Service, "POST /pay", t0)
                { Duration = 120 * Ms, Attributes = [("http.route", "/pay"), ("shop.amount", 250), ("card.number", "4111111111111111")] },
            new Span(shop.Paid, NewSpanId(), shop.Service, "SELECT orders", t0 + 5 * Ms)
                { Parent = paid, Duration = 30 * Ms, Kind = SpanKind.Client, Attributes = [("db.system", "postgresql")] },
            new Span(shop.Failed, failed, shop.Service, "POST /pay", t0 + 1_000 * Ms)
                { Duration = 900 * Ms, Status = SpanStatusCode.Error, Attributes = [("http.route", "/pay"), ("shop.amount", 70)] },
            new Span(shop.Failed, NewSpanId(), shop.Service, "SELECT orders", t0 + 1_005 * Ms)
                { Parent = failed, Duration = 850 * Ms, Kind = SpanKind.Client, Attributes = [("db.system", "postgresql")] },
            new Span(shop.Foreign, foreign, shop.Other, "GET /secret-place", t0 + 2_000 * Ms) { Duration = 7 * Ms, Status = SpanStatusCode.Error },
            new Span(shop.Foreign, NewSpanId(), shop.Service, "GET /price", t0 + 2_001 * Ms) { Parent = foreign, Duration = 3 * Ms });
        McpTesting.Event Logged(string service, string template, TraceId trace, int second, string level = "Information") => new(service, template, level)
        {
            At         = DateTimeOffset.FromUnixTimeMilliseconds(t0 / Ms + second * 1_000 + 500),
            Properties = { ["@tr"] = trace.ToString(), ["Amount"] = second },
        };
        await McpTesting.IngestAsync(host.CreateClient(),
            Logged(shop.Service, "Payment accepted", shop.Paid, 0),
            Logged(shop.Service, "Payment refused", shop.Failed, 1, "Error"),
            Logged(shop.Other,   "Nobody's business", shop.Foreign, 2, "Error"));
        return shop;
    }

    // ── Who may ask ───────────────────────────────────────────────────────────

    [Fact]
    public async Task ItReadsSpans_ForAProfileWithTheTraceSearch_AndTellsOnlyThatOneOfIt()
    {
        var shop  = await ShopAsync();
        var admin = host.CreateClient();
        const string Query = "select @name from spans limit 5";

        async Task<(string? Description, string? Instructions, string Answer, bool IsError)> Offered(string[]? tools)
        {
            var (_, key) = await McpTesting.CreateProfileAsync(admin, new { name = "offered " + Guid.NewGuid().ToString("N"), services = new[] { shop.Service }, tools });
            await using var client = await McpTesting.ConnectAsync(host, key);
            var (text, isError) = await Call(client, "logs_query", ("query", Query));
            return ((await client.ListToolsAsync()).SingleOrDefault(static t => t.Name == "logs_query")?.Description, client.ServerInstructions, text, isError);
        }

        var both = await Offered(["logs_query", "traces_search"]);
        Assert.False(both.IsError, both.Answer);
        Assert.Contains("from spans", both.Description);
        Assert.Contains("logs_query reads spans too", both.Instructions);

        // A profile as it is made, and one with every tool of the traces but the one that takes a filter over spans.
        foreach (string[]? tools in new string[]?[] { null, ["logs_query"], ["logs_query", "traces_get", "traces_fields", "traces_overview"] })
        {
            var logs = await Offered(tools);
            Assert.True(logs.IsError, logs.Answer);
            Assert.Contains("traces_search", logs.Answer);
            Assert.DoesNotContain("POST /pay", logs.Answer);
            Assert.DoesNotContain("spans", logs.Description ?? "");
            Assert.DoesNotContain("logs_query reads spans too", logs.Instructions);
        }

        var traces = await Offered(["traces_search"]);
        Assert.Null(traces.Description);
        Assert.True(traces.IsError, traces.Answer);
        Assert.DoesNotContain("logs_query", traces.Instructions);
    }

    [Theory]
    [InlineData("select @t, @name from events, spans")]
    [InlineData("select @t, @mt from events where @tr in (select @tr from spans where @status = 'Error')")]
    [InlineData("select @t, @mt from events where not (@l = 'Error' and @tr in (select @tr from events, spans where @duration > 5))")]
    [InlineData("select @tr, count(where @tr in (select @tr from spans)) from events group by @tr")]
    [InlineData("select count(*) from spans")]
    public async Task WithoutTheTraceSearch_NoRoadLeadsToSpans(string query)
    {
        await ReadyAsync(host);
        await using var client = await ReaderAsync([], tools: ["logs_query", "logs_search"]);
        string why = await Refusal(client, query);
        Assert.True(why.Contains("traces_search") || why.Contains("needs a query of its own"), why);
    }

    [Fact]
    public async Task ATraceSearchSwitchedOffForTheServer_TakesTheSpansOutOfTheQueries()
    {
        using var alone = new AmetoWebAppFactory();
        await ReadyAsync(alone);
        var admin    = alone.CreateClient();
        var (_, key) = await ProfileAsync(admin, "switched", [], tools: Both);
        await using var client = await McpTesting.ConnectAsync(alone, key);
        Assert.False((await Call(client, "logs_query", ("query", "select @name from spans"))).IsError);

        using (var put = await admin.PutAsJsonAsync("/api/mcp/settings", new { disabledTools = new[] { "traces_search" } }))
            Assert.Equal(HttpStatusCode.OK, put.StatusCode);
        Assert.Contains("traces_search", (await Refusal(client, "select @name from spans")));
        Assert.DoesNotContain("spans", (await client.ListToolsAsync()).Single(static t => t.Name == "logs_query").Description ?? "");
        await Table(client, "select @mt from events");
    }

    /// <summary>What a store that is not whole answers is a part, and is said to be: nothing of it is an answer that there is nothing.</summary>
    [Theory]
    [InlineData(QueryAvailability.Loading,  "still reading what it holds on disk")]
    [InlineData(QueryAvailability.Degraded, "could not read a part")]
    public async Task ATraceStoreThatIsNotWhole_IsSaidToBeSo(QueryAvailability state, string note)
    {
        await ReadyAsync(host);
        var store = host.Services.GetRequiredService<McpStore>();
        var tool  = new QueryTool(host.Services.GetRequiredService<IQueryExecutor>(), host.Services.GetRequiredService<StorageEngine>(), store,
                                  host.Services.GetRequiredService<ISpanSource>(), new Unready(Engine(host), state));
        async Task<ToolResult> Ask(string query) => await tool.RunAsync(new ToolCall
        {
            Profile = new McpProfile { Id = "p", Name = "p", KeyHash = "", Services = [McpTesting.NewService()] }, Snapshot = store.Current,
            Now = DateTimeOffset.UtcNow, TimedOut = static () => false, MayQuerySpans = true,
            Args = new Dictionary<string, JsonElement> { ["query"] = JsonSerializer.SerializeToElement(query) },
        }, CancellationToken.None);

        foreach (string query in new[] { "select @name from spans", "select @t, @name from events, spans", "select @mt from events where @tr in (select @tr from spans)" })
        {
            string text = (await Ask(query)).Text;
            Assert.Contains(note, text);
            Assert.Contains("in the part of the window that was read", text);
        }
        string events = (await Ask("select @mt from events")).Text;
        Assert.DoesNotContain(note, events);
        Assert.Contains("No events match in this window.", events);
    }

    /// <summary>The time of a call is the time of its reads, of spans as of events: what it did not get to is not said to be nothing.</summary>
    [Theory]
    [InlineData("select @name from spans where @name = 'nobody'")]
    [InlineData("select count(*) from spans")]
    [InlineData("select @name from events, spans where @name = 'nobody'")]
    [InlineData("select @mt from events where @tr in (select @tr from spans)")]
    public async Task AReadOfSpansOutOfTime_IsAPart(string query)
    {
        await ReadyAsync(host);
        var store = host.Services.GetRequiredService<McpStore>();
        var tool  = new QueryTool(host.Services.GetRequiredService<IQueryExecutor>(), host.Services.GetRequiredService<StorageEngine>(), store,
                                  new Ameto.Server.TraceSpanSource(new Endless()), new Endless());
        using var time = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
        var result = await tool.RunAsync(new ToolCall
        {
            Profile = new McpProfile { Id = "p", Name = "p", KeyHash = "" }, Snapshot = store.Current, Now = DateTimeOffset.UtcNow,
            TimedOut = () => time.IsCancellationRequested, MayQuerySpans = true,
            Args = new Dictionary<string, JsonElement> { ["query"] = JsonSerializer.SerializeToElement(query) },
        }, time.Token).WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal(ToolResult.TimedOut, result.Status);
        Assert.Contains("PARTIAL", result.Text);
        Assert.Contains("ran out of time", result.Text);
        Assert.DoesNotContain("in this window", result.Text);
    }

    /// <summary>Spans without an end, one every few milliseconds.</summary>
    private sealed class Endless : ITraceProvider
    {
        public QueryAvailability Availability => QueryAvailability.Available;

        public IAsyncEnumerable<SpanRecord> GetTraceAsync(TraceId traceId, CancellationToken ct = default) => throw new NotSupportedException();

        public IAsyncEnumerable<SpanRecord> SearchSpansAsync(
            DateTimeOffset? from = null, DateTimeOffset? to = null, string? serviceName = null, string? spanName = null,
            SpanStatusCode? status = null, long? minDurationNanos = null, long? maxDurationNanos = null, short? httpStatusCode = null,
            int limit = 200, IReadOnlyList<AttrHint>? attrHints = null, bool rootOnly = false, SpanScanFloor? scanFloor = null,
            CancellationToken ct = default) => throw new NotSupportedException();

        public async IAsyncEnumerable<SpanRecord> ScanSpansAsync(
            SpanScan scan, SpanScanFloor floor, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
        {
            for (long at = scan.ToNano; ; at -= Ms)
            {
                await Task.Delay(5, ct);
                var span = new SpanRecord { TraceId = NewTraceId(), SpanId = NewSpanId(), StartTimeUnixNano = at, Name = "span", ServiceName = "endless", AttributesBytes = Attributes() };
                if (scan.Predicate.Evaluate(span) == true) yield return span;
                if (!scan.Stop.IsCancellationRequested) continue;
                floor.StoppedAbove(at, SpanScanStop.Time);
                yield break;
            }
        }
    }

    private sealed class Unready(ITraceProvider inner, QueryAvailability state) : ITraceProvider
    {
        public QueryAvailability Availability => state;

        public IAsyncEnumerable<SpanRecord> GetTraceAsync(TraceId traceId, CancellationToken ct = default) => inner.GetTraceAsync(traceId, ct);

        public IAsyncEnumerable<SpanRecord> SearchSpansAsync(
            DateTimeOffset? from = null, DateTimeOffset? to = null, string? serviceName = null, string? spanName = null,
            SpanStatusCode? status = null, long? minDurationNanos = null, long? maxDurationNanos = null, short? httpStatusCode = null,
            int limit = 200, IReadOnlyList<AttrHint>? attrHints = null, bool rootOnly = false, SpanScanFloor? scanFloor = null,
            CancellationToken ct = default) =>
            inner.SearchSpansAsync(from, to, serviceName, spanName, status, minDurationNanos, maxDurationNanos, httpStatusCode, limit, attrHints, rootOnly, scanFloor, ct);
    }

    [Theory]
    [InlineData("-1h", "9999-12-31T23:59:59Z")]
    [InlineData("2262-04-11T23:00:00Z", "2300-01-01T00:00:00Z")]
    [InlineData("0001-01-01T00:00:00Z", "0001-01-02T00:00:00Z")]
    [InlineData("1677-09-20T00:00:00Z", "1677-09-22T00:00:00Z")]
    public async Task AWindowNoSpanCanBeIn_IsAnsweredAndNotTurnedAround(string from, string to)
    {
        await ShopAsync();
        await using var client = await ReaderAsync([]);
        foreach (string source in new[] { "spans", "events, spans" })
        {
            var (text, isError) = await Call(client, "logs_query", ("query", $"select @name from {source} where @duration > 0"), ("from", from), ("to", to));
            if (!isError) Assert.DoesNotContain("POST /pay", text.Contains("narrowed") ? "" : text);
            Assert.DoesNotContain("error occurred", text);
        }
    }

    [Fact]
    public async Task TheSettings_ShowTheToolAsItWas()
    {
        var overview = await host.CreateClient().GetFromJsonAsync<JsonElement>("/api/mcp");
        var tool     = overview.GetProperty("tools").EnumerateArray().Single(static t => t.GetProperty("name").GetString() == "logs_query");
        Assert.Equal("logs", tool.GetProperty("signal").GetString());
        Assert.DoesNotContain("spans", tool.GetRawText());
    }

    // ── What it answers ───────────────────────────────────────────────────────

    [Fact]
    public async Task Spans_AreARowEach_AndGroupsWithTheirPercentiles()
    {
        var shop = await ShopAsync();
        await using var client = await ReaderAsync([shop.Service]);

        string table = await Table(client, "select @name, @duration, @status, @kind, http.route, shop.amount from spans where @duration > 20 order by @duration desc");
        Assert.Contains("4 spans read · 4 rows", table);
        Assert.Equal(
        [
            "POST /pay|900|Error|Server|/pay|70",
            "SELECT orders|850|Ok|Client|null|null",
            "POST /pay|120|Ok|Server|/pay|250",
            "SELECT orders|30|Ok|Client|null|null",
        ], Rows(table).Select(static r => string.Join('|', Cells(r))));

        string groups = await Table(client,
            "select @name, count(*) as n, p50(@duration) as mid, p99(@duration) as slow, max(shop.amount) as most from spans where @name = 'POST /pay' group by @name");
        Assert.Contains("1 group", groups);
        Assert.Equal(["POST /pay", "2"], Cells(Assert.Single(Rows(groups)))[..2]);
        Assert.Equal("250", Cells(Rows(groups)[0])[^1]);

        Assert.Contains("No spans match in this window.", await Table(client, "select @name from spans where http.route = '/nowhere'"));
        Assert.Contains("note: more spans match than these rows", await Table(client, "select @name from spans limit 1"));
    }

    [Fact]
    public async Task EventsAndSpans_StandInOneTable_ByTime()
    {
        var shop = await ShopAsync();
        await using var client = await ReaderAsync([shop.Service]);
        string table = await Table(client, $"select @tr, @mt, @name, Amount from events, spans where @tr = '{shop.Failed}' order by @t");
        Assert.Contains("events and spans read", table);
        Assert.Equal(["null|POST /pay|null", "null|SELECT orders|null", "Payment refused|null|1"], Rows(table).Select(static r => string.Join('|', Cells(r)[1..])));
    }

    [Fact]
    public async Task ASubquery_ReadsTheOtherSource_AndTheProfilesServicesAlone()
    {
        var shop = await ShopAsync();
        await using var mine = await ReaderAsync([shop.Service]);
        await using var all  = await ReaderAsync([]);

        string events = await Table(mine, "select @mt from events where @tr in (select @tr from spans where @status = 'Error')");
        Assert.Equal(["Payment refused"], Rows(events));

        string spans = await Table(mine, "select @name from spans where @tr in (select @tr from events where @l = 'Error') order by @t");
        Assert.Equal(["POST /pay", "SELECT orders"], Rows(spans));

        // The trace of the other service failed too, and one span of it is this service's: that a span the profile does not
        // see is in a trace is not said, whichever way it is asked.
        foreach (string query in new[]
                 {
                     "select @name from spans where @tr in (select @tr from spans where @status = 'Error')",
                     "select @name from spans where @tr in (select @tr from events where @l = 'Error')",
                     "select @name from spans where @tr in (select @tr from events, spans where @l = 'Error' or @status = 'Error')",
                     $"select @name, count(*) from events, spans where @tr in (select @tr from spans where @service = '{shop.Other}') group by @name",
                 })
        {
            Assert.DoesNotContain("GET /price", await Table(mine, query));
            Assert.Contains("GET /price", await Table(all, query));
        }
        foreach (string source in new[] { "spans", "events, spans" })
        {
            string fields = source == "spans" ? "@service, @name" : "@service, @name, @mt";
            string seen   = await Table(mine, $"select {fields}, count(*) from {source} group by {fields}");
            Assert.DoesNotContain(shop.Other, seen);
            Assert.DoesNotContain("secret-place", seen);
            Assert.DoesNotContain("Nobody", seen);
            Assert.Contains("GET /price", seen);
        }
    }

    // ── A profile of some services, and the span another was called from ──────

    [Theory]
    [InlineData("select @parent from spans")]
    [InlineData("select @name from spans order by @parent")]
    [InlineData("select @parent, count(*) from spans group by @parent")]
    [InlineData("select @tr, first(@parent) from spans group by @tr")]
    [InlineData("select count(@parent) from spans")]
    [InlineData("select count(where has(@parent)) from spans")]
    [InlineData("select first(@name where @parent = null) from spans")]
    [InlineData("select @name from spans where @parent = null")]
    [InlineData("select @name from spans where @parent != '0000000000000001'")]
    [InlineData("select @name from spans where @sp = @parent")]
    [InlineData("select @name from spans where @parent = @sp")]
    [InlineData("select @name from spans where not has(@parent)")]
    [InlineData("select @name from spans where isDefined(@parent)")]
    [InlineData("select @name from spans where @parent in ['0000000000000001']")]
    [InlineData("select @name from spans where @parent like '00%'")]
    [InlineData("select @name from spans where startsWith(@parent, '0')")]
    [InlineData("select @name from spans where contains(@parent, '0')")]
    [InlineData("select @name from spans where endsWith(@parent, '0')")]
    [InlineData("select @name from spans where regexMatch(@parent, '^0')")]
    [InlineData("select @name from spans where length(@parent) > 3")]
    [InlineData("select @name from spans where fromJson(@parent).a = 1")]
    [InlineData("select @name from spans where has(fromJson(@parent).a)")]
    [InlineData("select @name from spans where @parent in (select @sp from spans)")]
    [InlineData("select @name from spans where @sp in (select @parent from spans)")]
    [InlineData("select @mt from events where @sp in (select @parent from spans)")]
    [InlineData("select @mt from events where @tr in (select @tr from spans where @name = 'a' or has(@parent))")]
    [InlineData("select @parent from events, spans")]
    [InlineData("select @name from events, spans where has(@parent)")]
    public async Task TheParentOfASpan_IsForAProfileOfEveryService(string query)
    {
        await ReadyAsync(host);
        await using var mine = await ReaderAsync(["some-service"]);
        Assert.Contains("@parent is not available to a profile limited to services", await Refusal(mine, query));

        await using var all = await ReaderAsync([]);
        var (text, _) = await Call(all, "logs_query", ("query", query));
        Assert.DoesNotContain("limited to services", text);
    }

    [Fact]
    public async Task AProfileOfEveryService_FollowsASpanToTheOneItWasCalledFrom()
    {
        var shop = await ShopAsync();
        await using var client = await ReaderAsync([]);
        string table = await Table(client, $"select @service, @name from spans where @tr = '{shop.Foreign}' and @sp in (select @parent from spans where @name = 'GET /price')");
        Assert.Equal([$"{shop.Other}|GET /secret-place"], Rows(table).Select(static r => string.Join('|', Cells(r))));
        // Of all the spans there are, which SQL lets one leave unsaid.
        string root = await Table(client, $"select @name from spans where @tr = '{shop.Foreign}' and @sp in (select @parent from spans)");
        Assert.Equal(["GET /secret-place"], Rows(root));
    }

    // ── What is hidden ────────────────────────────────────────────────────────

    /// <summary>An event and a span of one trace, each with every one of the fields; what a rule hides is named by the rule.</summary>
    private async Task<(string Service, TraceId Trace, string Tag)> HiddenAsync()
    {
        await ReadyAsync(host);
        var admin      = host.CreateClient();
        string service = McpTesting.NewService(), tag = Guid.NewGuid().ToString("N")[..8];
        var    trace   = NewTraceId();
        foreach (object rule in new object[]
                 {
                     new { field = "all.pin",    action = "hash",   services = new[] { service } },
                     new { field = "all.gone",   action = "remove", services = new[] { service } },
                     new { field = "docpin",     action = "hash",   services = new[] { service } },
                     new { field = "log.pin",    action = "hash",   services = new[] { service }, signals = new[] { "logs" } },
                     new { field = "span.pin",   action = "hash",   services = new[] { service }, signals = new[] { "traces" } },
                     new { field = "kept.log",   action = "keep",   services = new[] { service }, signals = new[] { "logs" } },
                     new { field = "kept.span",  action = "keep",   services = new[] { service }, signals = new[] { "traces" } },
                     new { field = "kept.both",  action = "keep",   services = new[] { service }, signals = new[] { "logs", "traces" } },
                 })
            await RuleAsync(admin, rule);

        string[] fields = ["all.pin", "all.gone", "log.pin", "span.pin", "kept.log", "kept.span", "kept.both", "open.field"];
        long t0 = Ago(TimeSpan.FromMinutes(4));
        Write(host, new Span(trace, NewSpanId(), service, "read " + tag, t0)
        {
            Attributes = [.. fields.Select(f => (f, (object?)$"{f}-of-span-{tag}")), ("mail", "someone@example.com"), ("body", $$"""{"all":{"docpin":"in-doc-{{tag}}"},"open":"seen"}""")],
        });
        var logged = new McpTesting.Event(service, "Read") { At = DateTimeOffset.FromUnixTimeMilliseconds(t0 / Ms + 100), Properties = { ["@tr"] = trace.ToString() } };
        foreach (string f in fields) logged.Properties[f] = $"{f}-of-event-{tag}";
        await McpTesting.IngestAsync(admin, logged);
        return (service, trace, tag);
    }

    /// <summary>What a cell shows of the value a source holds under <paramref name="field"/>.</summary>
    private static string Seen(string answer, string field, string tag) =>
        (answer.Contains($"{field}-of-event-{tag}"), answer.Contains($"{field}-of-span-{tag}")) switch
        {
            (true, true)   => "both",
            (false, false) => McpTesting.Token.IsMatch(answer) ? "token" : "nothing",
            var (ofEvent, _) => (ofEvent ? "event" : "span") + (McpTesting.Token.IsMatch(answer) ? "+token" : ""),
        };

    [Theory]
    // Standard: what no rule names is shown; in the table of both a row shows what the rules of its own signal leave open.
    [InlineData("standard", "events",        "all.pin:token all.gone:nothing log.pin:token span.pin:event open.field:event")]
    [InlineData("standard", "spans",         "all.pin:token all.gone:nothing log.pin:span span.pin:token open.field:span")]
    [InlineData("standard", "events, spans", "all.pin:token all.gone:nothing log.pin:span+token span.pin:event+token open.field:both")]
    // Strict: what no rule keeps is hidden.
    [InlineData("strict",   "events",        "all.pin:token kept.log:event kept.span:token kept.both:event open.field:token")]
    [InlineData("strict",   "spans",         "all.pin:token kept.log:token kept.span:span kept.both:span open.field:token")]
    [InlineData("strict",   "events, spans", "all.pin:token kept.log:event+token kept.span:span+token kept.both:both open.field:token")]
    public async Task AField_IsHiddenByTheRulesOfWhatTheTableReads(string mode, string source, string expected)
    {
        var (service, trace, tag) = await HiddenAsync();
        foreach (string one in expected.Split(' '))
        {
            await using var client = await ReaderAsync([service], mode);   // a profile has so many calls a minute
            var (field, sees) = (one.Split(':')[0], one.Split(':')[1]);
            foreach (string query in new[]
                     {
                         $"select {field} from {source} where @tr = '{trace}'",
                         $"select list({field}) from {source} where @tr = '{trace}'",
                         $"select {field}, count(*) from {source} where @tr = '{trace}' group by {field}",
                     })
                Assert.Equal($"{field}:{sees}", $"{field}:{Seen(await Table(client, query), field, tag)}");

            if (sees is not ("token" or "nothing") && !sees.EndsWith("+token", StringComparison.Ordinal)) continue;
            // And nothing but an equality is asked of what is hidden in any row of the table.
            foreach (string condition in new[] { $"{field} > 'a'", $"{field} like 'a%'", $"startsWith({field}, 'a')", $"length({field}) > 3", $"{field} = @service", $"{field} in (select @service from {source})" })
                await Refusal(client, $"select count(*) from {source} where {condition}");
            foreach (string pick in new[] { $"max({field})", $"p95({field})", $"sum({field})" })
                await Refusal(client, $"select {pick} from {source}");
            await Refusal(client, $"select @tr from {source} order by {field}");
        }
    }

    [Theory]
    [InlineData("log.pin",  "events", "spans")]           // hidden there, shown here
    [InlineData("log.pin",  "spans",  "events")]
    [InlineData("span.pin", "spans",  "events")]
    [InlineData("span.pin", "events", "spans")]
    [InlineData("log.pin",  "spans",  "events, spans")]
    [InlineData("span.pin", "events, spans", "events")]
    public async Task AValueHiddenInOneSource_IsNotFoundWithTheOtherWhereItIsShown(string field, string outer, string inner)
    {
        var (service, _, _) = await HiddenAsync();
        await using var client = await ReaderAsync([service]);
        await Refusal(client, $"select count(*) from {outer} where {field} in (select {field} from {inner})");
    }

    /// <summary>A condition is judged by the rules of what it reads: inside a subquery of that, and past it of the table again.</summary>
    [Theory]
    [InlineData("events", "spans",  "span.pin", "log.pin")]
    [InlineData("spans",  "events", "log.pin",  "span.pin")]
    public async Task AConditionOfASubquery_IsJudgedByWhatTheSubqueryReads(string outer, string inner, string hiddenInside, string hiddenOutside)
    {
        var (service, _, _) = await HiddenAsync();
        await using (var client = await ReaderAsync([service]))
        {
            string inTheTable = outer == "events" ? "@mt" : "@name", inTheSubquery = inner == "events" ? "@mt" : "@name";
            foreach (string condition in new[]
                     {
                         $"@tr in (select @tr from {inner} where {hiddenInside} > 'a')",
                         $"@tr in (select @tr from {inner} where {hiddenInside} like 'a%')",
                         $"@tr in (select @tr from {inner}) and {hiddenOutside} > 'a'",
                         $"@tr in (select @tr from {inner} where @tr != 'x') and startsWith({hiddenOutside}, 'a')",
                         $"@tr in (select @tr from {inner} where @tr in (select @tr from {outer} where {hiddenOutside} > 'a'))",
                         $"@tr in (select @tr from {inner} where @tr in (select @tr from {outer}) and {hiddenInside} > 'a')",
                         // A field shown as it is stored would tell the values of the hidden one.
                         $"{inTheTable} in (select {hiddenInside} from {inner})",
                         $"{hiddenOutside} in (select {inTheSubquery} from {inner})",
                     })
                await Refusal(client, $"select count(*) from {outer} where {condition}");
        }

        // What is hidden in the other alone may be asked where it is shown.
        await using var asked = await ReaderAsync([service]);
        await Table(asked, $"select count(*) from {outer} where @tr in (select @tr from {inner} where {hiddenOutside} > 'a')");
        await Table(asked, $"select count(*) from {outer} where @tr in (select @tr from {inner}) and {hiddenInside} > 'a'");
    }

    [Fact]
    public async Task AToken_FindsTheSpanItIsOf_AndNoFieldThatIsShown()
    {
        var (service, trace, tag) = await HiddenAsync();
        await using var client = await ReaderAsync([service]);
        string token = McpTesting.Token.Match(await Table(client, $"select span.pin from spans where @tr = '{trace}'")).Value;
        string alike = McpTesting.Token.Match(await Table(client, $"select all.pin from spans where @tr = '{trace}'")).Value;
        Assert.NotEmpty(token);
        Assert.NotEmpty(alike);

        Assert.Contains("read " + tag, await Table(client, $"select @name from spans where span.pin = '{token}'"));
        Assert.Contains("read " + tag, await Table(client, $"select @name from events, spans where all.pin = '{alike}'"));
        foreach (string query in new[]
                 {
                     $"select @mt from events where span.pin = '{token}'",       // shown there: the token would be read off
                     $"select @name from spans where log.pin = '{token}'",
                     $"select @name from events, spans where span.pin = '{token}'",   // of the events there it is shown
                     $"select @name from spans where @name = '{token}'",
                     $"select @name from spans where @status = '{token}'",
                     $"select @name from spans where @duration in ['{token}']",
                     $"select @name from events, spans where @kind = '{token}'",
                     $"select @name from spans where '{token}'",
                 })
            Assert.DoesNotContain(tag, await Refusal(client, query));
    }

    /// <summary>A rule that sends a field as it is stored holds for a table of both only when it is a rule for both: what a detector knows is hidden else.</summary>
    [Fact]
    public async Task AFieldKeptInOneSource_IsShownInTheRowsOfThatSourceAlone()
    {
        await ReadyAsync(host);
        var admin      = host.CreateClient();
        string service = McpTesting.NewService();
        const string Card = "4111111111111111";
        await RuleAsync(admin, new { field = "one.card",  action = "keep", services = new[] { service }, signals = new[] { "logs" } });
        await RuleAsync(admin, new { field = "both.card", action = "keep", services = new[] { service }, signals = new[] { "logs", "traces" } });
        long t0 = Ago(TimeSpan.FromMinutes(4));
        Write(host, new Span(NewTraceId(), NewSpanId(), service, "a span", t0) { Attributes = [("one.card", Card), ("both.card", Card)] });
        await McpTesting.IngestAsync(admin, new McpTesting.Event(service, "an event")
            { At = DateTimeOffset.FromUnixTimeMilliseconds(t0 / Ms + 50), Properties = { ["one.card"] = Card, ["both.card"] = Card } });
        await using var client = await ReaderAsync([service]);

        Assert.Contains(Card, await Table(client, "select one.card from events"));
        string token = McpTesting.Token.Match(await Table(client, "select one.card from spans")).Value;
        Assert.NotEmpty(token);
        string[] rows = Rows(await Table(client, "select @name, @mt, one.card, both.card from events, spans order by @t"));
        Assert.Equal(["a span", "null", token, Card], Cells(rows[0]));
        Assert.Equal(["null", "an event", Card, Card], Cells(rows[1]));
        string[] groups = Rows(await Table(client, "select one.card, list(one.card), count(*) as n from events, spans group by one.card"));
        Assert.Equal(2, groups.Length);
        Assert.All(groups, group => Assert.NotEqual(group.Contains(token), group.Contains(Card)));

        // And the token is not looked for where the events show what it is of.
        Assert.Contains("a span", await Table(client, $"select @name from spans where one.card = '{token}'"));
        await Refusal(client, $"select @name from events, spans where one.card = '{token}'");
    }

    /// <summary>One value, in a property of an event and in an attribute of a span: a row, a key or a pick made of both shows one token of it.</summary>
    [Fact]
    public async Task TheSameHiddenValueInBoth_IsOneToken_InEveryPlaceOfATable()
    {
        const string field = "both.pin";
        await ReadyAsync(host);
        var admin      = host.CreateClient();
        string service = McpTesting.NewService(), value = "same-" + Guid.NewGuid().ToString("N")[..8];
        await RuleAsync(admin, new { field, action = "hash", services = new[] { service } });
        long t0 = Ago(TimeSpan.FromMinutes(4));
        Write(host, new Span(NewTraceId(), NewSpanId(), service, "one", t0) { Attributes = [(field, value)] });
        await McpTesting.IngestAsync(admin, new McpTesting.Event(service, "one") { At = DateTimeOffset.FromUnixTimeMilliseconds(t0 / Ms + 50), Properties = { [field] = value } });
        await using var client = await ReaderAsync([service]);

        string group = await Table(client, $"select {field}, count(*) as n, first({field}), last({field}), list({field}) from events, spans group by {field}");
        Assert.Contains("2 events and spans read · 1 group", group);
        Assert.DoesNotContain(value, group);
        string token = McpTesting.Token.Match(group).Value;
        Assert.Equal(5, McpTesting.Token.Matches(group).Count(m => m.Value == token));

        string rows = await Table(client, $"select @name, @mt, {field} from events, spans");
        Assert.Contains("2 rows", rows);
        Assert.DoesNotContain(value, rows);
        Assert.Equal([token], McpTesting.Token.Matches(rows).Select(static m => m.Value).Distinct());

        foreach (string query in new[]
                 {
                     $"select min({field}) from events, spans", $"select @t from events, spans order by {field}", $"select @t from events, spans where {field} like 's%'",
                     $"select @t from events, spans where {field} = @service", $"select count(where {field} > 'a') from events, spans",
                 })
            Assert.DoesNotContain(value, await Refusal(client, query));
        foreach (string source in new[] { "events", "spans" })
            Assert.Contains(token, await Table(client, $"select {field} from {source}"));
    }

    /// <summary>
    /// A value the rules hide in one source and show in the other, the same in both: each row of a table of the two shows it by
    /// the rules for that row, and rows that show it differently are not one group.
    /// </summary>
    [Theory]
    [InlineData("hash",   "traces", "standard", "ivan.petrov")]
    [InlineData("hash",   "logs",   "standard", "ivan.petrov")]
    [InlineData("remove", "traces", "standard", "ivan.petrov")]
    [InlineData("remove", "logs",   "standard", "ivan.petrov")]
    [InlineData("keep",   "logs",   "strict",   "ivan.petrov")]
    [InlineData("keep",   "traces", "strict",   "ivan.petrov")]
    [InlineData("keep",   "logs",   "standard", "4111 1111 1111 1111")]
    [InlineData("keep",   "traces", "standard", "4111 1111 1111 1111")]
    public async Task AValueOfTheTwoSources_IsShownByTheRulesForItsRow(string action, string signal, string mode, string value)
    {
        await ReadyAsync(host);
        var admin      = host.CreateClient();
        string service = McpTesting.NewService();
        foreach (string ruled in new[] { "buyer.tag", "*.docpin" })
            await RuleAsync(admin, new { field = ruled, action, services = new[] { service }, signals = new[] { signal } });
        long   t0  = Ago(TimeSpan.FromMinutes(4));
        string doc = $$"""{"docpin":"{{value}}"}""", xml = $"<r><docpin>{value}</docpin></r>";
        Write(host, new Span(NewTraceId(), NewSpanId(), service, "a span", t0) { Attributes = [("buyer.tag", value), ("doc", doc), ("xml", xml)] });
        await McpTesting.IngestAsync(admin, new McpTesting.Event(service, "an event")
            { At = DateTimeOffset.FromUnixTimeMilliseconds(t0 / Ms + 900), Properties = { ["buyer.tag"] = value, ["doc"] = doc, ["xml"] = xml } });
        bool ofEvents = action == "keep" == (signal == "logs");
        var (open, hidden) = ofEvents ? ("an event", "a span") : ("a span", "an event");

        foreach (string field in new[] { "buyer.tag", "fromJson(doc).docpin", "fromXml(xml, '/r/docpin/text()')", "doc" })
        {
            await using var client = await ReaderAsync([service], mode);   // a profile has so many calls a minute
            if (field == "doc" && action == "keep") continue;   // a rule that keeps what is in a document does not keep its text
            Assert.Contains(value,       await Table(client, $"select {field} from {(ofEvents ? "events" : "spans")}"));
            Assert.DoesNotContain(value, await Table(client, $"select {field} from {(ofEvents ? "spans" : "events")}"));
            // A keep on a place in a document counts in a table when it holds for all the rows of it.
            bool kept = field != "buyer.tag" && action == "keep";

            foreach (string query in new[]
                     {
                         $"select @name, @mt, {field} from events, spans",
                         $"select @name, @mt, first({field}) from events, spans group by @name, @mt",
                         $"select @name, @mt, list({field}) from events, spans group by @name, @mt",
                         $"select {field}, first(@name), first(@mt) from events, spans group by {field}",
                     })
            {
                string[] rows = Rows(await Table(client, query));
                Assert.Equal(2, rows.Length);
                string shown = rows.Single(row => row.Contains(open)), other = rows.Single(row => row.Contains(hidden));
                Assert.Equal(!kept, shown.Contains(value));
                Assert.Equal(kept, McpTesting.Token.IsMatch(shown));
                Assert.DoesNotContain(value, other);
            }
            Assert.Contains("2 groups", await Table(client, $"select first(@t where has(@mt)) as e, first(@t where has(@name)) as s from events, spans group by {field}"));
        }

        await using var asked = await ReaderAsync([service], mode);
        await Refusal(asked, "select count(*) from events where buyer.tag in (select buyer.tag from spans)");
        await Refusal(asked, "select count(*) from events, spans where buyer.tag in (select buyer.tag from events, spans)");
        if (!char.IsDigit(value[0])) await Refusal(asked, "select min(buyer.tag) from events, spans");   // of what a detector alone finds the least may be asked, as in the logs
        if (McpTesting.Token.Match(await Table(asked, $"select buyer.tag from {(ofEvents ? "spans" : "events")}")) is { Success: true } token)
            foreach (string query in new[]
                     {
                         $"select buyer.tag from events, spans where buyer.tag = '{token}'", $"select buyer.tag from {(ofEvents ? "events" : "spans")} where buyer.tag = '{token}'",
                         $"select first(buyer.tag where buyer.tag = '{token}') from events, spans", $"select count(where buyer.tag in ['{token}']) from events, spans",
                     })
                Assert.DoesNotContain(value, await Refusal(asked, query));
    }

    /// <summary>
    /// A rule for one of the two sources on a document itself: what a query finds in it is shown in a table of both as in a
    /// table of its own source, and the document beside it is no other row's.
    /// </summary>
    [Theory]
    [InlineData("keep",   "logs",   "strict",   "ivan.petrov")]
    [InlineData("keep",   "traces", "strict",   "ivan.petrov")]
    [InlineData("keep",   "logs",   "standard", "4111 1111 1111 1111")]
    [InlineData("keep",   "traces", "standard", "4111 1111 1111 1111")]
    [InlineData("hash",   "logs",   "standard", "ivan.petrov")]
    [InlineData("hash",   "traces", "standard", "ivan.petrov")]
    [InlineData("remove", "logs",   "standard", "ivan.petrov")]
    [InlineData("remove", "traces", "standard", "ivan.petrov")]
    public async Task ADocumentOfTheTwoSources_IsShownAsInATableOfItsOwn(string action, string signal, string mode, string value)
    {
        await ReadyAsync(host);
        var admin      = host.CreateClient();
        string service = McpTesting.NewService();
        await RuleAsync(admin, new { field = "paper", action, services = new[] { service }, signals = new[] { signal } });
        long   t0  = Ago(TimeSpan.FromMinutes(4));
        string doc = $$"""{"sku":"{{value}}"}""";
        Write(host, new Span(NewTraceId(), NewSpanId(), service, "a span", t0) { Attributes = [("paper", doc)] });
        await McpTesting.IngestAsync(admin, new McpTesting.Event(service, "an event")
            { At = DateTimeOffset.FromUnixTimeMilliseconds(t0 / Ms + 900), Properties = { ["paper"] = doc } });

        await using var client = await ReaderAsync([service], mode);
        foreach (string field in new[] { "fromJson(paper).sku", "paper" })
        {
            string ofEvent = Assert.Single(Rows(await Table(client, $"select {field} from events"))), ofSpan = Assert.Single(Rows(await Table(client, $"select {field} from spans")));
            // The keep of a document does not keep the detectors from a place in it.
            Assert.Equal(field != "paper" && action == "keep" && mode == "standard", ofEvent == ofSpan);
            foreach (string query in new[] { $"select @name, @mt, {field} from events, spans", $"select first(@name), first(@mt), first({field}) from events, spans group by {field}" })
            {
                string[] rows = Rows(await Table(client, query));
                Assert.Equal(2, rows.Length);
                Assert.EndsWith(ofEvent, rows.Single(static row => row.Contains("an event")));
                Assert.EndsWith(ofSpan,  rows.Single(static row => row.Contains("a span")));
            }
        }
        // Where the place is shown alike, what it stands in is still not.
        string[] beside = Rows(await Table(client, "select fromJson(paper).sku, list(paper), count(*) from events, spans group by fromJson(paper).sku"));
        Assert.Equal(2, beside.Length);
    }

    /// <summary>
    /// A hidden key of a span is one of the services with the same rules about it, as one of an event is; the rules about it
    /// are those on the name of a span, on an attribute as the traces rules spell it, or on either.
    /// </summary>
    [Theory]
    [InlineData(QuerySource.Spans)]
    [InlineData(QuerySource.Events | QuerySource.Spans)]
    public void AHiddenKeyOfASpan_IsOneOfTheServicesWithTheSameRulesAboutIt(QuerySource source)
    {
        static McpMaskRule Of(string field, MaskAction action, params string[] services) =>
            new() { Id = Guid.NewGuid().ToString(), Field = field, Action = action, Services = services, Signals = McpSignals.Traces };
        void Apart(bool apart, string path, string text, params McpMaskRule[] rules)
        {
            MaskingPolicy For(McpSignals signal) => new(McpMaskingMode.Standard, rules, MaskDetectors.Default, new byte[32], new TokenVault(), signal);
            var (logs, traces) = (For(McpSignals.Logs), For(McpSignals.Traces));
            var kinds = new RowKinds(MaskingPolicy.ForTable(source, logs, traces),
                                     source == QuerySource.Spans ? null : logs, MaskingPolicy.ForTable(QuerySource.Spans, logs, traces), ["one", "two"]);
            var key = KeyForms.For(kinds)!.Of(path);
            string? one = key.In(true, "one", text), two = key.In(true, "two", text);
            Assert.True(one is not null && two is not null || !apart, $"{path} of {string.Join(", ", rules.Select(static r => r.Field))} is shown as stored");
            Assert.True(apart == (one != two), $"{path} of {string.Join(", ", rules.Select(static r => r.Field))}");
        }
        const string document = "{\"pin\":1}";

        // The name of a span, and what stands in it.
        Apart(true,  "@name",     "pay ivan", Of("@name", MaskAction.Hash), Of("@name", MaskAction.Remove, "one"));
        Apart(false, "@name",     "pay ivan", Of("@name", MaskAction.Hash), Of("@@name", MaskAction.Remove, "one"));
        Apart(false, "@name",     "pay ivan", Of("@name", MaskAction.Hash), Of("other", MaskAction.Remove, "one"));
        Apart(true,  "@name.pin", "ivan",     Of("@name", MaskAction.Hash), Of("@name", MaskAction.Remove, "one"));
        Apart(true,  "@name.pin", "ivan",     Of("@name", MaskAction.Hash), Of("@@name", MaskAction.Remove, "one"));
        Apart(false, "@name.pin", "ivan",     Of("@name", MaskAction.Hash), Of("other", MaskAction.Remove, "one"));

        // An attribute, whose sign of its own is doubled in a rule.
        Apart(true,  "@code", "ivan", Of("@@code", MaskAction.Hash), Of("@@code", MaskAction.Remove, "one"));
        Apart(false, "@code", "ivan", Of("@@code", MaskAction.Hash), Of("@code", MaskAction.Remove, "one"));
        Apart(true,  "code",  "ivan", Of("code", MaskAction.Hash), Of("code", MaskAction.Remove, "one"));

        // A document in it: hidden whole in every row nothing of it is shown, and else the rules about what it holds tell. The
        // events beside the spans have a property of that name, which the rule is not about.
        Apart(source != QuerySource.Spans, "@code", document, Of("@@code", MaskAction.Hash), Of("pin", MaskAction.Remove, "one"));
        Apart(true,  "@code", document, Of("pin", MaskAction.Hash), Of("@@code.pin", MaskAction.Remove, "one"));
        // So of a name that is a document: the rules for attributes are about what stands in it, unless it is hidden whole.
        Apart(true,  "@name", document, Of("pin", MaskAction.Hash), Of("pin", MaskAction.Remove, "one"));
        Apart(true,  "@name", document, Of("pin", MaskAction.Hash), Of("@@name.pin", MaskAction.Remove, "one"));
        Apart(false, "@name", document, Of("pin", MaskAction.Hash), Of("@name.pin", MaskAction.Remove, "one"));
        Apart(false, "@name", document, Of("@name", MaskAction.Hash), Of("pin", MaskAction.Remove, "one"));
        Apart(false, "@name", "mail x@example.com", Of("pin", MaskAction.Remove, "one"), Of("name", MaskAction.Hash, "one"), Of("@@name", MaskAction.Hash, "one"));
    }

    /// <summary>
    /// Where its name begins with an at sign, a property of the events and an attribute of the spans go by two paths in the
    /// rules, <c>@doc</c> and <c>@@doc</c>. A key of that name is one group of the two only where the rules are about both.
    /// </summary>
    [Fact]
    public void AKeyWithAnAtSign_IsOneOfBothSources_OnlyWhereNoRuleIsAboutIt()
    {
        void Apart(bool apart, string path, string text, params string[] fields) =>
            ApartBy(apart, McpMaskingMode.Standard, path, text, [.. fields.Select(static field => (field, MaskAction.Hash))]);
        void ApartBy(bool apart, McpMaskingMode mode, string path, string text, params (string Field, MaskAction Action)[] fields)
        {
            McpMaskRule[] rules = [.. fields.Select(static of => new McpMaskRule { Id = of.Field, Field = of.Field, Action = of.Action, Signals = McpSignals.Logs | McpSignals.Traces })];
            MaskingPolicy For(McpSignals signal) => new(mode, rules, MaskDetectors.Default, new byte[32], new TokenVault(), signal);
            var (logs, traces) = (For(McpSignals.Logs), For(McpSignals.Traces));
            var key = KeyForms.For(new RowKinds(MaskingPolicy.ForTable(QuerySource.Events | QuerySource.Spans, logs, traces), logs, MaskingPolicy.ForTable(QuerySource.Spans, logs, traces), ["one"]))!.Of(path);
            Assert.True(apart == (key.In(false, "one", text) != key.In(true, "one", text)), $"{path} {text} of {string.Join(", ", fields)}");
        }
        foreach (string text in new[] { "ivan", "{\"pin\":\"ivan\"}", "<r><pin>ivan</pin></r>", "[ivan] signed in", "\"ivan\"" })
        {
            foreach (string field in new[] { "@doc", "@@doc", "@d*", "@@d*", "*@@doc" })
                foreach (string path in new[] { "@doc", "@doc.0", "@doc.box" }) Apart(true, path, text, field);
            foreach (string field in new[] { "*doc", "@*" }) Apart(true, "@doc", text, field);   // of both, and it may say one thing of each
            Apart(false, "@doc", text, "doc");   // it may be about what stands in it, and nothing there is called so
            Apart(false, "@doc", text);
            Apart(false, "@doc", text, "@other.pin", "other.pin");
            Apart(true,  "@doc", text, "@doc", "@@doc");   // by a rule each, which may say different things
            Apart(false, "doc",  text, "doc");
            Apart(false, "doc",  text, "d*");
        }
        // Rules about what stands in it, one of which is about that of one source alone, though its beginning fits both.
        foreach (string field in new[] { "@doc.pin", "@@doc.pin", "@d*.pin", "@@doc*n", "*@@doc.pin", "@*@doc.pin" }) Apart(true, "@doc", "{\"pin\":\"ivan\"}", field);
        foreach (string field in new[] { "pin", "*.pin", "*pin*" }) Apart(true, "@doc", "{\"pin\":\"ivan\"}", field);
        Apart(false, "@doc", "{\"pin\":\"ivan\"}", "other", "*.other");   // shown as it is stored
        // One rule, and what it says of the value of an event is not what it says of that of a span.
        const string Words = "[ivan.petrov] signed in", Card = "4111 1111 1111 1111";
        ApartBy(true, McpMaskingMode.Strict,   "@name.x",  Words, ("@name", MaskAction.Keep), ("other", MaskAction.Remove));
        ApartBy(true, McpMaskingMode.Standard, "@a.@a1.y", Card,  ("@a*",   MaskAction.Keep));
        ApartBy(true, McpMaskingMode.Standard, "@a.@a",    Words, ("@a",    MaskAction.KeepLast4));
        ApartBy(true, McpMaskingMode.Standard, "@name.pin", "{\"b\":\"ivan.petrov\"}", ("@name", MaskAction.KeepLast4), ("other", MaskAction.Remove));
        // Strict mode hides both alike.
        foreach (string path in new[] { "@doc", "@name.x", "@a.@a" }) ApartBy(false, McpMaskingMode.Strict, path, "ivan", ("other", MaskAction.Remove));
    }

    /// <summary>
    /// Where any rule hides, documents are looked into, and what stands too deep in one is hidden then though no rule names
    /// it. A source without such a rule shows it, and is no group with the other.
    /// </summary>
    [Theory]
    [InlineData(McpSignals.Logs)]
    [InlineData(McpSignals.Traces)]
    public void ADocumentThatIsLookedIntoInOneSourceAlone_IsNoKeyOfBoth(McpSignals signal)
    {
        McpMaskRule[] rules = [new McpMaskRule { Id = "r", Field = "other.pin", Action = MaskAction.Hash, Signals = signal }];
        MaskingPolicy For(McpSignals of) => new(McpMaskingMode.Standard, rules, MaskDetectors.Default, new byte[32], new TokenVault(), of);
        var (logs, traces) = (For(McpSignals.Logs), For(McpSignals.Traces));
        foreach (string path in new[] { "doc", "@doc" })
        {
            var key = KeyForms.For(new RowKinds(MaskingPolicy.ForTable(QuerySource.Events | QuerySource.Spans, logs, traces), logs, MaskingPolicy.ForTable(QuerySource.Spans, logs, traces), []))!.Of(path);
            foreach (string text in new[] { string.Concat(Enumerable.Repeat("{\"a\":", 30)) + "\"ivan\"" + new string('}', 30), "<!DOCTYPE r [<!ENTITY who \"ivan\">]><r>1</r>" })
            {
                Assert.NotNull(key.In(ofSpan: signal == McpSignals.Traces, "one", text));
                Assert.Null(key.In(ofSpan: signal != McpSignals.Traces, "one", text));
            }
            foreach (string text in new[] { "{\"a\":1}", "ivan" }) Assert.Equal((null, null), (key.In(false, "one", text), key.In(true, "one", text)));
        }
    }

    /// <summary>The same as the tool answers it: what is hidden in one row is not told by the row of the other source it would be counted with.</summary>
    [Theory]
    [InlineData("@doc",  "remove", "@doc",              "{\"who\":\"ivan.petrov\"}")]
    [InlineData("@@doc", "remove", "@doc",              "{\"who\":\"ivan.petrov\"}")]
    [InlineData("@d*",   "hash",   "@doc",              "<who>ivan.petrov</who>")]
    [InlineData("@@doc", "hash",   "@doc",              "[ivan.petrov] signed in")]
    [InlineData("@@doc", "hash",   "@doc",              "ivan.petrov")]
    [InlineData("@doc",  "hash",   "fromJson(@doc).box", "{\"box\":\"{\\\"who\\\":\\\"ivan.petrov\\\"}\"}")]
    [InlineData("@@doc", "hash",   "fromJson(@doc).box", "{\"box\":\"{\\\"who\\\":\\\"ivan.petrov\\\"}\"}")]
    public async Task AKeyWithAnAtSign_HiddenInOneSource_IsNoGroupWithTheOther(string field, string action, string key, string value)
    {
        await ReadyAsync(host);
        var admin      = host.CreateClient();
        string service = McpTesting.NewService();
        await RuleAsync(admin, new { field, action, services = new[] { service } });
        long t0 = Ago(TimeSpan.FromMinutes(4));
        Write(host, new Span(NewTraceId(), NewSpanId(), service, "a span", t0) { Attributes = [("@doc", value)] });
        await McpTesting.IngestAsync(admin, new McpTesting.Event(service, "an event") { At = DateTimeOffset.FromUnixTimeMilliseconds(t0 / Ms + 900), Properties = { ["@doc"] = value } });

        var (open, hidden) = field.StartsWith("@@", StringComparison.Ordinal) ? ("an event", "a span") : ("a span", "an event");
        await using var client = await ReaderAsync([service]);
        foreach (string query in new[]
                 {
                     $"select @name, @mt, {key} from events, spans",
                     $"select {key}, count(*) as n, first(@mt), first(@name) from events, spans group by {key}",
                     $"select {key}, list(@doc), first(@mt), first(@name) from events, spans group by {key}",
                 })
        {
            string[] rows = Rows(await Table(client, query));
            Assert.Equal(2, rows.Length);
            Assert.Contains("ivan.petrov",       rows.Single(row => row.Contains(open)));
            Assert.DoesNotContain("ivan.petrov", rows.Single(row => row.Contains(hidden)));
        }
    }

    /// <summary>
    /// Strict mode lets a true and a false pass where no rule is about them. In a document it hides whole every rule of the
    /// table counts for every row of it: a flag that a rule cuts for one service is hidden, whatever the mode does in another.
    /// </summary>
    [Theory]
    [InlineData("events",        "logs")]
    [InlineData("spans",         "traces")]
    [InlineData("events, spans", "logs")]
    [InlineData("events, spans", "traces")]
    public async Task AFlagInAHiddenDocument_IsHiddenByARuleOfAnyRow(string source, string signal)
    {
        await ReadyAsync(host);
        var admin = host.CreateClient();
        string ruled = McpTesting.NewService(), free = McpTesting.NewService();
        await RuleAsync(admin, new { field = "is_blocked", action = "keepLast4", services = new[] { ruled }, signals = new[] { signal } });
        await RuleAsync(admin, new { field = "is_open", action = "keep", services = new[] { ruled }, signals = new[] { signal } });
        long t0 = Ago(TimeSpan.FromMinutes(4));
        const string doc = "{\"is_blocked\":true,\"is_open\":true}";
        foreach (string service in new[] { ruled, free })
        {
            await McpTesting.IngestAsync(admin, new McpTesting.Event(service, "an event") { At = DateTimeOffset.FromUnixTimeMilliseconds(t0 / Ms + 900), Properties = { ["doc"] = doc } });
            Write(host, new Span(NewTraceId(), NewSpanId(), service, "a span", t0) { Attributes = [("doc", doc)] });
        }
        await using var client = await ReaderAsync([ruled, free], "strict");
        Assert.DoesNotContain("true", await Table(client, $"select @service, fromJson(doc).is_blocked from {source}"));
        Assert.All(Rows(await Table(client, $"select @service, fromJson(doc).is_open from {source}")), static row => Assert.EndsWith("true", row));
    }

    /// <summary>
    /// The server remembers which values the tokens of its answers stand for, of the latest ones: a table of a thousand
    /// groups, of which one is shown, may not push the tokens of the answers before it out.
    /// </summary>
    [Fact]
    public async Task OnlyTheTokensThatAreShown_AreRemembered()
    {
        await ReadyAsync(host);
        var admin      = host.CreateClient();
        string service = McpTesting.NewService(), tag = Guid.NewGuid().ToString("N")[..8];
        await RuleAsync(admin, new { field = "shown.pin", action = "hash", services = new[] { service }, signals = new[] { "traces" } });
        string[] values = [.. Enumerable.Range(0, 6).Select(i => "pin-" + i + "-" + tag)];
        long t0 = Ago(TimeSpan.FromMinutes(4));
        Write(host, [.. values.Select((value, i) => new Span(NewTraceId(), NewSpanId(), service, "a span", t0 + i * Ms) { Attributes = [("shown.pin", value)] })]);

        await using var client = await ReaderAsync([service]);
        string table = await Table(client, "select shown.pin, count(*) as n, last(@name) from events, spans group by shown.pin limit 1");
        Assert.Contains("6 groups", table);
        var store = host.Services.GetRequiredService<McpStore>();
        string[] known = [.. values.Where(value =>
            MaskToken.TryParse(store.Current.Standard.TokenOfText(value, isNumber: false, remember: false), out ulong token) && store.Vault.TryResolve(token, out _))];
        Assert.Equal([values[5]], known);   // the newest, which is the row
    }

    /// <summary>A rule that is about one service alone, for a profile that reads another beside it.</summary>
    [Theory]
    [InlineData("spans")]
    [InlineData("events")]
    [InlineData("events, spans")]
    public async Task ARuleOfOneService_HidesInTheRowsOfThatServiceAlone(string source)
    {
        await ReadyAsync(host);
        var admin = host.CreateClient();
        string ruled = McpTesting.NewService(), free = McpTesting.NewService();
        const string value = "ivan.petrov";
        await RuleAsync(admin, new { field = "buyer.tag", action = "hash", services = new[] { ruled.ToUpperInvariant() } });
        long t0 = Ago(TimeSpan.FromMinutes(4));
        foreach (string service in new[] { ruled, free })
        {
            if (source != "events") Write(host, new Span(NewTraceId(), NewSpanId(), service, "a span", t0) { Attributes = [("buyer.tag", value)] });
            if (source != "spans")
                await McpTesting.IngestAsync(admin, new McpTesting.Event(service, "an event") { At = DateTimeOffset.FromUnixTimeMilliseconds(t0 / Ms + 900), Properties = { ["buyer.tag"] = value } });
        }
        await using var client = await ReaderAsync([ruled, free]);
        foreach (string query in new[]
                 {
                     $"select @service, buyer.tag from {source}",
                     $"select @service, list(buyer.tag) from {source} group by @service",
                     $"select buyer.tag, list(@service) from {source} group by buyer.tag",
                 })
        {
            string[] rows = Rows(await Table(client, query));
            Assert.Equal(query.Contains("group") || source != "events, spans" ? 2 : 4, rows.Length);
            foreach (string row in rows)
            {
                Assert.NotEqual(row.Contains(ruled), row.Contains(free));
                Assert.Equal(row.Contains(free), row.Contains(value));
                Assert.Equal(row.Contains(ruled), McpTesting.Token.IsMatch(row));
            }
        }
    }

    [Theory]
    [InlineData("spans")]
    [InlineData("events, spans")]
    public async Task APlaceInADocumentOfAnAttribute_IsJudgedByItsWayDown(string source)
    {
        await ReadyAsync(host);
        var admin      = host.CreateClient();
        string service = McpTesting.NewService(), pin = "pin-" + Guid.NewGuid().ToString("N")[..8];
        await RuleAsync(admin, new { field = "HolderPin", action = "hash", services = new[] { service } });
        Write(host, new Span(NewTraceId(), NewSpanId(), service, "call", Ago(TimeSpan.FromMinutes(4)))
        {
            Attributes =
            [
                ("req", $$$"""{"order":{"id":7,"HolderPin":"{{{pin}}}"}}"""), ("rep", $"<Reply><Code>E1</Code><HolderPin>{pin}</HolderPin></Reply>"),
                ("cut", $$"""{"order":{"id":7,"HolderPin":"{{pin}}","rest":"abc"""),
            ],
        });
        const string Json = "fromJson(req).order.HolderPin", Xml = "fromXml(rep, '/Reply/HolderPin')";

        await using (var client = await ReaderAsync([service]))
        {
            string table = await Table(client, $"select req, rep, cut, {Json}, {Xml}, fromJson(req).order.id, fromXml(rep, '/Reply/Code') from {source}");
            Assert.DoesNotContain(pin, table);
            Assert.Contains("…(cut)", table);
            Assert.Contains("E1", table);
            foreach (string place in new[] { Json, Xml })
            {
                Assert.Contains("call", await Table(client, $"select @name from {source} where {place} = '{pin}'"));    // an equality, as anywhere
                Assert.Contains("match in this window", await Table(client, $"select @name from {source} where {place} = 'other'"));
            }
        }
        await using var asked = await ReaderAsync([service]);
        foreach (string place in new[] { Json, Xml })
            foreach (string query in new[]
                     {
                         $"select @name from {source} where {place} > 'a'", $"select min({place}) from {source}", $"select @name from {source} order by {place}",
                         $"select p95({place}) from {source}",
                     })
                Assert.DoesNotContain(pin, await Refusal(asked, query));
        Assert.DoesNotContain(pin, await Refusal(asked, $"select @name from {source} where {Json} like 'p%'"));
    }

    /// <summary>A sum tells of a value as a cell does: what a detector knows is not in it, and that it is not is said.</summary>
    [Theory]
    [InlineData("spans")]
    [InlineData("events, spans")]
    public async Task ANumberOfAnAttribute_IsLeftOutOfASum_AsAPropertysIs(string source)
    {
        await ReadyAsync(host);
        string service = McpTesting.NewService();
        long   t0      = Ago(TimeSpan.FromMinutes(4));
        object[] paid  = [4111111111111111L, 10, 20, "30.00"];
        Write(host, [.. paid.Select((value, i) => new Span(NewTraceId(), NewSpanId(), service, "pay", t0 + i * Ms)
            { Attributes = [("paid", value), ("doc", $$"""{"n":{{(value is string ? "40" : value)}}}""")] })]);
        await using var client = await ReaderAsync([service]);

        string table = await Table(client, $"select sum(paid) as s, max(paid) as m, count(paid) as c, first(@name) as f from {source}");
        Assert.Contains("note: 1 value was left out of sum, min, max, avg and percentiles: by their digits they are card numbers", table);
        Assert.Contains("note: 1 value was left out of sum, min, max, avg and percentiles: numbers stored as text", table);
        Assert.Equal(["30", "20", "4", "pay"], Cells(Rows(table)[0]));

        string inside = await Table(client, $"select sum(fromJson(doc).n) as s, p99(fromJson(doc).n) as p, first(@name) as f from {source}");
        Assert.Contains("1 value was left out", inside);
        Assert.Equal(["70", "40", "pay"], Cells(Rows(inside)[0]));
        Assert.DoesNotContain("411111", table + inside);
    }

    [Fact]
    public async Task WhatADetectorKnows_AndWhatIsInADocument_IsHiddenInAnAttributeToo()
    {
        var (service, trace, tag) = await HiddenAsync();
        await using var client = await ReaderAsync([service]);
        foreach (string source in new[] { "spans", "events, spans" })
        {
            string table = await Table(client, $"select mail, body, fromJson(body).all.docpin, fromJson(body).open from {source} where @tr = '{trace}' and has(mail)");
            Assert.DoesNotContain("someone@example.com", table);
            Assert.DoesNotContain("in-doc-" + tag, table);
            Assert.Contains("seen", table);
        }
        var shop = await ShopAsync();
        await using var shopper = await ReaderAsync([shop.Service]);
        Assert.DoesNotContain("4111111111111111", await Table(shopper, "select card.number from spans where has(card.number)"));
    }

    [Fact]
    public async Task InStrictMode_ASpansOwnFieldsAreShown_BesideTheEventsToo()
    {
        var shop = await ShopAsync();
        // Attributes hidden in Strict mode, each equal to a field of the span's own.
        var twins = NewTraceId();
        Write(host, new Span(twins, NewSpanId(), shop.Service, "check", Ago(TimeSpan.FromMinutes(3)))
            { Duration = 42 * Ms, Status = SpanStatusCode.Error, Attributes = [("score", 42), ("result", "Error"), ("step", "check")] });
        await using var client = await ReaderAsync([shop.Service], "strict");

        string spans = await Table(client, "select @name, @duration, @status, @kind, http.route from spans where @duration >= 900");
        Assert.Contains("POST /pay", spans);     // a rule alone hides the name, as in the trace tools
        Assert.DoesNotContain("  /pay", spans);
        Assert.Contains("900", spans);
        Assert.Contains("Error", spans);
        Assert.Contains("Server", spans);

        Assert.Equal([["Error", "900", "POST /pay"]],
            Rows(await Table(client, "select @status, @duration, @name from events, spans where @duration >= 900 order by @duration")).Select(Cells));
        Assert.Contains("850", await Table(client, $"select p50(@duration) from events, spans where @tr = '{shop.Failed}' and @name in (select @name from spans where @duration = 850)"));
        await Table(client, "select count(*) from events, spans where @status in (select @status from events, spans where @kind = 'Server')");
        await Table(client, $"select @name, @mt from events, spans where pay order by @name");

        foreach (string source in new[] { "spans", "events, spans" })
        {
            string[] cells = Cells(Rows(await Table(client, $"select score, result, step, @duration, @status, @name from {source} where @tr = '{twins}'")).Single());
            Assert.All(cells[..3], static cell => Assert.Matches(McpTesting.Token, cell));
            Assert.Equal(["42", "Error", "check"], cells[3..]);
        }
    }

    /// <summary>
    /// A property of an event may be called as a field of a span's own. Other rules are for it, so in a table of both that
    /// event is none of the rows; of the events alone it is one as ever.
    /// </summary>
    [Fact]
    public async Task AnEventWithAPropertyCalledAsAFieldOfASpan_IsInNoTableOfBoth()
    {
        await ReadyAsync(host);
        var admin      = host.CreateClient();
        string service = McpTesting.NewService(), tag = Guid.NewGuid().ToString("N")[..8];
        await RuleAsync(admin, new { field = "@name", action = "hash", services = new[] { service }, signals = new[] { "logs" } });
        var  trace = NewTraceId();
        long t0    = Ago(TimeSpan.FromMinutes(4));
        Write(host, new Span(trace, NewSpanId(), service, "same " + tag, t0) { Duration = 5 * Ms });
        int at = 0;
        McpTesting.Event Logged(string template, string? name, object? value)
        {
            var logged = new McpTesting.Event(service, template) { At = DateTimeOffset.FromUnixTimeMilliseconds(t0 / Ms + 100 * ++at), Properties = { ["@tr"] = trace.ToString() } };
            if (name is not null) logged.Properties[name] = value!;
            return logged;
        }
        await McpTesting.IngestAsync(admin, Logged("plain", null, null), Logged("named", "@name", "same " + tag), Logged("timed", "@duration", 7),
            Logged("stated", "@status", "Error"), Logged("sorted", "@kind", "Server"), Logged("rooted", "@parent", "0000000000000001"));

        await using var client = await ReaderAsync([service]);
        string events = await Table(client, "select @mt, @name, @duration from events order by @t");
        Assert.Equal(["plain", "named", "timed", "stated", "sorted", "rooted"], Rows(events).Select(static row => Cells(row)[0]));
        Assert.DoesNotContain(tag, events);

        Assert.Equal([["same " + tag, "null"], ["null", "plain"]], Rows(await Table(client, "select @name, @mt from events, spans order by @t")).Select(Cells));
        Assert.Contains("2 events and spans read", await Table(client, "select count(*) from events, spans"));
        // Nor does a subquery of both take a value from one, or find one.
        foreach (string condition in new[] { "@mt = 'named' and @mt in (select @mt from events, spans)", "@tr in (select @tr from events, spans where @duration = 7)" })
            Assert.Contains("No events match", await Table(client, $"select @mt from events where {condition}"));
        Assert.Equal(6, Rows(await Table(client, "select @mt from events where @tr in (select @tr from events, spans where @duration = 5)")).Length);
    }

    /// <summary>The name of a span is shown in Strict mode, and an attribute that is called <c>@name</c> is an attribute.</summary>
    [Fact]
    public async Task InStrictMode_AnElementOfAnAttributeCalledAsAField_IsHidden()
    {
        const string source = "events, spans";   // of the spans alone the language has no such field
        await ReadyAsync(host);
        string service = McpTesting.NewService();
        Write(host, new Span(NewTraceId(), NewSpanId(), service, "the name", Ago(TimeSpan.FromMinutes(4)))
            { Attributes = [("@name", new List<object?> { "inside-one", new Dictionary<string, object?> { ["part"] = "inside-two" } })] });
        await using (var client = await ReaderAsync([service]))
            Assert.Equal(["inside-one", "inside-two"], Cells(Rows(await Table(client, $"select @name[0], @name[1].part from {source}"))[0]));

        await using var strict = await ReaderAsync([service], "strict");
        foreach (string query in new[] { $"select @name[0], @name[1].part from {source}", $"select list(@name[0]), first(@name[1].part) from {source}" })
        {
            string table = await Table(strict, query);
            Assert.Equal(2, McpTesting.Token.Matches(table).Count);
            Assert.DoesNotContain("inside-", table);
        }
        await Refusal(strict, $"select count(*) from {source} where @name[0] > 'a'");
        await Refusal(strict, $"select min(@name[1].part) from {source}");
        Assert.Contains("is no field of a span", await Refusal(strict, "select @name[0] from spans"));
    }

    // ── What is written down of a call ────────────────────────────────────────

    [Fact]
    public async Task TheRecord_HoldsTheQuery_AndCountsTheSpansSent()
    {
        var shop  = await ShopAsync();
        var admin = host.CreateClient();
        var (id, key) = await ProfileAsync(admin, "recorded " + Guid.NewGuid().ToString("N"), [shop.Service], tools: Both);
        await using var client = await McpTesting.ConnectAsync(host, key);
        await Table(client, "select @name, card.number from spans where @name = 'POST /pay'");
        await Refusal(client, "select @parent from spans");

        var calls = (await admin.GetFromJsonAsync<JsonElement>($"/api/mcp/activity?profile={id}")).GetProperty("calls").EnumerateArray()
            .Where(static c => c.GetProperty("tool").GetString() == "logs_query").ToDictionary(static c => c.GetProperty("status").GetString()!);
        Assert.Equal(["OK", "Refused"], calls.Keys.Order());
        Assert.Contains("from spans", calls["OK"].GetRawText());
        Assert.Equal(2, calls["OK"].GetProperty("events").GetInt32());
    }
}

/// <summary>A rule on <c>@name</c>, on a host of its own: to a profile of every service a rule for one is a rule.</summary>
public sealed class McpSpanNameQueryTests(AmetoWebAppFactory host) : IClassFixture<AmetoWebAppFactory>
{
    [Theory]
    [InlineData("spans")]
    [InlineData("events, spans")]
    public async Task ARuleOnTheNameOfASpan_HidesIt_AndPlainWordsAreNotLookedForInIt(string source)
    {
        await ReadyAsync(host);
        var admin     = host.CreateClient();
        string hidden = McpTesting.NewService(), open = McpTesting.NewService(), tag = Guid.NewGuid().ToString("N")[..8];
        await RuleAsync(admin, new { field = "@name", action = "hash", services = new[] { hidden }, signals = new[] { "traces" } });
        foreach (string service in new[] { hidden, open })
            Write(host, new Span(NewTraceId(), NewSpanId(), service, "GET /clients/" + tag, Ago(TimeSpan.FromMinutes(3))) { Attributes = [("k", "postgresql")] });

        async Task<(string Text, bool IsError)> Ask(string service, string query)
        {
            var (_, key) = await ProfileAsync(admin, "names " + Guid.NewGuid().ToString("N"), [service], tools: ["logs_query", "traces_search"]);
            await using var client = await McpTesting.ConnectAsync(host, key);
            return await Call(client, "logs_query", ("query", query));
        }

        var (table, isError) = await Ask(hidden, $"select @name, k from {source} where has(k)");
        Assert.False(isError, table);
        Assert.DoesNotContain(tag, table);
        string token = McpTesting.Token.Match(table).Value;
        Assert.NotEmpty(token);
        Assert.Contains("postgresql", (await Ask(hidden, $"select k from {source} where @name = '{token}'")).Text);

        foreach (string condition in new[] { "clients", "has(k) and clients", "@name like 'GET%'", "startsWith(@name, 'GET')", "@name in (select @name from events)" })
        {
            var (why, refused) = await Ask(hidden, $"select k from {source} where {condition}");
            Assert.True(refused, $"{condition}\n{why}");
            Assert.DoesNotContain(tag, why);
        }

        // Where no rule is about the name, that is where plain words are looked for, and in no attribute.
        Assert.Contains("GET /clients/" + tag, (await Ask(open, $"select @name from {source} where clients")).Text);
        Assert.Contains("match in this window", (await Ask(open, $"select @name from {source} where postgresql")).Text);
    }
}

/// <summary>A query that reads spans, while the trace store has shut down: it is said, and never "no spans".</summary>
public sealed class McpSpanQueryClosedStoreTests
{
    [Fact]
    public async Task AClosedTraceStore_IsSaidToBeClosed_AndEventsAreStillRead()
    {
        using var host = new AmetoWebAppFactory();
        await ReadyAsync(host);
        var (_, key) = await ProfileAsync(host.CreateClient(), "closed", [], tools: ["logs_query", "traces_search"]);
        await using var client = await McpTesting.ConnectAsync(host, key);

        var (open, openError) = await Call(client, "logs_query", ("query", "select @name from spans"));
        Assert.False(openError, open);

        await Engine(host).DisposeAsync();
        foreach (string query in new[]
                 {
                     "select @name from spans", "select count(*) from spans", "select @t, @name from events, spans",
                     "select @mt from events where @tr in (select @tr from spans)",
                     "select count(*) from events where @tr in (select @tr from events where @tr in (select @tr from spans))",
                 })
        {
            var (text, isError) = await Call(client, "logs_query", ("query", query));
            Assert.True(isError, text);
            Assert.Contains("The trace store has shut down", text);
        }
        var (events, eventsError) = await Call(client, "logs_query", ("query", "select @mt from events"));
        Assert.False(eventsError, events);
    }
}
