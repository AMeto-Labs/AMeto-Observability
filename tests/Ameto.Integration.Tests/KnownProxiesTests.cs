using System.Collections.Concurrent;
using System.Net;
using Ameto.Server;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Ameto.Integration.Tests;

/// <summary>
/// Whose X-Forwarded-* headers the server takes, by what <c>Ameto:KnownProxies</c> says. The case
/// that matters is a list with a mistake in it: the forwarded-headers middleware trusts every source
/// when it is handed no address, so an entry nobody could read used to open the server to all.
/// </summary>
public sealed class KnownProxiesTests
{
    private const string Client = "198.51.100.77";
    private const string Stranger = "203.0.113.9";

    [Theory]
    // An address; networks of both families, one written by an address inside it.
    [InlineData("10.0.0.5", "10.0.0.5", Stranger, null)]
    [InlineData("172.18.0.0/16 192.168.7.9/24 fd00::/8", "172.18.3.4 ::ffff:172.18.3.4 192.168.7.1 fd00::7", "172.19.0.1 192.168.8.1 fe80::1", null)]
    // One entry is wrong: the other still counts, and only the other.
    [InlineData("proxy.internal 10.0.0.5", "10.0.0.5", Stranger,
        "ignored: \"proxy.internal\". X-Forwarded-* headers are taken from the other entries only.")]
    // Every entry is wrong (a name, a mistyped ::1, a network with an impossible length).
    [InlineData("proxy.internal :1 10.0.0.0/33", "", $"{Stranger} 127.0.0.1 ::1 10.0.0.5",
        "ignored: \"proxy.internal\", \":1\", \"10.0.0.0/33\". No entry is left, so X-Forwarded-* headers are ignored from every source.")]
    // No list at all still means any source, and still says so.
    [InlineData("", Stranger, "", "TrustForwardedHeaders is on with no Ameto:KnownProxies")]
    public async Task Headers_are_taken_from_the_listed_proxies_only(string listed, string trusted, string refused, string? warning)
    {
        await using var factory = new ProxiedFactory(trustHeaders: true, Words(listed));
        using var client = factory.CreateClient();

        foreach (string peer in Words(trusted))
            Assert.Equal(("https", Client), await factory.SeenFromAsync(client, peer));
        foreach (string peer in Words(refused))
            Assert.Equal(("http", peer), await factory.SeenFromAsync(client, peer));

        var warnings = factory.ProxyWarnings();
        if (warning is null) Assert.Empty(warnings);
        else Assert.Contains(warning, Assert.Single(warnings), StringComparison.Ordinal);
    }

    [Fact]
    public async Task With_forwarded_headers_off_the_list_is_not_used_and_not_warned_about()
    {
        await using var factory = new ProxiedFactory(trustHeaders: false, ["proxy.internal"]);
        using var client = factory.CreateClient();

        Assert.Equal(("http", Stranger), await factory.SeenFromAsync(client, Stranger));
        Assert.Empty(factory.ProxyWarnings());
    }

    [Fact]
    public void A_null_list_is_no_list_and_a_null_or_blank_entry_is_a_wrong_one()
    {
        Assert.True(TrustedProxies.Parse(null).TrustsAnySource);

        var proxies = TrustedProxies.Parse([null, ""]);
        Assert.Equal(["", ""], proxies.Rejected);
        Assert.False(proxies.TrustsAnySource);
        Assert.False(proxies.HasUsableEntry);
    }

    private static string[] Words(string list) => list.Split(' ', StringSplitOptions.RemoveEmptyEntries);

    /// <summary>
    /// A host whose requests come from an address the test names (TestServer gives them none, and the
    /// middleware checks no source then), and that keeps what the pipeline made of each request.
    /// </summary>
    private sealed class ProxiedFactory(bool trustHeaders, string[] knownProxies) : AmetoWebAppFactory
    {
        private const string PeerHeader = "X-Test-Peer";

        private readonly StartupLog _log = new();
        private (string Scheme, string Client) _seen;

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.UseSetting("Ameto:TrustForwardedHeaders", trustHeaders ? "true" : "false");
            for (int i = 0; i < knownProxies.Length; i++)
                builder.UseSetting($"Ameto:KnownProxies:{i}", knownProxies[i]);
            builder.ConfigureServices(services =>
            {
                services.AddSingleton<ILoggerProvider>(_log);
                services.AddSingleton<IStartupFilter>(new Peer(this));
            });
        }

        /// <summary>The scheme and the client address the server settles on for a request forwarded by <paramref name="peer"/>.</summary>
        public async Task<(string Scheme, string Client)> SeenFromAsync(HttpClient client, string peer)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "/health");
            request.Headers.Add(PeerHeader, peer);
            request.Headers.Add("X-Forwarded-Proto", "https");
            request.Headers.Add("X-Forwarded-For", Client);
            using var response = await client.SendAsync(request);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return _seen;
        }

        /// <summary>
        /// The startup warnings about the proxies. A client can be had before the startup lines are
        /// all written, so this waits for the last of them.
        /// </summary>
        public List<string> ProxyWarnings()
        {
            Assert.True(SpinWait.SpinUntil(() => _log.Lines.Any(static l => l.Text.StartsWith("Listening on:", StringComparison.Ordinal)),
                TimeSpan.FromSeconds(30)), "The startup lines were not written.");
            return [.. _log.Lines.Where(static l => l.Level == LogLevel.Warning && l.Text.Contains("KnownProxies", StringComparison.Ordinal))
                                 .Select(static l => l.Text)];
        }

        private sealed class Peer(ProxiedFactory owner) : IStartupFilter
        {
            public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
            {
                app.Use(async (HttpContext ctx, RequestDelegate rest) =>
                {
                    if (ctx.Request.Headers.TryGetValue(PeerHeader, out var peer))
                        ctx.Connection.RemoteIpAddress = IPAddress.Parse(peer.ToString());
                    await rest(ctx);
                    owner._seen = (ctx.Request.Scheme, ctx.Connection.RemoteIpAddress?.ToString() ?? "");
                });
                next(app);
            };
        }
    }

    private sealed class StartupLog : ILoggerProvider
    {
        public ConcurrentQueue<(LogLevel Level, string Text)> Lines { get; } = new();

        public ILogger CreateLogger(string categoryName) => new Sink(this);
        public void Dispose() { }

        private sealed class Sink(StartupLog log) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                                    Func<TState, Exception?, string> formatter)
                => log.Lines.Enqueue((logLevel, formatter(state, exception)));
        }
    }
}
