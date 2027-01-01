using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text;
using Ameto.Server.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Ameto.Integration.Tests;

/// <summary>
/// Who may do what, as docs/ROLES.md has it, held against every endpoint the server maps.
///
/// <para>A refusal is asked for over HTTP, so that it is the endpoint's own answer, wherever it
/// decides: most by a policy, the users and the updates inside their handlers. What a role may do
/// is read off the endpoint's policies instead, because asking for it would do it: run the
/// retention, change the secret of the AI endpoint, look for an update.</para>
///
/// <para>An endpoint that is not in the table fails the first test. That is the point of it: a new
/// one is given to somebody here, and in the document, before it ships.</para>
/// </summary>
public sealed class RoleTableTests(RoleTableTests.Host host) : IClassFixture<RoleTableTests.Host>
{
    /// <summary>
    /// The server with everything mapped that a setting can leave out, and its own bearer tokens:
    /// the policies of the view scopes name that scheme, so a stand-in for it would not reach them.
    /// </summary>
    public sealed class Host : AmetoWebAppFactory
    {
        protected override bool UseTestAuthentication => false;

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.UseSetting("Ameto:Replication:Enabled", "true");
            builder.UseSetting("Ameto:Replication:Secret",  "role-table-secret");
        }
    }

    /// <summary>Whose an endpoint is. From <see cref="SignedIn"/> on, a user's: the rest have no user behind them.</summary>
    public enum Whose
    {
        /// <summary>Answers anybody: signing in and out, and whether the server is up.</summary>
        Open,
        /// <summary>Takes a credential that is no user's: an API key that writes, the replication secret, an AI profile's key.</summary>
        NotAUser,
        SignedIn,
        Logs, Metrics, Traces, Stats,
        /// <summary>The logs or the traces.</summary>
        Query,
        Manager,
        Admin,
    }

    private static readonly (Whose Whose, string[] Routes)[] Table =
    [
        (Whose.Open,
        [
            "GET /health",
            "POST /api/auth/login", "POST /api/auth/refresh", "POST /api/auth/logout",
            "GET /api/auth/oauth/{provider}", "GET /api/auth/providers",
        ]),
        (Whose.NotAUser,
        [
            "POST /api/events",
            "POST /v1/logs", "POST /v1/traces", "POST /v1/metrics",
            "POST /otlp/v1/logs", "POST /otlp/v1/traces", "POST /otlp/v1/metrics",
            "POST /api/replication/ping", "POST /api/replication/segments/{nodeId}/{segmentId}",
            "POST /mcp", "GET /mcp", "DELETE /mcp",
        ]),

        // ── Logs, Query, Traces, Metrics, Stats: by the view scopes ──────────────
        (Whose.Logs,
        [
            "GET /api/events", "GET /api/events/aggregate", "GET /api/events/validate", "GET /api/events/props",
            "GET /api/events/services", "GET /api/events/counts", "GET /api/events/counts/stream", "GET /api/events/live",
            "GET /api/events/groups", "GET /api/events/{id}", "POST /api/events/export",
            "GET /api/spans/{spanId}/logs", "GET /api/traces/{traceId}/logs",
        ]),
        (Whose.Metrics,
        [
            "GET /api/metrics/names", "GET /api/metrics/catalog", "GET /api/metrics/stats", "GET /api/metrics/{name}",
            "GET /api/metrics/{name}/labels", "GET /api/metrics/{name}/labels/{key}/values",
            "GET /api/metrics/{name}/heatmap", "GET /api/metrics/{name}/exemplars",
            "POST /api/metrics/query", "POST /api/metrics/expr",
        ]),
        (Whose.Traces,
        [
            "GET /api/traces", "GET /api/traces/stats", "GET /api/traces/latency", "GET /api/traces/compare",
            "GET /api/traces/service-graph", "POST /api/traces/query", "GET /api/traces/query/stream",
            "GET /api/traces/stream", "GET /api/traces/{traceId}", "GET /api/traces/{traceId}/flamegraph",
            "GET /api/traces/{traceId}/spans/{spanId}/events",
        ]),
        (Whose.Stats, ["GET /api/stats"]),
        (Whose.Query,
        [
            "GET /api/query", "GET /api/query/fields",
            // The caller's own, like the history below; they are for those the Query page opens to.
            "GET /api/query/saved", "POST /api/query/saved", "PUT /api/query/saved/{id}", "DELETE /api/query/saved/{id}",
            // Those the AI saved, of which each sees the ones over what they may read.
            "GET /api/query/ai",
        ]),

        // ── One's own history, and the alerts as they stand ──────────────────────
        (Whose.SignedIn,
        [
            "POST /api/auth/sse-ticket",
            "GET /api/search-history", "POST /api/search-history", "PUT /api/search-history/pin", "DELETE /api/search-history",
            "GET /api/alerts", "GET /api/alerts/{id}", "GET /api/alerts/state", "GET /api/alerts/history",
            "GET /api/alerts/silences", "GET /api/alerts/maintenance",
        ]),

        (Whose.Manager,
        [
            // Alerts: acknowledge, silence, maintenance.
            "POST /api/alerts/silences", "DELETE /api/alerts/silences/{id}",
            "POST /api/alerts/maintenance", "PUT /api/alerts/maintenance/{id}", "DELETE /api/alerts/maintenance/{id}",
            "POST /api/alerts/{id}/ack", "DELETE /api/alerts/{id}/ack", "DELETE /api/alerts/{id}/groups/{group}",
            // The state of the server, and of the others of its cluster.
            "GET /api/diagnostics", "GET /api/replication/nodes",
            // API keys: within the manager's own scopes, see ApiKeyScopeTests.
            "GET /api/auth/keys", "POST /api/auth/keys", "PATCH /api/auth/keys/{id}", "DELETE /api/auth/keys/{id}",
        ]),

        (Whose.Admin,
        [
            // Alerts: rules and channels.
            "POST /api/alerts", "PUT /api/alerts/{id}", "DELETE /api/alerts/{id}",
            "POST /api/alerts/preview", "POST /api/alerts/validate", "POST /api/alerts/draft", "POST /api/alerts/test",
            "GET /api/alerts/drafts", "POST /api/alerts/drafts/{id}/approve", "DELETE /api/alerts/drafts/{id}",
            // AI / MCP administration, and a query the AI saved for everybody.
            "DELETE /api/query/ai/{id}",
            "GET /api/mcp", "GET /api/mcp/summary", "PUT /api/mcp/settings", "POST /api/mcp/secret/rotate",
            "GET /api/mcp/profiles", "POST /api/mcp/profiles", "PUT /api/mcp/profiles/{id}", "DELETE /api/mcp/profiles/{id}",
            "GET /api/mcp/profiles/{id}/tools", "POST /api/mcp/profiles/{id}/rotate-key",
            "GET /api/mcp/rules", "POST /api/mcp/rules", "PUT /api/mcp/rules/{id}", "DELETE /api/mcp/rules/{id}",
            "GET /api/mcp/rules/packs", "POST /api/mcp/rules/packs/{id}",
            "GET /api/mcp/tools", "POST /api/mcp/tools", "PUT /api/mcp/tools/{id}", "DELETE /api/mcp/tools/{id}",
            "POST /api/mcp/tools/test", "GET /api/mcp/tools/usage", "POST /api/mcp/preview", "GET /api/mcp/activity",
            // Retention, the storage limit, deletions.
            "GET /api/retention", "PUT /api/retention", "POST /api/retention/run",
            "GET /api/retention/services", "PUT /api/retention/services",
            "GET /api/storage-limit", "PUT /api/storage-limit", "POST /api/storage-limit/plan",
            "GET /api/events/deletions", "POST /api/events/deletions", "POST /api/events/deletions/preview",
            // Users.
            "GET /api/users", "GET /api/users/{id}", "POST /api/users", "POST /api/users/oauth",
            "PATCH /api/users/{id}", "PATCH /api/users/{id}/role", "PATCH /api/users/{id}/password",
            "PATCH /api/users/{id}/blocked", "DELETE /api/users/{id}", "DELETE /api/users/{id}/sessions",
            "GET /api/users/oauth-domains", "POST /api/users/oauth-domains",
            "PATCH /api/users/oauth-domains/{id}", "DELETE /api/users/oauth-domains/{id}",
            // Updates.
            "GET /api/system/update", "POST /api/system/update/check", "POST /api/system/update/download", "POST /api/system/update/apply",
        ]),
    ];

    /// <summary>A user the table is asked about: a role, and the view scopes an administrator gave it.</summary>
    private sealed record Caller(string Role, ViewPermissions Scopes)
    {
        public bool May(Whose whose) => Role == "admin" || whose switch
        {
            Whose.SignedIn => true,
            Whose.Logs     => Scopes.HasFlag(ViewPermissions.Logs),
            Whose.Metrics  => Scopes.HasFlag(ViewPermissions.Metrics),
            Whose.Traces   => Scopes.HasFlag(ViewPermissions.Traces),
            Whose.Stats    => Scopes.HasFlag(ViewPermissions.Stats),
            Whose.Query    => (Scopes & (ViewPermissions.Logs | ViewPermissions.Traces)) != 0,
            Whose.Manager  => Role == "manager",
            Whose.Admin    => false,
            _              => throw new ArgumentOutOfRangeException(nameof(whose), whose, "no user's endpoint"),
        };

        /// <summary>The access token this user would hold, as signing in issues it.</summary>
        public string Token(JwtIssuer issuer) => issuer.Issue(
            new UserRecord("table-" + Role, "table-" + Role, "", "", "local", Role, Scopes, DateTimeOffset.UtcNow), "table-session");

        public ClaimsPrincipal Principal => new(new ClaimsIdentity(
            [
                new Claim(ClaimTypes.Name, "table-" + Role),
                new Claim(ClaimTypes.Role, Role),
                new Claim(ClaimsPrincipalExtensions.PermClaim, ((int)Scopes).ToString()),
            ], "RoleTable"));

        public override string ToString() => $"{Role} ({Scopes})";
    }

    private static Caller[] Callers(string role) =>
    [
        new(role, ViewPermissions.All), new(role, ViewPermissions.None),
        new(role, ViewPermissions.Logs), new(role, ViewPermissions.Metrics),
        new(role, ViewPermissions.Traces), new(role, ViewPermissions.Stats),
    ];

    /// <summary>Every endpoint as the table spells it: the method, then the pattern.</summary>
    private Dictionary<string, RouteEndpoint> Mapped()
    {
        host.CreateClient().Dispose();   // the host builds its routes as it starts
        var mapped = new Dictionary<string, RouteEndpoint>(StringComparer.Ordinal);
        foreach (var endpoint in host.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>())
        {
            string path = "/" + (endpoint.RoutePattern.RawText ?? "").Trim('/');
            if (path == "/{*path:nonfile}") continue;   // the page itself, whatever its address
            foreach (string method in endpoint.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods ?? ["ANY"])
                mapped.Add(method + " " + path, endpoint);
        }
        return mapped;
    }

    private static IEnumerable<(string Route, Whose Whose)> UserRoutes =>
        from row in Table where row.Whose >= Whose.SignedIn from route in row.Routes select (route, row.Whose);

    /// <summary>A request the endpoint can bind and that names nothing it has.</summary>
    private HttpRequestMessage Ask(string route, Caller? caller)
    {
        int space = route.IndexOf(' ');
        var method  = new HttpMethod(route[..space]);
        string path = System.Text.RegularExpressions.Regex.Replace(route[(space + 1)..], @"\{\w+\}", "1");
        if (route == "DELETE /api/search-history") path += "?query=x";

        var request = new HttpRequestMessage(method, path);
        if (method != HttpMethod.Get && method != HttpMethod.Delete)
            request.Content = new StringContent("{}", Encoding.UTF8, new MediaTypeHeaderValue("application/json"));
        if (caller is not null)
            request.Headers.Authorization = new("Bearer", caller.Token(host.Services.GetRequiredService<JwtIssuer>()));
        return request;
    }

    /// <summary>A browser's client: no API key beside the user, which the read policies would take as well.</summary>
    private HttpClient Browser()
    {
        var client = host.CreateClient();
        client.DefaultRequestHeaders.Remove("X-Seq-ApiKey");
        return client;
    }

    [Fact]
    public void Every_endpoint_is_in_the_table_and_the_table_names_no_other()
    {
        string[] mapped = [.. Mapped().Keys.Order(StringComparer.Ordinal)];
        string[] listed = [.. Table.SelectMany(row => row.Routes).Order(StringComparer.Ordinal)];

        Assert.Equal([], mapped.Except(listed));
        Assert.Equal([], listed.Except(mapped));
        Assert.Equal(listed.Length, listed.Distinct(StringComparer.Ordinal).Count());
    }

    [Theory]
    [InlineData("viewer")]
    [InlineData("manager")]
    [InlineData("admin")]
    public async Task What_a_role_may_not_do_is_refused_by_the_endpoint(string role)
    {
        using var client = Browser();
        var wrong = new List<string>();
        int asked = 0;
        foreach (var caller in Callers(role))
            foreach (var (route, whose) in UserRoutes)
            {
                if (caller.May(whose)) continue;
                asked++;
                using var request  = Ask(route, caller);
                using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
                if (response.StatusCode != HttpStatusCode.Forbidden) wrong.Add($"{caller}: {route} answered {(int)response.StatusCode}");
            }

        Assert.Equal([], wrong);
        Assert.Equal(role == "admin", asked == 0);
    }

    [Theory]
    [InlineData("viewer")]
    [InlineData("manager")]
    [InlineData("admin")]
    public async Task What_a_role_may_do_no_policy_of_the_endpoint_refuses(string role)
    {
        var mapped   = Mapped();
        var policies = host.Services.GetRequiredService<IAuthorizationPolicyProvider>();
        var auth     = host.Services.GetRequiredService<IAuthorizationService>();
        var wrong    = new List<string>();
        foreach (var caller in Callers(role))
            foreach (var (route, whose) in UserRoutes)
            {
                if (!caller.May(whose)) continue;
                var metadata = mapped[route].Metadata;
                var policy   = await AuthorizationPolicy.CombineAsync(
                    policies, metadata.GetOrderedMetadata<IAuthorizeData>(), metadata.GetOrderedMetadata<AuthorizationPolicy>());
                Assert.NotNull(policy);
                if (!(await auth.AuthorizeAsync(caller.Principal, null, policy)).Succeeded) wrong.Add($"{caller}: {route}");
            }

        Assert.Equal([], wrong);
    }

    [Fact]
    public async Task Nobody_signed_in_is_answered_by_none_of_them()
    {
        using var client = Browser();
        var wrong = new List<string>();
        foreach (var (route, _) in UserRoutes)
        {
            using var request  = Ask(route, caller: null);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
            if (response.StatusCode != HttpStatusCode.Unauthorized) wrong.Add($"{route} answered {(int)response.StatusCode}");
        }

        Assert.Equal([], wrong);
    }

    /// <summary>
    /// A key is no user, whatever it may read: with every right a key has, it opens the endpoints
    /// of the view scopes and nothing of a role's, nor the queries a user keeps: a key keeps none.
    /// </summary>
    [Fact]
    public async Task An_API_key_with_every_right_opens_nothing_that_is_a_role_s()
    {
        using var client = host.CreateClient();   // it carries such a key
        var wrong = new List<string>();
        foreach (var (route, whose) in UserRoutes)
        {
            if (whose is not (Whose.SignedIn or Whose.Manager or Whose.Admin) && !route.Contains(" /api/query/saved", StringComparison.Ordinal)) continue;
            using var request  = Ask(route, caller: null);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
            if (response.StatusCode != HttpStatusCode.Unauthorized) wrong.Add($"{route} answered {(int)response.StatusCode}");
        }

        Assert.Equal([], wrong);
    }

    // ── What a role keeps, asked for over HTTP where asking changes nothing ──────

    [Theory]
    [InlineData("viewer",  "/api/alerts",            HttpStatusCode.OK)]
    [InlineData("viewer",  "/api/alerts/state",      HttpStatusCode.OK)]
    [InlineData("viewer",  "/api/search-history",    HttpStatusCode.OK)]
    [InlineData("viewer",  "/api/query/saved",       HttpStatusCode.OK)]
    [InlineData("viewer",  "/api/query/ai",          HttpStatusCode.OK)]
    [InlineData("viewer",  "/api/stats",             HttpStatusCode.OK)]
    [InlineData("viewer",  "/api/events/services",   HttpStatusCode.OK)]
    [InlineData("manager", "/api/diagnostics",       HttpStatusCode.OK)]
    [InlineData("manager", "/api/replication/nodes", HttpStatusCode.OK)]
    [InlineData("manager", "/api/auth/keys",         HttpStatusCode.OK)]
    [InlineData("admin",   "/api/retention",         HttpStatusCode.OK)]
    [InlineData("admin",   "/api/retention/services", HttpStatusCode.OK)]
    [InlineData("admin",   "/api/storage-limit",     HttpStatusCode.OK)]
    [InlineData("admin",   "/api/events/deletions",  HttpStatusCode.OK)]
    [InlineData("admin",   "/api/mcp",               HttpStatusCode.OK)]
    [InlineData("admin",   "/api/users",             HttpStatusCode.OK)]
    [InlineData("admin",   "/api/system/update",     HttpStatusCode.OK)]
    public async Task What_a_role_keeps_is_answered(string role, string path, HttpStatusCode expected)
    {
        using var client   = Browser();
        using var request  = Ask("GET " + path, new Caller(role, ViewPermissions.All));
        using var response = await client.SendAsync(request);
        Assert.Equal(expected, response.StatusCode);
    }
}
