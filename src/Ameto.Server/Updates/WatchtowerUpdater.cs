using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Ameto.Core;

namespace Ameto.Server.Updates;

/// <summary>
/// The Docker half of Settings → Updates. A container cannot replace itself, so the admin's click
/// is handed to a Watchtower beside it (github.com/nicholas-fedor/watchtower, HTTP API endpoints
/// <c>update</c> and <c>history</c>): it pulls the image and recreates the container with the same
/// settings. Ameto itself never gets the Docker socket, which is root on the host.
///
/// <para>The update is asked for with <c>async=true</c>, never as a request that waits for its
/// result: the caller is the very container Watchtower stops half-way, and only the background
/// update is documented to outlive the request that started it. What came of it is read from the
/// history instead — and read only when nothing came of it, since a successful update ends this
/// process first.</para>
/// </summary>
public sealed class WatchtowerUpdater : IDisposable
{
    /// <summary>Watchtower allows 60 requests a minute from one address.</summary>
    internal static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(3);

    /// <summary>Watchtower gives up on an update after ten minutes by default; a minute more to say so.</summary>
    internal static readonly TimeSpan Deadline = TimeSpan.FromMinutes(11);

    internal const string NoNewerImage =
        "Watchtower found no newer image. Is the container on the :latest tag? " +
        "The image of a new release can take a few minutes to appear.";

    private const string EndpointsOff =
        "Watchtower's endpoints are off. Is WATCHTOWER_HTTP_API_ENDPOINTS set to update,history?";

    private readonly HttpClient   _http;
    private readonly TimeProvider _time;
    private readonly ILogger      _logger;
    private readonly string       _token;
    private readonly Uri?         _base;

    public WatchtowerUpdater(ServerOptions options, ILogger<WatchtowerUpdater> logger)
        : this(options, logger, TimeProvider.System, CreateHandler())
    {
    }

    /// <summary>
    /// No proxy: Watchtower is a neighbour on the compose network, and an HTTP_PROXY set for the
    /// outside world would be handed the token. No redirects, for the same reason.
    /// </summary>
    internal static SocketsHttpHandler CreateHandler() => new()
    {
        UseProxy          = false,
        AllowAutoRedirect = false,
        ConnectTimeout    = TimeSpan.FromSeconds(5),
    };

    internal WatchtowerUpdater(ServerOptions options, ILogger logger, TimeProvider time, HttpMessageHandler handler)
    {
        _logger = logger;
        _time   = time;
        _http   = new HttpClient(handler)
        {
            Timeout                      = TimeSpan.FromSeconds(30),
            MaxResponseContentBufferSize = 1024 * 1024,
        };

        // A key left empty in YAML ("WatchtowerUrl: ~") is bound as null.
        string url = options.Updates.WatchtowerUrl?.Trim() ?? "";
        _token = options.Updates.WatchtowerToken?.Trim() ?? "";

        if (url.Length == 0) return;   // not set up, which is nothing to complain about

        if (!Uri.TryCreate(url.TrimEnd('/') + "/", UriKind.Absolute, out var parsed)
            || (parsed.Scheme != Uri.UriSchemeHttp && parsed.Scheme != Uri.UriSchemeHttps))
            ConfigurationProblem = "Ameto:Updates:WatchtowerUrl is not an http(s) address";
        else if (_token.Length == 0)
            ConfigurationProblem = "Ameto:Updates:WatchtowerUrl is set without Ameto:Updates:WatchtowerToken";
        else
            _base = parsed;
    }

    /// <summary>True when there is a Watchtower to ask.</summary>
    public bool Configured => _base is not null;

    /// <summary>Why the settings are not used, for one line at startup; null when they are fine or absent.</summary>
    public string? ConfigurationProblem { get; }

    /// <summary>
    /// Asks for the update and waits for what came of it. RETURNS ONLY WHEN THIS CONTAINER WAS NOT
    /// REPLACED, with the reason in words for the admin. The other end of it is
    /// <paramref name="stopping"/>: the server is told to stop, and this throws
    /// <see cref="OperationCanceledException"/>.
    /// </summary>
    public async Task<string> UpdateAsync(CancellationToken stopping)
    {
        if (_base is null) return "Watchtower is not set up.";

        DateTimeOffset since;
        try
        {
            // The history first: without it an update that came to nothing could not be told from one
            // still running, and once the update is asked for it is too late to say so.
            using (var probe = Request(HttpMethod.Get, "v1/history?limit=1"))
            using (var res = await _http.SendAsync(probe, stopping).ConfigureAwait(false))
                if (Refusal(res.StatusCode, HttpStatusCode.OK) is { } refusal) return refusal;

            using var req = Request(HttpMethod.Post, "v1/update?async=true");
            using var taken = await _http.SendAsync(req, stopping).ConfigureAwait(false);
            if (Refusal(taken.StatusCode, HttpStatusCode.Accepted) is { } refused) return refused;

            // Watchtower's own clock, so that a history entry is compared with the clock that dated it.
            since = taken.Headers.Date ?? _time.GetUtcNow();
        }
        catch (Exception ex) when (!stopping.IsCancellationRequested)
        {
            _logger.LogDebug(ex, "Watchtower did not take the update request");
            return $"Could not reach Watchtower at {_base.Scheme}://{_base.Authority}.";
        }

        long started = _time.GetTimestamp();
        while (_time.GetElapsedTime(started) < Deadline)
        {
            await Task.Delay(PollInterval, _time, stopping).ConfigureAwait(false);
            if (await ReadOutcomeAsync(since, stopping).ConfigureAwait(false) is { } outcome) return outcome;
        }

        return "Watchtower took the request, but the container was not replaced. See Watchtower's log.";
    }

    /// <summary>What the update came to, or null while the history does not say.</summary>
    private async Task<string?> ReadOutcomeAsync(DateTimeOffset since, CancellationToken stopping)
    {
        try
        {
            string from = since.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
            using var req = Request(HttpMethod.Get, $"v1/history?since={from}");
            using var res = await _http.SendAsync(req, stopping).ConfigureAwait(false);
            if (res.StatusCode != HttpStatusCode.OK)
            {
                _logger.LogDebug("Watchtower history: {Status}", (int)res.StatusCode);
                return null;
            }

            await using var body = await res.Content.ReadAsStreamAsync(stopping).ConfigureAwait(false);
            using var doc = await JsonDocument.ParseAsync(body, cancellationToken: stopping).ConfigureAwait(false);
            if (!doc.RootElement.TryGetProperty("entries", out var entries)
                || entries.ValueKind != JsonValueKind.Array || entries.GetArrayLength() == 0)
                return null;

            return Describe(entries[0]);
        }
        catch (Exception ex) when (!stopping.IsCancellationRequested)
        {
            // One read that failed says nothing about the update: ask again until the deadline.
            _logger.LogDebug(ex, "Watchtower history could not be read");
            return null;
        }
    }

    /// <summary>
    /// A finished scan in words. This process is still here to read it, so whatever the scan did,
    /// it did not replace this container. An entry counts every container Watchtower watches and
    /// names only those it changed or failed on, so nothing is said of THIS one that the counts
    /// do not show.
    /// </summary>
    private static string Describe(JsonElement entry)
    {
        bool broke = entry.TryGetProperty("scan_failed", out var f) && f.ValueKind == JsonValueKind.True;
        if (broke || Count(entry, "failed") > 0)
            return FirstError(entry) ?? "Watchtower could not finish the update. See Watchtower's log.";

        // Before "scanned": a container whose image could not be checked or pulled is counted here
        // and NOT there. So is one held back by Watchtower's own settings (its cooldown, its image
        // signature policy), and the entry does not say which it was.
        if (Count(entry, "skipped") > 0)
            return "Watchtower skipped the update: it could not check or pull the image, " +
                   "or its settings hold it back. See Watchtower's log.";

        if (Count(entry, "stale") > 0)
            return "Watchtower found a newer image and did not apply it. Is it set to monitor only?";

        if (Count(entry, "scanned") == 0)
            return "Watchtower watches no container. Does this one have the labels of the compose example?";

        if (Count(entry, "updated") > 0)
            return "Watchtower updated other containers, not this one. " +
                   "Does it have the labels of the compose example, and is it on the :latest tag?";

        return NoNewerImage;
    }

    private static int Count(JsonElement entry, string name) =>
        entry.TryGetProperty(name, out var n) && n.ValueKind == JsonValueKind.Number && n.TryGetInt32(out int v) ? v : 0;

    private static string? FirstError(JsonElement entry)
    {
        if (!entry.TryGetProperty("containers", out var containers) || containers.ValueKind != JsonValueKind.Array)
            return null;
        foreach (var container in containers.EnumerateArray())
            if (Text(container, "error") is { Length: > 0 } error)
                return $"Watchtower could not update {Text(container, "name") ?? "a container"}: {error}";
        return null;

        static string? Text(JsonElement e, string name) =>
            e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    }

    private static string? Refusal(HttpStatusCode status, HttpStatusCode expected) =>
        status == expected ? null : status switch
        {
            HttpStatusCode.Unauthorized    => "Watchtower refused the token. Is it the same in both containers?",
            HttpStatusCode.NotFound        => EndpointsOff,
            HttpStatusCode.TooManyRequests => "Watchtower is busy with another update. Try again in a minute.",
            _                              => $"Watchtower answered {(int)status} to the update request.",
        };

    private HttpRequestMessage Request(HttpMethod method, string path) =>
        new(method, new Uri(_base!, path)) { Headers = { Authorization = new AuthenticationHeaderValue("Bearer", _token) } };

    public void Dispose() => _http.Dispose();
}
