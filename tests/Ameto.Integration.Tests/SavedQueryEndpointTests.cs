using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ameto.Server.Auth;
using Microsoft.Extensions.DependencyInjection;

namespace Ameto.Integration.Tests;

/// <summary>
/// <c>/api/query/saved</c>: the queries a user keeps by name. Each is its owner's alone, a name stands for one query, and
/// what one account can store has a bound.
/// </summary>
public sealed class SavedQueryEndpointTests : IClassFixture<AmetoWebAppFactory>
{
    private readonly AmetoWebAppFactory _factory;

    public SavedQueryEndpointTests(AmetoWebAppFactory factory) => _factory = factory;

    /// <summary><see cref="TestAuthHandler"/> makes the user's name from the role, so a role is a user here.</summary>
    private HttpClient ClientAs(string role)
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Add(TestAuthHandler.RoleHeader, role);
        return client;
    }

    private sealed record Saved(string Id, string Name, string Query, DateTimeOffset UpdatedAt);

    private const string Url = "/api/query/saved";

    private static async Task<Saved> SaveAsync(HttpClient client, string name, string query)
    {
        var response = await client.PostAsJsonAsync(Url, new { name, query });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<Saved>())!;
    }

    private static async Task<string[]> NamesAsync(HttpClient client) =>
        [.. (await client.GetFromJsonAsync<Saved[]>(Url))!.Select(s => s.Name)];

    private static async Task<string> ErrorAsync(HttpResponseMessage response, HttpStatusCode expected)
    {
        Assert.Equal(expected, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString()!;
    }

    private static string Unique(string name) => $"{name} {Guid.NewGuid():N}";

    [Fact]
    public async Task A_query_is_kept_changed_and_removed()
    {
        var client = ClientAs("admin");
        string name = Unique("Declined");
        var saved = await SaveAsync(client, $"  {name} ", "\nselect @tr\nfrom events\n");
        Assert.Equal((name, "select @tr\nfrom events"), (saved.Name, saved.Query));

        var changed = await client.PutAsJsonAsync($"{Url}/{saved.Id}", new { name = name + "!", query = "from events" });
        Assert.Equal(HttpStatusCode.OK, changed.StatusCode);
        var listed = Assert.Single((await client.GetFromJsonAsync<Saved[]>(Url))!, s => s.Id == saved.Id);
        Assert.Equal((name + "!", "from events"), (listed.Name, listed.Query));

        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"{Url}/{saved.Id}")).StatusCode);
        Assert.DoesNotContain(name + "!", await NamesAsync(client));
        await ErrorAsync(await client.DeleteAsync($"{Url}/{saved.Id}"), HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Nobody_sees_or_touches_the_query_of_another()
    {
        var owner = ClientAs("admin");
        var other = ClientAs("manager");
        string name = Unique("Mine");
        var saved = await SaveAsync(owner, name, "from events");

        Assert.DoesNotContain(name, await NamesAsync(other));
        await ErrorAsync(await other.PutAsJsonAsync($"{Url}/{saved.Id}", new { name, query = "x" }), HttpStatusCode.NotFound);
        await ErrorAsync(await other.DeleteAsync($"{Url}/{saved.Id}"), HttpStatusCode.NotFound);
        Assert.Equal("from events", Assert.Single((await owner.GetFromJsonAsync<Saved[]>(Url))!, s => s.Id == saved.Id).Query);

        await SaveAsync(other, name, "from events limit 1");   // a name is taken from one's own list only
    }

    [Fact]
    public async Task A_name_stands_for_one_query_in_any_case()
    {
        var client = ClientAs("admin");
        string name = Unique("Slow replies");
        await SaveAsync(client, name, "from events");
        var second = await SaveAsync(client, Unique("Second"), "from events");

        Assert.Contains("already have a query", await ErrorAsync(
            await client.PostAsJsonAsync(Url, new { name = name.ToUpperInvariant(), query = "from events" }), HttpStatusCode.Conflict));
        Assert.Contains("already have a query", await ErrorAsync(
            await client.PutAsJsonAsync($"{Url}/{second.Id}", new { name, query = "from events" }), HttpStatusCode.Conflict));
    }

    [Fact]
    public async Task A_name_in_Cyrillic_does_too()
    {
        var client = ClientAs("admin");
        string name = Unique("Оплаты");
        await SaveAsync(client, name, "from events");
        Assert.Contains("already have a query", await ErrorAsync(
            await client.PostAsJsonAsync(Url, new { name = name.ToLowerInvariant(), query = "from events" }), HttpStatusCode.Conflict));
    }

    /// <summary>They are kept by the user's name, and the next account of that name is another person's.</summary>
    [Fact]
    public void An_account_takes_its_queries_and_its_history_with_it()
    {
        var users   = _factory.Services.GetRequiredService<AuthStore>();
        var queries = _factory.Services.GetRequiredService<SavedQueryStore>();
        var history = _factory.Services.GetRequiredService<SearchHistoryStore>();
        string leaving = Unique("leaving"), staying = Unique("staying");
        string id = users.CreateUser(leaving, "a-password-of-a-test", "viewer").Id;
        foreach (string name in (string[])[leaving, staying])
        {
            queries.Create(name, "Mine", "from events");
            history.Record(name, "query", "from events");
        }

        Assert.True(users.DeleteUser(id));

        Assert.Empty(queries.List(leaving));
        Assert.Empty(history.Get(leaving, "query").Recent);
        Assert.Single(queries.List(staying));
        Assert.Single(history.Get(staying, "query").Recent);
        Assert.False(users.DeleteUser(id));
    }

    [Theory]
    [InlineData("", 5, "needs a name")]
    [InlineData("   ", 5, "needs a name")]
    [InlineData("n", 0, "no query to save")]
    [InlineData("n", 8001, "at most 8000")]
    public async Task What_cannot_be_kept_is_refused(string name, int length, string why) =>
        Assert.Contains(why, await ErrorAsync(
            await ClientAs("admin").PostAsJsonAsync(Url, new { name, query = new string('x', length) }), HttpStatusCode.BadRequest));

    [Fact]
    public async Task A_name_has_a_length_too()
    {
        var client = ClientAs("admin");
        Assert.Contains("at most 120", await ErrorAsync(
            await client.PostAsJsonAsync(Url, new { name = new string('n', 121), query = "x" }), HttpStatusCode.BadRequest));
        Assert.Contains("needs a name", await ErrorAsync(await client.PostAsJsonAsync(Url, new { }), HttpStatusCode.BadRequest));
    }

    [Fact]
    public async Task One_account_keeps_so_many_and_no_more()
    {
        const string user = "saved-query-limit";
        var store = _factory.Services.GetRequiredService<SavedQueryStore>();
        // Many at once: each asks for a place, and only so many are given.
        var outcomes = await Task.WhenAll(Enumerable.Range(0, SavedQueryStore.MaxPerUser + 10)
            .Select(i => Task.Run(() => store.Create(user, $"q{i}", "from events").Outcome)));

        Assert.Equal(SavedQueryStore.MaxPerUser, outcomes.Count(o => o == SavedQueryStore.Outcome.Saved));
        Assert.Equal(10, outcomes.Count(o => o == SavedQueryStore.Outcome.TooMany));
        Assert.Equal(SavedQueryStore.MaxPerUser, store.List(user).Count);

        Assert.True(store.Delete(user, store.List(user)[0].Id));
        Assert.Equal(SavedQueryStore.Outcome.Saved, store.Create(user, "one more", "from events").Outcome);
    }

    [Fact]
    public async Task Nobody_signed_in_has_none()
    {
        var client = ClientAs(TestAuthHandler.AnonymousRole);
        client.DefaultRequestHeaders.Remove("X-Seq-ApiKey");
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(Url)).StatusCode);
    }

    // ── The history of the page ───────────────────────────────────────────────

    /// <summary>Half of a query is no query, where half of a filter is a filter still.</summary>
    [Fact]
    public async Task The_page_s_history_keeps_a_long_query_whole_or_not_at_all()
    {
        var client = ClientAs("viewer");
        string whole = "select @tr from events where X = '" + new string('x', 5000) + "'";
        foreach (string query in new[] { whole, new string('y', 8001) })
            Assert.Equal(HttpStatusCode.NoContent, (await client.PostAsJsonAsync("/api/search-history", new { query, scope = "query" })).StatusCode);

        var history = await client.GetFromJsonAsync<JsonElement>("/api/search-history?scope=query");
        Assert.Equal([whole], history.GetProperty("recent").EnumerateArray().Select(q => q.GetString()!));
    }
}
