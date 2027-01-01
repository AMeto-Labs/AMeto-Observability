using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ameto.Ingestion;
using Ameto.Server.Auth;
using Microsoft.Extensions.DependencyInjection;

namespace Ameto.Integration.Tests;

/// <summary>
/// A role or a view scope taken from a user is gone at their next request, whatever the token in
/// their hands says; the sign-in itself goes on. See <see cref="AuthRevocations"/>.
/// </summary>
public sealed class RightsTakenAwayTests : IClassFixture<RealAuthWebAppFactory>
{
    private const ViewPermissions LogsAndStats = ViewPermissions.Logs | ViewPermissions.Stats;

    private readonly RealAuthWebAppFactory _factory;
    private readonly AuthStore             _store;

    public RightsTakenAwayTests(RealAuthWebAppFactory factory)
    {
        _factory = factory;
        _store   = factory.Services.GetRequiredService<AuthStore>();
    }

    /// <summary>A signed-in user: their row's id, and the two credentials their browser holds.</summary>
    private sealed record SignedIn(HttpClient Browser, string Id, string Name, string Token, string Cookie);

    private async Task<SignedIn> SignInAsync(string role, ViewPermissions scopes)
    {
        var name = $"{role}-{Guid.NewGuid():N}"[..20];
        var id   = _store.CreateUser(name, "password-for-tests", role, scopes).Id;
        var browser = _factory.CreateBrowser();
        // The factory hands out clients that carry an API key with every right, and the view scopes
        // are open to a key as well: with it here they would be measured by the key, not by the user.
        Assert.True(browser.DefaultRequestHeaders.Remove("X-Seq-ApiKey"));
        var (token, cookie) = await _factory.LoginAsync(browser, name, "password-for-tests");
        return new SignedIn(browser, id, name, token, cookie);
    }

    private static async Task<HttpStatusCode> AskAsync(
        HttpClient client, string token, HttpMethod method, string path, object? body = null)
    {
        using var request = SessionCookie.WithBearer(method, path, token);
        if (body is not null) request.Content = JsonContent.Create(body);
        using var response = await client.SendAsync(request);
        return response.StatusCode;
    }

    /// <summary>The administrator changes the user, through one of the two endpoints that can.</summary>
    private async Task ChangeAsync(SignedIn user, string role, ViewPermissions? scopes, string? displayName = null)
    {
        var admin = _factory.CreateBrowser();
        var (token, _) = await _factory.LoginAsync(admin, "admin", RealAuthWebAppFactory.AdminPassword);
        var status = scopes is null && displayName is null
            ? await AskAsync(admin, token, HttpMethod.Patch, $"/api/users/{user.Id}/role", new { role })
            : await AskAsync(admin, token, HttpMethod.Patch, $"/api/users/{user.Id}",
                new { displayName = displayName ?? user.Name, role, permissions = (int?)scopes });
        Assert.Equal(HttpStatusCode.NoContent, status);
    }

    /// <summary>What the page does on a 401: trades the session cookie for the next token.</summary>
    private static async Task<RealAuthWebAppFactory.TokenBody> NextTokenAsync(SignedIn user)
    {
        using var response = await SessionCookie.RefreshAsync(user.Browser, user.Cookie);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<RealAuthWebAppFactory.TokenBody>())!;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_administrator_made_a_manager_administers_nothing_with_the_token_they_hold(bool byRoleAlone)
    {
        var user = await SignInAsync("admin", ViewPermissions.All);
        Assert.Equal(HttpStatusCode.OK, await AskAsync(user.Browser, user.Token, HttpMethod.Get, "/api/users"));

        await ChangeAsync(user, "manager", byRoleAlone ? null : ViewPermissions.All);

        int keys = _store.ListApiKeys().Count, users = _store.ListUsers().Count, domains = _store.ListOAuthDomains().Count;
        foreach (var (method, path, body) in new (HttpMethod, string, object?)[]
        {
            (HttpMethod.Get,    "/api/users",                    null),
            (HttpMethod.Patch,  $"/api/users/{user.Id}/role",    new { role = "admin" }),
            (HttpMethod.Patch,  $"/api/users/{user.Id}",         new { displayName = "Me", role = "admin" }),
            (HttpMethod.Post,   "/api/users",                    new { username = "another", password = "password", role = "admin" }),
            (HttpMethod.Post,   "/api/users/oauth-domains",      new { domain = "corp.example", role = "admin" }),
            (HttpMethod.Get,    "/api/mcp",                      null),
            (HttpMethod.Put,    "/api/retention",                new { verboseDays = 1 }),
            (HttpMethod.Get,    "/api/auth/keys",                null),
            (HttpMethod.Post,   "/api/auth/keys",                new { name = "key", permissions = 1 }),
        })
            Assert.True(HttpStatusCode.Unauthorized == await AskAsync(user.Browser, user.Token, method, path, body), $"{method} {path}");

        Assert.Equal("manager", _store.GetUser(user.Id)!.Role);
        Assert.Equal((keys, users, domains), (_store.ListApiKeys().Count, _store.ListUsers().Count, _store.ListOAuthDomains().Count));

        // Nobody was signed out: the page goes on as a manager.
        var next = await NextTokenAsync(user);
        Assert.Equal("manager", next.Role);
        Assert.Equal(HttpStatusCode.Forbidden, await AskAsync(user.Browser, next.Token, HttpMethod.Get, "/api/users"));
        Assert.Equal(HttpStatusCode.Forbidden, await AskAsync(user.Browser, next.Token, HttpMethod.Get, "/api/mcp"));
        Assert.Equal(HttpStatusCode.OK,        await AskAsync(user.Browser, next.Token, HttpMethod.Get, "/api/auth/keys"));
    }

    [Fact]
    public async Task A_scope_taken_from_a_manager_opens_nothing_with_the_token_they_hold()
    {
        var user = await SignInAsync("manager", LogsAndStats | ViewPermissions.Traces);
        Assert.Equal(HttpStatusCode.OK, await AskAsync(user.Browser, user.Token, HttpMethod.Get, "/api/traces/stats"));

        await ChangeAsync(user, "manager", LogsAndStats);

        int keys = _store.ListApiKeys().Count;
        foreach (var (method, path, body) in new (HttpMethod, string, object?)[]
        {
            (HttpMethod.Get,  "/api/traces/stats", null),
            (HttpMethod.Get,  "/api/users",           null),
            (HttpMethod.Get,  "/api/mcp",             null),
            (HttpMethod.Get,  "/api/auth/keys",       null),
            (HttpMethod.Post, "/api/auth/keys",       new { name = "key", permissions = (int)ApiKeyPermissions.ReadTraces }),
        })
            Assert.True(HttpStatusCode.Unauthorized == await AskAsync(user.Browser, user.Token, method, path, body), $"{method} {path}");
        Assert.Equal(keys, _store.ListApiKeys().Count);

        var next = await NextTokenAsync(user);
        Assert.Equal(("manager", (int)LogsAndStats), (next.Role, next.Permissions));
        Assert.Equal(HttpStatusCode.Forbidden, await AskAsync(user.Browser, next.Token, HttpMethod.Get, "/api/traces/stats"));
        Assert.Equal(HttpStatusCode.Forbidden, await AskAsync(user.Browser, next.Token, HttpMethod.Post, "/api/auth/keys",
            new { name = "key", permissions = (int)ApiKeyPermissions.ReadTraces }));
        Assert.Equal(HttpStatusCode.OK, await AskAsync(user.Browser, next.Token, HttpMethod.Get, "/api/auth/keys"));
    }

    [Fact]
    public async Task A_role_raised_with_a_scope_taken_away_is_less_all_the_same()
    {
        var user = await SignInAsync("viewer", ViewPermissions.All);

        await ChangeAsync(user, "manager", LogsAndStats);

        Assert.Equal(HttpStatusCode.Unauthorized, await AskAsync(user.Browser, user.Token, HttpMethod.Get, "/api/traces/stats"));
        Assert.Equal("manager", (await NextTokenAsync(user)).Role);
    }

    /// <summary>A new name, more rights, or the same ones written again: the token in hand goes on as it was.</summary>
    [Theory]
    [InlineData("manager", LogsAndStats,        "manager", LogsAndStats,        "A new name")]
    [InlineData("manager", LogsAndStats,        "manager", LogsAndStats,        null)]
    [InlineData("manager", LogsAndStats,        "manager", ViewPermissions.All, null)]
    [InlineData("manager", LogsAndStats,        "admin",   LogsAndStats,        null)]
    [InlineData("viewer",  ViewPermissions.All, "manager", ViewPermissions.All, null)]
    [InlineData("admin",   ViewPermissions.All, "admin",   LogsAndStats,        null)]   // an administrator has every scope
    internal async Task Nothing_ends_when_nothing_is_taken(
        string role, ViewPermissions scopes, string newRole, ViewPermissions newScopes, string? newName)
    {
        var user = await SignInAsync(role, scopes);

        await ChangeAsync(user, newRole, newScopes, newName);

        Assert.Equal(HttpStatusCode.OK, await AskAsync(user.Browser, user.Token, HttpMethod.Get, "/api/alerts"));
        Assert.Equal(role == "viewer" ? HttpStatusCode.Forbidden : HttpStatusCode.OK,
            await AskAsync(user.Browser, user.Token, HttpMethod.Get, "/api/auth/keys"));
        // And the next token brings what was added.
        Assert.Equal(newRole, (await NextTokenAsync(user)).Role);
    }

    [Fact]
    public async Task What_is_given_back_is_good_again_with_the_token_of_the_time_before()
    {
        var user = await SignInAsync("manager", ViewPermissions.All);

        await ChangeAsync(user, "viewer", scopes: null);
        Assert.Equal(HttpStatusCode.Unauthorized, await AskAsync(user.Browser, user.Token, HttpMethod.Get, "/api/auth/keys"));

        await ChangeAsync(user, "manager", scopes: null);
        Assert.Equal(HttpStatusCode.OK, await AskAsync(user.Browser, user.Token, HttpMethod.Get, "/api/auth/keys"));
    }

    [Fact]
    public async Task An_account_made_again_under_the_same_name_is_measured_by_its_own_rights()
    {
        var old = await SignInAsync("manager", ViewPermissions.All);
        await ChangeAsync(old, "viewer", LogsAndStats);   // remembered as a viewer

        var admin = _factory.CreateBrowser();
        var (adminToken, _) = await _factory.LoginAsync(admin, "admin", RealAuthWebAppFactory.AdminPassword);
        Assert.Equal(HttpStatusCode.NoContent, await AskAsync(admin, adminToken, HttpMethod.Delete, $"/api/users/{old.Id}"));

        _store.CreateUser(old.Name, "another-password", "manager", ViewPermissions.All);
        var (token, _) = await _factory.LoginAsync(old.Browser, old.Name, "another-password");
        Assert.Equal(HttpStatusCode.OK,           await AskAsync(old.Browser, token,     HttpMethod.Get, "/api/auth/keys"));
        Assert.Equal(HttpStatusCode.Unauthorized, await AskAsync(old.Browser, old.Token, HttpMethod.Get, "/api/auth/keys"));
    }

    private static async Task<string> TicketAsync(SignedIn user)
    {
        using var response = await user.Browser.SendAsync(SessionCookie.WithBearer(HttpMethod.Post, "/api/auth/sse-ticket", user.Token));
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("ticket").GetString()!;
    }

    private static HttpRequestMessage LiveTail(string ticket, string? accept = "text/event-stream")
    {
        var open = new HttpRequestMessage(HttpMethod.Get, $"/api/events/live?ticket={Uri.EscapeDataString(ticket)}");
        if (accept is not null) open.Headers.Accept.ParseAdd(accept);
        return open;
    }

    [Theory]
    [InlineData("text/event-stream")]   // a page
    [InlineData(null)]                  // a script, which need not say what it accepts
    public async Task An_open_live_tail_is_cut_with_its_scope_and_a_ticket_in_hand_opens_no_other(string? accept)
    {
        var user = await SignInAsync("viewer", ViewPermissions.All);
        using var tail = await user.Browser.SendAsync(LiveTail(await TicketAsync(user), accept), HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(HttpStatusCode.OK, tail.StatusCode);
        var stream = await tail.Content.ReadAsStreamAsync();
        var unused = await TicketAsync(user);

        await ChangeAsync(user, "viewer", ViewPermissions.Metrics);

        var ended = ReadToEndOrFailureAsync(stream);
        Assert.Same(ended, await Task.WhenAny(ended, Task.Delay(TimeSpan.FromSeconds(30))));
        using var another = await user.Browser.SendAsync(LiveTail(unused), HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(HttpStatusCode.Unauthorized, another.StatusCode);
    }

    [Fact]
    public async Task An_open_live_tail_goes_on_when_only_the_name_changes()
    {
        var user = await SignInAsync("viewer", ViewPermissions.All);
        using var tail = await user.Browser.SendAsync(LiveTail(await TicketAsync(user)), HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(HttpStatusCode.OK, tail.StatusCode);
        var ended = ReadToEndOrFailureAsync(await tail.Content.ReadAsStreamAsync());

        await ChangeAsync(user, "viewer", ViewPermissions.All, "A new name");

        // An abort comes within the change itself; the second is for the reader to see it.
        Assert.NotSame(ended, await Task.WhenAny(ended, Task.Delay(TimeSpan.FromSeconds(1))));
    }

    /// <summary>Reads until the stream ends or breaks: either way the server stopped sending.</summary>
    private static async Task ReadToEndOrFailureAsync(Stream stream)
    {
        var buffer = new byte[4096];
        try
        {
            while (await stream.ReadAsync(buffer) > 0) { }
        }
        catch (IOException) { }
        catch (OperationCanceledException) { }
        catch (HttpRequestException) { }
    }
}
