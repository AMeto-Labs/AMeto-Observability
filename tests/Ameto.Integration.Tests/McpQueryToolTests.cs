using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ameto.Mcp.Tools;
using ModelContextProtocol.Client;

namespace Ameto.Integration.Tests;

/// <summary>
/// <c>logs_query</c> through a running host and a real MCP client: the tables it answers with, and that a table shows
/// nothing a search would hide, whatever road the value takes into it.
/// </summary>
public sealed class McpQueryToolTests(McpEndpointTests.Host host) : IClassFixture<McpEndpointTests.Host>
{
    private const string Pin = "S3CR3T-7788";

    private static Task<(string Text, bool IsError)> Query(McpClient client, string query) =>
        McpTesting.CallAsync(client, "logs_query", new() { ["query"] = query });

    private static async Task<string> Table(McpClient client, string query)
    {
        var (text, isError) = await Query(client, query);
        Assert.False(isError, text);
        return text;
    }

    private static async Task<string> Refusal(McpClient client, string query)
    {
        var (text, isError) = await Query(client, query);
        Assert.True(isError, text);
        return text;
    }

    private static async Task Rule(HttpClient admin, object rule)
    {
        using var response = await admin.PostAsJsonAsync("/api/mcp/rules", rule);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    private static string Trace(int n) => n.ToString("x32", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>Payments of two traces with ServiceId 1 and one with 2: a request with its address, an answer in XML, a line in between.</summary>
    private static McpTesting.Event[] Payments(string service, int firstTrace)
    {
        var events = new List<McpTesting.Event>();
        var start  = DateTimeOffset.UtcNow.AddMinutes(-10);
        for (int t = 0; t < 3; t++)
        {
            string trace = Trace(firstTrace + t);
            var    at    = start.AddSeconds(t * 10);
            events.Add(new(service, "Payment accepted")
            {
                At = at,
                Properties = { ["@tr"] = trace, ["1"] = new Dictionary<string, object?> { ["ServiceId"] = t == 2 ? 2 : 1, ["Amount"] = 100 + t }, ["Step"] = 1 },
            });
            events.Add(new(service, "Sent")
            {
                At = at.AddSeconds(1),
                Properties =
                {
                    ["@tr"] = trace, ["Url"] = "/partner/pay", ["Elapsed"] = 20 + t,
                    ["Body"] = $$"""{"order":{"id":{{500 + t}},"Pin":"{{Pin}}"},"note":"n{{t}}"}""",
                },
            });
            events.Add(new(service, "Answered", t == 0 ? "Error" : "Information")
            {
                At = at.AddSeconds(2),
                Properties =
                {
                    ["@tr"] = trace, ["Elapsed"] = 5, ["CardNumber"] = "4111111111111111",
                    ["Body"] = $"<Reply><ErrorCode>E{t}</ErrorCode><Holder Pin=\"{Pin}\"><Pin>{Pin}</Pin></Holder></Reply>",
                },
            });
        }
        return [.. events];
    }

    private async Task<string> IngestedAsync(int firstTrace)
    {
        var admin = await host.AdminAsync();
        await Rule(admin, new { field = "Pin", action = "hash" });
        string service = McpTesting.NewService();
        await McpTesting.IngestAsync(admin, Payments(service, firstTrace));
        return service;
    }

    private async Task<(McpClient Client, string Service, string ProfileId, HttpClient Admin)> ReaderAsync(string service, string mode = "standard")
    {
        var admin = await host.AdminAsync();
        var (id, key) = await McpTesting.CreateProfileAsync(admin, new { name = "query " + Guid.NewGuid().ToString("N"), services = new[] { service }, maskingMode = mode });
        return (await McpTesting.ConnectAsync(host, key), service, id, admin);
    }

    private async Task<(McpClient Client, string Service, string ProfileId, HttpClient Admin)> PaymentsAsync(int firstTrace) =>
        await ReaderAsync(await IngestedAsync(firstTrace));

    // ── What it answers ───────────────────────────────────────────────────────

    [Fact]
    public async Task EveryEventOfTheTracesOneEventPicks_ARowForEach()
    {
        var (client, _, _, _) = await PaymentsAsync(0x1000);
        await using var _c = client;

        string table = await Table(client,
            """
            select @tr,
                   first(@Properties['1'].Amount)           as amount,
                   first(Body where has(Url))               as request,
                   first(fromXml(Body, '/Reply/ErrorCode')) as code,
                   max(Elapsed) as ms, count(*) as events
            from events
            where @tr in (select @tr where @Properties['1'].ServiceId = 1)
            group by @tr
            limit 100
            """);

        var lines = table.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Contains("6 events read · 2 groups", lines[0]);
        // The newest trace first; the request's body with what the rules hide in it as a token; not the third trace.
        const string token = "h:[0-9a-f]{12}";
        Assert.Matches("^@tr +amount +request +code +ms +events$", lines[1]);
        Assert.Matches("^" + Trace(0x1001) + """  101 +\{"order":\{"id":501,"Pin":"TOKEN"\},"note":"n1"\}  E1 +21 +3$""".Replace("TOKEN", token), lines[2]);
        Assert.Matches("^" + Trace(0x1000) + """  100 +\{"order":\{"id":500,"Pin":"TOKEN"\},"note":"n0"\}  E0 +20 +3$""".Replace("TOKEN", token), lines[3]);
        Assert.Equal(4, lines.Length);
    }

    [Fact]
    public async Task FieldsOfEvents_AsAGrid_WithAPlaceInsideADocument()
    {
        var (client, service, profile, admin) = await PaymentsAsync(0x2000);
        await using var _c = client;

        string query = "select @t, @l, @service, @mt, fromJson(Body).order.id as orderId, Elapsed from events where has(Url) order by fromJson(Body).order.id desc limit 2";
        string table = await Table(client, query);
        var lines = table.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Contains("3 events read · 2 rows", lines[0]);
        Assert.StartsWith("@t", lines[^3]);
        Assert.Matches($@"^\d{{4}}-\d\d-\d\d \d\d:\d\d:\d\d\.\d{{3}}\s+Information\s+{service}\s+Sent\s+502\s+22$", lines[^2]);
        Assert.EndsWith("501      21", lines[^1]);
        Assert.Contains("note: more events match", table);

        Assert.Contains("No events match", await Table(client, "select @t from events where @mt = 'nothing like it'"));

        // The record of the call keeps the query as it was written.
        var activity = await admin.GetFromJsonAsync<JsonElement>($"/api/mcp/activity?profile={profile}&count=20");
        var call = activity.GetProperty("calls").EnumerateArray().First(c => c.TryGetProperty("filter", out var f) && f.GetString() == query);
        Assert.Equal("logs_query", call.GetProperty("tool").GetString());
    }

    [Fact]
    public async Task NumbersAlone_GoTheSameRoadAsAnAggregation()
    {
        var (client, _, _, _) = await PaymentsAsync(0x3000);
        await using var _c = client;
        Assert.Matches(@"Sent\s+3\s+63", await Table(client, "select @mt, count(*), sum(Elapsed) from events group by @mt"));
        Assert.Matches(@"Error\s+1", await Table(client, "select @l, count(*) as n from events group by @l order by n"));
        Assert.Contains("[\"Payment accepted\",\"Sent\",\"Answered\"]", await Table(client, "select list(@mt) from events where @tr = '" + Trace(0x3000) + "'"));
    }

    /// <summary>A sum that lacks some of its values says so, whatever they were left out for.</summary>
    [Fact]
    public async Task ValuesASumIsNotMadeOf_AreSaid()
    {
        var admin = await host.AdminAsync();
        string service = McpTesting.NewService();
        await McpTesting.IngestAsync(admin,
            [.. Enumerable.Range(1, 6).Select(i => new McpTesting.Event(service, "Paid") { Properties = { ["Price"] = i > 2 ? $"{i}.00" : i, ["Word"] = "w" + i } })]);
        var (client, _, _, _) = await ReaderAsync(service);
        await using var _c = client;

        string table = await Table(client, "select sum(Price), max(Price), count(Price) from events");
        Assert.Contains("note: 4 values were left out of sum, min, max, avg and percentiles: numbers stored as text", table);
        Assert.Matches(@"3\s+2\s+6", table);
        Assert.Contains("note: 4 values were left out", await Table(client, "select @mt, first(Word), sum(Price) from events group by @mt"));
        Assert.DoesNotContain("left out", await Table(client, "select @mt, first(Price), min(Word) from events group by @mt"));

        var (aggregated, _) = await McpTesting.CallAsync(client, "logs_aggregate", new() { ["query"] = "select sum(Price)" });
        Assert.Contains("note: 4 values were left out of sum, min, max, avg and percentiles: numbers stored as text", aggregated);

        // A rule that sends the field as it is stored lets them in.
        await Rule(admin, new { field = "Price", action = "keep", services = new[] { service } });
        table = await Table(client, "select sum(Price), max(Price), count(Price) from events");
        Assert.DoesNotContain("left out", table);
        Assert.Matches(@"21\s+6\s+6", table);
    }

    /// <summary>The record of a call says how many events it sent, how many values were hidden in them, and that it was cut.</summary>
    [Fact]
    public async Task TheRecord_CountsWhatWasSent()
    {
        var admin = await host.AdminAsync();
        await Rule(admin, new { field = "Pin", action = "hash" });
        string service = McpTesting.NewService();
        await McpTesting.IngestAsync(admin, [.. Enumerable.Range(1, 40).Select(i => new McpTesting.Event(service, "Sent")
        {
            Properties = { ["Pin"] = Pin + i, ["Kind"] = i % 2, ["Text"] = string.Concat(Enumerable.Repeat($"word{i} ", 400)) },
        })]);
        var (client, _, profile, _) = await ReaderAsync(service);
        await using var _c = client;

        async Task<(string Text, int Events, int Masked, string Status)> Recorded(string query)
        {
            string text = await Table(client, query);
            var activity = await admin.GetFromJsonAsync<JsonElement>($"/api/mcp/activity?profile={profile}&count=20");
            var call = activity.GetProperty("calls").EnumerateArray().First(c => c.TryGetProperty("filter", out var f) && f.GetString() == query);
            return (text, call.GetProperty("events").GetInt32(), call.GetProperty("masked").GetInt32(), call.GetProperty("status").GetString()!);
        }

        var cut = await Recorded("select Pin, Text from events limit 40");
        Assert.InRange(cut.Events, 1, 39);
        Assert.Contains($"only the first {cut.Events} of 40 rows", cut.Text);
        Assert.Equal(cut.Events, cut.Masked);
        Assert.Equal("Trimmed", cut.Status);

        var groups = await Recorded("select Kind, first(Pin) from events group by Kind");
        Assert.Equal((2, 2, "OK"), (groups.Events, groups.Masked, groups.Status));
        var counted = await Recorded("select Kind, count(*) from events group by Kind");
        Assert.Equal((0, 0, "OK"), (counted.Events, counted.Masked, counted.Status));
    }

    // ── What it does not show ─────────────────────────────────────────────────

    [Theory]
    [InlineData("select Body from events where has(Url)")]
    [InlineData("select fromJson(Body) as whole from events where has(Url)")]
    [InlineData("select fromJson(Body).order from events where has(Url)")]
    [InlineData("select fromJson(Body).order.Pin from events where has(Url)")]
    [InlineData("select fromXml(Body, '/Reply') from events")]
    [InlineData("select fromXml(Body, '/Reply/Holder') from events")]
    [InlineData("select fromXml(Body, '/Reply/Holder/@Pin') from events")]
    [InlineData("select fromXml(Body, '//Pin') from events")]
    [InlineData("select fromXml(Body, '//Pin/text()') from events")]
    [InlineData("select fromXml(Body, '//@Pin') from events")]
    [InlineData("select fromXml(Body, '/Reply/*[2]') from events")]
    [InlineData("select fromXml(Body, '//*[local-name()=''Holder'']/*') from events")]
    [InlineData("select first(Body), last(Body), list(Body) from events")]
    [InlineData("select min(Body), max(Body) from events")]
    [InlineData("select list(fromXml(Body, '//Pin')) from events")]
    [InlineData("select list(fromJson(Body).order) from events")]
    [InlineData("select count(*), fromJson(Body).order.Pin from events group by fromJson(Body).order.Pin")]
    [InlineData("select count(*) from events group by fromXml(Body, '/Reply/Holder/@Pin')")]
    [InlineData("select count(*) from events group by Body")]
    public async Task AHiddenValue_IsInNoCell(string query)
    {
        var (client, _, _, _) = await Shared();
        string table = await Table(client, query);
        Assert.DoesNotContain("S3CR3T", table);
        Assert.Matches("h:[0-9a-f]{12}", table);
    }

    [Theory]
    [InlineData("select CardNumber from events where has(CardNumber)")]
    [InlineData("select first(CardNumber), last(CardNumber), list(CardNumber) from events")]
    [InlineData("select count(*) from events group by CardNumber")]
    public async Task AHiddenProperty_IsAToken(string query)
    {
        var (client, _, _, _) = await Shared();
        string table = await Table(client, query);
        Assert.DoesNotContain("411111", table);
        Assert.Matches("h:[0-9a-f]{12}", table);
    }

    [Theory]
    [InlineData("select max(CardNumber) from events order by max(CardNumber)", "hidden field")]
    [InlineData("select min(fromJson(Body).order.Pin) from events", "hidden field")]
    [InlineData("select max(fromXml(Body, '/Reply/Holder/@Pin')) from events", "hidden field")]
    [InlineData("select @t from events order by CardNumber", "hidden field")]
    [InlineData("select @t from events order by fromJson(Body).order.Pin", "hidden field")]
    [InlineData("select @t, CardNumber as c from events order by c", "hidden field")]
    [InlineData("select count(*) from events group by CardNumber order by CardNumber", "hidden field")]
    [InlineData("select @tr, first(CardNumber) as c from events group by @tr order by c", "hidden field")]
    [InlineData("select @tr, first(fromXml(Body, '/Reply/Holder/Pin/text()')) as c from events group by @tr order by c", "hidden field")]
    [InlineData("select @t from events where fromJson(Body).order.Pin > 'S'", "is hidden")]
    [InlineData("select @t from events where fromJson(Body).order.Pin like 'S3%'", "is hidden")]
    [InlineData("select @t from events where ci_startsWith(fromJson(Body).order.Pin, 's3')", "is hidden")]
    [InlineData("select @t from events where fromXml(Body, '/Reply/Holder/@Pin') > 'S'", "is hidden")]
    [InlineData("select count(where fromJson(Body).order.Pin > 'S') from events", "is hidden")]
    [InlineData("select @t from events where @tr in (select @tr where fromJson(Body).order.Pin like 'S3%')", "is hidden")]
    [InlineData("select @t from events where @tr in (select @tr where CardNumber like '4111%')", "hidden field")]
    [InlineData("select @t from events where Url in (select CardNumber where has(CardNumber))", "not hidden alike")]
    [InlineData("select @t from events where @mt in (select CardNumber where has(CardNumber))", "not hidden alike")]
    [InlineData("select @t from events where CardNumber in (select Url where has(Url))", "not hidden alike")]
    [InlineData("select @t from events where CardNumber in (select @mt where has(Url))", "not hidden alike")]
    public async Task AQuestionThatWouldSpellAHiddenValueOut_IsRefused(string query, string why)
    {
        var (client, _, profile, admin) = await Shared();
        Assert.Contains(why, await Refusal(client, query));
        var activity = await admin.GetFromJsonAsync<JsonElement>($"/api/mcp/activity?profile={profile}&count=200");
        Assert.Contains(activity.GetProperty("calls").EnumerateArray(), c => c.TryGetProperty("filter", out var f) && f.GetString() == query);
    }

    [Theory]
    [InlineData("select * from events", "Name the fields")]
    [InlineData("from events where @l = 'Error'", "Name the fields")]
    [InlineData("@l = 'Error'", "starts with 'select'")]
    [InlineData("select @t from spans", "spans")]
    [InlineData("select fromXml(Body, 'string(//Pin)') from events", "not an XPath")]
    [InlineData("select fromXml(Body, '//Holder[Pin=''S3CR3T-7788'']') from events", "not an XPath")]
    [InlineData("select fromXml(Body, '//Pin/..') from events", "not an XPath")]
    [InlineData("select fromXml(Body, '//Pin | //ErrorCode') from events", "not an XPath")]
    [InlineData("select fromXml(Body, '//*//*/ErrorCode') from events", "not an XPath")]
    [InlineData("select fromXml(Body, 'count(//Pin)') from events", "not an XPath")]
    [InlineData("select @t from events where fromXml(Body, 'count(//Pin[. > ''S''])') = 1", "not an XPath")]
    [InlineData("select @t from events where fromXml(Body, '//Holder') > 'S'", "leads from the root")]
    [InlineData("select @t from events order by fromXml(Body, '/Reply/Holder')", "leads from the root")]
    [InlineData("select max(fromXml(Body, '/Reply')) from events", "leads from the root")]
    [InlineData("select count(*) from events group by fromXml(Body, '/Reply/Holder')", "leads from the root")]
    [InlineData("select sum(fromXml(Body, '/Reply/ErrorCode/text()')) from events", "XML holds texts")]
    [InlineData("select @t from events where fromJson(Body) = 'x'", "needs the way")]
    [InlineData("select @t from events where toUpper(CardNumber) = 'X'", "not available here")]
    public async Task WhatItDoesNotAnswer_ItSays(string query, string why)
    {
        var (client, _, _, _) = await Shared();
        Assert.Contains(why, await Refusal(client, query));
    }

    [Fact]
    public async Task AHiddenPlaceInADocument_IsAskedForWithAnEquality_AndATokenIsNot()
    {
        var (client, _, _, _) = await Shared();
        Assert.Contains("3 rows", await Table(client, $"select @mt from events where fromJson(Body).order.Pin = '{Pin}'"));
        Assert.Contains("3 rows", await Table(client, $"select @mt from events where fromXml(Body, '/Reply/Holder/Pin') = '{Pin}'"));
        Assert.Contains("3 rows", await Table(client, "select @mt from events where has(fromJson(Body).order.Pin)"));

        string token = McpTesting.Token.Match(await Table(client, "select fromJson(Body).order.Pin as p from events where has(Url) limit 1")).Value;
        Assert.Contains("is a token", await Refusal(client, $"select @mt from events where fromJson(Body).order.Pin = '{token}'"));
        Assert.Contains("is a token", await Refusal(client, $"select @mt from events where fromXml(Body, '//Pin') = '{token}'"));
        // With the property the value stands in, whole, it is.
        string card = McpTesting.Token.Match(await Table(client, "select CardNumber as c from events where has(CardNumber) limit 1")).Value;
        Assert.Contains("3 rows", await Table(client, $"select @mt from events where CardNumber = '{card}'"));
        Assert.Contains("9 rows", await Table(client, $"select @mt from events where @tr in (select @tr where CardNumber = '{card}')"));
        Assert.Matches(@"\n3\s+Answered\n", await Table(client, $"select count(where CardNumber = '{card}') as n, first(@mt where CardNumber = '{card}') from events"));
    }

    /// <summary>On the Logs page a word is looked for in every value, and would find a hidden one a piece at a time.</summary>
    [Theory]
    [InlineData("select count(*) from events where 'S3CR3T'")]
    [InlineData("select count(where 'S3CR3T') from events")]
    [InlineData("select count(@mt where 'S3CR3T') as n, first(@mt where 'S3CR3T') from events")]
    [InlineData("select count(*) from events where @tr in (select @tr where 'S3CR3T')")]
    public async Task APlainWord_IsLookedForInTheTemplateAndTheExceptionAlone(string query)
    {
        var (client, _, _, _) = await Shared();
        Assert.Matches(@"\n0(\s+null)?\n", await Table(client, query));
        Assert.Matches(@"\n[1-9](\s+Answered)?\n", await Table(client, query.Replace("'S3CR3T'", "'answer'")));
    }

    /// <summary>Strict mode hides what no rule keeps: here nothing is kept, and only what the engine itself writes is shown.</summary>
    [Theory]
    [InlineData("select Url, Elapsed, Body from events where has(Url)")]
    [InlineData("select fromJson(Body).note, fromJson(Body).order.id, fromJson(Body).order from events where has(Url)")]
    [InlineData("select fromXml(Body, '//ErrorCode'), fromXml(Body, '/Reply') from events where fromXml(Body, '/Reply/ErrorCode') = 'E1'")]
    [InlineData("select first(Url), list(Elapsed) from events")]
    [InlineData("select count(*) from events group by Url")]
    public async Task InStrictMode_AFieldNoRuleKeeps_IsHidden(string query)
    {
        var (client, _, _, _) = await Shared("strict");
        await using var _c = client;
        string table = await Table(client, query);
        foreach (string value in (string[])["/partner", "20", "21", "22", "\"n0\"", "n1", "500", "501", "E1<", "S3CR3T"])
            Assert.DoesNotContain(value, McpTesting.Token.Replace(table[table.IndexOf("\n\n", StringComparison.Ordinal)..], "h:"));
        Assert.Contains("hidden field", await Refusal(client, "select sum(Elapsed) from events"));
        Assert.Contains("hidden field", await Refusal(client, "select @t from events order by Elapsed"));
    }

    [Fact]
    public async Task ASearchAndAnEventInFull_HideWhatIsInsideADocumentToo()
    {
        var (client, _, _, _) = await Shared();
        var (search, _) = await McpTesting.CallAsync(client, "logs_search", new() { ["filter"] = "has(Url)", ["limit"] = 1 });
        Assert.DoesNotContain("S3CR3T", search);
        string reference = System.Text.RegularExpressions.Regex.Match(search, @"^(\S+)\s+\d\d:\d\d:\d\d", System.Text.RegularExpressions.RegexOptions.Multiline).Groups[1].Value;
        var (context, isError) = await McpTesting.CallAsync(client, "logs_context", new() { ["ref"] = reference });
        Assert.False(isError, context);
        Assert.Contains("\"Pin\":\"h:", context);
        Assert.DoesNotContain("S3CR3T", context);
        var (fields, _) = await McpTesting.CallAsync(client, "logs_fields", []);
        Assert.DoesNotContain("S3CR3T", fields);
    }

    // ── Whose events ──────────────────────────────────────────────────────────

    [Fact]
    public async Task ASubquery_ReadsTheProfilesServicesAlone()
    {
        var admin = await host.AdminAsync();
        string own = McpTesting.NewService(), other = McpTesting.NewService();
        string trace = Trace(0x5000), apart = Trace(0x5001);
        await McpTesting.IngestAsync(admin,
            new(own,   "Mine one") { Properties = { ["@tr"] = trace } },
            new(own,   "Mine two") { Properties = { ["@tr"] = apart, ["Marker"] = 7 } },
            new(other, "Theirs")   { Properties = { ["@tr"] = trace, ["Marker"] = 7, ["Told"] = "elsewhere" } });
        var (_, key) = await McpTesting.CreateProfileAsync(admin, new { name = "one service", services = new[] { own } });
        await using var client = await McpTesting.ConnectAsync(host, key);

        // The trace is marked by an event of the other service: this profile is not told of it.
        string table = await Table(client, "select @mt from events where @tr in (select @tr where Marker = 7)");
        Assert.Contains("Mine two", table);
        Assert.DoesNotContain("Mine one", table);
        Assert.DoesNotContain("Theirs", table);
        // An 'or' in either of the conditions, and one that closes a parenthesis of its own, are inside the scope.
        Assert.DoesNotContain("Mine one", await Table(client, "select @mt from events where @tr in (select @tr where Marker = 7 or Told = 'elsewhere')"));
        Assert.DoesNotContain("Theirs", await Table(client, "select @mt from events where has(Told) or has(@tr)"));
        Assert.DoesNotContain("elsewhere", await Table(client, "select list(Told where has(Told) or has(@tr)), count(*) from events"));

        var (_, all) = await McpTesting.CreateProfileAsync(admin, new { name = "every service" });
        await using var open = await McpTesting.ConnectAsync(host, all);
        Assert.Contains("Mine one", await Table(open, $"select @mt from events where @tr in (select @tr where Marker = 7) and @service = '{own}'"));
        // The calls to this server are no one's to read, whatever their services.
        Assert.Contains("No events match", await Table(open, "select @mt from events where @service = 'ameto-mcp'"));
        Assert.Contains("No events match", await Table(open, "select @mt from events where @service in (select @service where @service = 'ameto-mcp')"));
    }

    // ── How much ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task AnAnswer_HoldsNoMoreThanTheProfileMay_AndSaysSo()
    {
        var admin = await host.AdminAsync();
        string service = McpTesting.NewService();
        string body = new('b', 3_000);
        await McpTesting.IngestAsync(admin, [.. Enumerable.Range(0, 60).Select(i => new McpTesting.Event(service, "Row")
        {
            Properties = { ["N"] = i, ["Body"] = body + "\nN = 99\n[7]", ["@tr"] = Trace(0x6000 + i) },
        })]);
        var (_, key) = await McpTesting.CreateProfileAsync(admin, new { name = "few events", services = new[] { service }, maxEvents = 10 });
        await using var client = await McpTesting.ConnectAsync(host, key);

        string rows = await Table(client, "select N from events limit 50");
        Assert.Contains("10 rows", rows);
        Assert.Contains("more events match", rows);
        string groups = await Table(client, "select @tr, first(N) from events group by @tr limit 50");
        Assert.Contains("60 groups", groups);
        Assert.Contains("left out 50 of the 60 groups", groups);
        // Counts show no event: a table of them is as long as logs_aggregate's.
        Assert.DoesNotContain("left out", await Table(client, "select @tr, count(*) from events group by @tr limit 100"));

        var (_, more) = await McpTesting.CreateProfileAsync(admin, new { name = "many events", services = new[] { service }, maxEvents = 100 });
        await using var wide = await McpTesting.ConnectAsync(host, more);
        string bodies = await Table(wide, "select N, Body from events limit 60");
        Assert.Contains("rows are below: the answer reached its size budget", bodies);
        Assert.True(bodies.Length < 60_000, $"{bodies.Length} characters");
        // A value writes no line of its own.
        Assert.DoesNotContain("\nN = 99", bodies);
        Assert.DoesNotContain("\n[7]\n[", bodies);
    }

    [Fact]
    public async Task ValuesADetectorKnows_AreLeftOutOfASum_AndTheAnswerSaysHowMany()
    {
        var admin = await host.AdminAsync();
        string service = McpTesting.NewService();
        await McpTesting.IngestAsync(admin,
            new(service, "a") { Properties = { ["Paid"] = 4111111111111111L, ["Doc"] = """{"n":4111111111111111}""" } },
            new(service, "a") { Properties = { ["Paid"] = 10, ["Doc"] = """{"n":10}""" } },
            new(service, "a") { Properties = { ["Paid"] = 20, ["Doc"] = """{"n":20.5}""" } });
        var (_, key) = await McpTesting.CreateProfileAsync(admin, new { name = "sums", services = new[] { service } });
        await using var client = await McpTesting.ConnectAsync(host, key);

        foreach (string field in (string[])["Paid", "fromJson(Doc).n"])
        {
            string table = await Table(client, $"select sum({field}) as s, max({field}) as m, avg({field}) as a, count({field}) as c, first(@mt) from events");
            Assert.Contains("1 value was left out", table);
            Assert.DoesNotContain("411111", table);
            Assert.Matches(@"\n30(\.5)?\s+20(\.5)?\s+15(\.25)?\s+3\s+a\n", table);
        }
    }

    /// <summary>Rows with the same count would come in the order of their keys: for hidden ones, in the order of what is hidden.</summary>
    [Theory]
    [InlineData("logs_aggregate", "select count(*) group by CardNumber")]
    [InlineData("logs_query", "select count(*) from events group by CardNumber")]
    [InlineData("logs_query", "select count(*), max(N) from events group by CardNumber")]
    public async Task TheOrderOfTokens_IsNotTheOrderOfTheirValues(string tool, string query)
    {
        var admin = await host.AdminAsync();
        string service = McpTesting.NewService();
        string[] cards = [.. Enumerable.Range(0, 8).Select(static i => $"card {(i * 5) % 8}")];
        var start = DateTimeOffset.UtcNow.AddMinutes(-5);
        await McpTesting.IngestAsync(admin, [.. cards.Select((card, i) => new McpTesting.Event(service, "x")
        {
            At = start.AddSeconds(i), Properties = { ["CardNumber"] = card, ["N"] = 1, ["Shown"] = card },
        })]);
        var (_, key) = await McpTesting.CreateProfileAsync(admin, new { name = "ties " + query.Length, services = new[] { service } });
        await using var client = await McpTesting.ConnectAsync(host, key);

        var tokenOf = new Dictionary<string, string>();
        foreach (string card in cards)
            tokenOf[McpTesting.Token.Match(await Table(client, $"select CardNumber from events where Shown = '{card}'")).Value] = card;
        var (table, isError) = await McpTesting.CallAsync(client, tool, new() { ["query"] = query });
        Assert.False(isError, table);
        string[] order = [.. McpTesting.Token.Matches(table).Select(m => tokenOf[m.Value])];
        Assert.Equal(8, order.Length);
        Assert.NotEqual(order.Order(StringComparer.Ordinal), order);
        Assert.Equal(cards.Reverse(), order);   // newest first, which every search says
    }

    [Fact]
    public async Task AProfileWithoutFreeFilters_IsNotOfferedIt()
    {
        var admin = await host.AdminAsync();
        var (_, key) = await McpTesting.CreateProfileAsync(admin, new { name = "no filters", freeFilters = false });
        await using var client = await McpTesting.ConnectAsync(host, key);
        // A query is a way to ask about a hidden value, as a filter is.
        Assert.DoesNotContain("logs_query", (await client.ListToolsAsync()).Select(static t => t.Name));
        Assert.Equal("logs_query", BuiltInTools.Query);
    }

    // The payments most of the tests above ask about, ingested once; a profile for each test, as its calls are counted.
    private static readonly SemaphoreSlim Once = new(1, 1);
    private static string? _shared;

    private async Task<(McpClient Client, string Service, string ProfileId, HttpClient Admin)> Shared(string mode = "standard")
    {
        await Once.WaitAsync();
        try { _shared ??= await IngestedAsync(0x9000); }
        finally { Once.Release(); }
        return await ReaderAsync(_shared, mode);
    }
}
