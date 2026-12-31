using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text.Json;
using Ameto.Core;

namespace Ameto.Server.Updates;

/// <summary>One downloadable file attached to the latest GitHub release.</summary>
public sealed record ReleaseAsset(string Name, string DownloadUrl);

/// <summary>Self-update lifecycle: download (with progress) → explicit install approval.</summary>
public enum UpdatePhase { Idle, Downloading, Ready, Installing, Failed }

/// <summary>Immutable snapshot of the most recent successful check.</summary>
public sealed record LatestRelease(
    string Tag,
    string Url,
    DateTimeOffset? PublishedAt,
    ReleaseAsset[] Assets);

/// <summary>
/// Polls the GitHub Releases API on a timer (conditional ETag requests — a 304
/// costs nothing against the rate limit) and keeps the latest release in memory
/// for the Settings → Updates endpoints. Cold path: runs once an hour, so plain
/// async code — no pooling gymnastics needed here.
/// </summary>
public sealed class UpdateChecker(
    ServerOptions options,
    IHostApplicationLifetime lifetime,
    WatchtowerUpdater watchtower,
    ILogger<UpdateChecker> logger) : BackgroundService
{
    /// <summary>Asks GitHub for the latest version, no more: files are <see cref="Downloads"/>' work.</summary>
    private static readonly HttpClient Http = CreateClient();

    /// <summary>A download that has not ended by then is given up, whatever still comes.</summary>
    private static readonly TimeSpan DownloadDeadline = TimeSpan.FromMinutes(15);

    private readonly UpdatesOptions _opts = options.Updates;

    // Snapshot state — written by the check loop, read by the endpoints.
    private volatile LatestRelease? _latest;
    private string?         _etag;
    private DateTimeOffset? _checkedAt;
    private volatile string? _lastError;

    // Self-update state machine (download progress → install approval).
    private volatile UpdatePhase _phase = UpdatePhase.Idle;
    private long    _dlBytes;            // Interlocked-updated by the download worker
    private long    _dlTotal;            // 0 until Content-Length is known
    private volatile string? _dlVersion; // tag the downloaded file belongs to
    private volatile string? _dlPath;    // verified installer on disk (phase == Ready)
    private volatile string? _dlHash;    // its published SHA-256: checked again right before it starts
    private volatile string? _dlError;
    private readonly Lock _gate = new();   // two admins may click at once

    /// <summary>Version stamped at build time (-p:Version=…); "1.0.0-dev" for local builds.</summary>
    public static readonly string CurrentVersion =
        typeof(UpdateChecker).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        is { Length: > 0 } v ? StripBuildMetadata(v) : "dev";

    /// <summary>The version this server compares releases with; a test stands in for a released build.</summary>
    internal string RunningVersion { get; init; } = CurrentVersion;

    /// <summary>Whether this process runs in the Docker image; a test says so for itself.</summary>
    internal bool InContainer { get; init; } = IsContainer();

    internal TimeProvider Clock { get; init; } = TimeProvider.System;

    internal ReleaseDownloader Downloads { get; init; } = new(new SocketsHttpHandler(), TimeProvider.System, logger);

    /// <summary>True when a click can replace this container: it is one, and there is a Watchtower to ask.</summary>
    public bool CanUpdateContainer => InContainer && watchtower.Configured;

    public LatestRelease?  Latest      { get => _latest; internal set => _latest = value; }
    public DateTimeOffset? CheckedAt   => _checkedAt;
    public string?         LastError   => _lastError;

    public UpdatePhase Phase           => _phase;
    public long        DownloadedBytes => Interlocked.Read(ref _dlBytes);
    public long        DownloadTotalBytes => Interlocked.Read(ref _dlTotal);
    public string?     DownloadedVersion  => _dlVersion;
    public string?     DownloadError      => _dlError;

    public bool UpdateAvailable
    {
        get
        {
            var latest = _latest;
            if (latest is null) return false;
            // Dev/unstamped builds never nag — they are not a released version.
            if (!TryParseVersion(RunningVersion, out var cur)) return false;
            return TryParseVersion(latest.Tag, out var next) && next > cur;
        }
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        if (watchtower.ConfigurationProblem is { } problem)
            logger.LogWarning("{Problem}: updating the container from Settings → Updates is off", problem);

        if (!_opts.Enabled) return;

        var interval = TimeSpan.FromMinutes(Math.Max(15, _opts.CheckIntervalMinutes));
        // First check shortly after startup so the UI has data without waiting a full hour.
        await Task.Delay(TimeSpan.FromSeconds(15), ct).ConfigureAwait(false);
        while (!ct.IsCancellationRequested)
        {
            await CheckAsync(ct).ConfigureAwait(false);
            await Task.Delay(interval, ct).ConfigureAwait(false);
        }
    }

    /// <summary>One conditional GET of /releases/latest. Never throws.</summary>
    public async Task CheckAsync(CancellationToken ct)
    {
        try
        {
            using var req = new HttpRequestMessage(
                HttpMethod.Get, $"https://api.github.com/repos/{_opts.GitHubRepository}/releases/latest");
            if (_etag is { } etag)
                req.Headers.IfNoneMatch.Add(new EntityTagHeaderValue(etag, isWeak: true));

            using var res = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);

            if (res.StatusCode == HttpStatusCode.NotModified)
            {
                _checkedAt = DateTimeOffset.UtcNow;
                _lastError = null;
                return;
            }
            if (!res.IsSuccessStatusCode)
            {
                // 403/429 = rate limited; anything else is transient. Keep the old
                // snapshot and try again on the next tick.
                _lastError = $"GitHub API: {(int)res.StatusCode} {res.ReasonPhrase}";
                return;
            }

            await using var stream = await res.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
            var root = doc.RootElement;

            var tag = root.GetProperty("tag_name").GetString();
            if (string.IsNullOrEmpty(tag)) { _lastError = "GitHub API: release without tag_name"; return; }

            var assets = Array.Empty<ReleaseAsset>();
            if (root.TryGetProperty("assets", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                assets = new ReleaseAsset[arr.GetArrayLength()];
                int i = 0;
                foreach (var a in arr.EnumerateArray())
                    assets[i++] = new ReleaseAsset(
                        a.GetProperty("name").GetString() ?? "",
                        a.GetProperty("browser_download_url").GetString() ?? "");
            }

            _latest = new LatestRelease(
                tag,
                root.TryGetProperty("html_url", out var u) ? u.GetString() ?? "" : "",
                root.TryGetProperty("published_at", out var p) && p.ValueKind == JsonValueKind.String
                    ? p.GetDateTimeOffset() : null,
                assets);
            _etag      = res.Headers.ETag?.Tag;
            _checkedAt = DateTimeOffset.UtcNow;
            _lastError = null;

            if (UpdateAvailable)
                logger.LogInformation("Update available: {Current} → {Latest}", CurrentVersion, tag);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            _lastError = ex.Message;
            logger.LogDebug(ex, "Update check failed");
        }
    }

    /// <summary>
    /// Phase 1 of the Windows self-update: kicks off a background download of the
    /// installer asset for this architecture (progress is exposed via
    /// <see cref="DownloadedBytes"/>/<see cref="DownloadTotalBytes"/>), verifies its
    /// SHA-256 against the published checksums file and parks the file on disk.
    /// NOTHING is installed and the server keeps running — the restart only happens
    /// when the admin explicitly approves via <see cref="TryInstall"/>.
    /// </summary>
    public (bool Ok, string Message) StartDownload()
    {
        if (!CanSelfUpdate)
            return (false, OperatingSystem.IsLinux()
                ? "Self-update needs the systemd service install (set up via install.sh)."
                : "Self-update is not supported on this platform.");
        var latest = _latest;
        if (latest is null)      return (false, "No release information yet — check for updates first.");
        if (!UpdateAvailable)    return (false, "Already on the latest version.");

        ReleaseAsset? installer;
        ReleaseAsset? sums;
        if (OperatingSystem.IsWindows())
        {
            var arch = RuntimeInformation.OSArchitecture == Architecture.X86 ? "x86" : "x64";
            installer = Find(latest.Assets, $"-setup-{arch}.exe");
            sums      = Find(latest.Assets, "SHA256SUMS-win-installer.txt");
            if (installer is null) return (false, $"Release {latest.Tag} has no {arch} installer asset.");
        }
        else
        {
            if (RuntimeInformation.OSArchitecture != Architecture.X64)
                return (false, "Self-update archives are published for x64 only.");
            installer = Find(latest.Assets, "-linux-x64.tar.gz");
            sums      = Find(latest.Assets, "SHA256SUMS.txt");
            if (installer is null) return (false, $"Release {latest.Tag} has no linux-x64 archive asset.");
        }

        // Fail closed: without the checksums asset the download cannot be verified,
        // and running an unverified binary is a remote-code-execution risk. Refuse
        // rather than silently skipping verification.
        if (sums is null)
            return (false, $"Release {latest.Tag} has no SHA256SUMS asset — refusing an unverifiable update.");

        lock (_gate)
        {
            switch (_phase)
            {
                case UpdatePhase.Downloading: return (true, "Download already in progress.");
                case UpdatePhase.Installing:  return (false, "An install is already in progress.");
                case UpdatePhase.Ready when _dlVersion == latest.Tag && File.Exists(_dlPath):
                    return (true, $"{latest.Tag} is already downloaded and verified.");
            }

            _dlVersion = latest.Tag;
            _dlError   = null;
            _dlPath    = null;
            Interlocked.Exchange(ref _dlBytes, 0);
            Interlocked.Exchange(ref _dlTotal, 0);
            _phase     = UpdatePhase.Downloading;
        }

        _ = Task.Run(() => DownloadWorkerAsync(latest.Tag, installer, sums));
        return (true, $"Downloading {latest.Tag}…");
    }

    internal async Task DownloadWorkerAsync(string tag, ReleaseAsset installer, ReleaseAsset sums)
    {
        var path = Path.Combine(Path.GetTempPath(), installer.Name);
        var sw   = Stopwatch.StartNew();
        var stopping = lifetime.ApplicationStopping;
        using var deadline = new CancellationTokenSource(DownloadDeadline, Clock);
        using var cts      = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token, stopping);
        try
        {
            // The checksums first: without this file's line in them the 50 MB would be for nothing.
            string published = await Downloads.ReadTextAsync(sums, cts.Token).ConfigureAwait(false);
            string expected  = PublishedHash(published, installer.Name)
                ?? throw new InvalidDataException($"{sums.Name} does not list {installer.Name}: nothing was downloaded.");
            await Downloads.SaveAsync(installer, path, (done, total) =>
            {
                Interlocked.Exchange(ref _dlBytes, done);
                Interlocked.Exchange(ref _dlTotal, total);
            }, cts.Token).ConfigureAwait(false);

            bool genuine;
            using (var file = OpenVerified(path, expected)) genuine = file is not null;
            if (!genuine)
            {
                File.Delete(path);
                _dlError = "Checksum verification failed — download discarded.";
                _phase   = UpdatePhase.Failed;
                return;
            }

            _dlHash = expected;
            _dlPath = path;
            _phase  = UpdatePhase.Ready;
            var bytes = Interlocked.Read(ref _dlBytes);
            logger.LogInformation(
                "Update {Tag} downloaded and verified: {Path} ({Mb:F1} MB in {Seconds:F0} s, {MbitPerSec:F1} Mbit/s)",
                tag, path, bytes / 1048576.0, sw.Elapsed.TotalSeconds,
                bytes * 8 / Math.Max(sw.Elapsed.TotalSeconds, 0.001) / 1e6);
        }
        catch (Exception ex)
        {
            try { File.Delete(path); } catch { /* best effort */ }
            if (stopping.IsCancellationRequested) return;   // the server is on its way out: nobody is left to tell

            _dlError = deadline.IsCancellationRequested
                ? $"{tag} could not be downloaded in {DownloadDeadline.TotalMinutes:0} minutes."
                : ex.Message;
            _phase   = UpdatePhase.Failed;
            logger.LogWarning(ex, "Update download failed: {Reason}", _dlError);
        }
    }

    /// <summary>
    /// Phase 2 — the admin's explicit approval.
    /// Windows: launches the already-downloaded, verified installer silently; it
    /// stops the service, replaces the binaries and starts it again (this process
    /// dies mid-way, which is expected).
    /// Linux (systemd): extracts the verified tar.gz, swaps the install directory
    /// in place and exits non-zero — Restart=on-failure brings up the new build.
    /// Docker: there is no phase 1; Watchtower pulls the image and replaces the container.
    /// </summary>
    public (bool Ok, string Message) TryInstall()
    {
        if (CanUpdateContainer) return StartContainerUpdate();

        var latest = _latest;
        string path, hash;
        lock (_gate)
        {
            if (_phase != UpdatePhase.Ready || _dlPath is null || _dlHash is null)
                return (false, "No verified installer is ready — download the update first.");
            if (latest is not null && _dlVersion != latest.Tag)
                return (false, $"Downloaded {_dlVersion} but the latest release is now {latest.Tag} — download again.");
            if (!File.Exists(_dlPath))
            {
                _phase = UpdatePhase.Idle;
                return (false, "The downloaded installer is gone — download the update again.");
            }
            (path, hash) = (_dlPath, _dlHash);
            _phase = UpdatePhase.Installing;
        }

        try
        {
            // Verified again right before it starts, and kept open and closed to writers until it has.
            using var installer = OpenVerified(path, hash);
            if (installer is null)
            {
                try { File.Delete(path); } catch { /* best effort */ }
                _dlError = "The installer no longer matches its checksum — download it again.";
                _phase   = UpdatePhase.Failed;
                logger.LogWarning("{Path} no longer matches its checksum: it was not started", path);
                return (false, _dlError);
            }

            if (OperatingSystem.IsWindows())
            {
                logger.LogInformation("Launching installer {Path} for {Tag}", path, _dlVersion);
                Process.Start(new ProcessStartInfo
                {
                    FileName        = path,
                    Arguments       = "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART",
                    // Service (LocalSystem): already elevated — CreateProcess starts the
                    // installer silently, no prompts. Interactive (portable/dev) run:
                    // ShellExecute is the only route, and Windows raises UAC there.
                    UseShellExecute = Environment.UserInteractive,
                    CreateNoWindow  = true,
                });
                return (true, $"Installing {_dlVersion} — the server will restart shortly.");
            }

            if (!OperatingSystem.IsLinux())
            {
                _phase = UpdatePhase.Failed;
                return (false, "Self-update is not supported on this platform.");
            }

            logger.LogInformation("Applying update {Tag} from {Path}", _dlVersion, path);
            InstallLinux(installer);
            ScheduleRestartExit();
            return (true, $"Installing {_dlVersion} — the service will restart in a few seconds.");
        }
        catch (Exception ex)
        {
            _phase   = UpdatePhase.Failed;
            _dlError = ex.Message;
            logger.LogWarning(ex, "Installer launch failed");
            return (false, $"Install failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Hands the update to Watchtower in the background. The phase stays Installing until this
    /// process is stopped by it, or turns to Failed with the reason when the container stays.
    /// </summary>
    private (bool Ok, string Message) StartContainerUpdate()
    {
        string tag;
        lock (_gate)
        {
            if (_phase == UpdatePhase.Installing) return (true, "An update is already in progress.");
            if (_latest is not { } latest)        return (false, "No release information yet — check for updates first.");
            if (!UpdateAvailable)                 return (false, "Already on the latest version.");

            tag      = latest.Tag;
            _dlError = null;
            _phase   = UpdatePhase.Installing;
        }

        logger.LogInformation("Asking Watchtower to update {Current} → {Tag}", RunningVersion, tag);
        ContainerUpdate = Task.Run(() => ContainerUpdateWorkerAsync(tag));
        return (true, $"Updating to {tag} — the server will restart shortly.");
    }

    /// <summary>The last update handed to Watchtower: over when it failed or the server is stopping.</summary>
    internal Task ContainerUpdate { get; private set; } = Task.CompletedTask;

    private async Task ContainerUpdateWorkerAsync(string tag)
    {
        string reason;
        try
        {
            reason = await watchtower.UpdateAsync(lifetime.ApplicationStopping).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (lifetime.ApplicationStopping.IsCancellationRequested)
        {
            return;   // the container is being replaced
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Container update failed");
            reason = ex.Message;
        }

        _dlError = reason;
        _phase   = UpdatePhase.Failed;
        logger.LogWarning("The container was not updated to {Tag}: {Reason}", tag, reason);
    }

    /// <summary>
    /// Extracts the verified release archive and swaps it over the install
    /// directory. config.yml is never touched. Safe while running: each file is
    /// written as "&lt;name&gt;.new" beside its target (same filesystem) and then
    /// renamed over the original — rename(2) is atomic on Linux and legal even
    /// for the currently executing binary (the old inode lives on until exit).
    /// </summary>
    [SupportedOSPlatform("linux")]
    private static void InstallLinux(Stream archive)
    {
        string staging = Path.Combine(Path.GetTempPath(), "ameto-update-staging");
        if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true);
        Directory.CreateDirectory(staging);
        try
        {
            using (var gz = new GZipStream(archive, CompressionMode.Decompress, leaveOpen: true))
                TarFile.ExtractToDirectory(gz, staging, overwriteFiles: true);

            if (!File.Exists(Path.Combine(staging, "Ameto.Server")))
                throw new InvalidOperationException("The archive does not contain Ameto.Server.");

            SwapTree(staging, AppContext.BaseDirectory, isRoot: true);
        }
        finally
        {
            try { Directory.Delete(staging, recursive: true); } catch { /* best effort */ }
        }
    }

    [SupportedOSPlatform("linux")]
    private static void SwapTree(string source, string target, bool isRoot)
    {
        Directory.CreateDirectory(target);
        foreach (var dir in Directory.EnumerateDirectories(source))
            SwapTree(dir, Path.Combine(target, Path.GetFileName(dir)), isRoot: false);

        foreach (var file in Directory.EnumerateFiles(source))
        {
            var name = Path.GetFileName(file);
            if (isRoot && name == "config.yml") continue;   // preserve the user's config

            var dest = Path.Combine(target, name);
            var tmp  = dest + ".new";
            File.Copy(file, tmp, overwrite: true);
            File.SetUnixFileMode(tmp, File.GetUnixFileMode(file));   // keep the exec bit
            File.Move(tmp, dest, overwrite: true);
        }
    }

    /// <summary>
    /// Graceful restart-through-exit: flush/shutdown normally, but leave a
    /// non-zero exit code so systemd's Restart=on-failure starts the swapped
    /// binaries. A watchdog hard-exits if graceful shutdown wedges.
    /// </summary>
    private void ScheduleRestartExit()
    {
        _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
            logger.LogInformation("Update applied — exiting so systemd restarts the service");
            Environment.ExitCode = 1;
            lifetime.StopApplication();
            await Task.Delay(TimeSpan.FromSeconds(30)).ConfigureAwait(false);
            Environment.Exit(1);
        });
    }

    public static bool IsContainer() =>
        Environment.GetEnvironmentVariable("DOTNET_RUNNING_IN_CONTAINER") == "true";

    /// <summary>
    /// True when this install can update itself in place: any Windows install
    /// (service or portable), or a Linux install running under systemd — the
    /// Linux path swaps the binaries and relies on Restart=on-failure to come
    /// back up, so a bare console run (no INVOCATION_ID) is excluded.
    /// </summary>
    public static bool CanSelfUpdate =>
        !IsContainer() &&
        (OperatingSystem.IsWindows() ||
         (OperatingSystem.IsLinux() &&
          Environment.GetEnvironmentVariable("INVOCATION_ID") is { Length: > 0 }));

    // ── helpers ──────────────────────────────────────────────────────────────

    private static HttpClient CreateClient()
    {
        var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        // GitHub rejects requests without a User-Agent.
        http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("Ameto", CurrentVersion));
        http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        return http;
    }

    private static ReleaseAsset? Find(ReleaseAsset[] assets, string suffix)
    {
        foreach (var a in assets)
            if (a.Name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                return a;
        return null;
    }

    /// <summary>The SHA-256 the release publishes for a file, or null when its checksums do not list it.</summary>
    private static string? PublishedHash(string sums, string fileName)
    {
        foreach (var line in sums.AsSpan().EnumerateLines())
        {
            // "abc123…  ameto-v1.0.11-setup-x64.exe"
            var trimmed = line.Trim();
            if (trimmed.Length > 64 && trimmed.EndsWith(fileName, StringComparison.OrdinalIgnoreCase))
                return trimmed[..64].ToString();
        }
        return null;
    }

    /// <summary>
    /// The file, open at its start and closed to writers for as long as it stays open; null when it
    /// is not the one with this SHA-256.
    /// </summary>
    internal static FileStream? OpenVerified(string path, string expected)
    {
        var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            if (string.Equals(Convert.ToHexString(SHA256.HashData(file)), expected, StringComparison.OrdinalIgnoreCase))
            {
                file.Position = 0;
                return file;
            }
        }
        catch
        {
            file.Dispose();
            throw;
        }
        file.Dispose();
        return null;
    }

    /// <summary>"1.0.11+abc123" → "1.0.11" (SourceLink appends commit metadata).</summary>
    private static string StripBuildMetadata(string v)
    {
        int plus = v.IndexOf('+');
        return plus > 0 ? v[..plus] : v;
    }

    /// <summary>
    /// "v1.0.11" → 1.0.11. Pre-release strings ("1.0.0-dev") deliberately fail:
    /// a dev build is not a released version, so it never reports an update.
    /// </summary>
    internal static bool TryParseVersion(string tag, out Version version)
    {
        var span = tag.AsSpan().Trim();
        if (span.StartsWith("v", StringComparison.OrdinalIgnoreCase)) span = span[1..];
        int dash = span.IndexOf('-');
        if (dash == 0) { version = new Version(); return false; }
        if (dash > 0)
        {
            // Pre-release ("1.0.0-dev") is never a comparable released version.
            version = new Version();
            return false;
        }
        return Version.TryParse(span, out version!);
    }
}
