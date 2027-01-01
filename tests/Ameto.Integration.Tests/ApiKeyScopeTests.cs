using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ameto.Ingestion;
using Ameto.Server.Auth;
using Microsoft.Extensions.DependencyInjection;

namespace Ameto.Integration.Tests;

/// <summary>
/// The API keys a manager deals in: none that covers more than the manager sees, by creating it, by
/// changing one, or by a right left out of the request. On a host that signs people in for real,
/// because what decides is the user as the database has them, not the token.
/// </summary>
public sealed class ApiKeyScopeTests(RealAuthWebAppFactory factory) : IClassFixture<RealAuthWebAppFactory>
{
    private const string Keys     = "/api/auth/keys";
    private const string Password = "manager-password";

    private AuthStore Store => factory.Services.GetRequiredService<AuthStore>();

    /// <summary>A signed-in manager who may see <paramref name="scopes"/>, and their id.</summary>
    private async Task<(HttpClient Client, string Id)> ManagerAsync(ViewPermissions scopes)
    {
        string name = "keys-" + Guid.NewGuid().ToString("N")[..8];
        string id   = Store.CreateUser(name, Password, "manager", scopes).Id;
        return (await SignedInAsync(name, Password), id);
    }

    private Task<HttpClient> AdminAsync() => SignedInAsync("admin", RealAuthWebAppFactory.AdminPassword);

    private async Task<HttpClient> SignedInAsync(string name, string password)
    {
        var client = factory.CreateBrowser();
        client.DefaultRequestHeaders.Remove("X-Seq-ApiKey");
        client.DefaultRequestHeaders.Authorization = new("Bearer", (await factory.LoginAsync(client, name, password)).Token);
        return client;
    }

    private static async Task<(string Id, string Key, ApiKeyPermissions Permissions)> CreateAsync(HttpClient client, ApiKeyPermissions permissions)
    {
        using var response = await client.PostAsJsonAsync(Keys, new { name = "a key", permissions = (int)permissions });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var key = await response.Content.ReadFromJsonAsync<JsonElement>();
        return (key.GetProperty("id").GetString()!, key.GetProperty("key").GetString()!, (ApiKeyPermissions)key.GetProperty("permissions").GetInt32());
    }

    private ApiKeyRecord? Stored(string id) => Store.ListApiKeys().FirstOrDefault(k => k.Id == id);

    private static async Task<string> ErrorOf(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString()!;

    // ── A value that is taken ─────────────────────────────────────────────────

    /// <summary>The one who asks may have no say over the key that has the value, and is not told whose it is.</summary>
    [Fact]
    public async Task A_value_in_use_by_another_key_is_refused_without_telling_whose_it_is()
    {
        var (manager, _) = await ManagerAsync(ViewPermissions.Logs);
        string value = "taken-" + Guid.NewGuid().ToString("N"), owner = "owner-" + value, asked = "asked-" + value;
        using (var first = await (await AdminAsync()).PostAsJsonAsync(
                   Keys, new { name = owner, key = value, permissions = (int)ApiKeyPermissions.All }))
            Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        var kept = Store.ListApiKeys().Single(k => k.Name == owner);

        // As it is typed: the spaces around a value are not a part of it.
        using var response = await manager.PostAsJsonAsync(
            Keys, new { name = asked, key = $" {value} ", permissions = (int)ApiKeyPermissions.Logs });

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("This key value is already in use. Enter another one, or leave it empty to have one generated.", await ErrorOf(response));
        Assert.DoesNotContain(Store.ListApiKeys(), k => k.Name == asked);
        Assert.Equal(kept, Store.ListApiKeys().Single(k => k.Id == kept.Id));
    }

    // ── What each right needs ─────────────────────────────────────────────────

    /// <summary>Every set of rights against every set of scopes: 64 by 16.</summary>
    [Fact]
    public void A_key_is_within_the_scopes_exactly_when_each_of_its_signals_is_seen()
    {
        for (var key = ApiKeyPermissions.None; key <= ApiKeyPermissions.All; key++)
            for (var own = ViewPermissions.None; own <= ViewPermissions.All; own++)
            {
                bool logs = own.HasFlag(ViewPermissions.Logs), stats = own.HasFlag(ViewPermissions.Stats);
                bool within =
                       (!key.HasFlag(ApiKeyPermissions.Logs)        || logs)
                    && (!key.HasFlag(ApiKeyPermissions.Traces)      || own.HasFlag(ViewPermissions.Traces))
                    && (!key.HasFlag(ApiKeyPermissions.Metrics)     || own.HasFlag(ViewPermissions.Metrics))
                    // A key that reads the logs reads the statistics too.
                    && (!key.HasFlag(ApiKeyPermissions.ReadLogs)    || (logs && stats))
                    && (!key.HasFlag(ApiKeyPermissions.ReadTraces)  || own.HasFlag(ViewPermissions.Traces))
                    && (!key.HasFlag(ApiKeyPermissions.ReadMetrics) || own.HasFlag(ViewPermissions.Metrics));

                Assert.Equal(within, ApiKeyScopes.Refusal(own, key, stored: false) is null);
                Assert.Equal(within, ApiKeyScopes.Refusal(own, key, stored: true)  is null);
                Assert.NotNull(ApiKeyScopes.Refusal(null, key, stored: false));   // nobody who deals in keys
            }
    }

    // ── Creating ──────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(ApiKeyPermissions.Logs)]
    [InlineData(ApiKeyPermissions.ReadLogs)]
    [InlineData(ApiKeyPermissions.Logs | ApiKeyPermissions.ReadLogs)]
    public async Task A_manager_gives_a_key_what_they_see(ApiKeyPermissions permissions)
    {
        var (manager, _) = await ManagerAsync(ViewPermissions.Logs | ViewPermissions.Stats);
        var made = await CreateAsync(manager, permissions);

        Assert.Equal(permissions, made.Permissions);
        Assert.Equal(permissions, Stored(made.Id)!.Permissions);
    }

    [Theory]
    [InlineData((int)ApiKeyPermissions.ReadTraces, "Traces")]
    [InlineData((int)ApiKeyPermissions.Traces, "Traces")]
    [InlineData((int)(ApiKeyPermissions.ReadLogs | ApiKeyPermissions.ReadMetrics), "Metrics")]
    [InlineData((int)ApiKeyPermissions.All, "Metrics, Traces")]
    // Left out, a key's rights are the writing of all three signals: two of them are not this manager's.
    [InlineData(null, "Metrics, Traces")]
    [InlineData(0, "Metrics, Traces")]
    // A bit no right has is dropped before the rest is measured, and then nothing is left.
    [InlineData(64, "Metrics, Traces")]
    public async Task A_key_that_covers_more_is_refused_by_name_and_not_made(int? permissions, string missing)
    {
        var (manager, _) = await ManagerAsync(ViewPermissions.Logs | ViewPermissions.Stats);
        string name = "refused-" + Guid.NewGuid().ToString("N");

        using var response = await manager.PostAsJsonAsync(Keys, new { name, permissions });

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal($"A key can cover only what you may see yourself. This one also needs: {missing}.", await ErrorOf(response));
        Assert.DoesNotContain(Store.ListApiKeys(), k => k.Name == name);
    }

    [Fact]
    public async Task Reading_the_logs_opens_the_statistics_so_it_needs_them()
    {
        var (manager, _) = await ManagerAsync(ViewPermissions.Logs);

        using var refused = await manager.PostAsJsonAsync(Keys, new { name = "reads logs", permissions = (int)ApiKeyPermissions.ReadLogs });
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        Assert.EndsWith("needs: Stats.", await ErrorOf(refused), StringComparison.Ordinal);

        Assert.Equal(ApiKeyPermissions.Logs, (await CreateAsync(manager, ApiKeyPermissions.Logs)).Permissions);
    }

    [Fact]
    public async Task A_manager_who_sees_everything_and_an_administrator_give_every_right()
    {
        var (manager, _) = await ManagerAsync(ViewPermissions.All);
        foreach (var client in new[] { manager, await AdminAsync() })
        {
            var made = await CreateAsync(client, ApiKeyPermissions.All);
            Assert.Equal(ApiKeyPermissions.All, made.Permissions);

            // And with none named, the writing of all three signals.
            using var unnamed = await client.PostAsJsonAsync(Keys, new { name = "unnamed" });
            Assert.Equal(HttpStatusCode.OK, unnamed.StatusCode);
            Assert.Equal((int)ApiKeyPermissions.Ingest, (await unnamed.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("permissions").GetInt32());
        }
    }

    /// <summary>An administrator's stored scopes do not limit them: the role holds every one.</summary>
    [Fact]
    public async Task An_administrator_is_not_held_to_the_scopes_in_their_row()
    {
        string name = "keys-admin-" + Guid.NewGuid().ToString("N")[..8];
        Store.CreateUser(name, Password, "admin", ViewPermissions.None);

        var made = await CreateAsync(await SignedInAsync(name, Password), ApiKeyPermissions.All);
        Assert.Equal(ApiKeyPermissions.All, made.Permissions);
    }

    // ── Changing ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task A_change_takes_a_key_no_further_than_the_manager_sees()
    {
        var (manager, _) = await ManagerAsync(ViewPermissions.Logs | ViewPermissions.Stats);
        var key = await CreateAsync(manager, ApiKeyPermissions.Logs);

        using (var wider = await manager.PatchAsJsonAsync($"{Keys}/{key.Id}", new { permissions = (int)(ApiKeyPermissions.Logs | ApiKeyPermissions.ReadTraces) }))
        {
            Assert.Equal(HttpStatusCode.Forbidden, wider.StatusCode);
            Assert.Contains("Traces", await ErrorOf(wider), StringComparison.Ordinal);
        }
        Assert.Equal(ApiKeyPermissions.Logs, Stored(key.Id)!.Permissions);

        // Within their scopes it changes, and a right left out of the request stays as it is.
        using (var within = await manager.PatchAsJsonAsync($"{Keys}/{key.Id}", new { permissions = (int)ApiKeyPermissions.ReadLogs }))
            Assert.Equal(HttpStatusCode.NoContent, within.StatusCode);
        using (var renamed = await manager.PatchAsJsonAsync($"{Keys}/{key.Id}", new { name = "renamed" }))
            Assert.Equal(HttpStatusCode.NoContent, renamed.StatusCode);
        Assert.Equal(("renamed", ApiKeyPermissions.ReadLogs), (Stored(key.Id)!.Name, Stored(key.Id)!.Permissions));
    }

    /// <summary>
    /// A key that covers more than the manager sees is in their list and is nothing else of theirs:
    /// not renamed, not narrowed, not deleted. An administrator does all three.
    /// </summary>
    [Fact]
    public async Task A_key_that_covers_more_is_seen_and_left_to_an_administrator()
    {
        var admin        = await AdminAsync();
        var (manager, _) = await ManagerAsync(ViewPermissions.Logs | ViewPermissions.Stats);
        var wide = ApiKeyPermissions.Logs | ApiKeyPermissions.ReadTraces;
        var key  = await CreateAsync(admin, wide);

        var listed = await manager.GetFromJsonAsync<JsonElement>(Keys);
        Assert.Contains(listed.EnumerateArray(), k => k.GetProperty("id").GetString() == key.Id && k.GetProperty("permissions").GetInt32() == (int)wide);
        Assert.DoesNotContain(key.Key, listed.GetRawText(), StringComparison.Ordinal);

        foreach (object change in new object[] { new { name = "theirs" }, new { description = "theirs" }, new { permissions = (int)ApiKeyPermissions.Logs } })
        {
            using var changed = await manager.PatchAsJsonAsync($"{Keys}/{key.Id}", change);
            Assert.Equal(HttpStatusCode.Forbidden, changed.StatusCode);
            Assert.Equal("This key covers what you may not see yourself (Traces). Only an administrator can change or delete it.", await ErrorOf(changed));
        }
        using (var deleted = await manager.DeleteAsync($"{Keys}/{key.Id}"))
            Assert.Equal(HttpStatusCode.Forbidden, deleted.StatusCode);
        Assert.Equal(("a key", wide), (Stored(key.Id)!.Name, Stored(key.Id)!.Permissions));

        using (var changed = await admin.PatchAsJsonAsync($"{Keys}/{key.Id}", new { name = "the administrator's" }))
            Assert.Equal(HttpStatusCode.NoContent, changed.StatusCode);
        using (var deleted = await admin.DeleteAsync($"{Keys}/{key.Id}"))
            Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        Assert.Null(Stored(key.Id));
    }

    [Fact]
    public async Task A_manager_deletes_a_key_within_their_scopes_whoever_made_it()
    {
        var key          = await CreateAsync(await AdminAsync(), ApiKeyPermissions.ReadMetrics);
        var (manager, _) = await ManagerAsync(ViewPermissions.Metrics);

        using var deleted = await manager.DeleteAsync($"{Keys}/{key.Id}");
        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        Assert.Null(Stored(key.Id));
        using var again = await manager.DeleteAsync($"{Keys}/{key.Id}");
        Assert.Equal(HttpStatusCode.NotFound, again.StatusCode);
    }

    // ── A scope, or the role, lost a moment ago ───────────────────────────────

    /// <summary>
    /// The access token still names the scope for up to fifteen minutes; a key made with it would
    /// name it for good. What counts is what the administrator has set by now.
    /// </summary>
    [Fact]
    public async Task A_scope_taken_from_the_manager_counts_at_once_on_new_keys_and_on_their_own_old_ones()
    {
        var (manager, id) = await ManagerAsync(ViewPermissions.All);
        var theirs = await CreateAsync(manager, ApiKeyPermissions.Logs | ApiKeyPermissions.ReadTraces);
        var plain  = await CreateAsync(manager, ApiKeyPermissions.Logs);

        Assert.True(Store.UpdateUser(id, "a manager", "manager", ViewPermissions.Logs | ViewPermissions.Stats));

        using (var made = await manager.PostAsJsonAsync(Keys, new { name = "late", permissions = (int)ApiKeyPermissions.ReadTraces }))
            Assert.Equal(HttpStatusCode.Forbidden, made.StatusCode);
        using (var widened = await manager.PatchAsJsonAsync($"{Keys}/{plain.Id}", new { permissions = (int)ApiKeyPermissions.ReadTraces }))
            Assert.Equal(HttpStatusCode.Forbidden, widened.StatusCode);
        using (var renamed = await manager.PatchAsJsonAsync($"{Keys}/{theirs.Id}", new { name = "kept wide" }))
            Assert.Equal(HttpStatusCode.Forbidden, renamed.StatusCode);
        Assert.Equal(ApiKeyPermissions.Logs, Stored(plain.Id)!.Permissions);
    }

    [Fact]
    public async Task A_manager_who_is_one_no_longer_makes_no_key_with_the_token_they_still_hold()
    {
        var (manager, id) = await ManagerAsync(ViewPermissions.All);
        var key = await CreateAsync(manager, ApiKeyPermissions.Logs);

        Assert.True(Store.UpdateUserRole(id, "viewer"));

        using (var made = await manager.PostAsJsonAsync(Keys, new { name = "late", permissions = (int)ApiKeyPermissions.Logs }))
            Assert.Equal(HttpStatusCode.Forbidden, made.StatusCode);
        using (var changed = await manager.PatchAsJsonAsync($"{Keys}/{key.Id}", new { name = "late" }))
            Assert.Equal(HttpStatusCode.Forbidden, changed.StatusCode);
        using (var deleted = await manager.DeleteAsync($"{Keys}/{key.Id}"))
            Assert.Equal(HttpStatusCode.Forbidden, deleted.StatusCode);
        Assert.Equal("a key", Stored(key.Id)!.Name);
    }

    // ── What the key then opens ───────────────────────────────────────────────

    [Fact]
    public async Task A_key_opens_what_its_rights_say_and_no_endpoint_of_a_role()
    {
        var (manager, _) = await ManagerAsync(ViewPermissions.Logs | ViewPermissions.Stats);
        var key = await CreateAsync(manager, ApiKeyPermissions.ReadLogs);

        using var client = factory.CreateBrowser();
        client.DefaultRequestHeaders.Remove("X-Seq-ApiKey");
        client.DefaultRequestHeaders.Add("X-Seq-ApiKey", key.Key);

        foreach (var (path, expected) in new (string, HttpStatusCode)[]
        {
            ("/api/events/services", HttpStatusCode.OK),
            ("/api/stats",           HttpStatusCode.OK),
            ("/api/metrics/names",   HttpStatusCode.Forbidden),
            ("/api/traces/stats",    HttpStatusCode.Forbidden),
            ("/api/auth/keys",       HttpStatusCode.Unauthorized),
            ("/api/diagnostics",     HttpStatusCode.Unauthorized),
            ("/api/alerts",          HttpStatusCode.Unauthorized),
        })
        {
            using var response = await client.GetAsync(path);
            Assert.True(expected == response.StatusCode, $"{path} answered {(int)response.StatusCode}, not {(int)expected}");
        }
    }
}
