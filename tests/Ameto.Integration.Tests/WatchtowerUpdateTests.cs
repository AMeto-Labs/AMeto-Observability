using System.Net;
using System.Text;
using Ameto.Core;
using Ameto.Server.Updates;
using Ameto.Testing;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

namespace Ameto.Integration.Tests;

/// <summary>
/// Settings → Updates in Docker: the click handed to a Watchtower, and what the admin is told when
/// the container was not replaced. The Watchtower here is a stub with the answers its 1.26.0 gives.
/// </summary>
public sealed class WatchtowerUpdateTests
{
    private const string Token = "token-for-tests";
    private static readonly DateTimeOffset Accepted = new(2026, 12, 25, 10, 0, 0, TimeSpan.Zero);

    // ── What is asked ─────────────────────────────────────────────────────────

    [Fact]
    public async Task The_update_is_asked_for_in_the_background_with_the_token()
    {
        using var stub = new StubWatchtower { History = _ => Entry("\"scanned\":1") };
        await Run(stub);

        var (method, uri, authorization) = stub.Requests[1];
        Assert.Equal(HttpMethod.Post, method);
        // Not a request that waits: its caller is the container Watchtower is about to stop.
        Assert.Equal("http://watchtower:8080/v1/update?async=true", uri);
        Assert.Equal($"Bearer {Token}", authorization);
    }

    [Fact]
    public async Task The_outcome_is_read_from_the_moment_Watchtower_took_the_request_by_its_own_clock()
    {
        using var stub = new StubWatchtower { History = _ => Entry("\"scanned\":1") };
        await Run(stub);

        Assert.Equal("http://watchtower:8080/v1/history?since=2026-12-25T10:00:00Z", stub.Requests[2].Uri);
        Assert.Equal($"Bearer {Token}", stub.Requests[2].Authorization);
    }

    [Fact]
    public async Task With_the_history_off_no_update_is_asked_for()
    {
        // Its outcome could not be read: the page would wait to the deadline for nothing.
        using var stub = new StubWatchtower { ProbeStatus = HttpStatusCode.NotFound };

        Assert.Contains("WATCHTOWER_HTTP_API_ENDPOINTS", await Run(stub), StringComparison.Ordinal);
        Assert.Equal("http://watchtower:8080/v1/history?limit=1", Assert.Single(stub.Requests).Uri);
    }

    [Fact]
    public void The_token_goes_through_no_proxy_and_follows_no_redirect()
    {
        using var handler = WatchtowerUpdater.CreateHandler();

        Assert.False(handler.UseProxy);
        Assert.False(handler.AllowAutoRedirect);
    }

    [Theory]
    [InlineData("http://watchtower:8080/")]
    [InlineData("  http://watchtower:8080  ")]
    public async Task The_address_may_be_written_with_a_slash_or_spaces(string url)
    {
        using var stub = new StubWatchtower { History = _ => Entry("\"scanned\":1") };
        await Run(stub, url);

        Assert.Equal("http://watchtower:8080/v1/update?async=true", stub.Requests[1].Uri);
    }

    // ── What is said when the container stayed ────────────────────────────────

    [Theory]
    [InlineData("\"scanned\":1,\"updated\":0,\"failed\":0,\"skipped\":0", "found no newer image")]
    [InlineData("\"scanned\":0,\"updated\":0", "watches no container")]
    [InlineData("\"scanned\":2,\"updated\":1", "updated other containers, not this one")]
    // An image that could not be checked or pulled: Watchtower leaves the container out of "scanned".
    [InlineData("\"scanned\":0,\"skipped\":1", "could not check or pull the image")]
    [InlineData("\"scanned\":1,\"skipped\":1", "could not check or pull the image")]
    [InlineData("\"scanned\":1,\"stale\":1", "monitor only")]
    [InlineData("\"scanned\":1,\"failed\":1,\"containers\":[{\"name\":\"ameto\",\"state\":\"Failed\",\"error\":\"port is taken\"}]", "could not update ameto: port is taken")]
    // Another container's failure is said of that container.
    [InlineData("\"scanned\":2,\"failed\":1,\"containers\":[{\"name\":\"db\",\"state\":\"Failed\",\"error\":\"port is taken\"}]", "could not update db: port is taken")]
    [InlineData("\"scanned\":1,\"failed\":1", "could not finish the update")]
    [InlineData("\"scanned\":0,\"scan_failed\":true", "could not finish the update")]
    public async Task A_finished_scan_that_left_the_container_is_put_in_words(string entry, string expected)
    {
        using var stub = new StubWatchtower { History = _ => Entry(entry) };

        Assert.Contains(expected, await Run(stub), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized,    "refused the token")]
    [InlineData(HttpStatusCode.NotFound,        "WATCHTOWER_HTTP_API_ENDPOINTS")]
    [InlineData(HttpStatusCode.TooManyRequests, "busy with another update")]
    [InlineData(HttpStatusCode.BadGateway,      "answered 502")]
    public async Task A_refused_request_says_why_and_asks_nothing_more(HttpStatusCode status, string expected)
    {
        using var stub = new StubWatchtower { UpdateStatus = status };

        Assert.Contains(expected, await Run(stub), StringComparison.Ordinal);
        Assert.Equal(2, stub.Requests.Count);   // the probe and the update
    }

    [Fact]
    public async Task A_Watchtower_that_is_not_there_is_named_by_its_address_and_the_token_is_not()
    {
        using var stub = new StubWatchtower { Unreachable = true };

        string reason = await Run(stub);

        Assert.Contains("http://watchtower:8080", reason, StringComparison.Ordinal);
        Assert.DoesNotContain(Token, reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_history_that_does_not_say_yet_is_asked_again()
    {
        using var stub = new StubWatchtower
        {
            History = n => n switch
            {
                0 => Json("{\"entries\":[],\"count\":0}"),
                1 => new HttpResponseMessage(HttpStatusCode.InternalServerError),
                2 => Json("not json"),
                _ => Entry("\"scanned\":1"),
            },
        };

        Assert.Equal(WatchtowerUpdater.NoNewerImage, await Run(stub));
        Assert.Equal(6, stub.Requests.Count);   // the probe, the update and four reads
    }

    [Fact]
    public async Task A_history_that_never_says_ends_at_the_deadline()
    {
        using var stub = new StubWatchtower { History = _ => new HttpResponseMessage(HttpStatusCode.InternalServerError) };

        Assert.Contains("was not replaced", await Run(stub), StringComparison.Ordinal);
        Assert.Equal(222, stub.Requests.Count);   // the probe, the update and eleven minutes of reads every three seconds
    }

    // ── Settings ──────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("",                       "",    false)]
    [InlineData("",                       Token, false)]
    [InlineData("http://watchtower:8080", "",    true)]
    [InlineData("http://watchtower:8080", "  ",  true)]
    [InlineData("watchtower:8080",        Token, true)]
    [InlineData("ftp://watchtower",       Token, true)]
    [InlineData(null,                     null,  false)]   // "WatchtowerUrl: ~" in YAML
    [InlineData("http://watchtower:8080", null,  true)]
    public void Settings_that_cannot_work_leave_it_off_and_only_a_mistake_is_reported(string? url, string? token, bool reported)
    {
        using var stub    = new StubWatchtower();
        using var updater = Updater(stub, new ManualTimeProvider(), url!, token!);

        Assert.False(updater.Configured);
        Assert.Equal(reported, updater.ConfigurationProblem is not null);
    }

    // ── The checker: phases ───────────────────────────────────────────────────

    [Fact]
    public async Task A_click_goes_through_Installing_to_Failed_with_the_reason_and_can_be_repeated()
    {
        using var stub    = new StubWatchtower { ProbeStatus = HttpStatusCode.Unauthorized };
        using var updater = Updater(stub, TimeProvider.System);
        using var life    = new Lifetime();
        using var checker = Checker(updater, life);

        for (int click = 1; click <= 2; click++)
        {
            Assert.True(checker.TryInstall().Ok);
            await checker.ContainerUpdate.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(UpdatePhase.Failed, checker.Phase);
            Assert.Contains("refused the token", checker.DownloadError, StringComparison.Ordinal);
            Assert.Equal(click, stub.Requests.Count);
        }
    }

    [Fact]
    public async Task A_second_click_while_an_update_runs_asks_Watchtower_nothing()
    {
        using var stub    = new StubWatchtower { Hold = new TaskCompletionSource() };
        using var updater = Updater(stub, TimeProvider.System);
        using var life    = new Lifetime();
        using var checker = Checker(updater, life);

        Assert.True(checker.TryInstall().Ok);
        await Until(() => stub.Requests.Count == 1);
        var running = checker.ContainerUpdate;
        Assert.True(checker.TryInstall().Ok);

        Assert.Equal(UpdatePhase.Installing, checker.Phase);
        Assert.Same(running, checker.ContainerUpdate);   // no second one was started
        Assert.Single(stub.Requests);
        life.StopApplication();
    }

    [Fact]
    public async Task A_server_that_is_told_to_stop_reports_no_failure()
    {
        using var stub    = new StubWatchtower { Hold = new TaskCompletionSource() };
        using var updater = Updater(stub, TimeProvider.System);
        using var life    = new Lifetime();
        using var checker = Checker(updater, life);

        checker.TryInstall();
        await Until(() => stub.Requests.Count == 1);
        life.StopApplication();
        await checker.ContainerUpdate.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(UpdatePhase.Installing, checker.Phase);
        Assert.Null(checker.DownloadError);
    }

    [Fact]
    public void Without_a_newer_release_nothing_is_asked()
    {
        using var stub    = new StubWatchtower();
        using var updater = Updater(stub, TimeProvider.System);
        using var life    = new Lifetime();
        using var checker = Checker(updater, life, latest: "v1.0.7.161");

        Assert.False(checker.TryInstall().Ok);
        Assert.Empty(stub.Requests);
        Assert.Equal(UpdatePhase.Idle, checker.Phase);
    }

    [Fact]
    public void Outside_a_container_the_settings_change_nothing()
    {
        using var stub    = new StubWatchtower();
        using var updater = Updater(stub, TimeProvider.System);
        using var life    = new Lifetime();
        using var checker = Checker(updater, life, inContainer: false);

        Assert.False(checker.CanUpdateContainer);
        Assert.False(checker.TryInstall().Ok);   // no installer was downloaded
        Assert.Empty(stub.Requests);
    }

    // ── helpers ───────────────────────────────────────────────────────────────

    private static WatchtowerUpdater Updater(
        StubWatchtower stub, TimeProvider time, string url = "http://watchtower:8080", string token = Token) =>
        new(new ServerOptions { Updates = new UpdatesOptions { WatchtowerUrl = url, WatchtowerToken = token } },
            NullLogger.Instance, time, stub);

    private static UpdateChecker Checker(
        WatchtowerUpdater updater, IHostApplicationLifetime life, bool inContainer = true, string latest = "v1.0.7.162") =>
        new(new ServerOptions(), life, updater, NullLogger<UpdateChecker>.Instance)
        {
            InContainer    = inContainer,
            RunningVersion = "1.0.7.161",
            Latest         = new LatestRelease(latest, "", null, []),
        };

    /// <summary>One update against the stub, its clock pushed on until the updater has its answer.</summary>
    private static async Task<string> Run(StubWatchtower stub, string url = "http://watchtower:8080")
    {
        var time = new ManualTimeProvider();
        using var updater = Updater(stub, time, url);
        var update = updater.UpdateAsync(CancellationToken.None);

        long limit = Environment.TickCount64 + 30_000;
        while (!update.IsCompleted)
        {
            Assert.True(Environment.TickCount64 < limit, "the update never ended");
            if (time.ActiveTimers > 0) time.Advance(WatchtowerUpdater.PollInterval);
            await Task.Yield();
        }
        return await update;
    }

    private static async Task Until(Func<bool> condition)
    {
        long limit = Environment.TickCount64 + 10_000;
        while (!condition())
        {
            Assert.True(Environment.TickCount64 < limit, "timed out");
            await Task.Delay(5);
        }
    }

    private static HttpResponseMessage Json(string body) =>
        new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage Entry(string fields) =>
        Json($"{{\"entries\":[{{\"timestamp\":\"2026-12-25T10:00:07Z\",{fields}}}],\"count\":1}}");

    private sealed class StubWatchtower : HttpMessageHandler
    {
        private int _reads;

        public HttpStatusCode UpdateStatus { get; init; } = HttpStatusCode.Accepted;
        public bool Unreachable { get; init; }
        /// <summary>The answer to the read of the history that comes before the update.</summary>
        public HttpStatusCode ProbeStatus { get; init; } = HttpStatusCode.OK;
        /// <summary>The answer to the n-th read of the history after the update, counted from zero.</summary>
        public Func<int, HttpResponseMessage> History { get; init; } = _ => Json("{\"entries\":[]}");
        /// <summary>Set, it keeps the first request unanswered until it is cancelled.</summary>
        public TaskCompletionSource? Hold { get; init; }

        public List<(HttpMethod Method, string Uri, string? Authorization)> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add((request.Method, request.RequestUri!.AbsoluteUri, request.Headers.Authorization?.ToString()));
            if (Unreachable) throw new HttpRequestException("Name or service not known");
            if (Hold is not null) await Hold.Task.WaitAsync(ct);
            if (request.RequestUri.Query == "?limit=1") return new HttpResponseMessage(ProbeStatus);
            if (request.RequestUri.AbsolutePath != "/v1/update") return History(_reads++);

            var response = new HttpResponseMessage(UpdateStatus);
            response.Headers.Date = Accepted;
            return response;
        }
    }

    private sealed class Lifetime : IHostApplicationLifetime, IDisposable
    {
        private readonly CancellationTokenSource _stopping = new();
        public CancellationToken ApplicationStarted  => CancellationToken.None;
        public CancellationToken ApplicationStopping => _stopping.Token;
        public CancellationToken ApplicationStopped  => CancellationToken.None;
        public void StopApplication() => _stopping.Cancel();
        public void Dispose() => _stopping.Dispose();
    }
}
