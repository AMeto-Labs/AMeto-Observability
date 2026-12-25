using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ameto.Core;
using Ameto.Server.Updates;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

namespace Ameto.Integration.Tests;

/// <summary>
/// /api/system/update on a host that believes it is the Docker image with a Watchtower beside it:
/// what Settings → Updates draws its button from, and who may press it.
/// </summary>
public sealed class UpdateEndpointTests(UpdateEndpointTests.DockerFactory factory)
    : IClassFixture<UpdateEndpointTests.DockerFactory>
{
    [Fact]
    public async Task The_snapshot_offers_the_button_and_an_admin_s_click_reaches_Watchtower()
    {
        using var client = factory.CreateClient();

        var before = await client.GetFromJsonAsync<JsonElement>("/api/system/update");
        Assert.Equal("docker",     before.GetProperty("platform").GetString());
        Assert.Equal("1.0.7.161",  before.GetProperty("currentVersion").GetString());
        Assert.Equal("v1.0.7.162", before.GetProperty("latestVersion").GetString());
        Assert.True(before.GetProperty("updateAvailable").GetBoolean());
        Assert.True(before.GetProperty("canUpdateContainer").GetBoolean());
        // The token is the key to the host's Docker: no answer carries it.
        Assert.DoesNotContain(DockerFactory.Token, before.GetRawText(), StringComparison.Ordinal);

        using var applied = await client.PostAsync("/api/system/update/apply", null);
        Assert.Equal(HttpStatusCode.Accepted, applied.StatusCode);

        long limit = Environment.TickCount64 + 10_000;
        JsonElement after;
        do
        {
            Assert.True(Environment.TickCount64 < limit, "the refusal never showed");
            await Task.Delay(10);
            after = await client.GetFromJsonAsync<JsonElement>("/api/system/update");
        }
        while (after.GetProperty("downloadPhase").GetString() == "installing");

        Assert.Equal("failed", after.GetProperty("downloadPhase").GetString());
        Assert.Contains("refused the token", after.GetProperty("downloadError").GetString(), StringComparison.Ordinal);
        Assert.Equal(1, factory.Watchtower.Asked);
    }

    public sealed class DockerFactory : AmetoWebAppFactory
    {
        public const string Token = "endpoint-test-token";

        public RefusingWatchtower Watchtower { get; } = new();

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.ConfigureTestServices(services =>
            {
                services.AddSingleton(_ => new WatchtowerUpdater(
                    new ServerOptions { Updates = new UpdatesOptions { WatchtowerUrl = "http://watchtower:8080", WatchtowerToken = Token } },
                    NullLogger.Instance, TimeProvider.System, Watchtower));
                services.AddSingleton(sp => new UpdateChecker(
                    new ServerOptions { Updates = new UpdatesOptions { Enabled = false } },
                    sp.GetRequiredService<IHostApplicationLifetime>(),
                    sp.GetRequiredService<WatchtowerUpdater>(),
                    NullLogger<UpdateChecker>.Instance)
                {
                    InContainer    = true,
                    RunningVersion = "1.0.7.161",
                    Latest         = new LatestRelease("v1.0.7.162", "", null, []),
                });
            });
        }
    }

    public sealed class RefusingWatchtower : HttpMessageHandler
    {
        private int _asked;
        public int Asked => Volatile.Read(ref _asked);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref _asked);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
        }
    }
}

/// <summary>The same endpoints on a host that signs people in for real: every one of them is an admin's.</summary>
public sealed class UpdateAuthorizationTests(RealAuthWebAppFactory factory) : IClassFixture<RealAuthWebAppFactory>
{
    [Fact]
    public async Task Only_an_admin_reads_the_update_status_or_starts_an_update()
    {
        factory.CreateLocalUser("update-manager", "manager-password", "manager");
        using var client = factory.CreateBrowser();
        client.DefaultRequestHeaders.Remove("X-Seq-ApiKey");
        string manager = (await factory.LoginAsync(client, "update-manager", "manager-password")).Token;

        foreach (var (method, path) in ((HttpMethod, string)[])
                 [(HttpMethod.Get, "/api/system/update"), (HttpMethod.Post, "/api/system/update/apply")])
        {
            Assert.Equal(HttpStatusCode.Unauthorized, await SendAsync(client, method, path, bearer: null));
            Assert.Equal(HttpStatusCode.Forbidden,    await SendAsync(client, method, path, manager));
        }
    }

    private static async Task<HttpStatusCode> SendAsync(HttpClient client, HttpMethod method, string path, string? bearer)
    {
        using var request = new HttpRequestMessage(method, path);
        if (bearer is not null) request.Headers.Authorization = new("Bearer", bearer);
        using var response = await client.SendAsync(request);
        return response.StatusCode;
    }
}
