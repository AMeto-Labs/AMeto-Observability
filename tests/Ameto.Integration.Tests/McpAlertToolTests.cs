using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ameto.Alerts;
using Ameto.Core;
using Ameto.Metrics;
using Ameto.Metrics.Storage;
using Ameto.Server.Auth;
using Ameto.Tracing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using static Ameto.Integration.Tests.McpTraceTesting;

namespace Ameto.Integration.Tests;

/// <summary>
/// The tools about alerts over MCP, as a client and an admin see them: who is given them, what a draft becomes, what of a rule
/// a profile may read, and that none of it tells more than a search of the profile's own would.
/// </summary>
public sealed class McpAlertToolTests(McpEndpointTests.Host host) : IClassFixture<McpEndpointTests.Host>
{
    private const string Drafts = "/api/alerts/drafts";

    private static readonly string[] Alerts = ["alerts_list", "alerts_history", "alerts_preview", "alerts_create"];

    private static readonly string[] Every = ["logs_search", "logs_query", "traces_search", "metrics_catalog", .. Alerts];

    private sealed record Assistant(McpClient Client, string Id, string Name) : IAsyncDisposable
    {
        public async Task<string> Ok(string tool, params (string Key, object? Value)[] args)
        {
            var (text, isError) = await Call(Client, tool, args);
            Assert.False(isError, text);
            return text;
        }

        public async Task<string> Refused(string tool, params (string Key, object? Value)[] args)
        {
            var (text, isError) = await Call(Client, tool, args);
            Assert.True(isError, text);
            return text;
        }

        public ValueTask DisposeAsync() => Client.DisposeAsync();
    }

    private async Task<Assistant> AssistantAsync(string[]? tools = null, string[]? services = null, object? more = null)
    {
        var admin = await host.AdminAsync();
        string name = "watcher " + Guid.NewGuid().ToString("N")[..8];
        var (id, key) = await McpTesting.CreateProfileAsync(admin, new { name, tools = tools ?? Every, services = services ?? [], callsPerMinute = 600 });
        if (more is not null) (await admin.PutAsJsonAsync($"/api/mcp/profiles/{id}", more)).EnsureSuccessStatusCode();
        return new Assistant(await McpTesting.ConnectAsync(host, key), id, name);
    }

    private static (string, object?)[] Rule(string name, params (string Key, object? Value)[] args) =>
        [("name", name), ("why", "So that somebody looks."), .. args];

    private async Task<JsonElement[]> DraftsOf(Assistant assistant) =>
        [.. (await (await host.AdminAsync()).GetFromJsonAsync<JsonElement>(Drafts)).EnumerateArray().Where(d => d.GetProperty("profile").GetString() == assistant.Name)];

    private async Task<string> DraftAsync(Assistant assistant, string name, params (string Key, object? Value)[] args)
    {
        await assistant.Ok("alerts_create", Rule(name, args));
        return (await DraftsOf(assistant)).Single(d => d.GetProperty("rule").GetProperty("name").GetString() == name).GetProperty("id").GetString()!;
    }

    private async Task<string> RuleAsync(object rule)
    {
        using var response = await (await host.AdminAsync()).PostAsJsonAsync("/api/alerts", rule);
        string body = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, body);
        return JsonDocument.Parse(body).RootElement.GetProperty("id").GetString()!;
    }

    private static object LogRule(string name, string? filter, object? measure = null, double threshold = 1, string[]? groupBy = null, object[]? channels = null) => new
    {
        name, source = "Log", filter, threshold, comparator = "GreaterOrEqual", windowSeconds = 3600, measure, groupBy, perGroup = groupBy is not null, channels, stringEscapes = true,
    };

    private Task CheckAsync() => host.Services.GetRequiredService<AlertEvaluator>().EvaluateOnceAsync();

    private async Task<(string Mine, string Other)> ShopAsync()
    {
        string mine = McpTesting.NewService(), other = McpTesting.NewService();
        var admin = await host.AdminAsync();
        await McpTesting.IngestAsync(admin,
            new(mine, "Payment {n} declined", "Error")  { Properties = { ["n"] = 1, ["CardNumber"] = "4111111111111111", ["Amount"] = 100 } },
            new(mine, "Payment {n} declined", "Error")  { Properties = { ["n"] = 2, ["CardNumber"] = "4222222222222222", ["Amount"] = 300 } },
            new(other, "Parcel {n} lost", "Error")      { Properties = { ["n"] = 3, ["CardNumber"] = "4333333333333333", ["Amount"] = 900 } });
        return (mine, other);
    }

    private async Task GaugeAsync(string metric, params (string Service, string Route, string Customer, double Value)[] points)
    {
        var engine = host.Services.GetRequiredService<MetricStorageEngine>();
        await engine.ColdLoadCompleted.WaitAsync(TimeSpan.FromSeconds(60));
        long at = (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - 30_000) * 1_000_000L;
        engine.Ingest([.. points.Select(p => new MetricIngestItem
        {
            Name = metric, Kind = MetricKind.Gauge, Unit = "ms", TimestampUnixNano = at, ScalarValue = p.Value,
            Labels = new LabelSet([new("service.name", p.Service), new("route", p.Route), new("Customer.Iin", p.Customer)]),
        })]);
    }

    // ── Who is given them ─────────────────────────────────────────────────────

    [Fact]
    public async Task TheyAreOff_UntilAnAdminSwitchesEachOn()
    {
        var admin = await host.AdminAsync();
        var (id, key) = await McpTesting.CreateProfileAsync(admin, new { name = "as it is made " + Guid.NewGuid().ToString("N")[..8], callsPerMinute = 600 });
        await using var assistant = new Assistant(await McpTesting.ConnectAsync(host, key), id, "");
        Assert.DoesNotContain(await assistant.Client.ListToolsAsync(), static t => t.Name.StartsWith("alerts_", StringComparison.Ordinal) || t.Name.StartsWith("metrics_", StringComparison.Ordinal));
        Assert.DoesNotContain("alerts_", assistant.Client.ServerInstructions);
        Assert.Contains("is not offered to this profile", await assistant.Refused("alerts_create", Rule("x", ("signal", "logs"), ("threshold", 1))));

        // Reading the rules is one switch, and proposing them another.
        (await admin.PutAsJsonAsync($"/api/mcp/profiles/{id}", new { tools = (string[])["logs_search", "alerts_list"] })).EnsureSuccessStatusCode();
        Assert.Contains("is not offered to this profile", await assistant.Refused("alerts_create", Rule("x", ("signal", "logs"), ("threshold", 1))));
        await using var reader = new Assistant(await McpTesting.ConnectAsync(host, key), id, "");
        Assert.Contains("alerts_list", reader.Client.ServerInstructions);
        Assert.DoesNotContain("alerts_create", reader.Client.ServerInstructions);

        (await admin.PutAsJsonAsync($"/api/mcp/profiles/{id}", new { tools = Every })).EnsureSuccessStatusCode();
        var tools = (await assistant.Client.ListToolsAsync()).ToDictionary(static t => t.Name, static t => t.ProtocolTool.Annotations!.ReadOnlyHint);
        Assert.Equal([true, true, true, false], Alerts.Select(name => tools[name]));
        Assert.True(tools["metrics_catalog"]);

        // With filters of its own withdrawn it neither tries a rule nor proposes one.
        (await admin.PutAsJsonAsync($"/api/mcp/profiles/{id}", new { freeFilters = false })).EnsureSuccessStatusCode();
        Assert.Equal(["alerts_history", "alerts_list", "metrics_catalog"], (await assistant.Client.ListToolsAsync()).Select(static t => t.Name).Order());
    }

    [Fact]
    public async Task ASignalTheProfileDoesNotRead_IsNotOpenedByAnAlert()
    {
        var (mine, _) = await ShopAsync();
        string id = await RuleAsync(LogRule("Declined " + mine, $"@service = '{mine}'"));
        await using var assistant = await AssistantAsync(tools: Alerts);

        foreach (string signal in (string[])["logs", "traces", "metrics"])
            Assert.Contains("signal: this profile has no", await assistant.Refused("alerts_preview", ("signal", signal), ("threshold", 1)));
        string list = await assistant.Ok("alerts_list");
        Assert.DoesNotContain(id, list);
        Assert.Contains("rules over logs and traces and metrics are not listed", list);
        Assert.Contains("There is no rule with the id", await assistant.Refused("alerts_list", ("rule", id)));
        Assert.Contains("There is no rule with the id", await assistant.Refused("alerts_history", ("rule", id)));
    }

    // ── A draft, and what an admin makes of it ────────────────────────────────

    [Fact]
    public async Task ADraft_IsNoRule_UntilAnAdminApprovesIt()
    {
        var (mine, other) = await ShopAsync();
        await using var assistant = await AssistantAsync(services: [mine, other]);
        string answer = await assistant.Ok("alerts_create", Rule("Cards are declined", ("signal", "logs"), ("filter", "@l = 'Error'"), ("threshold", 1), ("window", "1h"), ("severity", "critical")));
        Assert.Contains("Saved as a draft: “Cards are declined”", answer);
        Assert.Contains("an admin finds it on the Alerts page", answer);
        Assert.Contains($"It was limited to what this profile reads: {mine} and {other}", answer);

        var draft = Assert.Single(await DraftsOf(assistant));
        string id = draft.GetProperty("id").GetString()!;
        Assert.Contains($"[{id}]", answer);
        Assert.Equal("So that somebody looks.", draft.GetProperty("why").GetString());
        var rule = draft.GetProperty("rule");
        Assert.Equal($"@l = 'Error' and @service in ['{mine}', '{other}']", rule.GetProperty("filter").GetString());
        Assert.Equal(0, rule.GetProperty("channels").GetArrayLength());

        // It is checked by nobody and is among the rules of nobody.
        var admin = await host.AdminAsync();
        await CheckAsync();
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync($"/api/alerts/{id}")).StatusCode);
        Assert.DoesNotContain(id, await admin.GetStringAsync("/api/alerts/state"));
        Assert.Contains($"[{id}] Cards are declined · critical · saved", await assistant.Ok("alerts_list"));

        // The admin picks where it is sent; the assistant sees the kind of it and no more.
        using var approved = await admin.PostAsJsonAsync($"{Drafts}/{id}/approve", new
        {
            name = "Cards are declined", severity = "Critical", source = "Log", filter = rule.GetProperty("filter").GetString(), threshold = 1, comparator = "GreaterOrEqual",
            windowSeconds = 3600, stringEscapes = true, channels = new[] { new { type = "Webhook", url = "https://hooks.example.com/secret-path" } },
        });
        Assert.True(approved.StatusCode == HttpStatusCode.Created, await approved.Content.ReadAsStringAsync());
        Assert.Empty(await DraftsOf(assistant));
        await CheckAsync();
        string seen = await assistant.Ok("alerts_list", ("rule", id));
        Assert.Contains($"[{id}] Cards are declined · critical · FIRING", seen);
        Assert.Contains("sent by: Webhook", seen, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("example.com", seen);
        Assert.DoesNotContain("secret", seen);
        Assert.Contains("now: 3 at", seen);
        Assert.Contains($"FIRED     [{id}] Cards are declined  3, threshold 1", await assistant.Ok("alerts_history", ("rule", id)));

        // It is the admins' now: the assistant cannot write it anew by its old id.
        Assert.Contains("it may have been approved or rejected", await assistant.Refused("alerts_create", Rule("Mine again", ("signal", "logs"), ("threshold", 5), ("draft", id))));
        Assert.Equal(HttpStatusCode.NotFound, (await admin.PostAsJsonAsync($"{Drafts}/{id}/approve", LogRule("x", null))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.DeleteAsync($"{Drafts}/{id}")).StatusCode);
    }

    [Fact]
    public async Task ARefusedApproval_KeepsTheDraft_AndARejectedOneIsGone()
    {
        await using var assistant = await AssistantAsync();
        string id = await DraftAsync(assistant, "Too many errors", ("signal", "logs"), ("filter", "@l = 'Error'"), ("threshold", 10));
        var admin = await host.AdminAsync();

        using var bad = await admin.PostAsJsonAsync($"{Drafts}/{id}/approve", LogRule("Too many errors", "@l = "));
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        Assert.Equal("filter", (await bad.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("field").GetString());
        Assert.Single(await DraftsOf(assistant));

        Assert.Equal(HttpStatusCode.NoContent, (await admin.DeleteAsync($"{Drafts}/{id}")).StatusCode);
        Assert.Empty(await DraftsOf(assistant));
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync($"/api/alerts/{id}")).StatusCode);
    }

    /// <summary>Two admins approve one draft in the same moment: it becomes one rule, and the second is told that it was decided.</summary>
    [Fact]
    public async Task ADraftApprovedTwiceAtOnce_BecomesARuleOnce()
    {
        await using var assistant = await AssistantAsync();
        string id = await DraftAsync(assistant, "Too many errors", ("signal", "logs"), ("filter", "@l = 'Error'"), ("threshold", 10));
        var admin = await host.AdminAsync();

        // While the database is held for writing both find the draft there, and wait to take it away.
        Task<HttpResponseMessage>[] approvals;
        using (var db = new SqliteConnection($"Data Source={Path.Combine(host.Services.GetRequiredService<ServerOptions>().DataDirectory, "Ameto.db")}"))
        {
            db.Open();
            using var held = db.BeginTransaction(deferred: false);
            approvals = [.. ((int[])[10, 20]).Select(threshold => admin.PostAsJsonAsync($"{Drafts}/{id}/approve", LogRule("Too many errors", "@l = 'Error'", threshold: threshold)))];
            await Task.Delay(500);
            Assert.All(approvals, static one => Assert.False(one.IsCompleted));
        }
        var answers = await Task.WhenAll(approvals);
        Assert.Equal([HttpStatusCode.Created, HttpStatusCode.NotFound], answers.Select(static one => one.StatusCode).Order());
        int approved = Array.FindIndex(answers, static one => one.StatusCode == HttpStatusCode.Created);
        Assert.Equal(10 * (approved + 1), (await admin.GetFromJsonAsync<JsonElement>($"/api/alerts/{id}")).GetProperty("threshold").GetInt32());
    }

    [Fact]
    public async Task AProfileWritesItsOwnDraftsAnew_AndNoOthers()
    {
        await using var one = await AssistantAsync();
        await using var two = await AssistantAsync();
        string id = await DraftAsync(one, "First words", ("signal", "logs"), ("threshold", 10));

        Assert.Contains("no draft of this profile waits under the id", await two.Refused("alerts_create", Rule("Theirs", ("signal", "logs"), ("threshold", 1), ("draft", id))));
        Assert.DoesNotContain("First words", await two.Ok("alerts_list"));
        Assert.DoesNotContain("First words", await two.Ok("alerts_list", ("firing", true)));

        Assert.Contains("Written anew", await one.Ok("alerts_create", Rule("Better words", ("signal", "logs"), ("threshold", 20), ("draft", id))));
        var draft = Assert.Single(await DraftsOf(one));
        Assert.Equal((id, "Better words", 20), (draft.GetProperty("id").GetString(), draft.GetProperty("rule").GetProperty("name").GetString(), draft.GetProperty("rule").GetProperty("threshold").GetInt32()));
    }

    [Fact]
    public async Task SoManyDraftsWait_AndNoMore()
    {
        await using var assistant = await AssistantAsync();
        for (int i = 0; i < AlertDraftStore.MaxPerProfile; i++)
            await assistant.Ok("alerts_create", Rule("Draft " + i, ("signal", "logs"), ("threshold", 1)));
        Assert.Contains("20 drafts of this profile wait for an admin", await assistant.Refused("alerts_create", Rule("One more", ("signal", "logs"), ("threshold", 1))));

        string first = (await DraftsOf(assistant)).Single(static d => d.GetProperty("rule").GetProperty("name").GetString() == "Draft 0").GetProperty("id").GetString()!;
        await assistant.Ok("alerts_create", Rule("In the place of the first", ("signal", "logs"), ("threshold", 1), ("draft", first)));
        await (await host.AdminAsync()).DeleteAsync($"{Drafts}/{first}");
        await assistant.Ok("alerts_create", Rule("One more", ("signal", "logs"), ("threshold", 1)));
        Assert.Equal(AlertDraftStore.MaxPerProfile, (await DraftsOf(assistant)).Length);
    }

    // ── What is wrong with a rule, in words to act on ─────────────────────────

    public static TheoryData<string, string> Mistakes => new()
    {
        { """{ "signal": "events", "threshold": 1 }""",                                                   "signal: say what the rule is over: logs, traces or metrics." },
        { """{ "signal": "logs" }""",                                                                     "threshold: give the number" },
        { """{ "signal": "logs", "threshold": "1e400" }""",                                               "threshold: give the number" },
        { """{ "signal": "logs", "threshold": 1, "comparator": "==" }""",                                 "comparator: '==' is none of" },
        { """{ "signal": "logs", "threshold": 1, "severity": "page" }""",                                 "severity: 'page' is none of" },
        { """{ "signal": "logs", "threshold": 1, "window": "soon" }""",                                   "window: 'soon' is not a length of time" },
        { """{ "signal": "logs", "threshold": 1, "window": "5s" }""",                                     "window: it is between 1m and" },
        { """{ "signal": "logs", "threshold": 1, "window": "90d" }""",                                    "window: it is between 1m and" },
        { """{ "signal": "logs", "threshold": 1, "for": "2d" }""",                                        "for: it is at most 1d" },
        { """{ "signal": "logs", "threshold": 1, "filter": "@l = " }""",                                  "filter:" },
        { """{ "signal": "logs", "threshold": 1, "measure": "sum" }""",                                   "measure: A sum needs a property" },
        { """{ "signal": "logs", "threshold": 1, "measure": "p95" }""",                                   "measure:" },
        { """{ "signal": "logs", "threshold": 1, "measure": "sum", "property": "CardNumber" }""",         "property: CardNumber is a hidden field" },
        { """{ "signal": "logs", "threshold": 1, "filter": "CardNumber like '4%'" }""",                   "filter: CardNumber is a hidden field" },
        { """{ "signal": "logs", "threshold": 1, "filter": "CardNumber = 'h:0123456789ab'" }""",          "filter:" },
        { """{ "signal": "logs", "threshold": 1, "filter": "@service = 'ameto-mcp'" }""",                 "is the record of the calls of AI profiles" },
        { """{ "signal": "logs", "threshold": 1, "per_group": true }""",                                  "per_group: there are no groups without group_by" },
        { """{ "signal": "logs", "threshold": 1, "metric": "cpu" }""",                                    "metric: a rule over logs has none." },
        { """{ "signal": "traces", "threshold": 1, "filter": "{ name = }" }""",                           "filter:" },
        { """{ "signal": "traces", "threshold": 1, "filter": "{ service = \"ameto-mcp\" }" }""",          "is the record of the calls of AI profiles" },
        { """{ "signal": "traces", "threshold": 1, "measure": "count_of" }""",                            "measure:" },
        { """{ "signal": "traces", "threshold": 1, "property": "x" }""",                                  "property: a rule over traces" },
        { """{ "signal": "traces", "threshold": 1, "measure": "p95", "trace_search": {} }""",             "trace_search: it counts traces" },
        { """{ "signal": "traces", "threshold": 1, "trace_search": { "service": "h:0123456789ab" } }""",  "trace_search: h:0123456789ab is a token" },
        { """{ "signal": "metrics", "threshold": 1 }""",                                                  "metric: name the metric" },
        { """{ "signal": "metrics", "threshold": 1, "metric": "no.such.metric" }""",                      "metric: there is no metric 'no.such.metric'" },
        { """{ "signal": "metrics", "threshold": 1, "metric": "x", "filter": "a" }""",                    "filter: a rule over metrics has none." },
    };

    [Theory]
    [MemberData(nameof(Mistakes))]
    public async Task AMistake_IsNamedWithTheArgumentItIsIn(string args, string said)
    {
        await using var assistant = await AssistantAsync();
        (string, object?)[] sent = [.. JsonDocument.Parse(args).RootElement.EnumerateObject().Select(static p => (p.Name, (object?)p.Value.Clone()))];
        Assert.Contains(said, await assistant.Refused("alerts_create", Rule("x", sent)));
        Assert.Contains(said, await assistant.Refused("alerts_preview", sent));
        Assert.Empty(await DraftsOf(assistant));
    }

    [Theory]
    [InlineData("name", "", "'name' is empty")]
    [InlineData("name", "two\nlines", "'name' holds a line break")]
    [InlineData("why", "", "'why' is empty")]
    [InlineData("why", "\u202Ebackwards", "'why' holds a line break or a character that does not show")]
    public async Task TheNameAndTheReason_AreLinesOfPlainText(string field, string text, string said)
    {
        await using var assistant = await AssistantAsync();
        var args = Rule("x", ("signal", "logs"), ("threshold", 1)).Where(a => a.Item1 != field).Append((field, text)).ToArray();
        Assert.Contains(said, await assistant.Refused("alerts_create", args));
    }

    // ── The services of a profile ─────────────────────────────────────────────

    [Fact]
    public async Task ALimitedProfile_ProposesRulesOverItsServicesAlone()
    {
        var (mine, other) = await ShopAsync();
        string metric = "latency." + Guid.NewGuid().ToString("N")[..8], foreign = metric + ".other";
        await GaugeAsync(metric, (mine, "/pay", "900101300111", 5), (other, "/ship", "900101300222", 50));
        await GaugeAsync(foreign, (other, "/ship", "900101300222", 50));
        await using var assistant = await AssistantAsync(services: [mine]);

        foreach (var (signal, field, args) in new (string, string, (string, object?)[])[]
        {
            ("logs",    "@service",     [("filter", $"@service = '{other}'")]),
            ("traces",  "service",      [("filter", $"{{ service = \"{other}\" }}")]),
            ("traces",  "service",      [("trace_search", new { service = other })]),
            ("metrics", "service.name", [("metric", metric), ("labels", new Dictionary<string, string> { ["service.name"] = $"{mine}|{other}" })]),
        })
        {
            string refusal = await assistant.Refused("alerts_create", Rule("Not mine", [("signal", signal), ("threshold", 1), .. args]));
            Assert.Contains($"This profile reads {mine}, and the ", refusal);
            Assert.Contains($"asks for {field} = '{other}'. Ask for that one, or leave {field} out.", refusal);
        }
        Assert.Contains("is asked of the whole trace", await assistant.Refused("alerts_create", Rule("x", ("signal", "traces"), ("threshold", 1), ("trace_search", new { service = mine, status = "Error" }))));
        Assert.Contains("from the services this profile reads", await assistant.Refused("alerts_create", Rule("x", ("signal", "metrics"), ("threshold", 1), ("metric", foreign))));
        Assert.Empty(await DraftsOf(assistant));

        await assistant.Ok("alerts_create", Rule("spans",  ("signal", "traces"),  ("threshold", 1), ("filter", "{ status = error }"), ("measure", "p95")));
        await assistant.Ok("alerts_create", Rule("traces", ("signal", "traces"),  ("threshold", 1), ("measure", "traces")));
        await assistant.Ok("alerts_create", Rule("metric", ("signal", "metrics"), ("threshold", 1), ("metric", metric), ("aggregation", "max"), ("group_by", new[] { "route" })));
        var rules = (await DraftsOf(assistant)).ToDictionary(static d => d.GetProperty("rule").GetProperty("name").GetString()!, static d => d.GetProperty("rule"));
        Assert.Equal($"{{ status = error && service = \"{mine}\" }}", rules["spans"].GetProperty("filter").GetString());
        Assert.Equal(mine, rules["traces"].GetProperty("traceSearch").GetProperty("service").GetString());
        Assert.Equal(mine, rules["metric"].GetProperty("labels").GetProperty("service.name").GetString());

        // What it is shown of them it could have asked for itself.
        string list = await assistant.Ok("alerts_list");
        Assert.Contains($"traces · filter: {{ status = error && service = \"{mine}\" }}", list);
        Assert.Contains($"traces · trace_search: service {mine}", list);
        Assert.Contains($"metrics · metric: {metric} · labels: service.name={mine}", list);
    }

    [Fact]
    public async Task ALimitedProfile_IsToldOfTheRulesOverItsServices_AndOfNoOthers()
    {
        var (mine, other) = await ShopAsync();
        string tag = Guid.NewGuid().ToString("N")[..8];
        string[] seen =
        [
            await RuleAsync(LogRule($"{tag} mine", $"@service = '{mine}' and @l = 'Error'")),
            await RuleAsync(new { name = $"{tag} my spans", source = "Trace", filter = $"{{ service = \"{mine}\" }}", measure = new { kind = "p95" }, threshold = 1, windowSeconds = 300 }),
        ];
        string[] unseen =
        [
            await RuleAsync(LogRule($"{tag} all", "@l = 'Error'")),
            await RuleAsync(LogRule($"{tag} theirs", $"@service = '{other}'")),
            await RuleAsync(LogRule($"{tag} both", $"@service in ['{mine}', '{other}']")),
            await RuleAsync(LogRule($"{tag} either", $"@service = '{mine}' or Amount > 5")),
            await RuleAsync(new { name = $"{tag} all spans", source = "Trace", filter = "{ status = error }", measure = new { kind = "count" }, threshold = 1, windowSeconds = 300 }),
            await RuleAsync(new { name = $"{tag} errors of traces", source = "Trace", traceSearch = new { service = mine, status = "Error" }, threshold = 1, windowSeconds = 300 }),
        ];
        await CheckAsync();

        await using var limited = await AssistantAsync(services: [mine]);
        string list = await limited.Ok("alerts_list"), history = await limited.Ok("alerts_history");
        Assert.All(seen, id => Assert.Contains($"[{id}]", list));
        Assert.Contains($"[{seen[0]}]", history);
        Assert.All(unseen, id => { Assert.DoesNotContain(id, list); Assert.DoesNotContain(id, history); });
        Assert.DoesNotContain(other, list + history);
        Assert.Contains("A rule that may be of other services too is not listed.", list);
        foreach (string id in unseen)
            Assert.Contains("There is no rule with the id", await limited.Refused("alerts_list", ("rule", id)));

        await using var whole = await AssistantAsync();
        string all = await whole.Ok("alerts_list", ("firing", true));
        Assert.All((string[])[seen[0], .. unseen[..4]], id => Assert.Contains($"[{id}]", all));
    }

    /// <summary>A rule over a metric is of the services its label filter names, and of every service where it names none.</summary>
    [Fact]
    public async Task ALimitedProfile_IsToldOfTheMetricRulesOverItsServices_AndOfNoOthers()
    {
        string mine = McpTesting.NewService(), other = McpTesting.NewService(), metric = "queue." + Guid.NewGuid().ToString("N")[..8];
        await GaugeAsync(metric, (mine, "/pay", "900101300111", 7), (other, "/ship", "900101300222", 70));
        Task<string> OverAsync(string name, object? labels) =>
            RuleAsync(new { name, source = "Metric", metric, aggregation = "max", labels, threshold = 1, comparator = "GreaterOrEqual", windowSeconds = 300 });
        string seen = await OverAsync("mine", new Dictionary<string, string> { ["service.name"] = mine, ["route"] = "/pay" });
        string[] unseen =
        [
            await OverAsync("all", null),
            await OverAsync("a route of all", new Dictionary<string, string> { ["route"] = "/pay" }),
            await OverAsync("theirs", new Dictionary<string, string> { ["service.name"] = other }),
            await OverAsync("both", new Dictionary<string, string> { ["service.name"] = $"{mine}|{other}" }),
        ];
        await CheckAsync();

        await using var limited = await AssistantAsync(services: [mine]);
        string list = await limited.Ok("alerts_list"), history = await limited.Ok("alerts_history");
        Assert.Contains($"[{seen}] mine", list);
        Assert.Contains("now: 7 at", list);
        Assert.Contains($"[{seen}]", history);
        Assert.All(unseen, id => { Assert.DoesNotContain(id, list); Assert.DoesNotContain(id, history); });
        Assert.DoesNotContain(other, list + history);
        foreach (string id in unseen)
            Assert.Contains("There is no rule with the id", await limited.Refused("alerts_list", ("rule", id)));

        // And a profile with no tool over the metrics is told of none of them.
        await using var logs = await AssistantAsync(tools: ["logs_search", .. Alerts]);
        list = await logs.Ok("alerts_list");
        Assert.All((string[])[seen, .. unseen], id => Assert.DoesNotContain(id, list));
        Assert.Contains("rules over traces and metrics are not listed", list);
        Assert.Contains("There is no rule with the id", await logs.Refused("alerts_list", ("rule", seen)));
        Assert.DoesNotContain(metric, await logs.Ok("alerts_history"));
    }

    [Fact]
    public async Task ARuleOverTheRecordOfCalls_IsNotTheAssistantsToKnowOf()
    {
        string id = await RuleAsync(LogRule("An assistant probes", "@service = 'ameto-mcp' and RefusalKind = 'masking'"));
        await using var assistant = await AssistantAsync();
        Assert.DoesNotContain(id, await assistant.Ok("alerts_list"));
        Assert.Contains("There is no rule with the id", await assistant.Refused("alerts_list", ("rule", id)));
    }

    /// <summary>The record has a rule over it with no word of its service, as the guide gave one. The assistant would read in its value how near it is to being noticed.</summary>
    [Theory]
    [InlineData("RefusalKind = 'masking'", null, false)]
    [InlineData("toLower(RefusalKind) = 'masking'", null, false)]
    [InlineData("Tool = 'alerts_create' and Status = 'OK'", null, false)]
    [InlineData("@mt like 'AI call%'", null, false)]
    [InlineData("Status = 'Refused'", "Profile", false)]
    [InlineData("Status = 'Refused'", null, true)]
    [InlineData("@service = 'workshop' and Tool = 'hammer'", null, true)]
    [InlineData("@service != 'ameto-mcp' and Tool = 'hammer'", null, true)]
    public async Task ARuleThatWatchesTheCalls_IsKnownByItsWords(string filter, string? groupBy, bool isListed)
    {
        string id = await RuleAsync(LogRule("Watches", filter, groupBy: groupBy is null ? null : [groupBy]));
        await CheckAsync();
        await using var assistant = await AssistantAsync();
        Assert.Equal(isListed, (await assistant.Ok("alerts_list")).Contains(id, StringComparison.Ordinal));
        Assert.DoesNotContain(isListed ? "nothing of it" : id, await assistant.Ok("alerts_history"));
        await using var watcher = await AssistantAsync(services: ["ameto-mcp"]);
        Assert.DoesNotContain(id, await watcher.Ok("alerts_list"));   // it is of every service, and this profile of one
    }

    // ── What is hidden ────────────────────────────────────────────────────────

    [Fact]
    public async Task AToken_IsKeptAsItsValue_AndShownAsAToken()
    {
        var (mine, _) = await ShopAsync();
        await using var assistant = await AssistantAsync(services: [mine]);
        string token = McpTesting.Token.Match(await assistant.Ok("logs_query", ("query", "select CardNumber where Amount = 100"))).Value;

        string id = await DraftAsync(assistant, "One card", ("signal", "logs"), ("filter", $"CardNumber = '{token}'"), ("threshold", 1), ("window", "1h"));
        var draft = Assert.Single(await DraftsOf(assistant));
        string filter = draft.GetProperty("rule").GetProperty("filter").GetString()!;
        Assert.Contains("CardNumber = '4111111111111111'", filter);
        string list = await assistant.Ok("alerts_list");
        Assert.Contains($"CardNumber = '{token}'", list);
        Assert.DoesNotContain("4111111111111111", list);
        Assert.Contains("now: 1 — past the threshold", await assistant.Ok("alerts_preview", ("signal", "logs"), ("filter", $"CardNumber = '{token}'"), ("threshold", 1), ("window", "1h")));

        // Approved, it is a rule like any other: what is typed in one is hidden, and no token stands for it.
        var admin = await host.AdminAsync();
        (await admin.PostAsJsonAsync($"{Drafts}/{id}/approve", LogRule("One card 4111111111111111", filter))).EnsureSuccessStatusCode();
        await CheckAsync();
        string rule = await assistant.Ok("alerts_list", ("rule", id));
        Assert.Contains("CardNumber = '(hidden)'", rule);
        Assert.DoesNotContain("4111111111111111", rule);
        Assert.DoesNotContain("4111111111111111", await assistant.Ok("alerts_history", ("rule", id)));
    }

    [Fact]
    public async Task ARuleThatAsksWhatTheProfileMayNot_IsShownWithoutItsFilterAndItsValues()
    {
        var (mine, _) = await ShopAsync();
        string like = await RuleAsync(LogRule("Cards of one bank", $"@service = '{mine}' and CardNumber like '4111%'"));
        string sum  = await RuleAsync(LogRule("Sum of cards", $"@service = '{mine}'", new { kind = "max", property = "CardNumber" }, threshold: 4_100_000_000_000_000));
        string plain = await RuleAsync(LogRule("Sum of amounts", $"@service = '{mine}'", new { kind = "max", property = "Amount" }, threshold: 250));
        await CheckAsync();
        await using var assistant = await AssistantAsync();

        string likeText = await assistant.Ok("alerts_list", ("rule", like)), sumText = await assistant.Ok("alerts_list", ("rule", sum));
        Assert.Contains("(not shown: it asks for what this profile may not)", likeText);
        Assert.DoesNotContain("4111", likeText);
        Assert.Contains("fires when: >= (hidden) over 1h", likeText);
        Assert.Contains("now: (hidden)", likeText);
        Assert.Contains("fires when: >= (hidden) over 1h", sumText);
        Assert.DoesNotContain("4100000000000000", sumText);
        Assert.DoesNotContain("4222222222222222", sumText);
        Assert.DoesNotContain("4222222222222222", await assistant.Ok("alerts_history", ("rule", sum)));
        string amounts = await assistant.Ok("alerts_list", ("rule", plain));
        Assert.Contains("fires when: >= 250 over 1h", amounts);
        Assert.Contains("now: 300 at", amounts);
    }

    /// <summary>A filter is kept with the services of its profile in it, and may be longer so than one that a call carries. The rule is still the profile's to read.</summary>
    [Theory]
    [InlineData("logs")]
    [InlineData("traces")]
    public async Task ARuleLongerThanACallsFilter_IsShownWhole(string signal)
    {
        await ReadyAsync(host);
        string mine = McpTesting.NewService();
        string[] services = [mine, .. Enumerable.Range(0, 60).Select(i => $"{mine}-warehouse-of-the-north-{i:000}")];
        string filter = signal == "logs" ? $"Note != '{new string('a', 3_000)}' and Last = 'end'" : $"{{ .note != \"{new string('a', 3_000)}\" && .last = \"end\" }}";
        await using var assistant = await AssistantAsync(services: services);
        string id = await DraftAsync(assistant, "Long", ("signal", signal), ("filter", filter), ("threshold", 0));
        string shown = services[^1];
        string draft = await assistant.Ok("alerts_list", ("rule", id));
        Assert.Contains(shown, draft);

        var rule = (await DraftsOf(assistant)).Single().GetProperty("rule");
        Assert.InRange(rule.GetProperty("filter").GetString()!.Length, 4_001, 8_000);
        using var approved = await (await host.AdminAsync()).PostAsJsonAsync($"{Drafts}/{id}/approve", new
        {
            name = "Long", source = signal == "logs" ? "Log" : "Trace", filter = rule.GetProperty("filter").GetString(), stringEscapes = true,
            measure = signal == "logs" ? null : new { kind = "count" }, threshold = 0, comparator = "GreaterOrEqual", windowSeconds = 300,
        });
        Assert.True(approved.IsSuccessStatusCode, await approved.Content.ReadAsStringAsync());
        await CheckAsync();
        string text = await assistant.Ok("alerts_list", ("rule", id));
        Assert.Contains(shown, text);
        Assert.Contains("now: 0 at", text);
        Assert.DoesNotContain("not shown", text);
    }

    [Fact]
    public async Task TheGroupsOfARule_AreMaskedAsAnAnswersAre()
    {
        var (mine, _) = await ShopAsync();
        string id = await RuleAsync(LogRule("By card", $"@service = '{mine}'", groupBy: ["CardNumber", "Amount"]));
        await CheckAsync();
        await using var assistant = await AssistantAsync(services: [mine]);

        string table = await assistant.Ok("logs_query", ("query", "select CardNumber, Amount where Amount = 300"));
        string token = McpTesting.Token.Match(table).Value;
        foreach (string text in (string[])
        [
            await assistant.Ok("alerts_list", ("rule", id)), await assistant.Ok("alerts_history", ("rule", id)),
            await assistant.Ok("alerts_preview", ("signal", "logs"), ("group_by", new[] { "CardNumber", "Amount" }), ("threshold", 1), ("window", "1h")),
        ])
        {
            Assert.Contains($"{token} · 300", text);
            Assert.DoesNotContain("4222222222222222", text);
        }
    }

    private static string[] TokensIn(string text) => [.. McpTesting.Token.Matches(text).Select(static match => match.Value)];

    /// <summary>
    /// Groups of one value come in the order of their stored keys, and hidden values in the order of themselves: in an answer
    /// either would say which of two hidden values is the greater, and beside an open key what it is.
    /// </summary>
    [Fact]
    public async Task TheOrderOfTheGroups_SaysNothingOfWhatIsHiddenInThem()
    {
        string service = McpTesting.NewService();
        await McpTesting.IngestAsync(await host.AdminAsync(), [.. Enumerable.Range(0, 30).Select(i =>
            new McpTesting.Event(service, "Paid", "Error") { Properties = { ["CardNumber"] = $"41111111111111{i:00}", ["n"] = i } })]);
        await using var assistant = await AssistantAsync(services: [service]);
        string[] byCard = TokensIn(await assistant.Ok("logs_query", ("query", "select CardNumber, n order by n limit 30")));
        Assert.Equal(30, byCard.Distinct().Count());

        string[] previewed = TokensIn(await assistant.Ok("alerts_preview", ("signal", "logs"), ("group_by", new[] { "CardNumber" }), ("threshold", 1), ("window", "1h")));
        Assert.Equal(20, previewed.Length);
        Assert.Equal(previewed.Order(StringComparer.Ordinal), previewed);

        // An open key with nothing in it beside the cards: the cards would stand among the amounts.
        string mixed = await assistant.Ok("alerts_preview", ("signal", "logs"), ("measure", "count_of"), ("property", "NoSuchThing"), ("group_by", new[] { "CardNumber", "n" }), ("threshold", 1), ("window", "1h"));
        string[] lines = [.. mixed.Split('\n').Where(static line => line.Contains(" · ", StringComparison.Ordinal) && line.StartsWith("  h:", StringComparison.Ordinal))];
        Assert.Equal(20, lines.Length);
        Assert.Equal(lines.Order(StringComparer.Ordinal), lines);

        // The same of a rule in force, by the greatest card of each group: the values are hidden, and so is their order.
        string id = await RuleAsync(LogRule("The greatest card", $"@service = '{service}' and n < 12", new { kind = "max", property = "CardNumber" }, groupBy: ["n"]));
        string cards = await RuleAsync(LogRule("By card", $"@service = '{service}'", groupBy: ["CardNumber"]));
        await CheckAsync();
        string[] groups = [.. (await assistant.Ok("alerts_list", ("rule", id))).Split('\n').Where(static line => line.Contains("  (hidden)  FIRING", StringComparison.Ordinal)).Select(static line => line.Trim().Split(' ')[0])];
        Assert.Equal(12, groups.Length);
        Assert.Equal(groups.Order(StringComparer.Ordinal), groups);
        string[] tokens = TokensIn(await assistant.Ok("alerts_list", ("rule", cards)));
        Assert.Equal(20, tokens.Length);
        Assert.Equal(tokens.Order(StringComparer.Ordinal), tokens);
        // Five of the twenty stand in the list of rules, and not the five least cards.
        string[] few = TokensIn(await assistant.Ok("alerts_list"));
        Assert.Equal(5, few.Length);
        Assert.NotEqual(byCard.Where(tokens.Contains).Take(5).Order(StringComparer.Ordinal), few);
    }

    [Fact]
    public async Task TheOrderOfSpanGroupsAndOfLabels_SaysNothingEither()
    {
        await ReadyAsync(host);
        string service = McpTesting.NewService(), metric = "order." + Guid.NewGuid().ToString("N")[..8];
        long at = Ago(TimeSpan.FromMinutes(1));
        Write(host, [.. Enumerable.Range(0, 12).Select(i =>
            new Span(NewTraceId(), NewSpanId(), service, "POST /pay", at) { Duration = 100 * Ms, Attributes = [("Customer.Iin", $"9001013001{i:00}")] })]);
        await GaugeAsync(metric, [.. Enumerable.Range(0, 30).Select(i => (service, "/pay", $"9001013001{i:00}", 1.0))]);
        await using var assistant = await AssistantAsync(services: [service]);

        string[] spans = TokensIn(await assistant.Ok("alerts_preview", ("signal", "traces"), ("group_by", new[] { ".Customer.Iin" }), ("threshold", 1)));
        Assert.Equal(12, spans.Length);
        Assert.Equal(spans.Order(StringComparer.Ordinal), spans);

        string catalog = await assistant.Ok("metrics_catalog", ("metric", metric));
        Assert.Contains(" … 30 values in all", catalog);
        string[] labels = TokensIn(catalog);
        Assert.Equal(20, labels.Length);
        Assert.Equal(labels.Order(StringComparer.Ordinal), labels);
        Assert.NotEmpty(spans.Except(labels));   // the twelve are the least: in the order of the values all of them would be shown
    }

    /// <summary>A rule keeps a long value cut, with a hash of the whole at its end: a card number cut in two is no card number to a detector.</summary>
    [Fact]
    public async Task ALongKey_IsNotShownByItsHalf()
    {
        string service = McpTesting.NewService(), before = new('x', 189);
        await McpTesting.IngestAsync(await host.AdminAsync(),
            new McpTesting.Event(service, "Short", "Error") { Properties = { ["Note"] = $"{before} 4111111111111111 {new string('y', 80)}", ["Kind"] = "kept" } });
        await using var assistant = await AssistantAsync(services: [service]);
        string text = await assistant.Ok("alerts_preview", ("signal", "logs"), ("group_by", new[] { "Note", "Kind" }), ("threshold", 1), ("window", "1h"));
        Assert.Contains("(a text too long to show) · kept  1  past", text);
        Assert.DoesNotContain("41111", text);
        Assert.DoesNotContain("… #", text);
    }

    /// <summary>A rule in force is checked over every value, and no answer adds up identifiers: a number that may be a sum of some is hidden.</summary>
    [Fact]
    public async Task ASumThatMayBeOfIdentifiers_IsHiddenInARuleInForce()
    {
        string service = McpTesting.NewService();
        await McpTesting.IngestAsync(await host.AdminAsync(),
            new(service, "x") { Properties = { ["Paid"] = 1_500_000_000L, ["Parcels"] = 400 } }, new(service, "x") { Properties = { ["Paid"] = 1_000_000_001L, ["Parcels"] = 300 } });
        string great = await RuleAsync(LogRule("Great", $"@service = '{service}'", new { kind = "sum", property = "Paid" }));
        string small = await RuleAsync(LogRule("Small", $"@service = '{service}'", new { kind = "sum", property = "Parcels" }));
        await CheckAsync();
        await using var assistant = await AssistantAsync();
        string text = await assistant.Ok("alerts_list", ("rule", great)) + await assistant.Ok("alerts_history", ("rule", great));
        Assert.Contains("now: (hidden) at", text);
        Assert.Contains("Great  (hidden), threshold 1", text);
        Assert.DoesNotContain("2500000001", text);
        Assert.Contains("now: 700 at", await assistant.Ok("alerts_list", ("rule", small)));
    }

    [Fact]
    public async Task ASilence_IsShownWithItsReasonMasked()
    {
        var (mine, _) = await ShopAsync();
        string id = await RuleAsync(LogRule("Silenced", $"@service = '{mine}'"));
        var admin = await host.AdminAsync();
        (await admin.PostAsJsonAsync("/api/alerts/silences", new { ruleId = id, minutes = 30, reason = "card 4111111111111111 is being replaced" })).EnsureSuccessStatusCode();
        await using var assistant = await AssistantAsync();
        string text = await assistant.Ok("alerts_list", ("rule", id));
        Assert.Contains("silenced until ", text);
        Assert.Contains("is being replaced", text);
        Assert.DoesNotContain("4111111111111111", text);
    }

    [Fact]
    public async Task WhatARuleSaidBeforeItWasChanged_IsNotALimitedProfilesToRead()
    {
        var (mine, other) = await ShopAsync();
        string id = await RuleAsync(LogRule("Was theirs", $"@service = '{other}'"));
        await CheckAsync();
        var admin = await host.AdminAsync();
        await Task.Delay(20);
        (await admin.PutAsJsonAsync($"/api/alerts/{id}", LogRule("Is mine", $"@service = '{mine}'", threshold: 100))).EnsureSuccessStatusCode();

        await using var limited = await AssistantAsync(services: [mine]);
        Assert.DoesNotContain("FIRED", await limited.Ok("alerts_history", ("rule", id)));
        await using var whole = await AssistantAsync();
        Assert.Contains($"[{id}] Is mine  (before the rule was last changed)", await whole.Ok("alerts_history", ("rule", id)));
    }

    /// <summary>Until a changed rule is checked its state is that of the rule as it was: here of another service, and by a key that is hidden.</summary>
    [Fact]
    public async Task WhatTheLastCheckFoundBeforeAChange_IsNotShown()
    {
        var (mine, other) = await ShopAsync();
        string id = await RuleAsync(LogRule("Changes", $"@service = '{other}'", new { kind = "max", property = "Amount" }, groupBy: ["CardNumber"]));
        await CheckAsync();
        await Task.Delay(20);
        var admin = await host.AdminAsync();
        (await admin.PutAsJsonAsync($"/api/alerts/{id}", LogRule("Changes", $"@service = '{mine}'", new { kind = "max", property = "Amount" }, groupBy: ["n"]))).EnsureSuccessStatusCode();

        await using var assistant = await AssistantAsync(services: [mine]);
        string text = await assistant.Ok("alerts_list", ("rule", id));
        Assert.Contains("Changes · warning · not checked since it was last saved", text);
        Assert.DoesNotContain("now:", text);
        Assert.DoesNotContain("groups:", text);
        Assert.Empty(TokensIn(text));
        Assert.DoesNotContain(id, await assistant.Ok("alerts_list", ("firing", true)));

        await Task.Delay(20);
        await CheckAsync();
        text = await assistant.Ok("alerts_list", ("rule", id));
        Assert.Contains("Changes · warning · FIRING", text);
        Assert.Contains("now: 300 at", text);
    }

    /// <summary>A rule goes on firing when it is changed, and was last sent as the rule it was: of another service here.</summary>
    [Fact]
    public async Task WhenARuleWasSentBeforeItWasChanged_IsNotShown()
    {
        var (mine, other) = await ShopAsync();
        string id = await RuleAsync(LogRule("Changes", $"@service = '{other}'"));
        await CheckAsync();
        await using var whole = await AssistantAsync();
        Assert.Contains(" · last sent ", await whole.Ok("alerts_list", ("rule", id)));

        await Task.Delay(20);
        (await (await host.AdminAsync()).PutAsJsonAsync($"/api/alerts/{id}", LogRule("Changes", $"@service = '{mine}'"))).EnsureSuccessStatusCode();
        await Task.Delay(20);
        await CheckAsync();
        await using var limited = await AssistantAsync(services: [mine]);
        foreach (var assistant in (Assistant[])[limited, whole])
        {
            string text = await assistant.Ok("alerts_list", ("rule", id));
            Assert.Contains("Changes · warning · FIRING", text);
            Assert.Contains("now: 2 at", text);
            Assert.DoesNotContain("last sent", text);
        }
    }

    // ── Trying a rule out ─────────────────────────────────────────────────────

    [Fact]
    public async Task APreview_SaysWhatTheRuleWouldHaveDone_AndSavesNothing()
    {
        var (mine, _) = await ShopAsync();
        await using var assistant = await AssistantAsync(services: [mine]);
        string text = await assistant.Ok("alerts_preview", ("signal", "logs"), ("measure", "sum"), ("property", "Amount"), ("threshold", 300), ("window", "10m"), ("range", "6h"));
        Assert.StartsWith("Nothing was saved.", text);
        Assert.Contains("now: 400 — past the threshold", text);
        Assert.Contains("over the last 6h: it would have fired 1 time", text);
        Assert.Contains($"It was limited to what this profile reads: {mine}.", text);
        Assert.Contains("now: 400 — not past the threshold", await assistant.Ok("alerts_preview", ("signal", "logs"), ("measure", "sum"), ("property", "Amount"), ("threshold", 500), ("window", "10m")));
        Assert.Contains("fires when: < 1 over 10m", await assistant.Ok("alerts_preview", ("signal", "logs"), ("comparator", "<"), ("threshold", 1), ("window", "10m")));
        Assert.Contains("range: ", await assistant.Refused("alerts_preview", ("signal", "logs"), ("threshold", 1), ("range", "30d")));
        Assert.Empty(await DraftsOf(assistant));
    }

    /// <summary>A sum of a preview is made of what an answer makes one of: a value that may be a card number is left out of both.</summary>
    [Fact]
    public async Task APreviewsSum_LeavesOutWhatAnAnswersDoes()
    {
        string service = McpTesting.NewService();
        await McpTesting.IngestAsync(await host.AdminAsync(),
            new(service, "x") { Properties = { ["Reading"] = 5 } }, new(service, "x") { Properties = { ["Reading"] = 4111111111111111L } });
        await using var assistant = await AssistantAsync(services: [service]);
        string answer = await assistant.Ok("logs_query", ("query", "select max(Reading)"));
        Assert.DoesNotContain("4111111111111111", answer);
        string text = await assistant.Ok("alerts_preview", ("signal", "logs"), ("measure", "max"), ("property", "Reading"), ("threshold", 1), ("window", "10m"), ("range", "1h"));
        Assert.Contains("now: 5 — past the threshold", text);
        Assert.Contains("peak 5\n", text);   // and so is every value of its history
        Assert.DoesNotContain("4111111111111111", text);
    }

    /// <summary>A profile reads so much at once, and the history of a rule is a read as any.</summary>
    [Fact]
    public async Task ATryOut_GoesNoFurtherBackThanTheProfileReads()
    {
        await using var assistant = await AssistantAsync(more: new { maxWindowMinutes = 120 });
        Assert.Contains("over the last 2h: ", await assistant.Ok("alerts_preview", ("signal", "logs"), ("threshold", 1), ("window", "1h"), ("range", "2h")));
        Assert.Equal("range: this profile reads at most 2h at once.", await assistant.Refused("alerts_preview", ("signal", "logs"), ("threshold", 1), ("window", "1h"), ("range", "3h")));
    }

    /// <summary>What a profile tries out is shown as a table shows it: a sum of money is a great number, and no identifier.</summary>
    [Fact]
    public async Task AGreatSum_IsShownInAPreview()
    {
        string service = McpTesting.NewService();
        await McpTesting.IngestAsync(await host.AdminAsync(),
            new(service, "x") { Properties = { ["Paid"] = 1_500_000_000L } }, new(service, "x") { Properties = { ["Paid"] = 1_000_000_001L } });
        await using var assistant = await AssistantAsync(services: [service]);
        string text = await assistant.Ok("alerts_preview", ("signal", "logs"), ("measure", "sum"), ("property", "Paid"), ("threshold", 2_000_000_000), ("window", "10m"));
        Assert.Contains("fires when: >= 2000000000 over 10m", text);
        Assert.Contains("now: 2500000001 — past the threshold", text);
    }

    /// <summary>
    /// An assistant that changes its draft reads it first, and a value it typed in may be hidden there. Written back, the word that
    /// stands for the value would be in its place: the rule an admin approves would watch for the word.
    /// </summary>
    [Fact]
    public async Task ADraftWrittenAnewFromTheList_DoesNotLoseItsHiddenValues()
    {
        string service = McpTesting.NewService(), metric = "queue." + Guid.NewGuid().ToString("N")[..8];
        await GaugeAsync(metric, (service, "/pay", "900101300111", 7));
        await using var assistant = await AssistantAsync();

        int asked = 0;
        async Task RefusedAnewAsync((string, object?)[] args, string argument, string shown, params (string, object?)[] back)
        {
            string id = await DraftAsync(assistant, $"One customer, {asked++}", args);
            string before = (await DraftsOf(assistant)).Single(d => d.GetProperty("id").GetString() == id).GetProperty("rule").GetRawText();
            Assert.Contains(shown, await assistant.Ok("alerts_list"));
            Assert.StartsWith(argument + ": (hidden) is not a value", await assistant.Refused("alerts_create", Rule("One customer", [.. back, ("threshold", 5), ("draft", id)])));
            Assert.Equal(before, (await DraftsOf(assistant)).Single(d => d.GetProperty("id").GetString() == id).GetProperty("rule").GetRawText());
            if (argument != "trace_search")
                Assert.StartsWith(argument + ": (hidden) is not a value", await assistant.Refused("alerts_preview", [.. back, ("threshold", 5)]));
        }

        await RefusedAnewAsync([("signal", "logs"), ("filter", "Who = 'ann@example.com' and Amount > 5"), ("threshold", 1)], "filter", "Who = '(hidden)' and Amount > 5",
                               ("signal", "logs"), ("filter", "Who = '(hidden)' and Amount > 5"));
        await RefusedAnewAsync([("signal", "traces"), ("filter", "{ .who = \"ann@example.com\" }"), ("threshold", 1)], "filter", ".who = \"(hidden)\"",
                               ("signal", "traces"), ("filter", "{ .who = \"(hidden)\" }"));
        await RefusedAnewAsync([("signal", "traces"), ("trace_search", new { name = "mail ann@example.com" }), ("threshold", 1)], "trace_search", "mail (hidden)",
                               ("signal", "traces"), ("trace_search", new { name = "mail (hidden)" }));
        await RefusedAnewAsync([("signal", "metrics"), ("metric", metric), ("labels", new Dictionary<string, string> { ["Customer.Iin"] = "900101300111" }), ("threshold", 1)], "labels", "Customer.Iin=(hidden)",
                               ("signal", "metrics"), ("metric", metric), ("labels", new Dictionary<string, string> { ["Customer.Iin"] = "(hidden)" }));

        Assert.Contains("'name' holds (hidden)", await assistant.Refused("alerts_create", Rule("Of (hidden)", ("signal", "logs"), ("threshold", 1))));
        Assert.Contains("'why' holds (hidden)", await assistant.Refused("alerts_create", [("name", "x"), ("why", "asked by (hidden)"), ("signal", "logs"), ("threshold", 1)]));
        // A property may be called that.
        await DraftAsync(assistant, "Called so", ("signal", "logs"), ("filter", "has(hidden) and length(hidden) > 3"), ("group_by", new[] { "hidden" }), ("threshold", 1));
        await DraftAsync(assistant, "Called so too", ("signal", "traces"), ("filter", "{ .hidden = 1 }"), ("threshold", 1));
    }

    [Theory]
    [InlineData("""{ "signal": "logs", "filter": "Note = 'paid \u202E'" }""",                          "filter: ")]
    [InlineData("""{ "signal": "logs", "group_by": ["No\u200Bte"] }""",                                 "group_by: ")]
    [InlineData("""{ "signal": "metrics", "metric": "m", "labels": { "route": "/pay\u2066" } }""",       "labels: ")]
    [InlineData("""{ "signal": "traces", "measure": "traces", "trace_search": { "name": "\u202Dpay" } }""", "trace_search: ")]
    public async Task ACharacterThatDoesNotShow_IsInNothingAnAdminApproves(string args, string argument)
    {
        await using var assistant = await AssistantAsync();
        var given = JsonDocument.Parse(args).RootElement.EnumerateObject().Select(static one => (one.Name, (object?)one.Value));
        Assert.Matches(argument + @"it holds U\+[0-9A-F]{4}, which does not show", await assistant.Refused("alerts_create", Rule("x", [("threshold", 1), .. given])));
        Assert.Empty(await DraftsOf(assistant));
    }

    [Fact]
    public async Task ARuleOverSpansOrAMetric_IsTriedOutToo()
    {
        await ReadyAsync(host);
        string mine = McpTesting.NewService(), other = McpTesting.NewService(), metric = "queue." + Guid.NewGuid().ToString("N")[..8];
        long at = Ago(TimeSpan.FromMinutes(1));
        Write(host,
            new Span(NewTraceId(), NewSpanId(), mine, "POST /pay", at)  { Duration = 100 * Ms, Status = SpanStatusCode.Error },
            new Span(NewTraceId(), NewSpanId(), mine, "POST /pay", at)  { Duration = 300 * Ms },
            new Span(NewTraceId(), NewSpanId(), other, "POST /pay", at) { Duration = 900 * Ms, Status = SpanStatusCode.Error });
        await GaugeAsync(metric, (mine, "/pay", "900101300111", 7), (other, "/ship", "900101300222", 70));
        await using var assistant = await AssistantAsync(services: [mine]);

        Assert.Contains("now: 2 ", await assistant.Ok("alerts_preview", ("signal", "traces"), ("threshold", 1)));
        Assert.Contains("now: 300 ", await assistant.Ok("alerts_preview", ("signal", "traces"), ("measure", "max"), ("threshold", 1)));
        Assert.Contains("now: 50 ", await assistant.Ok("alerts_preview", ("signal", "traces"), ("measure", "error_rate"), ("threshold", 1)));
        Assert.Contains("now: 2 ", await assistant.Ok("alerts_preview", ("signal", "traces"), ("measure", "traces"), ("threshold", 1)));
        string byLabel = await assistant.Ok("alerts_preview", ("signal", "metrics"), ("metric", metric), ("aggregation", "max"), ("group_by", new[] { "Customer.Iin" }), ("threshold", 1));
        Assert.Contains("now: 7 ", byLabel);
        Assert.Matches("h:[0-9a-f]{12}  7  past", byLabel);
        Assert.DoesNotContain("900101300111", byLabel);
        Assert.DoesNotContain("  70", byLabel);   // the group of the other service
    }

    // ── Metrics ───────────────────────────────────────────────────────────────

    /// <summary>A service is the same in any case, and the labels of a metric are compared letter for letter: a rule has the letters they are stored with.</summary>
    [Fact]
    public async Task ARuleOfAServiceSpelledInAnotherCase_ReadsWhatIsStored()
    {
        await ReadyAsync(host);
        string stored = McpTesting.NewService(), metric = "queue." + Guid.NewGuid().ToString("N")[..8], silent = McpTesting.NewService();
        string spelled = stored.ToUpperInvariant(), title = "Svc" + stored[3..];
        await GaugeAsync(metric, (stored, "/pay", "900101300111", 5), (title, "/pay", "900101300111", 9), ("else-" + stored, "/pay", "900101300111", 70));
        await McpTesting.IngestAsync(await host.AdminAsync(), new McpTesting.Event(stored, "x"));
        Write(host, new Span(NewTraceId(), NewSpanId(), stored, "POST /pay", Ago(TimeSpan.FromMinutes(1))) { Duration = 100 * Ms });

        await using var assistant = await AssistantAsync(services: [spelled, silent]);
        (string, object?)[] over = [("signal", "metrics"), ("metric", metric), ("aggregation", "max"), ("threshold", 1)];
        Assert.Contains("now: 9 ", await assistant.Ok("alerts_preview", over));
        Assert.Contains("now: 9 ", await assistant.Ok("alerts_preview", [.. over, ("labels", new Dictionary<string, string> { ["service.name"] = spelled })]));
        Assert.Contains("now: 1 ", await assistant.Ok("alerts_preview", ("signal", "logs"), ("threshold", 1)));
        Assert.Contains("now: 1 ", await assistant.Ok("alerts_preview", ("signal", "traces"), ("threshold", 1)));
        Assert.Contains("now: 1 ", await assistant.Ok("alerts_preview", ("signal", "traces"), ("measure", "traces"), ("trace_search", new { service = spelled }), ("threshold", 1)));

        // A service the metric has nothing of yet stays as the profile has it.
        string id = await DraftAsync(assistant, "In their letters", over);
        var rule = (await DraftsOf(assistant)).Single().GetProperty("rule");
        Assert.Equal($"{title}|{stored}|{silent}", rule.GetProperty("labels").GetProperty("service.name").GetString());
        Assert.Contains($"service.name={title}|{stored}|{silent}", await assistant.Ok("alerts_list", ("rule", id)));

        // One that reads every service asks for the label as it writes it, as the page does.
        await using var whole = await AssistantAsync();
        Assert.Contains("now: 5 ", await whole.Ok("alerts_preview", [.. over, ("labels", new Dictionary<string, string> { ["service.name"] = stored })]));
    }

    [Fact]
    public async Task TheCatalog_IsOfTheProfilesServices_AndItsLabelsAreMasked()
    {
        string mine = McpTesting.NewService(), other = McpTesting.NewService(), tag = Guid.NewGuid().ToString("N")[..8];
        await GaugeAsync($"{tag}.both",   (mine, "/pay", "900101300111", 5), (other, "/ship", "900101300222", 50));
        await GaugeAsync($"{tag}.theirs", (other, "/ship", "900101300222", 50));
        await using var limited = await AssistantAsync(services: [mine]);

        string list = await limited.Ok("metrics_catalog", ("search", tag));
        Assert.Contains($"{tag}.both  gauge, ms", list);
        Assert.DoesNotContain("theirs", list);
        string one = await limited.Ok("metrics_catalog", ("metric", $"{tag}.both"));
        Assert.Contains("route: /pay\n", one);
        Assert.Contains($"service.name: {mine}\n", one);
        Assert.Matches("Customer.Iin: h:[0-9a-f]{12}\n", one);
        foreach (string hidden in (string[])["900101300111", "900101300222", "/ship", other]) Assert.DoesNotContain(hidden, one);
        Assert.Contains("There is no metric of that name from the services", await limited.Refused("metrics_catalog", ("metric", $"{tag}.theirs")));

        // The token is taken where a label keeps its values hidden, and only there.
        string token = McpTesting.Token.Match(one).Value;
        string id = await DraftAsync(limited, "One customer", ("signal", "metrics"), ("metric", $"{tag}.both"), ("threshold", 1),
            ("labels", new Dictionary<string, string> { ["Customer.Iin"] = token }));
        var labels = (await DraftsOf(limited)).Single(d => d.GetProperty("id").GetString() == id).GetProperty("rule").GetProperty("labels");
        Assert.Equal("900101300111", labels.GetProperty("Customer.Iin").GetString());
        string drafts = await limited.Ok("alerts_list");
        Assert.Contains($"Customer.Iin={token}", drafts);
        Assert.DoesNotContain("900101300111", drafts);
        Assert.Contains("would find the value in the open", await limited.Refused("alerts_create",
            Rule("x", ("signal", "metrics"), ("metric", $"{tag}.both"), ("threshold", 1), ("labels", new Dictionary<string, string> { ["route"] = token }))));

        await using var whole = await AssistantAsync();
        Assert.Contains($"{tag}.theirs", await whole.Ok("metrics_catalog", ("search", tag)));
    }

    // ── The record of calls ───────────────────────────────────────────────────

    [Fact]
    public async Task EveryWrite_IsInTheRecord_AndTheSettingsKnowTheTools()
    {
        await using var assistant = await AssistantAsync();
        await assistant.Ok("alerts_create", Rule("Recorded", ("signal", "logs"), ("filter", "Amount > 5"), ("threshold", 1)));
        await assistant.Refused("alerts_create", Rule("Not kept", ("signal", "logs"), ("filter", "CardNumber like '4%'"), ("threshold", 1)));

        await assistant.Ok("alerts_preview", ("signal", "traces"), ("threshold", 1));
        await assistant.Ok("alerts_list");

        // Each under what it read: a call about one rule, what that rule is over.
        var admin = await host.AdminAsync();
        async Task<string[]> RecordOf(string signal) =>
            [.. (await admin.GetFromJsonAsync<JsonElement>($"/api/mcp/activity?profile={assistant.Id}&signal={signal}")).GetProperty("calls").EnumerateArray()
                .Select(static c => string.Join(' ', new[] { "tool", "signal", "status", "saved", "refusalKind", "filter" }.Select(f => c.GetProperty(f).GetString())))];
        Assert.Equal(["alerts_create logs Refused  masking CardNumber like '4%'", "alerts_create logs OK draft “Recorded”  Amount > 5"], await RecordOf("logs"));
        Assert.Equal(["alerts_preview traces OK   "], await RecordOf("traces"));
        Assert.Equal(["alerts_list alerts OK   "], await RecordOf("alerts"));

        var tools = (await admin.GetFromJsonAsync<JsonElement>("/api/mcp")).GetProperty("tools").EnumerateArray().ToDictionary(static t => t.GetProperty("name").GetString()!);
        Assert.All(Alerts, name =>
        {
            Assert.Equal(("alerts", "alerts", false, true, name == "alerts_create"), (tools[name].GetProperty("signal").GetString(), tools[name].GetProperty("group").GetString(),
                tools[name].GetProperty("defaultOn").GetBoolean(), tools[name].GetProperty("available").GetBoolean(), tools[name].GetProperty("writes").GetBoolean()));
        });
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync("/api/mcp/rules", new { field = "x", action = "hash", signals = new[] { "alerts" } })).StatusCode);
    }

    [Theory]
    [InlineData("viewer")]
    [InlineData("manager")]
    public async Task TheDrafts_AreAnAdminsToSeeAndToDecide(string role)
    {
        await using var assistant = await AssistantAsync();
        string id = await DraftAsync(assistant, "For an admin", ("signal", "logs"), ("threshold", 1));
        var client = host.CreateClient();
        client.DefaultRequestHeaders.Remove("X-Seq-ApiKey");
        client.DefaultRequestHeaders.Add(TestAuthHandler.RoleHeader, role);
        client.DefaultRequestHeaders.Add(TestAuthHandler.PermHeader, ((int)ViewPermissions.All).ToString());
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(Drafts)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync($"{Drafts}/{id}/approve", LogRule("x", null))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.DeleteAsync($"{Drafts}/{id}")).StatusCode);
        Assert.Single(await DraftsOf(assistant));
    }
}
