using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ameto.Mcp;
using Ameto.Server.Auth;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;

namespace Ameto.Integration.Tests;

/// <summary>
/// <c>queries_save</c> and <c>queries_list</c> through a running host and a real MCP client, and <c>/api/query/ai</c>, where
/// people find what was saved: who may save, who sees it, and that it runs. What a text is kept as is asked in
/// <see cref="McpKeptQueryTests"/>.
/// </summary>
public sealed class McpSavedQueryTests(McpEndpointTests.Host host) : IClassFixture<McpEndpointTests.Host>
{
    private static readonly string[] Saving = ["logs_search", "logs_query", "queries_save", "queries_list"];

    private const string Url = "/api/query/ai";

    private sealed record Listed(string Id, string Name, string Query, string Profile, DateTimeOffset SavedAt);

    private static string Unique(string name) => $"{name} {Guid.NewGuid().ToString("N")[..8]}";

    private async Task<(McpClient Client, string Id, string Name)> ProfileAsync(string[]? tools = null, string[]? services = null, object? more = null)
    {
        var admin = await host.AdminAsync();
        string name = Unique("keeper");
        var (id, key) = await McpTesting.CreateProfileAsync(admin, new { name, tools, services = services ?? [], callsPerMinute = 600 });
        if (more is not null) (await admin.PutAsJsonAsync($"/api/mcp/profiles/{id}", more)).EnsureSuccessStatusCode();
        return (await McpTesting.ConnectAsync(host, key), id, name);
    }

    private static Task<(string Text, bool IsError)> Save(McpClient client, string name, string query) =>
        McpTesting.CallAsync(client, "queries_save", new() { ["name"] = name, ["query"] = query });

    private static async Task<string> SavedAsync(McpClient client, string name, string query)
    {
        var (text, isError) = await Save(client, name, query);
        Assert.False(isError, text);
        return text;
    }

    private static async Task<string> RefusedAsync(McpClient client, string name, string query)
    {
        var (text, isError) = await Save(client, name, query);
        Assert.True(isError, text);
        return text;
    }

    private static async Task<string> ListAsync(McpClient client)
    {
        var (text, isError) = await McpTesting.CallAsync(client, "queries_list", []);
        Assert.False(isError, text);
        return text;
    }

    private HttpClient ClientAs(string role, ViewPermissions? perm = null)
    {
        var client = host.CreateClient();
        client.DefaultRequestHeaders.Remove("X-Seq-ApiKey");   // it has the right to read everything
        client.DefaultRequestHeaders.Add(TestAuthHandler.RoleHeader, role);
        if (perm is { } bits) client.DefaultRequestHeaders.Add(TestAuthHandler.PermHeader, ((int)bits).ToString());
        return client;
    }

    private static async Task<Listed[]> ListedAsync(HttpClient client, string profile) =>
        [.. (await client.GetFromJsonAsync<Listed[]>(Url))!.Where(q => q.Profile == profile)];

    // ── Who may save ──────────────────────────────────────────────────────────

    [Fact]
    public async Task SavingIsOff_UntilAnAdminSwitchesItOnByName()
    {
        var (client, id, _) = await ProfileAsync();
        await using var _c = client;
        Assert.DoesNotContain(await client.ListToolsAsync(), static t => t.Name.StartsWith("queries_", StringComparison.Ordinal));
        Assert.DoesNotContain("queries_save", client.ServerInstructions);
        Assert.Contains("is not offered to this profile", await RefusedAsync(client, "x", "select count(*)"));

        var admin = await host.AdminAsync();
        (await admin.PutAsJsonAsync($"/api/mcp/profiles/{id}", new { tools = (string[])[.. Saving, "logs_overview"] })).EnsureSuccessStatusCode();
        var tools = await client.ListToolsAsync();
        Assert.False(tools.Single(static t => t.Name == "queries_save").ProtocolTool.Annotations!.ReadOnlyHint);
        Assert.True(tools.Single(static t => t.Name == "queries_list").ProtocolTool.Annotations!.ReadOnlyHint);
        Assert.True(tools.Single(static t => t.Name == "logs_query").ProtocolTool.Annotations!.ReadOnlyHint);
        await SavedAsync(client, "x", "select count(*)");

        // With filters of its own withdrawn it writes no query either, and may still read what it wrote.
        (await admin.PutAsJsonAsync($"/api/mcp/profiles/{id}", new { freeFilters = false })).EnsureSuccessStatusCode();
        Assert.Contains("is not offered to this profile", await RefusedAsync(client, "y", "select count(*)"));
        Assert.Contains("select count(*)", await ListAsync(client));
        // But not once it has no tool that reads the logs.
        (await admin.PutAsJsonAsync($"/api/mcp/profiles/{id}", new { tools = Saving })).EnsureSuccessStatusCode();
        Assert.Contains("(not shown: it reads log events, and this profile does not)", await ListAsync(client));

        (await admin.PutAsJsonAsync($"/api/mcp/profiles/{id}", new { freeFilters = true, toolsMode = "publishedOnly" })).EnsureSuccessStatusCode();
        Assert.Empty(await client.ListToolsAsync());
    }

    [Fact]
    public async Task TheSignalOfAQuery_IsOneTheProfileReadsByAnotherTool()
    {
        var (logs, _, _)   = await ProfileAsync(["logs_overview", "queries_save"]);
        var (traces, _, _) = await ProfileAsync(["traces_search", "queries_save"]);
        var (none, _, _)   = await ProfileAsync(["traces_get", "queries_save"]);
        await using var _1 = logs;
        await using var _2 = traces;
        await using var _3 = none;

        await SavedAsync(logs, "events", "select count(*) from events");
        Assert.Contains("traces_search", await RefusedAsync(logs, "spans", "select @name from spans"));
        await SavedAsync(traces, "spans", "select @name from spans");
        foreach (string query in new[] { "select count(*)", "select @name from events, spans", "select @name from spans where @tr in (select @tr from events where @l = 'Error')" })
            Assert.Contains("no tool that reads the logs", await RefusedAsync(traces, "events", query));
        await RefusedAsync(none, "events", "select count(*)");
        await RefusedAsync(none, "spans", "select @name from spans");

        Assert.Contains("Saving: queries_save", logs.ServerInstructions);
        Assert.DoesNotContain("Ameto log tools", traces.ServerInstructions);
    }

    // ── What people find ──────────────────────────────────────────────────────

    [Fact]
    public async Task PeopleFindIt_UnderTheProfilesName_AndItRuns()
    {
        var admin = await host.AdminAsync();
        string service = McpTesting.NewService();
        await McpTesting.IngestAsync(admin,
            new(service, "Declined") { Properties = { ["CardNumber"] = "4111111111111111", ["Amount"] = 10 } },
            new(service, "Declined") { Properties = { ["CardNumber"] = "5500005555555559", ["Amount"] = 20 } });
        var (client, id, profile) = await ProfileAsync(Saving, [service]);
        await using var _c = client;

        var (found, _) = await McpTesting.CallAsync(client, "logs_search", new() { ["filter"] = "Amount = 10" });
        string token = McpTesting.Token.Match(found).Value;
        string name = Unique("Оплаты картой");
        string said = await SavedAsync(client, name, $"select @t, Amount from events where CardNumber = '{token}'");
        Assert.Equal($"Saved: “{name}”. People find it on the Query page, in the list “From AI”. It was limited to what this profile reads: {service}.", said);

        var listed = Assert.Single(await ListedAsync(ClientAs("viewer"), profile));
        Assert.Equal((name, $"select @t, Amount from events where CardNumber = '4111111111111111' and @service = '{service}'"), (listed.Name, listed.Query));
        Assert.True(DateTimeOffset.UtcNow - listed.SavedAt < TimeSpan.FromMinutes(1));

        var table = await admin.GetFromJsonAsync<JsonElement>("/api/query?q=" + Uri.EscapeDataString(listed.Query));
        Assert.Equal(10, Assert.Single(table.GetProperty("rows").EnumerateArray())[1].GetInt32());

        string read = await ListAsync(client);
        Assert.Contains(name, read);
        Assert.Contains($"CardNumber = '{token}'", read);
        Assert.DoesNotContain("4111", read);

        // Renamed, it is found under its new name; gone, its queries stay under its last one.
        string renamed = Unique("renamed");
        (await admin.PutAsJsonAsync($"/api/mcp/profiles/{id}", new { name = renamed })).EnsureSuccessStatusCode();
        Assert.Single(await ListedAsync(admin, renamed));
        await SavedAsync(client, name, "select count(*)");
        (await admin.DeleteAsync($"/api/mcp/profiles/{id}")).EnsureSuccessStatusCode();
        Assert.Single(await ListedAsync(admin, renamed));
    }

    [Fact]
    public async Task ANameStandsForOneQueryOfAProfile_AndAProfileReadsItsOwn()
    {
        var (one, _, oneName) = await ProfileAsync(Saving);
        var (two, _, twoName) = await ProfileAsync(Saving);
        await using var _1 = one;
        await using var _2 = two;
        await SavedAsync(one, "Errors by service", "select count(*) where @l = 'Error' group by @service");
        await SavedAsync(two, "Errors by service", "select count(*) where @l = 'Fatal' group by @service");
        string before = Assert.Single(await ListedAsync(host.CreateClient(), oneName)).Id;

        Assert.StartsWith("Saved in the place of the query this profile had", await SavedAsync(one, "ERRORS by service", "select count(*) where @l = 'Warning'"));
        var now = Assert.Single(await ListedAsync(host.CreateClient(), oneName));
        Assert.Equal((before, "ERRORS by service", "select count(*) where @l = 'Warning'"), (now.Id, now.Name, now.Query));
        Assert.Contains("'Fatal'", Assert.Single(await ListedAsync(host.CreateClient(), twoName)).Query);

        string mine = await ListAsync(one);
        Assert.StartsWith("1 of at most 50 queries", mine);
        Assert.DoesNotContain("Fatal", mine);
    }

    [Fact]
    public async Task EachSeesTheQueriesOverWhatTheyMayRead_AndAnAdminRemovesThem()
    {
        var (client, _, profile) = await ProfileAsync([.. Saving, "traces_search"]);
        await using var _c = client;
        await SavedAsync(client, "logs", "select count(*)");
        await SavedAsync(client, "traces", "select @name from spans");
        await SavedAsync(client, "both", "select @t from events where @tr in (select @tr from spans where @status = 'Error')");

        async Task<string[]> NamesAsync(HttpClient who) => [.. (await ListedAsync(who, profile)).Select(static q => q.Name).Order()];
        Assert.Equal(["both", "logs", "traces"], await NamesAsync(ClientAs("viewer")));
        Assert.Equal(["logs"], await NamesAsync(ClientAs("viewer", ViewPermissions.Logs)));
        Assert.Equal(["traces"], await NamesAsync(ClientAs("viewer", ViewPermissions.Traces)));
        Assert.Equal(HttpStatusCode.Forbidden, (await ClientAs("viewer", ViewPermissions.Metrics).GetAsync(Url)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await ClientAs(TestAuthHandler.AnonymousRole).GetAsync(Url)).StatusCode);

        string id = (await ListedAsync(host.CreateClient(), profile)).Single(static q => q.Name == "logs").Id;
        foreach (string role in new[] { "viewer", "manager" })
            Assert.Equal(HttpStatusCode.Forbidden, (await ClientAs(role).DeleteAsync($"{Url}/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await ClientAs("admin").DeleteAsync($"{Url}/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await ClientAs("admin").DeleteAsync($"{Url}/{id}")).StatusCode);
        Assert.Equal(["both", "traces"], await NamesAsync(ClientAs("admin")));
    }

    // ── Limits and the record ─────────────────────────────────────────────────

    [Fact]
    public async Task AProfileKeepsSoManyAndNoMore()
    {
        var (client, id, profile) = await ProfileAsync(Saving);
        await using var _c = client;
        var store = host.Services.GetRequiredService<AiQueryStore>();
        var owner = host.Services.GetRequiredService<McpStore>().Current.FindProfile(id)!;
        for (int n = 1; n < AiQueryStore.MaxPerProfile; n++)
            store.Save(owner, $"query {n}", "select count(*)", "select count(*)", Query.Filtering.QuerySource.Events, DateTimeOffset.UtcNow);

        await SavedAsync(client, "the last", "select count(*)");
        Assert.Contains("keeps 50 queries, the most it may", await RefusedAsync(client, "one more", "select count(*)"));
        await SavedAsync(client, "query 1", "select count(*) group by @l");   // in the place of one there is
        Assert.Equal(AiQueryStore.MaxPerProfile, (await ListedAsync(host.CreateClient(), profile)).Length);
    }

    [Theory]
    [InlineData("", "'name' is empty")]
    [InlineData("two\nlines", "a line break")]
    [InlineData("turned \u202Ereveals", "a character that does not show (U+202E)")]
    [InlineData("\u3164", "does not show (U+3164)")]
    [InlineData("a\u2060b", "does not show (U+2060)")]
    [InlineData("a\u00ADb", "does not show (U+00AD)")]
    [InlineData("a\u180Eb", "does not show (U+180E)")]
    [InlineData("\u2800\u2800", "does not show (U+2800)")]
    [InlineData("a\U000E0041", "does not show (U+E0041)")]
    [InlineData("\u00A0\u200D\uFE0F", "'name' is empty")]
    [InlineData("Payments of (hidden)", "'name' holds (hidden)")]
    public async Task ANameIsOneLineOfPlainText(string name, string why)
    {
        var (client, _, _) = await ProfileAsync(Saving);
        await using var _c = client;
        Assert.Contains(why, await RefusedAsync(client, name, "select count(*)"));
        Assert.Contains("at most 120", await RefusedAsync(client, new string('n', 121), "select count(*)"));
    }

    [Theory]
    [InlineData("Платежи по мерчантам")]
    [InlineData("می\u200Cخواهم")]
    [InlineData("👨\u200D👩\u200D👧 ⚠\uFE0F")]
    public async Task ANameIsInAnyLanguage(string name)
    {
        var (client, _, profile) = await ProfileAsync(Saving);
        await using var _c = client;
        await SavedAsync(client, name, "select count(*)");
        Assert.Equal(name, Assert.Single(await ListedAsync(host.CreateClient(), profile)).Name);
    }

    /// <summary>The engine passes over such a character outside a string, and an editor may show what stands around it in another order.</summary>
    [Fact]
    public async Task AQueryMayHaveLines_AndNoCharacterThatDoesNotShow()
    {
        var (client, _, profile) = await ProfileAsync(Saving);
        await using var _c = client;
        foreach (string odd in new[] { "\u202E", "\u2066", "\u200B", "\u3164", "\U000E0041" })
        {
            Assert.Contains("which does not show", await RefusedAsync(client, "turned", $"select count(*) where Note = 'a{odd}b'"));
            Assert.Contains("which does not show", await RefusedAsync(client, "turned", $"select count(*) {odd} where A = 1"));
        }
        await SavedAsync(client, "in lines", "select count(*)\r\n\twhere Elapsed > 5");
        Assert.Equal("in lines", Assert.Single(await ListedAsync(host.CreateClient(), profile)).Name);
    }

    /// <summary>An assistant reads its query, adds a column and saves it under the same name.</summary>
    [Fact]
    public async Task AQueryChangedFromTheList_DoesNotLoseItsHiddenValue()
    {
        var (client, _, profile) = await ProfileAsync([.. Saving, "logs_overview"]);
        await using var _c = client;
        const string Query = "select @t from events where Who = 'ann@example.com'";
        await SavedAsync(client, "Of one customer", Query);
        string shown = (await ListAsync(client)).Split('\n').Single(static line => line.StartsWith("select ", StringComparison.Ordinal));
        Assert.Equal("select @t from events where Who = '(hidden)'", shown);

        Assert.StartsWith("(hidden) is not a value", await RefusedAsync(client, "Of one customer", shown.Replace("select @t", "select @t, Amount")));
        Assert.Equal(Query, Assert.Single(await ListedAsync(host.CreateClient(), profile)).Query);
        Assert.Contains("stands as (hidden), which is not the value", (await client.ListToolsAsync()).Single(static t => t.Name == "queries_list").Description);
    }

    [Fact]
    public async Task TheRecordOfCalls_HasWhatWasSaved_AndWhatWasRefused()
    {
        var (client, id, _) = await ProfileAsync(Saving, ["pay"]);
        await using var _c = client;
        await SavedAsync(client, "Slow payments", "select count(*) where Elapsed > 500");
        await RefusedAsync(client, "Not mine", "select count(*) where @service = 'gateway'");

        var table = await host.CreateClient().GetFromJsonAsync<JsonElement>("/api/query?q=" + Uri.EscapeDataString(
            $"select Status, Saved, RefusalKind, Filter from events where @service = 'ameto-mcp' and ProfileId = '{id}' and Tool = 'queries_save' order by @t"));
        var rows = table.GetProperty("rows").EnumerateArray().Select(static row => string.Join(" | ", row.EnumerateArray())).ToArray();
        Assert.Equal(["OK | query “Slow payments” |  | select count(*) where Elapsed > 500", "Refused |  | scope | select count(*) where @service = 'gateway'"], rows);

        // As the Activity tab reads it, newest first.
        var admin = await host.AdminAsync();
        var calls = (await admin.GetFromJsonAsync<JsonElement>($"/api/mcp/activity?profile={id}&tool=queries_save")).GetProperty("calls");
        Assert.Equal([null, "query “Slow payments”"], calls.EnumerateArray().Select(static call => call.GetProperty("saved").GetString()));
    }

    [Fact]
    public async Task TheSettings_KnowWhichToolsAreAboutQueries_AndWhichWrites()
    {
        var admin = await host.AdminAsync();
        // The two places the page reads the built-in tools from.
        foreach (var tools in new[]
        {
            (await admin.GetFromJsonAsync<JsonElement>("/api/mcp")).GetProperty("tools"),
            (await admin.GetFromJsonAsync<JsonElement>("/api/mcp/tools")).GetProperty("builtIn"),
        })
        {
            var rows = tools.EnumerateArray().ToDictionary(
                static t => t.GetProperty("name").GetString()!, static t => (Group: t.GetProperty("group").GetString(), Writes: t.GetProperty("writes").GetBoolean()));
            Assert.Equal(("queries", true),  rows["queries_save"]);
            Assert.Equal(("queries", false), rows["queries_list"]);
            Assert.Equal(("logs", false),    rows["logs_query"]);
            Assert.Equal(("traces", false),  rows["traces_search"]);
        }
    }
}
