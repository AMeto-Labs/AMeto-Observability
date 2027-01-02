using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using Ameto.Core;
using Ameto.Server.Updates;
using Ameto.Testing;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

namespace Ameto.Integration.Tests;

/// <summary>
/// The download half of the Windows and Linux self-update, over links that are slow, silent or
/// broken. A stub plays GitHub and the clock moves by hand, so minutes of waiting cost none.
/// </summary>
public sealed class ReleaseDownloadTests : IDisposable
{
    private static readonly byte[] Body = RandomNumberGenerator.GetBytes(200_000);

    private readonly ManualTimeProvider _clock = new();
    private readonly Lifetime _life = new();
    private readonly StubGitHub _github = new();
    private readonly WatchtowerUpdater _watchtower = new(new ServerOptions(), NullLogger<WatchtowerUpdater>.Instance);
    private readonly UpdateChecker _checker;
    private Func<Process?> _setup = static () => throw new InvalidOperationException("no setup in this test");
    private readonly ReleaseAsset _file = new($"ameto-test-{Guid.NewGuid():N}.tar.gz", "https://github.test/file");
    private readonly ReleaseAsset _sums = new("SHA256SUMS.txt", "https://github.test/sums");

    private string SavedAt => Path.Combine(Path.GetTempPath(), _file.Name);

    public ReleaseDownloadTests()
    {
        _github.Sums = _ => Task.FromResult(Text($"{Convert.ToHexStringLower(SHA256.HashData(Body))}  {_file.Name}\n"));
        _checker = new UpdateChecker(new ServerOptions(), _life, _watchtower, NullLogger<UpdateChecker>.Instance)
        {
            Clock     = _clock,
            Downloads = new ReleaseDownloader(_github, _clock, NullLogger.Instance),
            StartSetup     = _ => _setup(),
            RunningVersion = "1.0.7.161",
        };
    }

    public void Dispose()
    {
        _checker.Dispose();
        _watchtower.Dispose();
        _life.Dispose();
        File.Delete(SavedAt);
    }

    /// <summary>What was verified is what is run: while it is held open nobody writes to it, moves it or deletes it. Windows alone holds a file so.</summary>
    [WindowsFact]
    public void A_verified_file_cannot_be_changed_while_it_is_open()
    {
        File.WriteAllBytes(SavedAt, Body);
        Assert.Null(UpdateChecker.OpenVerified(SavedAt, Convert.ToHexString(SHA256.HashData("other"u8))));
        using (var held = UpdateChecker.OpenVerified(SavedAt, Convert.ToHexString(SHA256.HashData(Body))))
        {
            Assert.NotNull(held);
            Assert.Throws<IOException>(() => new FileStream(SavedAt, FileMode.Open, FileAccess.Write, FileShare.ReadWrite).Dispose());
            Assert.Throws<IOException>(() => File.Move(SavedAt, SavedAt + ".moved"));
            Assert.Throws<IOException>(() => File.Delete(SavedAt));
            Assert.Equal(Body, File.ReadAllBytes(SavedAt));
        }
        new FileStream(SavedAt, FileMode.Open, FileAccess.Write, FileShare.ReadWrite).Dispose();
    }

    private sealed class WindowsFactAttribute : FactAttribute
    {
        public WindowsFactAttribute()
        {
            if (!OperatingSystem.IsWindows()) Skip = "a file is held closed to others, and setup.exe runs, on Windows alone";
        }
    }

    private sealed class WindowsTheoryAttribute : TheoryAttribute
    {
        public WindowsTheoryAttribute()
        {
            if (!OperatingSystem.IsWindows()) Skip = "setup.exe runs on Windows alone";
        }
    }

    [Fact]
    public async Task Headers_that_take_longer_than_thirty_seconds_are_waited_for()
    {
        // The client's own timeout is real time and cuts through any token: it has to be off, for
        // the checker as it is made in production too.
        using var made = new UpdateChecker(new ServerOptions(), _life, _watchtower, NullLogger<UpdateChecker>.Instance);
        Assert.Equal(Timeout.InfiniteTimeSpan, made.Downloads.ClientTimeout);

        var headers = new Gate();
        _github.File = async ct => { await headers.WaitAsync(ct); return Bytes(new MemoryStream(Body)); };
        var download = Start();

        await headers.Reached();
        _clock.Advance(TimeSpan.FromSeconds(110));
        Assert.False(download.IsCompleted);
        headers.Open();
        await Ended(download);

        Assert.Equal(UpdatePhase.Ready, _checker.Phase);
        Assert.Equal(Body, await File.ReadAllBytesAsync(SavedAt));
        Assert.Equal(1, _github.FileRequests);
    }

    [Fact]
    public async Task The_checksums_may_take_as_long()
    {
        var headers = new Gate();
        var answer  = _github.Sums;
        _github.Sums = async ct => { await headers.WaitAsync(ct); return await answer(ct); };
        var download = Start();

        await headers.Reached();
        _clock.Advance(TimeSpan.FromSeconds(110));
        headers.Open();
        await Ended(download);

        Assert.Equal(UpdatePhase.Ready, _checker.Phase);
    }

    [Fact]
    public async Task A_slow_download_goes_on_as_long_as_something_comes()
    {
        // Four reads, 110 seconds apart: longer in all than the silence that ends a download.
        var chunks = Enumerable.Range(0, 4).Select(_ => new Gate()).ToArray();
        _github.File = _ => Task.FromResult(Bytes(new ScriptedStream(async (i, buf, ct) =>
        {
            if (i == chunks.Length) return 0;
            await chunks[i].WaitAsync(ct);
            Body.AsSpan(i * 50_000, 50_000).CopyTo(buf.Span);
            return 50_000;
        })));
        var download = Start();

        for (int i = 0; i < chunks.Length; i++)
        {
            await chunks[i].Reached();
            Assert.Equal(i * 50_000, _checker.DownloadedBytes);
            Assert.Equal(Body.Length, _checker.DownloadTotalBytes);
            _clock.Advance(TimeSpan.FromSeconds(110));
            chunks[i].Open();
        }
        await Ended(download);

        Assert.Equal(UpdatePhase.Ready, _checker.Phase);
        Assert.Equal(1, _github.FileRequests);
    }

    [Fact]
    public async Task A_download_that_falls_silent_is_started_anew()
    {
        var silent = new Gate();
        _github.File = async ct =>
        {
            if (_github.FileRequests == 1) await silent.WaitAsync(ct);
            return Bytes(new MemoryStream(Body));
        };
        var download = Start();

        await silent.Reached();
        _clock.Advance(ReleaseDownloader.StallLimit);
        await PassPause(0, timers: 2);   // the silence has run out, and its timer is gone
        await Ended(download);

        Assert.Equal(UpdatePhase.Ready, _checker.Phase);
        Assert.Equal(2, _github.FileRequests);
    }

    [Fact]
    public async Task A_download_that_breaks_half_way_is_started_anew_and_counted_anew()
    {
        _github.File = _ => Task.FromResult(Bytes(_github.FileRequests == 1 ? BrokenHalfWay() : new MemoryStream(Body)));
        var download = Start();

        await PassPause(0);
        await Ended(download);

        Assert.Equal(UpdatePhase.Ready, _checker.Phase);
        Assert.Equal(Body, await File.ReadAllBytesAsync(SavedAt));
        Assert.Equal(Body.Length, _checker.DownloadedBytes);
    }

    [Fact]
    public async Task A_link_that_keeps_breaking_is_given_up_with_the_file_and_the_reason()
    {
        _github.File = _ => Task.FromResult(Bytes(BrokenHalfWay()));
        var download = Start();

        await PassPause(0);
        await PassPause(1);
        await Ended(download);

        Assert.Equal(UpdatePhase.Failed, _checker.Phase);
        Assert.Equal($"{_file.Name} could not be downloaded: connection reset", _checker.DownloadError);
        Assert.Equal(3, _github.FileRequests);
        Assert.False(File.Exists(SavedAt));
    }

    [Fact]
    public async Task Checksums_that_cannot_be_had_are_named_and_the_big_file_is_not_asked_for()
    {
        _github.Sums = _ => throw new HttpRequestException("no route to host");
        var download = Start();

        await PassPause(0);
        await PassPause(1);
        await Ended(download);

        Assert.Equal("SHA256SUMS.txt could not be downloaded: no route to host", _checker.DownloadError);
        Assert.Equal(0, _github.FileRequests);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound,           1)]
    [InlineData(HttpStatusCode.Forbidden,          1)]
    [InlineData(HttpStatusCode.TooManyRequests,    3)]
    [InlineData(HttpStatusCode.ServiceUnavailable, 3)]
    public async Task Only_a_refusal_that_may_pass_is_tried_again(HttpStatusCode status, int requests)
    {
        _github.File = _ => Task.FromResult(new HttpResponseMessage(status));
        var download = Start();

        for (int i = 0; i < requests - 1; i++) await PassPause(i);
        await Ended(download);

        Assert.Equal(UpdatePhase.Failed, _checker.Phase);
        Assert.Equal($"{_file.Name} could not be downloaded: the server answered {(int)status}", _checker.DownloadError);
        Assert.Equal(requests, _github.FileRequests);
    }

    [Fact]
    public async Task A_download_that_only_trickles_ends_at_the_deadline_and_says_so()
    {
        Gate next = new();
        _github.File = _ => Task.FromResult(Bytes(new ScriptedStream(async (_, _, ct) =>
        {
            await next.WaitAsync(ct);
            return 1;
        })));
        var download = Start();

        for (int minute = 0; minute < 15; minute++)
        {
            var gate = next;
            await gate.Reached();
            _clock.Advance(TimeSpan.FromMinutes(1));
            next = new Gate();
            gate.Open();
        }
        await Ended(download);

        Assert.Equal(UpdatePhase.Failed, _checker.Phase);
        Assert.Contains("15 minutes", _checker.DownloadError, StringComparison.Ordinal);
        Assert.False(File.Exists(SavedAt));
    }

    [Fact]
    public async Task A_server_that_stops_leaves_no_half_of_a_file_and_no_failure()
    {
        var chunk = new Gate();
        _github.File = _ => Task.FromResult(Bytes(new ScriptedStream(async (i, _, ct) =>
        {
            if (i == 0) return 1000;
            await chunk.WaitAsync(ct);
            return 0;
        })));
        var download = Start();

        await chunk.Reached();
        Assert.True(File.Exists(SavedAt));
        _life.StopApplication();
        await Ended(download);

        Assert.False(File.Exists(SavedAt));
        Assert.NotEqual(UpdatePhase.Failed, _checker.Phase);
        Assert.Null(_checker.DownloadError);
    }

    [Fact]
    public async Task A_file_that_is_not_the_published_one_is_discarded()
    {
        _github.File = _ => Task.FromResult(Bytes(new MemoryStream(new byte[Body.Length])));

        await Ended(Start());

        Assert.Equal(UpdatePhase.Failed, _checker.Phase);
        Assert.Contains("Checksum", _checker.DownloadError, StringComparison.Ordinal);
        Assert.False(File.Exists(SavedAt));
    }

    [Fact]
    public async Task Checksums_without_this_file_end_it_before_the_big_download()
    {
        _github.Sums = _ => Task.FromResult(Text("<html>Sign in to the guest network</html>"));

        await Ended(Start());

        Assert.Equal(UpdatePhase.Failed, _checker.Phase);
        Assert.Equal($"SHA256SUMS.txt does not list {_file.Name}: nothing was downloaded.", _checker.DownloadError);
        Assert.Equal(0, _github.FileRequests);
    }

    [Fact]
    public async Task The_installer_is_verified_again_right_before_it_starts()
    {
        await Ended(Start());
        Assert.Equal(UpdatePhase.Ready, _checker.Phase);
        await File.WriteAllBytesAsync(SavedAt, new byte[Body.Length]);

        var (ok, message) = _checker.TryInstall();

        Assert.False(ok);
        Assert.Contains("no longer matches its checksum", message, StringComparison.Ordinal);
        Assert.Equal(UpdatePhase.Failed, _checker.Phase);
        Assert.False(File.Exists(SavedAt));
    }

    /// <summary>Setup fills its folder while the server runs, and may give up there, as on a full disk: no restart comes then to end the wait.</summary>
    [WindowsTheory, InlineData(5, "Setup ended with code 5, and 1.0.7.161 goes on."), InlineData(0, "Setup has ended, but it did not replace this server")]
    public async Task A_setup_that_ends_while_the_server_lives_is_a_failed_update_that_can_be_tried_again(int code, string reason)
    {
        await Ended(Start());
        Process setup = null!;
        _setup = () => setup = WaitingSetup(code);

        Assert.True(_checker.TryInstall().Ok);
        Assert.Equal(UpdatePhase.Installing, _checker.Phase);   // for as long as setup is at work
        Assert.False(_checker.Setup.IsCompleted);
        setup.StandardInput.Close();
        await Ended(_checker.Setup);

        Assert.Equal(UpdatePhase.Failed, _checker.Phase);
        Assert.Contains(reason, _checker.DownloadError, StringComparison.Ordinal);
        await Ended(Start());   // the button again
        Assert.Equal(UpdatePhase.Ready, _checker.Phase);
    }

    /// <summary>The way of every update that goes well: setup has the service stopped, and ends after it.</summary>
    [WindowsFact]
    public async Task A_server_that_setup_has_stopped_tells_of_no_failure()
    {
        await Ended(Start());
        _setup = static () => WaitingSetup(0);

        Assert.True(_checker.TryInstall().Ok);
        _life.StopApplication();
        await Ended(_checker.Setup);

        Assert.Equal(UpdatePhase.Installing, _checker.Phase);
        Assert.Null(_checker.DownloadError);
    }

    /// <summary>Windows need not give the process it has started, and then its end is not seen.</summary>
    [WindowsFact]
    public async Task A_setup_that_cannot_be_watched_is_given_ten_minutes()
    {
        await Ended(Start());
        _setup = static () => null;

        Assert.True(_checker.TryInstall().Ok);
        long limit = Environment.TickCount64 + 10_000;
        while (_clock.ActiveTimers == 0) { Assert.True(Environment.TickCount64 < limit, "nothing waits"); await Task.Delay(5); }
        _clock.Advance(UpdateChecker.SetupDeadline - TimeSpan.FromSeconds(1));
        Assert.Equal(UpdatePhase.Installing, _checker.Phase);
        _clock.Advance(TimeSpan.FromSeconds(1));
        await Ended(_checker.Setup);

        Assert.Equal(UpdatePhase.Failed, _checker.Phase);
        Assert.Contains("10 minutes ago, and 1.0.7.161 still runs", _checker.DownloadError, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_reason_keeps_the_host_and_the_cause_and_tells_a_proxy_from_the_server()
    {
        var failures = new (HttpRequestException Failure, string Reason)[]
        {
            // As the runtime words a refused connection, a certificate it does not trust and a proxy that wants a login.
            (new HttpRequestException("Connection refused (cdn.test:443)", new IOException("Connection refused")),
                "Connection refused (cdn.test:443)"),
            (new HttpRequestException("The SSL connection could not be established, see inner exception.", new IOException("The certificate is not trusted.")),
                "The SSL connection could not be established, see inner exception. The certificate is not trusted."),
            (new HttpRequestException(HttpRequestError.ProxyTunnelError, "The proxy tunnel request to proxy 'http://proxy.test/' failed with status code '407'.", null, HttpStatusCode.ProxyAuthenticationRequired),
                "The proxy tunnel request to proxy 'http://proxy.test/' failed with status code '407'."),
        };
        foreach (var (failure, reason) in failures)
        {
            _github.File = _ => throw failure;
            var download = Start();
            if (failure.StatusCode is null) { await PassPause(0); await PassPause(1); }
            await Ended(download);
            Assert.Equal($"{_file.Name} could not be downloaded: {reason}", _checker.DownloadError);
        }
    }

    // ── helpers ───────────────────────────────────────────────────────────────

    /// <summary>A program that ends with this code once its input is closed, which disposing it does too.</summary>
    private static Process WaitingSetup(int code) => Process.Start(
        new ProcessStartInfo("cmd.exe", $"/c \"set /p wait= & exit {code}\"") { RedirectStandardInput = true, CreateNoWindow = true })!;

    private Task Start() => Task.Run(() => _checker.DownloadWorkerAsync("v1.0.7.162", _file, _sums));

    private static Task Ended(Task download) => download.WaitAsync(TimeSpan.FromSeconds(20));

    /// <summary>
    /// Waits for the pause before the next attempt to begin, and passes it. Its timer is the third:
    /// the deadline and the silence of the attempt that broke have the other two.
    /// </summary>
    private async Task PassPause(int n, int timers = 3)
    {
        long limit = Environment.TickCount64 + 10_000;
        while (_clock.ActiveTimers < timers)
        {
            Assert.True(Environment.TickCount64 < limit, "no pause began");
            await Task.Delay(5);
        }
        _clock.Advance(ReleaseDownloader.RetryAfter[n]);
    }

    private static HttpResponseMessage Text(string text) => new(HttpStatusCode.OK) { Content = new StringContent(text) };

    private static HttpResponseMessage Bytes(Stream stream)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(stream) };
        response.Content.Headers.ContentLength = Body.Length;
        return response;
    }

    private static ScriptedStream BrokenHalfWay() => new((i, buf, _) =>
    {
        if (i == 1) throw new IOException("connection reset");
        Body.AsSpan(0, 50_000).CopyTo(buf.Span);
        return Task.FromResult(50_000);
    });

    /// <summary>A point the code under test waits at until the test lets it go on.</summary>
    private sealed class Gate
    {
        private readonly TaskCompletionSource _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _open    = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task WaitAsync(CancellationToken ct) { _reached.TrySetResult(); return _open.Task.WaitAsync(ct); }
        public Task Reached() => _reached.Task.WaitAsync(TimeSpan.FromSeconds(20));
        public void Open() => _open.TrySetResult();
    }

    [Fact]
    public async Task A_file_there_is_no_room_for_is_refused_before_it_is_begun()
    {
        var downloads = new ReleaseDownloader(_github, _clock, NullLogger.Instance) { FreeBytes = _ => Body.Length - 1 };

        var refused = await Assert.ThrowsAsync<IOException>(() => downloads.SaveAsync(_file, SavedAt, (_, _) => { }, CancellationToken.None));

        Assert.Contains("1 MB too few", refused.Message, StringComparison.Ordinal);
        Assert.Equal(1, _github.FileRequests);      // no retry makes room
        Assert.False(File.Exists(SavedAt));
    }

    private sealed class StubGitHub : HttpMessageHandler
    {
        private int _fileRequests;
        public int FileRequests => Volatile.Read(ref _fileRequests);
        public Func<CancellationToken, Task<HttpResponseMessage>> File { get; set; } = _ => Task.FromResult(Bytes(new MemoryStream(Body)));
        public Func<CancellationToken, Task<HttpResponseMessage>> Sums { get; set; } = _ => Task.FromResult(Text(""));

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.RequestUri!.AbsolutePath == "/sums") return await Sums(ct);
            Interlocked.Increment(ref _fileRequests);
            return await File(ct);
        }
    }

    /// <summary>A body read step by step: the script is given the number of the read.</summary>
    private sealed class ScriptedStream(Func<int, Memory<byte>, CancellationToken, Task<int>> read) : Stream
    {
        private int _reads;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) =>
            await read(_reads++, buffer, ct);

        public override bool CanRead  => true;
        public override bool CanSeek  => false;
        public override bool CanWrite => false;
        public override long Length   => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int  Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin)       => throw new NotSupportedException();
        public override void SetLength(long value)                      => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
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
