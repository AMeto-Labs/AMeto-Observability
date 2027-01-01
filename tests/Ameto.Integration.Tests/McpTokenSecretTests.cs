using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ameto.Core;
using Ameto.Mcp;
using Ameto.Testing;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using EventId = Microsoft.Extensions.Logging.EventId;
using LogLevel = Microsoft.Extensions.Logging.LogLevel;

namespace Ameto.Integration.Tests;

/// <summary>
/// The secret the masking tokens are made with, across restarts: a server that cannot read it runs,
/// keeps the AI endpoint closed and changes nothing of it, until the master key it was made with is
/// back or an admin makes a new one.
/// </summary>
public sealed class McpTokenSecretTests : IDisposable
{
    private const string Card = "4111111111111111";

    private static readonly string FirstKey  = Convert.ToBase64String(Enumerable.Repeat((byte)1, 32).ToArray());
    private static readonly string SecondKey = Convert.ToBase64String(Enumerable.Repeat((byte)2, 32).ToArray());

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ameto-mcp-secret-" + Guid.NewGuid().ToString("N"));

    public McpTokenSecretTests() => Directory.CreateDirectory(_dir);

    public void Dispose() => TestDataDirectory.Delete(_dir);

    // ── The server ────────────────────────────────────────────────────────────

    [Fact]
    public async Task UnderAnotherMasterKey_TheServerRuns_AndTheEndpointIsClosed_UntilTheOldKeyIsBack()
    {
        string key, token, stored;
        await using (var server = new KeyedServer(_dir, FirstKey))
        {
            using var admin = server.CreateClient();
            (_, key) = await McpTesting.CreateProfileAsync(admin, new { name = "secret" });
            token    = await TokenOfTheCardAsync(server, admin, key);
            stored   = StoredSecret();
            Assert.Empty(server.SecretWarnings);
            Assert.True((await SectionAsync(admin)).GetProperty("secretReadable").GetBoolean());
        }

        await using (var server = new KeyedServer(_dir, SecondKey))
        {
            _ = server.Server;   // started, and nothing asked of it yet
            string warning = Assert.Single(server.SecretWarnings);
            Assert.Contains("another master key", warning, StringComparison.Ordinal);
            Assert.Contains("Start the server with the old key", warning, StringComparison.Ordinal);
            Assert.Contains("every token", warning, StringComparison.Ordinal);

            // Everything but the AI endpoint works.
            using var admin = server.CreateClient();
            await McpTesting.IngestAsync(admin, new McpTesting.Event("svc-open", "Still taken"));
            Assert.Single(await TestHelpers.StreamEventsAsync(admin, "/api/events?count=10&filter=" + Uri.EscapeDataString("@service = 'svc-open'")));

            // Closed whatever the switch says: on, as it was left; off; and on again.
            await AssertClosedAsync(admin, key, "secret");
            await SwitchAsync(admin, false);
            await AssertClosedAsync(admin, key, "secret");
            await SwitchAsync(admin, true);
            await AssertClosedAsync(admin, key, "secret");

            var section = await SectionAsync(admin);
            Assert.True(section.GetProperty("enabled").GetBoolean());
            Assert.False(section.GetProperty("secretReadable").GetBoolean());

            Assert.Equal(stored, StoredSecret());
        }

        await using (var server = new KeyedServer(_dir, FirstKey))
        {
            using var admin = server.CreateClient();
            Assert.Empty(server.SecretWarnings);
            Assert.Equal(token, await TokenOfTheCardAsync(server, admin, key));
            Assert.Equal(stored, StoredSecret());
        }
    }

    /// <summary>What Settings shows of an answer is made with the same secret: there is none to show.</summary>
    [Fact]
    public async Task UnderAnotherMasterKey_NeitherThePreviewNorATestRunMakesATokenOfItsOwn()
    {
        string id;
        await using (var server = new KeyedServer(_dir, FirstKey))
        {
            using var admin = server.CreateClient();
            (id, _) = await McpTesting.CreateProfileAsync(admin, new { name = "secret" });
        }

        await using (var server = new KeyedServer(_dir, SecondKey))
        {
            using var admin = server.CreateClient();
            await McpTesting.IngestAsync(admin, new McpTesting.Event("svc-preview", "Paid") { Properties = { ["CardNumber"] = Card } });

            foreach (var (path, body) in new (string, object)[]
                     {
                         ("/api/mcp/preview",    new { filter = "@service = 'svc-preview'" }),
                         ("/api/mcp/preview",    new { signal = "traces" }),
                         ("/api/mcp/tools/test", new { profileId = id, tool = Tool }),
                     })
            {
                using var response = await admin.PostAsJsonAsync(path, body);
                Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
                string said = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString()!;
                Assert.Contains("another master key", said, StringComparison.Ordinal);
            }

            // A tool can be written and saved all the same: that is the filter's check, not an answer.
            using var saved = await admin.PostAsJsonAsync("/api/mcp/tools", Tool);
            Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        }
    }

    [Fact]
    public async Task ANewSecret_OpensTheEndpointAtOnce_WithOtherTokens_AndIsReadAfterARestart()
    {
        string key, token, stored;
        await using (var server = new KeyedServer(_dir, FirstKey))
        {
            using var admin = server.CreateClient();
            (_, key) = await McpTesting.CreateProfileAsync(admin, new { name = "secret" });
            token    = await TokenOfTheCardAsync(server, admin, key);
            stored   = StoredSecret();
        }

        string renewed;
        await using (var server = new KeyedServer(_dir, SecondKey))
        {
            using var admin = server.CreateClient();
            await SwitchAsync(admin, false);

            using var rotated = await admin.PostAsync("/api/mcp/secret/rotate", null);
            Assert.Equal(HttpStatusCode.OK, rotated.StatusCode);
            Assert.NotEqual(stored, StoredSecret());
            Assert.True((await SectionAsync(admin)).GetProperty("secretReadable").GetBoolean());

            // The switch has its say again.
            await AssertClosedAsync(admin, key, "switched off");
            await SwitchAsync(admin, true);

            renewed = await TokenOfTheCardAsync(server, admin, key);
            Assert.NotEqual(token, renewed);
            using var preview = await admin.PostAsJsonAsync("/api/mcp/preview", new { filter = "has(CardNumber)" });
            Assert.Equal(HttpStatusCode.OK, preview.StatusCode);
            Assert.Contains(renewed, await preview.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        }

        await using (var server = new KeyedServer(_dir, SecondKey))
        {
            using var admin = server.CreateClient();
            Assert.Empty(server.SecretWarnings);
            Assert.Equal(renewed, await TokenOfTheCardAsync(server, admin, key));
        }
    }

    // ── The store ─────────────────────────────────────────────────────────────

    private static object Damaged(string what)
    {
        var protector = Protector(FirstKey);
        string Encrypted(int bytes) => protector.Protect(Convert.ToBase64String(new byte[bytes]));
        return what switch
        {
            "empty"                       => "",
            "a value of another type"     => new byte[] { 1, 2, 3 },
            "no base64"                   => "not a secret",
            "encrypted, no base64 inside" => protector.Protect("not a secret"),
            "encrypted, no bytes"         => protector.Protect(" "),
            "encrypted, 31 bytes"         => Encrypted(31),
            "encrypted, 33 bytes"         => Encrypted(33),
            "31 bytes, not encrypted"     => Convert.ToBase64String(new byte[31]),
            "cut short"                   => Encrypted(32)[..^8],
            "the prefix alone"            => AesGcmSecretProtector.Prefix,
            _                             => throw new ArgumentOutOfRangeException(nameof(what)),
        };
    }

    [Theory]
    [InlineData("empty")]
    [InlineData("a value of another type")]
    [InlineData("no base64")]
    [InlineData("encrypted, no base64 inside")]
    [InlineData("encrypted, no bytes")]
    [InlineData("encrypted, 31 bytes")]
    [InlineData("encrypted, 33 bytes")]
    [InlineData("31 bytes, not encrypted")]
    [InlineData("cut short")]
    [InlineData("the prefix alone")]
    public void AnythingButThirtyTwoBytes_IsUnreadable_AndLeftAsItIs(string what)
    {
        Assert.True(Open(FirstKey).Current.SecretReadable);
        Execute("UPDATE mcp_settings SET value = @v WHERE key = 'token_secret'", ("@v", Damaged(what)));
        string before = StoredSecret();

        var lines = new Lines();
        var store = Open(FirstKey, lines);
        Assert.False(store.Current.SecretReadable);
        Assert.False(store.Current.IsOpen);
        Assert.Single(lines.Warnings);

        // Every other change of the section is stored, and leaves the secret alone.
        store.UpdateSettings(store.Current.Settings with { Enabled = true, MaxEvents = 123 });
        Assert.Equal(123, store.Current.Settings.MaxEvents);
        Assert.False(store.Current.IsOpen);
        Assert.Equal(before, StoredSecret());

        store.RotateSecret();
        Assert.True(store.Current.IsOpen);
        Assert.True(Open(FirstKey).Current.SecretReadable);
    }

    [Fact]
    public void ANewInstallation_MakesItsSecretOnce()
    {
        var lines = new Lines();
        Assert.True(Open(FirstKey, lines).Current.IsOpen);
        string made = StoredSecret();
        Assert.True(Open(FirstKey, lines).Current.IsOpen);

        Assert.Equal(made, StoredSecret());
        Assert.Empty(lines.Warnings);
    }

    /// <summary>The policies of a closed section are made with random bytes of their own, new at every start.</summary>
    [Fact]
    public void WhileTheSecretIsUnreadable_NoTwoStartsMakeTheSameToken()
    {
        _ = Open(FirstKey);
        Assert.NotEqual(TokenOf(Open(SecondKey)), TokenOf(Open(SecondKey)));
        Assert.Equal(TokenOf(Open(FirstKey)), TokenOf(Open(FirstKey)));
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    private static readonly object Tool = new
    {
        name = "paid_lately", description = "Payments of the last hour.", filter = "has(CardNumber)", published = true,
    };

    private static ISecretProtector Protector(string key) => new AesGcmSecretProtector(Convert.FromBase64String(key));

    private McpStore Open(string key, ILogger<McpStore>? log = null) => new(_dir, Protector(key), log ?? NullLogger<McpStore>.Instance);

    private static string TokenOf(McpStore store)
    {
        store.UpsertRule(null, "CardNumber", null, MaskAction.Hash);
        var ev = new LogEvent
        {
            Id = default, Timestamp = DateTimeOffset.UnixEpoch, Level = Ameto.Core.LogLevel.Information, MessageTemplate = "Paid",
            Properties = new Dictionary<string, object?> { ["CardNumber"] = Card },
        };
        string sent = store.Current.Standard.Mask(ev, new Ameto.Mcp.Masking.MaskStats()).Properties.Single(static p => p.Key == "CardNumber").Value;
        return McpTesting.Token.Match(sent).Value is { Length: > 0 } token ? token : throw new InvalidOperationException($"No token in '{sent}'.");
    }

    /// <summary>The token an AI client is shown in the place of the card's number.</summary>
    private static async Task<string> TokenOfTheCardAsync(AmetoWebAppFactory server, HttpClient admin, string key)
    {
        string service = McpTesting.NewService();
        await McpTesting.IngestAsync(admin, new McpTesting.Event(service, "Paid") { Properties = { ["CardNumber"] = Card } });

        await using var client = await McpTesting.ConnectAsync(server, key);
        var (text, isError) = await McpTesting.CallAsync(client, "logs_search", new() { ["filter"] = $"@service = '{service}'" });
        Assert.False(isError, text);
        Assert.DoesNotContain(Card, text, StringComparison.Ordinal);
        return Assert.Single(McpTesting.Token.Matches(text).Select(static m => m.Value).Distinct());
    }

    private static async Task<JsonElement> SectionAsync(HttpClient admin) => await admin.GetFromJsonAsync<JsonElement>("/api/mcp");

    private static async Task SwitchAsync(HttpClient admin, bool enabled)
    {
        using var response = await admin.PutAsJsonAsync("/api/mcp/settings", new { enabled });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    private static async Task AssertClosedAsync(HttpClient client, string key, string because)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/mcp")
        {
            Content = JsonContent.Create(new { jsonrpc = "2.0", id = 1, method = "tools/list" }),
        };
        request.Headers.Authorization = new("Bearer", key);
        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        string said = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString()!;
        Assert.Contains(because, said, StringComparison.Ordinal);
    }

    /// <summary>The secret's row as the database holds it, its type included.</summary>
    private string StoredSecret()
    {
        using var conn = new SqliteConnection($"Data Source={Path.Combine(_dir, "Ameto.db")}");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT typeof(value) || ':' || hex(value) FROM mcp_settings WHERE key = 'token_secret'";
        return Assert.IsType<string>(cmd.ExecuteScalar());
    }

    private void Execute(string sql, params (string Name, object Value)[] parameters) => McpEarlierBuild.Execute(_dir, sql, parameters);

    private sealed class Lines : ILogger<McpStore>
    {
        private readonly ConcurrentQueue<string> _warnings = new();

        public string[] Warnings => [.. _warnings];

        IDisposable? ILogger.BeginScope<TState>(TState state) => null;
        bool ILogger.IsEnabled(LogLevel logLevel) => true;
        void ILogger.Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel >= LogLevel.Warning) _warnings.Enqueue(formatter(state, exception));
        }
    }

    /// <summary>A server over a directory the test keeps, with the master key it is started with.</summary>
    private sealed class KeyedServer(string dir, string masterKey) : AmetoWebAppFactory, ILoggerProvider, ILogger
    {
        private readonly ConcurrentQueue<string> _warnings = new();

        /// <summary>What was warned of the tokens' secret since the start.</summary>
        public string[] SecretWarnings => [.. _warnings.Where(static w => w.Contains("secret of the masking tokens", StringComparison.Ordinal))];

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.UseSetting("Ameto:DataDirectory", dir);
            builder.UseSetting("Ameto:MasterKey", masterKey);
            builder.ConfigureServices(services =>
            {
                var options = new ServerOptions { DataDirectory = dir, HttpPort = 0, HotTier = new HotTierOptions { MaxSizeBytes = 8 * 1024 * 1024 } };
                services.AddSingleton(options);
                services.AddSingleton<IOptions<ServerOptions>>(_ => Options.Create(options));
                services.AddSingleton<ILoggerProvider>(this);
            });
        }

        ILogger ILoggerProvider.CreateLogger(string categoryName) => this;
        IDisposable? ILogger.BeginScope<TState>(TState state) => null;
        bool ILogger.IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;
        void ILogger.Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel >= LogLevel.Warning) _warnings.Enqueue(formatter(state, exception));
        }
    }
}
