using Ameto.Core;
using Ameto.Server.Auth;
using Ameto.Storage;

namespace Ameto.Server;

/// <summary>
/// Maps the storage limit endpoints:
///   GET /api/storage-limit — the limit, what the log files and the disk take now, and what the
///                            limit has done (admin)
///   PUT /api/storage-limit — sets the limit (admin)
///   POST /api/storage-limit/plan — what a limit would remove if it were saved now; saves and
///                            removes nothing (admin)
///
/// All of it is the administrator's, for retention's reason: a smaller limit removes stored events for
/// good, at the next look of the limit's service — within a minute. That is why the page asks
/// first, with the plan's numbers, whenever the limit to be saved removes a file the one in force
/// keeps.
/// </summary>
public static class StorageLimitEndpointMapper
{
    /// <summary>What a client sends to set the limit; sizes in bytes.</summary>
    public sealed record StorageLimitRequest(bool Enabled, long MaxLogBytes, long MinFreeBytes);

    public static void MapStorageLimitEndpoints(this WebApplication app)
    {
        app.MapGet("/api/storage-limit", (
            StorageLimitStore store, StorageEngine storage, RetentionStore retention, ServerOptions options) =>
            Results.Ok(Status(store, storage, retention, options, DateTimeOffset.UtcNow)))
            .RequireAuthorization(AuthServiceExtensions.PolicyAdmin);

        app.MapPut("/api/storage-limit", IResult (
            StorageLimitRequest body, StorageLimitStore store, StorageEngine storage, RetentionStore retention, ServerOptions options) =>
        {
            var limit = new StorageLimitSettings(body.Enabled, body.MaxLogBytes, body.MinFreeBytes);
            if (Refusal(limit, storage) is { } refusal) return refusal;

            store.Set(limit);
            return Results.Ok(Status(store, storage, retention, options, DateTimeOffset.UtcNow));
        }).RequireAuthorization(AuthServiceExtensions.PolicyAdmin);

        // A question with a body, not a change: nothing is saved and nothing removed. A limit the
        // save would refuse is refused here in the same words, so the page says them once.
        app.MapPost("/api/storage-limit/plan", IResult (StorageLimitRequest body, StorageLimitStore store, StorageEngine storage) =>
        {
            var limit = new StorageLimitSettings(body.Enabled, body.MaxLogBytes, body.MinFreeBytes);
            if (Refusal(limit, storage) is { } refused) return refused;
            // A server that has just started lists its log files one by one. A count of the ones
            // listed so far would be taken for the count of them all, and a limit saved on it
            // would remove files nobody was asked about: the count waits for the whole list.
            if (storage.Availability == QueryAvailability.Loading)
                return Results.Json(
                    new { error = "The server is still reading its log files after a start. Try again in a moment." },
                    statusCode: StatusCodes.Status503ServiceUnavailable);
            return Results.Ok(Plan(storage, limit, store.Get()));
        }).RequireAuthorization(AuthServiceExtensions.PolicyAdmin);
    }

    /// <summary>Why a limit cannot be saved, as the answer to give, or null for one that can.</summary>
    private static IResult? Refusal(StorageLimitSettings limit, StorageEngine storage)
    {
        if (limit.FirstInvalidField() is { } field)
            return Results.BadRequest(new
            {
                error = field == "maxLogBytes" && limit.Enabled && limit.MaxLogBytes is >= 0 and < StorageLimitSettings.MinMaxLogBytes
                    ? $"{field} must be at least {StorageLimitSettings.MinMaxLogBytes} bytes while the limit is on"
                    : $"{field} must be between 0 and {StorageLimitSettings.MaxBytes} bytes",
                field,
            });

        // A reserve the disk cannot hold would be kept by removing every log file older than a
        // day, and still not kept: a slip of the hand, refused rather than obeyed.
        long diskBytes = storage.MeasureDisk().TotalBytes;
        if (limit.Enabled && diskBytes > 0 && limit.MinFreeBytes >= diskBytes)
            return Results.BadRequest(new
            {
                error = $"minFreeBytes must be less than the size of the disk, {diskBytes} bytes",
                field = "minFreeBytes",
            });
        return null;
    }

    /// <summary>What <c>POST /api/storage-limit/plan</c> answers; sizes in bytes.</summary>
    /// <param name="Files">The log files a pass would remove for the limit asked about.</param>
    /// <param name="Bytes">What they take.</param>
    /// <param name="NewestAt">The newest event among them: events up to it would be gone. Null when no file goes.</param>
    /// <param name="SavedFiles">
    /// The files the limit in force would remove by itself now. The limit asked about removes a
    /// file the one in force keeps when <paramref name="Files"/> is the larger: both take the
    /// oldest first.
    /// </param>
    /// <param name="Unkept">What the limit would still not be kept by with every file older than a day removed, or null.</param>
    public sealed record PlanAnswer(int Files, long Bytes, DateTimeOffset? NewestAt, int SavedFiles, PlanUnkept? Unkept);

    /// <param name="Size">The size is still passed (<c>true</c>) or the free space is still short (<c>false</c>).</param>
    /// <param name="LeftLogBytes">The log files left, which are never removed for the limit.</param>
    /// <param name="FreeBytes">What the disk would have free; -1 when it cannot say.</param>
    public sealed record PlanUnkept(bool Size, long LeftLogBytes, long FreeBytes);

    /// <summary>The plan of <paramref name="asked"/>, beside what <paramref name="saved"/> — the limit in force — removes anyway.</summary>
    internal static PlanAnswer Plan(StorageEngine storage, StorageLimitSettings asked, StorageLimitSettings saved)
    {
        // The limit in force first: a file that turns a day old between the two counts is then in
        // the count of the limit asked about, never in the other alone.
        int inForce = storage.PlanStorageLimit(saved).Files;
        var plan    = storage.PlanStorageLimit(asked);
        return new PlanAnswer(
            plan.Files, plan.Bytes,
            plan.Files > 0 ? NewestAt(plan.NewestTicks) : null,
            inForce,
            plan.Unkept is { } left ? new PlanUnkept(left.Size, left.LeftLogBytes, left.FreeBytes) : null);
    }

    /// <summary>
    /// The moment of <paramref name="ticks"/>, as near as a date can say it. A file of an older
    /// format names its newest event in a header nothing has checked, and a pass removes such a
    /// file whatever the header says: the count of it is answered too, not refused over the date.
    /// </summary>
    internal static DateTimeOffset NewestAt(long ticks) =>
        new(Math.Clamp(ticks, DateTimeOffset.MinValue.Ticks, DateTimeOffset.MaxValue.Ticks), TimeSpan.Zero);

    /// <summary>
    /// The card's whole answer from one moment: the limit, the log files measured now, the disk and
    /// what else of the data directory is on it, and what the limit has done.
    /// </summary>
    internal static object Status(
        StorageLimitStore store, StorageEngine storage, RetentionStore retention, ServerOptions options, DateTimeOffset now)
    {
        var limit = store.Get();
        var state = store.GetState();
        var logs  = storage.MeasureLogDisk();
        var disk  = storage.MeasureDisk();
        var root  = Path.GetFullPath(options.DataDirectory);
        var dir   = DiagnosticsEndpointMapper.DirCache.Get(root);

        // "Other" is the rest of the disk, whoever wrote it, and what the file system keeps to
        // itself (the blocks ext4 reserves for root): the bar is the disk, not the data directory.
        long known = logs.Total + dir.TracesBytes + dir.MetricsBytes + dir.DatabaseBytes;
        long other = disk.TotalBytes > 0 && disk.FreeBytes >= 0 ? Math.Max(0, disk.TotalBytes - disk.FreeBytes - known) : 0;

        return new
        {
            enabled      = limit.Enabled,
            maxLogBytes  = limit.MaxLogBytes,
            minFreeBytes = limit.MinFreeBytes,

            logBytes = logs.Total,
            // Of them, the damaged files set aside: counted, and never removed for the limit.
            quarantinedBytes = logs.QuarantinedBytes,
            disk = new
            {
                // The data directory, as /api/diagnostics names it: what the page calls the disk by.
                path          = root,
                totalBytes    = disk.TotalBytes,
                freeBytes     = disk.FreeBytes,
                logsBytes     = logs.Total,
                tracesBytes   = dir.TracesBytes,
                metricsBytes  = dir.MetricsBytes,
                databaseBytes = dir.DatabaseBytes,
                otherBytes    = other,
            },

            lastRemoval = state.LastRemovalAt is { } at
                ? new { at, files = state.LastRemovalFiles, bytes = state.LastRemovalBytes }
                : null,
            shortened = ShortenedTerms(state, retention.GetPolicy(), now),
            unkept = state.Unkept is { } u
                ? new
                {
                    at = u.At, size = u.Size, leftLogBytes = u.LeftLogBytes, freeBytes = u.FreeBytes, onlyLastDay = u.OnlyLastDay,
                    unfreedBytes = u.UnfreedBytes,
                }
                : null,
        };
    }

    /// <summary>A level whose events the limit has removed before their term, and how long they are kept for now.</summary>
    public sealed record ShortenedTerm(string Level, int KeptDays, int TermDays);

    /// <summary>
    /// The levels the limit keeps for less than their term at <paramref name="now"/>: the limit
    /// removed a file of the level whose newest event is younger than the term reaches back. As
    /// days pass with nothing more removed, what is kept grows back to the term and the level
    /// leaves the list.
    /// </summary>
    internal static List<ShortenedTerm> ShortenedTerms(StorageLimitState state, RetentionPolicy policy, DateTimeOffset now)
    {
        var shortened = new List<ShortenedTerm>();
        for (int i = 0; i < state.CutTicks.Count && i < StorageLimitState.Levels; i++)
        {
            long cut = state.CutTicks[i];
            if (cut <= 0) continue;
            var level = (Ameto.Core.LogLevel)i;
            var term  = policy.GetTtl(level);
            long kept = now.UtcTicks - cut;
            if (kept < 0) continue;   // a clock set back since: nothing to say of it
            // In whole days, as the page says both: a term is a number of days.
            int keptDays = (int)(kept / TimeSpan.TicksPerDay);
            int termDays = (int)Math.Round(term.TotalDays);
            if (keptDays >= termDays) continue;
            shortened.Add(new ShortenedTerm(level.ToString(), keptDays, termDays));
        }
        return shortened;
    }
}
