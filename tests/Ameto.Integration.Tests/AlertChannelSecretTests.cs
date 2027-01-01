using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ameto.Alerts;
using Ameto.Core;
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
/// The secrets of a rule's channels that the server cannot read — encrypted with another master key, or
/// damaged: they are kept as they are through every save, nothing is sent to their channel, and the start,
/// the rule and the log say so. With the old key they are read again.
/// </summary>
public sealed class AlertChannelSecretTests : IDisposable
{
    private const string Mask = "********";

    private static readonly string FirstKey  = Convert.ToBase64String(Enumerable.Repeat((byte)1, 32).ToArray());
    private static readonly string SecondKey = Convert.ToBase64String(Enumerable.Repeat((byte)2, 32).ToArray());

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ameto-channel-secret-" + Guid.NewGuid().ToString("N"));

    public AlertChannelSecretTests() => Directory.CreateDirectory(_dir);

    public void Dispose() => TestDataDirectory.Delete(_dir);

    // ── The server ────────────────────────────────────────────────────────────

    /// <summary>A rule of every kind of channel, read and saved as the page does it, under another key and back.</summary>
    [Fact]
    public async Task UnderAnotherMasterKey_ASavedRuleKeepsItsSecrets_AndTheOldKeyReadsThemAgain()
    {
        string id, stored;
        await using (var server = new KeyedServer(_dir, FirstKey))
        {
            using var admin = server.CreateClient();
            id     = await CreateAsync(admin, EveryKind());
            stored = StoredChannels(id);
            Assert.Empty(server.Warnings);
            Assert.DoesNotContain("unreadableSecrets", await admin.GetStringAsync("/api/alerts"), StringComparison.Ordinal);
        }

        await using (var server = new KeyedServer(_dir, SecondKey))
        {
            using var admin = server.CreateClient();
            string warning = Assert.Single(server.Warnings);
            Assert.Contains("another master key", warning, StringComparison.Ordinal);
            Assert.Contains("started with the old key", warning, StringComparison.Ordinal);
            Assert.Contains("Every kind", warning, StringComparison.Ordinal);

            // Every channel is there, its secret hidden as a readable one is, and named as unreadable.
            string body = await admin.GetStringAsync("/api/alerts");
            Assert.DoesNotContain(AesGcmSecretProtector.Prefix, body, StringComparison.Ordinal);
            var channels = await ChannelsAsync(admin, id);
            Assert.Equal(
                ["telegram: botToken", "webhook: Authorization,X-Team", "slack: webhookUrl", "discord: webhookUrl",
                 "teams: webhookUrl", "pagerduty: routingKey", "httpflow: TOKEN", "smtp: password"],
                channels.EnumerateArray().Select(c => $"{c.GetProperty("type").GetString()}: {string.Join(',', Unreadable(c))}"));
            Assert.Equal(Mask, channels[0].GetProperty("botToken").GetString());

            // Saved with another threshold, and then once more: the row's channels are the same to the byte.
            for (int threshold = 7; threshold < 9; threshold++)
            {
                using var saved = await admin.PutAsJsonAsync("/api/alerts/" + id, Rule(await ChannelsAsync(admin, id), threshold));
                string answer = await saved.Content.ReadAsStringAsync();
                Assert.True(saved.IsSuccessStatusCode, answer);
                Assert.DoesNotContain(AesGcmSecretProtector.Prefix, answer, StringComparison.Ordinal);
                Assert.Contains($"\"threshold\":{threshold}", answer, StringComparison.Ordinal);
                Assert.Equal(stored, StoredChannels(id));
            }
        }

        await using (var server = new KeyedServer(_dir, FirstKey))
        {
            using var admin = server.CreateClient();
            Assert.Empty(server.Warnings);
            Assert.DoesNotContain("unreadableSecrets", await admin.GetStringAsync("/api/alerts"), StringComparison.Ordinal);
            Assert.Equal(SecretsOfEveryKind, SecretsOf(server.Stored(id)));
        }
    }

    /// <summary>How the key goes off the data volume, as the warning of its making says: the file's text is the setting, and the file is not needed.</summary>
    [Fact]
    public async Task TheGeneratedKey_GivenAsTheMasterKey_ReadsTheSecretsWithoutItsFile()
    {
        string id, file = Path.Combine(_dir, "secret.key"), key;
        await using (var server = new KeyedServer(_dir, masterKey: null))
        {
            using var admin = server.CreateClient();
            id  = await CreateAsync(admin, EveryKind());
            key = File.ReadAllText(file);

            string warning = Assert.Single(server.AllWarnings, static w => w.Contains("generated a new master key", StringComparison.Ordinal));
            Assert.Contains(file, warning, StringComparison.Ordinal);
            Assert.Contains("set AMETO__MasterKey to what that file holds", warning, StringComparison.Ordinal);
            Assert.All(server.AllWarnings, w => Assert.DoesNotContain(key, w, StringComparison.Ordinal));
        }
        File.Delete(file);

        await using (var server = new KeyedServer(_dir, key))
        {
            using var admin = server.CreateClient();
            Assert.Empty(server.Warnings);
            Assert.DoesNotContain("unreadableSecrets", await admin.GetStringAsync("/api/alerts"), StringComparison.Ordinal);
            Assert.Equal(SecretsOfEveryKind, SecretsOf(server.Stored(id)));
            Assert.False(File.Exists(file));
        }
    }

    [Fact]
    public async Task ASecretEnteredAgain_IsReadUnderTheNewKey_AndItsChannelIsSentToAtOnce()
    {
        string id;
        await using (var server = new KeyedServer(_dir, FirstKey))
        {
            using var admin = server.CreateClient();
            id = await CreateAsync(admin, [Telegram("first"), Webhook("first")]);
        }

        await using (var server = new KeyedServer(_dir, SecondKey))
        {
            using var admin = server.CreateClient();

            // Nobody is sent anything, and the test says why.
            using (var refused = await admin.PostAsJsonAsync("/api/alerts/test", Rule(await ChannelsAsync(admin, id), id: id)))
            {
                Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
                Assert.Contains("another master key", await refused.Content.ReadAsStringAsync(), StringComparison.Ordinal);
                Assert.Empty(server.Wire.Sent);
            }

            // A new destination takes the secret typed again, as of any channel: the one kept is for the old one.
            using (var moved = await admin.PutAsJsonAsync("/api/alerts/" + id, Rule(new object[] { Telegram(Mask, chatId: "43"), Webhook(Mask) })))
                Assert.Equal(HttpStatusCode.BadRequest, moved.StatusCode);

            using (var saved = await admin.PutAsJsonAsync("/api/alerts/" + id, Rule(new object[] { Telegram("second"), Webhook(Mask) })))
                Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
            var channels = await ChannelsAsync(admin, id);
            Assert.Empty(Unreadable(channels[0]));
            Assert.Equal(["Authorization"], Unreadable(channels[1]));

            using var tested = await admin.PostAsJsonAsync("/api/alerts/test", Rule(channels, id: id));
            Assert.Equal("""{"sent":1,"unreadable":1}""", await tested.Content.ReadAsStringAsync());
            var (url, _) = Assert.Single(server.Wire.Sent);
            Assert.Contains("/botsecond/", url, StringComparison.Ordinal);
        }

        await using (var server = new KeyedServer(_dir, SecondKey))
            Assert.Equal(["second", null], SecretsOf(server.Stored(id)).Select(NullIfStored));
        // Each key reads what was entered under it.
        await using (var server = new KeyedServer(_dir, FirstKey))
            Assert.Equal([null, "first"], SecretsOf(server.Stored(id)).Select(NullIfStored));
    }

    // ── The store ─────────────────────────────────────────────────────────────

    /// <summary>What a damaged value is, a save leaves it; the secrets beside it are read and written as ever.</summary>
    [Theory]
    [InlineData("cut short")]
    [InlineData("the prefix alone")]
    [InlineData("no base64")]
    public void ADamagedSecret_IsLeftAsItIs_AndTheOneBesideItIsRead(string what)
    {
        string whole = Protector(FirstKey).Protect("lost");
        string damaged = what switch
        {
            "cut short"        => whole[..^8],
            "the prefix alone" => AesGcmSecretProtector.Prefix,
            _                  => AesGcmSecretProtector.Prefix + "not base64",
        };
        using (var store = Open(FirstKey))
            store.Upsert(StoreRule(new WebhookChannel { Url = "https://hooks.invalid/x", Headers = new() { ["Lost"] = damaged, ["Kept"] = "kept" } }));

        var lines = new Lines();
        using (var store = Open(FirstKey, lines))
        {
            var channel = Assert.IsType<WebhookChannel>(Assert.Single(store.GetById("r")!.Channels));
            Assert.Equal(["Lost"], channel.FindUnreadableSecrets());
            Assert.Equal("kept", channel.Headers!["Kept"]);
            Assert.Contains("damaged", Assert.Single(lines.Warnings), StringComparison.Ordinal);
            store.Upsert(store.GetById("r")!);
        }
        using (var store = Open(FirstKey))
        {
            var channel = Assert.IsType<WebhookChannel>(Assert.Single(store.GetById("r")!.Channels));
            Assert.Equal(damaged, channel.Headers!["Lost"]);
            Assert.Equal("kept", channel.Headers["Kept"]);
        }
    }

    /// <summary>A secret that is not there is none that cannot be read: it is said of nobody, and the channel is sent to.</summary>
    [Fact]
    public void ChannelsWithoutASecret_AreNotAmongTheUnreadable()
    {
        using (var store = Open(FirstKey))
            store.Upsert(StoreRule(
                new WebhookChannel { Url = "https://hooks.invalid/x" },
                new WebhookChannel { Url = "https://hooks.invalid/y", Headers = new() { ["Empty"] = "" } },
                new SmtpChannel { Host = "mail.invalid", From = "a@example.invalid", To = "b@example.invalid", Username = "u" }));

        var lines = new Lines();
        using var other = Open(SecondKey, lines);
        Assert.All(other.GetById("r")!.Channels, static c => Assert.Empty(c.FindUnreadableSecrets()));
        Assert.Empty(lines.Warnings);
    }

    /// <summary>The rules of a legacy alerts.json are taken over with the secrets they have, readable or not.</summary>
    [Fact]
    public void ALegacyFile_IsTakenOver_WithASecretThatCannotBeRead()
    {
        string token = Protector(FirstKey).Protect("first");
        File.WriteAllText(Path.Combine(_dir, "alerts.json"),
            $$"""[{"Id":"old","Name":"Old","Channels":[{"Type":"telegram","BotToken":"{{token}}","ChatId":"42"}]}]""");

        using (var store = Open(SecondKey)) Assert.Equal(["botToken"], store.GetById("old")!.Channels[0].FindUnreadableSecrets());
        Assert.False(File.Exists(Path.Combine(_dir, "alerts.json")));
        using (var store = Open(FirstKey)) Assert.Equal(["first"], SecretsOf(store.GetById("old")!));
    }

    /// <summary>The warning names the rules, and of many the first ten.</summary>
    [Fact]
    public void TheWarning_IsOne_AndNamesAtMostTenRules()
    {
        using (var store = Open(FirstKey))
            for (int i = 1; i <= 12; i++)
                store.Upsert(StoreRule($"r{i:00}", new SlackChannel { WebhookUrl = "https://slack.invalid/hook" }));

        var lines = new Lines();
        using var other = Open(SecondKey, lines);
        string said = Assert.Single(lines.Warnings);
        Assert.StartsWith("12 alert rule(s)", said, StringComparison.Ordinal);
        Assert.Contains("name of r10 and 2 more", said, StringComparison.Ordinal);
        Assert.DoesNotContain("r11", said, StringComparison.Ordinal);
    }

    // ── The dispatcher ────────────────────────────────────────────────────────

    [Theory]
    [InlineData("telegram", "botToken")]
    [InlineData("webhook", "Authorization, X-Team")]
    [InlineData("slack", "webhookUrl")]
    [InlineData("discord", "webhookUrl")]
    [InlineData("teams", "webhookUrl")]
    [InlineData("pagerduty", "routingKey")]
    [InlineData("httpflow", "TOKEN")]
    [InlineData("smtp", "password")]
    public async Task NothingIsSentToAChannelWhoseSecretCannotBeRead_TheLogSaysWhy_AndTheOthersAreSentTo(string type, string secrets)
    {
        string token = Protector(FirstKey).Protect("first");
        AlertChannel mute = type switch
        {
            "telegram"  => new TelegramChannel { BotToken = token, ChatId = "42" },
            "webhook"   => new WebhookChannel { Url = "https://hooks.invalid/mute", Headers = new() { ["Authorization"] = token, ["X-Plain"] = "p", ["X-Team"] = token } },
            "slack"     => new SlackChannel { WebhookUrl = token },
            "discord"   => new DiscordChannel { WebhookUrl = token },
            "teams"     => new TeamsChannel { WebhookUrl = token },
            "pagerduty" => new PagerDutyChannel { RoutingKey = token },
            "httpflow"  => new HttpFlowChannel { Steps = [new HttpFlowStep { Url = "https://flow.invalid/?t={{secret.TOKEN}}" }], Secrets = new() { ["TOKEN"] = token } },
            _           => Mail("u", token),
        };
        var (wire, mails, said) = await SendAsync(mute, new WebhookChannel { Url = "https://hooks.invalid/heard" });

        Assert.Equal("https://hooks.invalid/heard", Assert.Single(wire.Sent).Url);
        Assert.Equal(0, mails);
        string line = Assert.Single(said);
        Assert.Contains($"Nothing was sent to a {type} channel of rule name of r, whose secret cannot be read: {secrets}. ", line, StringComparison.Ordinal);
        Assert.DoesNotContain(AesGcmSecretProtector.Prefix, line, StringComparison.Ordinal);
    }

    /// <summary>A mail server that is given no user name is given no password: one that cannot be read stops nothing.</summary>
    [Fact]
    public async Task AnEmailWithoutAUserName_GoesOut_WhateverItsPassword()
    {
        var (_, mails, said) = await SendAsync(Mail(null, Protector(FirstKey).Protect("first")));
        Assert.Equal(1, mails);
        Assert.Empty(said);
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    private static object Telegram(string token, string chatId = "42") => new { type = "telegram", botToken = token, chatId };

    private static object Webhook(string value) =>
        new { type = "webhook", url = "https://hooks.invalid/x", headers = new Dictionary<string, string> { ["Authorization"] = value } };

    private static object[] EveryKind() =>
    [
        Telegram("bot"),
        new { type = "webhook", url = "https://hooks.invalid/x", headers = new Dictionary<string, string> { ["Authorization"] = "Bearer h1", ["X-Team"] = "h2" } },
        new { type = "slack", webhookUrl = "https://slack.invalid/hook" },
        new { type = "discord", webhookUrl = "https://discord.invalid/hook" },
        new { type = "teams", webhookUrl = "https://teams.invalid/hook" },
        new { type = "pagerduty", routingKey = "rk" },
        new { type = "httpflow", steps = new[] { new { url = "https://flow.invalid/?t={{secret.TOKEN}}" } }, secrets = new Dictionary<string, string> { ["TOKEN"] = "flow" } },
        new { type = "smtp", host = "mail.invalid", from = "a@example.invalid", to = "b@example.invalid", username = "u", password = "pw" },
    ];

    private static readonly string[] SecretsOfEveryKind =
        ["bot", "Bearer h1", "h2", "https://slack.invalid/hook", "https://discord.invalid/hook", "https://teams.invalid/hook", "rk", "flow", "pw"];

    private static string[] SecretsOf(AlertRule rule) => [.. rule.Channels.SelectMany(static channel => channel switch
    {
        TelegramChannel t  => (string[])[t.BotToken],
        WebhookChannel w   => [.. w.Headers!.Values],
        SlackChannel s     => [s.WebhookUrl],
        DiscordChannel d   => [d.WebhookUrl],
        TeamsChannel t     => [t.WebhookUrl],
        PagerDutyChannel p => [p.RoutingKey],
        HttpFlowChannel f  => [.. f.Secrets.Values],
        SmtpChannel m      => [m.Password!],
        _                  => throw new InvalidOperationException(channel.Type),
    })];

    /// <summary>A secret's value, or null for one that is still as the database has it.</summary>
    private static string? NullIfStored(string secret) => secret.StartsWith(AesGcmSecretProtector.Prefix, StringComparison.Ordinal) ? null : secret;

    private static object Rule(object channels, double threshold = 5, string? id = null) => new
    {
        id, name = "Every kind", enabled = false, source = "Log", filter = "@level = 'Error'", threshold, windowSeconds = 300, channels,
    };

    private static async Task<string> CreateAsync(HttpClient admin, object[] channels)
    {
        using var made = await admin.PostAsJsonAsync("/api/alerts", Rule(channels));
        Assert.Equal(HttpStatusCode.Created, made.StatusCode);
        return (await made.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString()!;
    }

    private static async Task<JsonElement> ChannelsAsync(HttpClient admin, string id) =>
        (await admin.GetFromJsonAsync<JsonElement>("/api/alerts/" + id)).GetProperty("channels");

    private static string[] Unreadable(JsonElement channel) =>
        channel.TryGetProperty("unreadableSecrets", out var names) ? [.. names.EnumerateArray().Select(static n => n.GetString()!)] : [];

    /// <summary>The channels of a rule's row as the database holds them.</summary>
    private string StoredChannels(string id)
    {
        using var conn = new SqliteConnection($"Data Source={Path.Combine(_dir, "Ameto.db")}");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT data FROM alert_rules WHERE id = @id";
        cmd.Parameters.AddWithValue("@id", id);
        using var row = JsonDocument.Parse(Assert.IsType<string>(cmd.ExecuteScalar()));
        return row.RootElement.GetProperty("Channels").GetRawText();
    }

    private static ISecretProtector Protector(string key) => new AesGcmSecretProtector(Convert.FromBase64String(key));

    private AlertRuleStore Open(string key, ILogger<AlertRuleStore>? log = null) => new(_dir, Protector(key), log ?? NullLogger<AlertRuleStore>.Instance);

    private static AlertRule StoreRule(params AlertChannel[] channels) => StoreRule("r", channels);
    private static AlertRule StoreRule(string id, params AlertChannel[] channels) =>
        new() { Id = id, Name = "name of " + id, Source = AlertSource.Log, Filter = "@l = 'Error'", Channels = channels };

    private static SmtpChannel Mail(string? username, string password) => new()
    {
        Host = "mail.invalid", From = "a@example.invalid", To = "b@example.invalid", Username = username, Password = password,
    };

    private static async Task<(Recorder Wire, int Mails, string[] Said)> SendAsync(params AlertChannel[] channels)
    {
        var wire  = new Recorder();
        var lines = new Lines();
        int mails = 0;
        var dispatcher = new AlertDispatcher(lines, wire) { SendMail = (_, _, _) => { Interlocked.Increment(ref mails); return Task.CompletedTask; } };
        await dispatcher.DispatchAsync(new AlertFiredEvent { Rule = StoreRule(channels), State = AlertState.Firing, Value = 9, At = DateTimeOffset.UtcNow });
        return (wire, mails, lines.Errors);
    }

    private sealed class Lines : ILogger<AlertRuleStore>, ILogger<AlertDispatcher>
    {
        private readonly ConcurrentQueue<(LogLevel Level, string Text)> _lines = new();

        public string[] Warnings => [.. _lines.Where(static l => l.Level == LogLevel.Warning).Select(static l => l.Text)];
        public string[] Errors   => [.. _lines.Where(static l => l.Level == LogLevel.Error).Select(static l => l.Text)];

        IDisposable? ILogger.BeginScope<TState>(TState state) => null;
        bool ILogger.IsEnabled(LogLevel logLevel) => true;
        void ILogger.Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            _lines.Enqueue((logLevel, formatter(state, exception)));
    }

    /// <summary>Answers every request 200 and keeps its address and its body.</summary>
    private sealed class Recorder : HttpMessageHandler
    {
        public readonly ConcurrentQueue<(string Url, string Body)> Sent = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Sent.Enqueue((request.RequestUri!.ToString(), request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct)));
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }

    /// <summary>A server over a directory the test keeps, with the master key it is started with; what its channels send is kept here.</summary>
    private sealed class KeyedServer(string dir, string? masterKey) : AmetoWebAppFactory, ILoggerProvider, ILogger
    {
        private readonly ConcurrentQueue<string> _warnings = new();

        public Recorder Wire { get; } = new();

        public string[] AllWarnings => [.. _warnings];

        /// <summary>What was warned of the channels' secrets since the start.</summary>
        public string[] Warnings => [.. _warnings.Where(static w => w.Contains("have a channel whose secret cannot be read", StringComparison.Ordinal))];

        /// <summary>A rule as the server has read it, its secrets as they are in memory.</summary>
        public AlertRule Stored(string id) => Services.GetRequiredService<AlertRuleStore>().GetById(id)!;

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
                services.AddSingleton(_ => new AlertDispatcher(NullLogger<AlertDispatcher>.Instance, Wire));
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
