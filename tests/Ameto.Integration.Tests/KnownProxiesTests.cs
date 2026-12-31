using System.Collections.Concurrent;
using System.Net;
using Ameto.Server;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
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
    [InlineData("10.0.0.5", "10.0.0.5", $"{Stranger} 127.0.0.1 ::1", null)]
    [InlineData("172.18.0.0/16 192.168.7.9/24 fd00::/8", "172.18.3.4 ::ffff:172.18.3.4 192.168.7.1 fd00::7", "172.19.0.1 192.168.8.1 fe80::1", null)]
    // One entry is wrong: the other still counts, and only the other.
    [InlineData("proxy.internal 10.0.0.5", "10.0.0.5", Stranger,
        "ignored: \"proxy.internal\". X-Forwarded-* headers are taken from the other entries only.")]
    // Every entry is wrong (a name, a mistyped ::1, a network with an impossible length).
    [InlineData("proxy.internal :1 10.0.0.0/33", "", $"{Stranger} 127.0.0.1 ::1 10.0.0.5",
        "ignored: \"proxy.internal\", \":1\", \"10.0.0.0/33\". No entry is left, so X-Forwarded-* headers are ignored from every source.")]
    // An IPv4 address written as IPv6, alone and in a network: a source that is it is seen as IPv4.
    [InlineData("::ffff:10.0.0.5 ::ffff:172.18.0.0/112", "10.0.0.5 ::ffff:10.0.0.5 172.18.3.4", $"{Stranger} 172.19.0.1", null)]
    // A short form of IPv4, which .NET reads as another address, is a wrong entry; so is an octal part.
    [InlineData("172.18 10 010.0.0.5 172.18/16", "", $"172.0.0.18 0.0.0.10 8.0.0.5 172.0.3.4 {Stranger}",
        "ignored: \"172.18\", \"10\", \"010.0.0.5\", \"172.18/16\". No entry is left")]
    // A link-local address is one of its zone.
    [InlineData("fe80::1%3", "fe80::1%3", $"fe80::1%4 {Stranger}", null)]
    [InlineData("fe80::1", "", $"fe80::1%3 {Stranger}", "link-local addresses without a zone, and no source matches them: fe80::1.")]
    // No list at all still means any source, and still says so.
    [InlineData("", Stranger, "", "TrustForwardedHeaders is on with no Ameto:KnownProxies")]
    public Task Headers_are_taken_from_the_listed_proxies_only(string listed, string trusted, string refused, string? warning)
        => AssertTrustAsync([.. Words(listed).Select(static (entry, i) => ($":{i}", entry))], trusted, refused, warning);

    [Theory]
    // Ameto__KnownProxies=10.0.0.5, or KnownProxies: 10.0.0.5 in config.yml: no list, one value.
    [InlineData("10.0.0.5", "10.0.0.5", Stranger, null)]
    // Several entries, with the blank after the comma and the end of a line from a Windows file.
    [InlineData("10.0.0.5, 172.18.0.0/16\r", "10.0.0.5 172.18.3.4", Stranger, null)]
    [InlineData("proxy.internal\r", "", $"{Stranger} 127.0.0.1",
        "ignored: \"proxy.internal\". No entry is left, so X-Forwarded-* headers are ignored from every source.")]
    // A blank value is no list, as an empty list is.
    [InlineData(" ", Stranger, "", "TrustForwardedHeaders is on with no Ameto:KnownProxies")]
    public Task One_value_instead_of_a_list_is_read_as_its_entries(string value, string trusted, string refused, string? warning)
        => AssertTrustAsync([("", value)], trusted, refused, warning);

    private static async Task AssertTrustAsync((string Key, string Value)[] knownProxies, string trusted, string refused, string? warning)
    {
        await using var factory = new ProxiedFactory(trustHeaders: true, knownProxies);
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
        await using var factory = new ProxiedFactory(trustHeaders: false, [(":0", "proxy.internal")]);
        using var client = factory.CreateClient();

        Assert.Equal(("http", Stranger), await factory.SeenFromAsync(client, Stranger));
        Assert.Empty(factory.ProxyWarnings());
    }

    [Fact]
    public void A_null_list_is_no_list_and_a_null_or_blank_entry_is_a_wrong_one()
    {
        Assert.True(Read().TrustsAnySource);
        Assert.True(Read(("", null)).TrustsAnySource);

        // With nothing in it to quote, an entry is named by its place.
        foreach (var (proxies, places) in new[]
                 {
                     (Read((":0", null), (":1", "")), new[] { "KnownProxies:0", "KnownProxies:1" }),
                     (Read(("", ",")),                new[] { "KnownProxies", "KnownProxies" }),
                 })
        {
            Assert.Equal(places, proxies.Rejected);
            Assert.False(proxies.TrustsAnySource);
            Assert.False(proxies.HasUsableEntry);
        }
    }

    /// <summary>
    /// <c>- ip: 10.0.0.5</c> in config.yml: the item has a key of its own where its value belongs. Not
    /// shown through a host, because <c>UseSetting</c> gives such an item an empty value and the file does not.
    /// </summary>
    [Fact]
    public void An_item_without_a_value_is_a_wrong_entry()
    {
        var proxies = Read((":0:ip", "10.0.0.5"));

        Assert.Equal(["KnownProxies:0"], proxies.Rejected);
        Assert.False(proxies.TrustsAnySource);
        Assert.False(proxies.HasUsableEntry);
    }

    /// <summary>A list in config.yml and one value in a variable: both are there, as two lists are merged.</summary>
    [Fact]
    public void One_value_adds_to_a_list()
    {
        var proxies = Read((":0", "10.0.0.5"), ("", "10.0.0.6,172.18.0.0/16"));

        Assert.Equal(["10.0.0.5", "10.0.0.6"], proxies.Addresses.Select(static a => a.ToString()).Order());
        Assert.Equal("172.18.0.0/16", Assert.Single(proxies.Networks).ToString());
        Assert.Empty(proxies.Rejected);
    }

    private static TrustedProxies Read(params (string Key, string? Value)[] knownProxies)
        => TrustedProxies.Read(new ConfigurationBuilder()
            .AddInMemoryCollection(knownProxies.Select(static s => KeyValuePair.Create($"KnownProxies{s.Key}", s.Value)))
            .Build().GetSection("KnownProxies"));

    private static string[] Words(string list) => list.Split(' ', StringSplitOptions.RemoveEmptyEntries);

    /// <summary>
    /// A host whose requests come from an address the test names (TestServer gives them none, and the
    /// middleware checks no source then), and that keeps what the pipeline made of each request.
    /// </summary>
    private sealed class ProxiedFactory(bool trustHeaders, (string Key, string Value)[] knownProxies) : AmetoWebAppFactory
    {
        private const string PeerHeader = "X-Test-Peer";

        private readonly StartupLog _log = new();
        private (string Scheme, string Client) _seen;

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.UseSetting("Ameto:TrustForwardedHeaders", trustHeaders ? "true" : "false");
            foreach (var (key, value) in knownProxies)
                builder.UseSetting($"Ameto:KnownProxies{key}", value);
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
