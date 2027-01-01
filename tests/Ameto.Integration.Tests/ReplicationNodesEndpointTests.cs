using System.Net;
using System.Net.Http.Json;
using Ameto.Core;
using Ameto.Replication;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Ameto.Integration.Tests;

/// <summary>
/// <c>GET /api/replication/nodes</c>, which the Nodes page shows: the node that answers and the
/// peers it has heard from, or an empty list when the server runs without a cluster.
/// </summary>
public sealed class ReplicationNodesEndpointTests
{
    private const string Path   = "/api/replication/nodes";
    private const string Secret = "replication-nodes-secret";

    private sealed record Node(uint Id, string Address, DateTimeOffset LastSeenUtc, bool Healthy, bool Local);

    private sealed class NodeFactory(bool replication) : AmetoWebAppFactory
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.UseSetting("Ameto:Replication:Enabled",      replication ? "true" : "false");
            builder.UseSetting("Ameto:Replication:Secret",       Secret);
            builder.UseSetting("Ameto:Replication:LocalAddress", "http://node0:5341");
        }
    }

    [Fact]
    public async Task A_node_lists_itself_as_up_and_every_peer_by_its_last_ping()
    {
        await using var factory = new NodeFactory(replication: true);
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Ameto-Replication", Secret);
        var now = DateTimeOffset.UtcNow;

        // The later id first: the list is in the order of the ids, not of the arrivals.
        foreach (var (id, seen) in new[] { (9u, now.AddMinutes(-5)), (7u, now) })
        {
            using var ping = await client.PostAsJsonAsync("/api/replication/ping",
                new PeerPayload { NodeId = id, Address = $"http://node{id}:5341", Timestamp = seen });
            Assert.Equal(HttpStatusCode.OK, ping.StatusCode);
        }

        var nodes = await client.GetFromJsonAsync<Node[]>(Path);

        Assert.NotNull(nodes);
        Assert.Equal([0u, 7u, 9u], nodes.Select(static n => n.Id));
        // Nobody pings this node on its own behalf, and it used to be listed as down since the year 1.
        Assert.Equal(("http://node0:5341", true, true), (nodes[0].Address, nodes[0].Healthy, nodes[0].Local));
        Assert.InRange(nodes[0].LastSeenUtc, now.AddSeconds(-1), DateTimeOffset.UtcNow.AddSeconds(1));
        Assert.Equal(new Node(7, "http://node7:5341", now, Healthy: true, Local: false), nodes[1]);
        Assert.Equal(new Node(9, "http://node9:5341", now.AddMinutes(-5), Healthy: false, Local: false), nodes[2]);
    }

    /// <summary>What a peer sends is taken on the shared secret alone: no API key stands in for it, and no user.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("another-secret")]
    public async Task A_peer_without_the_shared_secret_is_refused_and_leaves_nothing(string? secret)
    {
        await using var factory = new NodeFactory(replication: true);
        using var client = factory.CreateClient();   // signed in as an administrator, with an API key beside
        if (secret is not null) client.DefaultRequestHeaders.Add("X-Ameto-Replication", secret);

        using var ping = await client.PostAsJsonAsync("/api/replication/ping",
            new PeerPayload { NodeId = 7, Address = "http://node7:5341", Timestamp = DateTimeOffset.UtcNow });
        Assert.Equal(HttpStatusCode.Unauthorized, ping.StatusCode);

        using var segment = await client.PostAsync("/api/replication/segments/7/1", new ByteArrayContent([1, 2, 3]));
        Assert.Equal(HttpStatusCode.Unauthorized, segment.StatusCode);

        Assert.Equal([0u], (await client.GetFromJsonAsync<Node[]>(Path))!.Select(static n => n.Id));
        Assert.Empty(Directory.EnumerateFiles(
            factory.Services.GetRequiredService<IOptions<ServerOptions>>().Value.DataDirectory, "7-1.*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task Without_a_cluster_the_list_is_empty_and_the_peers_endpoints_are_not_there()
    {
        await using var factory = new NodeFactory(replication: false);
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Ameto-Replication", Secret);

        using var response = await client.GetAsync(Path);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal("[]", await response.Content.ReadAsStringAsync());

        using var ping = await client.PostAsJsonAsync("/api/replication/ping",
            new PeerPayload { NodeId = 7, Address = "http://node7:5341", Timestamp = DateTimeOffset.UtcNow });
        Assert.Equal(HttpStatusCode.MethodNotAllowed, ping.StatusCode);   // nothing but the page is at that path, for a GET
    }
}
