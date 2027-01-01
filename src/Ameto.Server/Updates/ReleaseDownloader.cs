using System.Net;
using System.Net.Http.Headers;

namespace Ameto.Server.Updates;

/// <summary>
/// Downloads the files of a release, over links that may be slow or broken.
///
/// <para>It has a client of its own, with no <see cref="HttpClient.Timeout"/>. That timeout holds
/// whatever a token allows: the client that asks for the latest version gives up after 30 seconds,
/// and shared with the downloads it cut them off too, while they waited for the headers of a file
/// and for the whole of the checksums. What ends a download here is silence: nothing received for
/// <see cref="StallLimit"/>. A download that broke off is started anew.</para>
/// </summary>
internal sealed class ReleaseDownloader
{
    /// <summary>How long nothing may come, before the headers or between two reads.</summary>
    internal static readonly TimeSpan StallLimit = TimeSpan.FromMinutes(2);

    /// <summary>The pauses between attempts, and so their number: one more than the pauses.</summary>
    internal static readonly TimeSpan[] RetryAfter = [TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(20)];

    private readonly HttpClient   _http;
    private readonly TimeProvider _time;
    private readonly ILogger      _logger;

    internal ReleaseDownloader(HttpMessageHandler handler, TimeProvider time, ILogger logger)
    {
        _time   = time;
        _logger = logger;
        _http   = new HttpClient(handler)
        {
            Timeout                      = Timeout.InfiniteTimeSpan,
            MaxResponseContentBufferSize = 1024 * 1024,   // of a text; a file is not buffered
        };
        // GitHub rejects requests without a User-Agent.
        _http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("Ameto", UpdateChecker.CurrentVersion));
    }

    internal TimeSpan ClientTimeout => _http.Timeout;

    /// <summary>What is free beside a path; negative when unknown.</summary>
    internal Func<string, long> FreeBytes { get; init; } = InPlaceUpdate.FreeBytes;

    /// <summary>The whole of a small text file.</summary>
    /// <exception cref="HttpRequestException">It could not be downloaded; the message names the file and the reason.</exception>
    public Task<string> ReadTextAsync(ReleaseAsset file, CancellationToken ct) =>
        WithRetriesAsync(file, (_, token) => _http.GetStringAsync(file.DownloadUrl, token), ct);

    /// <summary>Saves a file to <paramref name="path"/>, telling the bytes received and the total (0 while unknown).</summary>
    /// <exception cref="HttpRequestException">It could not be downloaded; the message names the file and the reason.</exception>
    /// <exception cref="IOException">It could not be written, or there is no room for it: said before the first byte is.</exception>
    public Task SaveAsync(ReleaseAsset file, string path, Action<long, long> progress, CancellationToken ct) =>
        WithRetriesAsync(file, async (alive, token) =>
        {
            progress(0, 0);
            using var res = await _http.GetAsync(file.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            res.EnsureSuccessStatusCode();
            long total = res.Content.Headers.ContentLength ?? 0;
            long done  = 0;
            progress(0, total);

            File.Delete(path);      // of an earlier download: its room counts
            InPlaceUpdate.RequireRoom(Path.GetDirectoryName(Path.GetFullPath(path))!, total, FreeBytes);

            await using var src = await res.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            await using var dst = File.Create(path);
            var buf = new byte[81920];
            while (true)
            {
                alive();
                int n = await ReceiveAsync(src, buf, token).ConfigureAwait(false);
                if (n == 0) return done;
                await dst.WriteAsync(buf.AsMemory(0, n), token).ConfigureAwait(false);
                progress(done += n, total);
            }
        }, ct);

    /// <summary>A read of the network whose failure cannot be taken for one of the disk, which no retry helps.</summary>
    private static async ValueTask<int> ReceiveAsync(Stream src, Memory<byte> buf, CancellationToken ct)
    {
        try { return await src.ReadAsync(buf, ct).ConfigureAwait(false); }
        catch (IOException ex) { throw new HttpRequestException(ex.Message, ex); }
    }

    private async Task<T> WithRetriesAsync<T>(
        ReleaseAsset file, Func<Action, CancellationToken, Task<T>> attempt, CancellationToken ct)
    {
        for (int i = 0; ; i++)
        {
            using var stall = new CancellationTokenSource(StallLimit, _time);
            using var both  = CancellationTokenSource.CreateLinkedTokenSource(ct, stall.Token);
            Exception cause;
            string    reason;
            bool      final = i == RetryAfter.Length;
            try
            {
                return await attempt(() => stall.CancelAfter(StallLimit), both.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException ex) when (stall.IsCancellationRequested && !ct.IsCancellationRequested)
            {
                cause  = ex;
                reason = $"nothing came for {StallLimit.TotalMinutes:0} minutes";
            }
            catch (HttpRequestException ex) when (!ct.IsCancellationRequested)
            {
                cause  = ex;
                reason = Reason(ex);
                // A file that is not there, or not for us, will not be there in 20 seconds either.
                final |= ex.StatusCode is >= HttpStatusCode.BadRequest and < HttpStatusCode.InternalServerError
                                          and not HttpStatusCode.RequestTimeout and not HttpStatusCode.TooManyRequests;
            }

            if (final) throw new HttpRequestException($"{file.Name} could not be downloaded: {reason}", cause);

            _logger.LogWarning("The download of {File} broke off: {Reason}. Trying again in {Seconds} s",
                file.Name, reason, RetryAfter[i].TotalSeconds);
            await Task.Delay(RetryAfter[i], _time, ct).ConfigureAwait(false);
        }
    }

    private static string Reason(HttpRequestException ex)
    {
        // The refusal of a proxy on the way has a status too, and is not the server's.
        if (ex.StatusCode is { } status && ex.HttpRequestError != HttpRequestError.ProxyTunnelError)
            return $"the server answered {(int)status}";

        // The outer message names the host, which may be the CDN and not the one asked; the innermost
        // names the cause. For a connection that was refused the first has both.
        string cause = ex.GetBaseException().Message;
        return ex.Message.Contains(cause, StringComparison.Ordinal) ? ex.Message : $"{ex.Message} {cause}";
    }
}
