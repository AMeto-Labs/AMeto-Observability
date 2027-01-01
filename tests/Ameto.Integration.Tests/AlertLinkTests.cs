using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Ameto.Alerts;
using Ameto.Core;
using EventId = Microsoft.Extensions.Logging.EventId;
using LogLevel = Microsoft.Extensions.Logging.LogLevel;

namespace Ameto.Integration.Tests;

/// <summary>
/// THE LINK OF A NOTIFICATION. It leads from a rule that counts traces to the Traces page with the same search, over the window
/// that was counted, and is written as each channel reads one. There is none where the server was not told at what address people
/// open it. That the page reads it back as the same search is held by the table that both sides read
/// (<see cref="AlertFromTracesMatchTests"/>).
/// </summary>
public sealed class AlertLinkTests
{
    private static readonly DateTimeOffset At = new(2027, 1, 1, 7, 15, 30, 250, TimeSpan.Zero);

    /// <summary>Everything in the name that means something in an address, in Slack or in markdown is in its code.</summary>
    private static readonly AlertTraceSearch Search = new()
    {
        Service = "checkout", Name = "GET /pay?a=1&b=(x)*_|>", Status = "Error", MinDurationMs = 200, MaxDurationMs = 500.5, HttpStatus = "5xx",
    };

    private const string Link = "https://logs.example.com/ameto/traces?svc=checkout&name=GET%20%2Fpay%3Fa%3D1%26b%3D%28x%29%2A_%7C%3E&status=Error"
                              + "&min=200&max=500.5&http=5xx&range=custom&cfrom=2027-01-01T07:10:30Z&cto=2027-01-01T07:15:31Z";

    private static AlertRule Rule(AlertTraceSearch? search, string? template = null, string name = "r") => new()
    {
        Id = "r", Name = name, Source = AlertSource.Trace, TraceSearch = search, Filter = search?.NearQuery() ?? "{ status = error }",
        Measure = new AlertMeasure(), Threshold = 10, Window = TimeSpan.FromMinutes(5), Template = template,
        Channels =
        [
            new TelegramChannel  { BotToken = "t", ChatId = "1" },
            new SlackChannel     { WebhookUrl = "https://slack.invalid/hook" },
            new DiscordChannel   { WebhookUrl = "https://discord.invalid/hook" },
            new TeamsChannel     { WebhookUrl = "https://teams.invalid/hook" },
            new PagerDutyChannel { RoutingKey = "rk" },
            new WebhookChannel   { Url = "https://hooks.invalid/x" },
            new HttpFlowChannel  { Steps = [new HttpFlowStep { Method = "POST", Url = "https://flow.invalid/x", BodyType = "json", Body = "{\"link\":\"{{alert.link}}\"}" }] },
            new SmtpChannel      { Host = "mail.invalid", Port = 25, UseSsl = false, From = "ameto@example.invalid", To = "ops@example.invalid" },
        ],
    };

    /// <summary>What each channel gets of one notification: its text, and the link where it has a place of its own.</summary>
    private sealed record Got(string Telegram, string Slack, string Discord, string Teams, string Mail, string? PagerDuty, string? Webhook, string WebhookText, string Flow);

    private static async Task<Got> SendAsync(AlertRule rule, string? publicUrl = "https://logs.example.com/ameto", AlertState state = AlertState.Firing, bool isTest = false)
    {
        var    wire = new Recorder();
        string mail = "";
        var dispatcher = new AlertDispatcher(NullLogger<AlertDispatcher>.Instance, wire)
        {
            PublicUrl = publicUrl,
            SendMail  = (_, message, _) => { mail = message.Body; return Task.CompletedTask; },
        };
        await dispatcher.DispatchAsync(new AlertFiredEvent { Rule = rule, State = state, Value = 12, At = At, IsTest = isTest });
        JsonElement Of(string host) => Assert.Single(wire.Sent, s => s.Host == host).Body;

        var pagerDuty = Of("events.pagerduty.com");
        return new Got(
            Of("api.telegram.org").GetProperty("text").GetString()!,
            Of("slack.invalid").GetProperty("attachments")[0].GetProperty("text").GetString()!,
            Of("discord.invalid").GetProperty("embeds")[0].GetProperty("description").GetString()!,
            Of("teams.invalid").GetProperty("text").GetString()!,
            mail,
            pagerDuty.TryGetProperty("links", out var links) ? $"{links[0].GetProperty("href")} {links[0].GetProperty("text")} of {links.GetArrayLength()}" : null,
            Of("hooks.invalid").GetProperty("link").GetString(),
            Of("hooks.invalid").GetProperty("message").GetString()!,
            Of("flow.invalid").GetProperty("link").GetString()!);
    }

    private static string LastLine(string text) => text.ReplaceLineEndings("\n").TrimEnd().Split('\n')[^1];

    [Theory]
    [InlineData(AlertState.Firing, false)]
    [InlineData(AlertState.Firing, true)]
    [InlineData(AlertState.Ok,     false)]
    public async Task Each_channel_gets_it_as_it_reads_one(AlertState state, bool isTest)
    {
        var got = await SendAsync(Rule(Search), state: state, isTest: isTest);

        foreach (string plain in new[] { got.Telegram, got.Mail, got.WebhookText }) Assert.Equal("Open in Traces: " + Link, LastLine(plain));
        Assert.Equal($"<{Link.Replace("&", "&amp;")}|Open in Traces>", LastLine(got.Slack));
        Assert.Equal($"[Open in Traces]({Link})", LastLine(got.Discord));
        Assert.Equal($"[Open in Traces]({Link})", LastLine(got.Teams));
        Assert.Equal(Link, got.Webhook);
        Assert.Equal(Link, got.Flow);
        // Of an incident that is closed PagerDuty is told that and no more.
        Assert.Equal(state == AlertState.Ok ? null : Link + " Open in Traces of 1", got.PagerDuty);
    }

    /// <summary>An address has times and numbers one way, and a host writes them as its language does.</summary>
    [Fact]
    public void It_is_the_same_whatever_the_language_of_the_host()
    {
        var own  = CultureInfo.CurrentCulture;
        var host = (CultureInfo)CultureInfo.InvariantCulture.Clone();
        host.NumberFormat.NumberDecimalSeparator = ",";
        host.DateTimeFormat.TimeSeparator        = ".";
        try
        {
            CultureInfo.CurrentCulture = host;
            Assert.Equal("500,5 07.15", $"{500.5} {At:HH:mm}");
            Assert.Equal(Link, Search.LinkOn("https://logs.example.com/ameto", At - TimeSpan.FromMinutes(5), At));
        }
        finally { CultureInfo.CurrentCulture = own; }
    }

    public static TheoryData<AlertTraceSearch?, string?> WithoutOne => new()
    {
        { Search, null },                                // the server does not know its address
        { null,   "https://logs.example.com/ameto" },    // the rule measures spans
    };

    [Theory]
    [MemberData(nameof(WithoutOne))]
    public async Task There_is_none_without_an_address_or_for_a_rule_of_another_kind(AlertTraceSearch? search, string? publicUrl)
    {
        var got = await SendAsync(Rule(search), publicUrl);

        foreach (string text in new[] { got.Telegram, got.Slack, got.Discord, got.Teams, got.Mail, got.WebhookText })
        {
            Assert.StartsWith("at 2027-01-01 07:15:30 UTC", LastLine(text));
            Assert.DoesNotContain("Open in Traces", text);
        }
        Assert.Equal((null, null, ""), (got.PagerDuty, got.Webhook, got.Flow));
    }

    /// <summary>In a template of one's own it stands where its placeholder does, and is nothing where there is none to put. Any other rule's text stays as it was written.</summary>
    [Fact]
    public async Task A_template_has_it_where_it_is_asked_for()
    {
        const string Template = "{{value}} traces: {{link}}!";
        var got = await SendAsync(Rule(Search, Template));
        Assert.Equal($"12 traces: {Link}!", got.Telegram);
        Assert.Equal($"12 traces: <{Link.Replace("&", "&amp;")}|Open in Traces>!", got.Slack);
        Assert.Equal($"12 traces: [Open in Traces]({Link})!", got.Discord);

        Assert.Equal("12 traces: !", (await SendAsync(Rule(Search, Template), publicUrl: null)).Telegram);
        Assert.Equal("12 traces: {{link}}!", (await SendAsync(Rule(null, Template))).Telegram);
        Assert.Equal("12", (await SendAsync(Rule(Search, "{{value}}"))).Telegram);
    }

    /// <summary>
    /// Telegram and Discord refuse a text of more than 4 096 characters whole. So one that would be too long with a link goes out
    /// without it, and what has a place of its own for a link has it all the same.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task It_is_left_out_of_a_text_that_it_would_make_too_long(bool isOwnTemplate)
    {
        string? template = isOwnTemplate ? "{{name}} {{link}}" : null;
        int others = isOwnTemplate ? " ".Length : (await SendAsync(Rule(Search, name: ""), publicUrl: null)).Telegram.Length;
        int room   = AlertDispatcher.LongestWithLink - others - Link.Length;

        var fits = await SendAsync(Rule(Search, template, name: new string('n', room)));
        Assert.Contains(Link, fits.Telegram);
        Assert.InRange(fits.Telegram.Length, AlertDispatcher.LongestWithLink - 10, 4096);

        var tooLong = await SendAsync(Rule(Search, template, name: new string('n', room + 1)));
        Assert.DoesNotContain("logs.example.com", tooLong.Telegram + tooLong.Slack + tooLong.Discord);
        Assert.StartsWith(isOwnTemplate ? "nnn" : "🟠 FIRING — nnn", tooLong.Telegram);
        Assert.Equal((Link, Link), (tooLong.Webhook, tooLong.Flow));
    }

    /// <summary>A template that asks for it twice gets both, or neither.</summary>
    [Fact]
    public async Task Each_place_for_it_is_counted_in_the_length()
    {
        const string Template = "{{name}} {{link}} {{link}}";
        string longest = new('n', AlertDispatcher.LongestWithLink - 2 * (1 + Link.Length));
        Assert.Equal($"{longest} {Link} {Link}", (await SendAsync(Rule(Search, Template, longest))).Telegram);
        Assert.Equal($"{longest}n  ", (await SendAsync(Rule(Search, Template, longest + "n"))).Telegram);
    }

    /// <summary>The words of a search are those of the list of rules (<c>searchWords</c> of the client).</summary>
    [Fact]
    public void The_words_of_the_search_are_those_of_the_list_of_rules()
    {
        static string Words(AlertTraceSearch search) => search.Tidied().Words;

        Assert.Equal("", Words(new()));
        Assert.Equal("“pay” · checkout · Error · 200–1500.5 ms · 5xx",
            Words(new() { Service = "checkout", Name = "pay", Status = "error", MinDurationMs = 200, MaxDurationMs = 1500.5, HttpStatus = "5XX" }));
        Assert.Equal("OK · ≥ 0 ms", Words(new() { Status = "ok", MinDurationMs = 0 }));
        Assert.Equal("Unset · ≤ 30 ms · 404", Words(new() { Status = "Unset", MaxDurationMs = 30, HttpStatus = "404" }));
    }

    /// <summary>
    /// The words of the search stand beside it, and are words in every channel: a service is called what whoever sends its traces
    /// calls it.
    /// </summary>
    [Fact]
    public async Task The_words_of_the_search_are_no_markup()
    {
        var got = await SendAsync(Rule(new AlertTraceSearch { Service = "<!channel>", Name = "pay_*_&" }));
        static string Words(string text) => Assert.Single(text.ReplaceLineEndings("\n").Split('\n'), static line => line.StartsWith("traces: ", StringComparison.Ordinal));

        foreach (string plain in new[] { got.Telegram, got.Mail, got.WebhookText }) Assert.Equal("traces: “pay_*_&” · <!channel>", Words(plain));
        Assert.Equal("traces: “pay_*_&amp;” · &lt;!channel&gt;", Words(got.Slack));
        Assert.Equal(@"traces: “pay\_\*\_&” · \<!channel\>", Words(got.Discord));
        Assert.Equal(@"traces: “pay\_\*\_&amp;” · &lt;!channel&gt;", Words(got.Teams));
    }

    // ── The address ──────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("https://logs.example.com",              "https://logs.example.com")]
    [InlineData(" https://logs.example.com/ \r",         "https://logs.example.com")]
    [InlineData("http://10.0.0.5:5341",                  "http://10.0.0.5:5341")]
    [InlineData("HTTPS://Logs.Example.com:443/ameto//",  "https://logs.example.com/ameto")]
    [InlineData("http://[fd00::7]:5341/a/b",             "http://[fd00::7]:5341/a/b")]
    [InlineData(null,                                    null)]
    [InlineData("",                                      null)]
    [InlineData("  ",                                    null)]
    [InlineData("logs.example.com",                      null)]
    [InlineData("logs.example.com:5341",                 null)]
    [InlineData("/ameto",                                null)]
    [InlineData("https://",                              null)]
    [InlineData("ftp://logs.example.com",                null)]
    [InlineData("javascript:alert(1)",                   null)]
    [InlineData("https://me:secret@logs.example.com",    null)]
    [InlineData("https://logs.example.com/?a=1",         null)]
    [InlineData("https://logs.example.com/#/traces",     null)]
    public void An_address_is_whole_and_of_the_web(string? setting, string? address) => Assert.Equal(address, PublicAddress.Read(setting));

    /// <summary>
    /// What is no address costs the links and nothing else: the server runs, and says at startup what it was given, but for
    /// one that may have a password in it.
    /// </summary>
    [Theory]
    [InlineData("https://logs.example.com/",          "https://logs.example.com", null)]
    [InlineData("logs.example.com",                   null,                       "it is ignored: \"logs.example.com\".")]
    [InlineData("https://me:secret@logs.example.com", null,                       "it is ignored.")]
    [InlineData(" ",                                  null,                       null)]
    public async Task The_server_reads_it_from_its_settings(string setting, string? address, string? warning)
    {
        await using var factory = new AddressedFactory(setting);
        using var client = factory.CreateClient();
        Assert.Equal(address, factory.Services.GetRequiredService<AlertDispatcher>().PublicUrl);

        var said = factory.Said();
        if (warning is null) Assert.Empty(said);
        else                 Assert.Contains(warning, Assert.Single(said), StringComparison.Ordinal);
    }

    private sealed class AddressedFactory(string publicUrl) : AmetoWebAppFactory
    {
        private readonly StartupLog _log = new();

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.UseSetting("Ameto:PublicUrl", publicUrl);
            builder.ConfigureServices(services => services.AddSingleton<ILoggerProvider>(_log));
        }

        /// <summary>The startup warnings about the address, once the last of the startup lines is there.</summary>
        public List<string> Said()
        {
            Assert.True(SpinWait.SpinUntil(() => _log.Lines.Any(static l => l.Text.StartsWith("Listening on:", StringComparison.Ordinal)),
                TimeSpan.FromSeconds(30)), "The startup lines were not written.");
            return [.. _log.Lines.Where(static l => l.Level == LogLevel.Warning && l.Text.Contains("PublicUrl", StringComparison.Ordinal)).Select(static l => l.Text)];
        }
    }

    private sealed class StartupLog : ILoggerProvider, ILogger
    {
        public ConcurrentQueue<(LogLevel Level, string Text)> Lines { get; } = new();

        public ILogger CreateLogger(string categoryName) => this;
        public void Dispose() { }
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Lines.Enqueue((logLevel, formatter(state, exception)));
    }

    private sealed class Recorder : HttpMessageHandler
    {
        public readonly ConcurrentQueue<(string Host, JsonElement Body)> Sent = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            string body = request.Content is null ? "{}" : await request.Content.ReadAsStringAsync(ct);
            Sent.Enqueue((request.RequestUri!.Host, JsonDocument.Parse(body).RootElement.Clone()));
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }
}
