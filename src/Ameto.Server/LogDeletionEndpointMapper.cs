using System.Buffers;
using System.Security.Claims;
using System.Text.Json;
using Ameto.Core;
using Ameto.Query;
using Ameto.Server.Auth;
using Ameto.Storage;

namespace Ameto.Server;

/// <summary>
/// Maps the deletion of log events by a filter — administrators only, all three:
///   POST /api/events/deletions/preview — what a filter matches in a range: how many events, of how many
///                                        services, in which files, a chart and a sample
///   POST /api/events/deletions         — confirms the last preview: its events are hidden at once and
///                                        removed as their files are written again
///   GET  /api/events/deletions         — the deletions made, newest first, each as far as it is
///
/// A deletion is of what a preview showed, never of a filter sent with the confirmation: the
/// confirmation names the preview and repeats its count, and the server deletes the events it
/// counted for that preview — in the files it has held since, so that no merge moves them.
/// </summary>
public static class LogDeletionEndpointMapper
{
    /// <summary>How many of the newest matching events a preview shows.</summary>
    private const int Samples = 4;

    /// <summary>The bars of a preview's chart.</summary>
    private const int Bars = 60;

    /// <summary>
    /// What a rewrite gets through in a second, for the time a preview says the deletion will take:
    /// bytes of segment files as they are stored. A guess to be within the right order — a file is
    /// read, filtered row by row, packed and indexed again.
    /// </summary>
    private const long RewriteBytesPerSecond = 8L * 1024 * 1024;

    /// <summary>The longest filter a deletion takes, in characters: a saved query's own bound.</summary>
    private const int MaxFilterLength = 8000;

    /// <summary>How long a preview may count for. Every match is read, so one of a hundred million events takes minutes.</summary>
    internal static TimeSpan PreviewTimeout = TimeSpan.FromMinutes(10);

    private const string MayDependOnTheLoad =
        "A filter whose pattern has a lookaround, a backreference, an atomic group or a condition cannot be used to delete events: whether it matches may depend on the load.";

    public static void MapLogDeletionEndpoints(this WebApplication app)
    {
        app.MapPost("/api/events/deletions/preview", async (
            HttpContext ctx, PreviewBody body, StorageEngine storage, QueryGuard guard, LogDeletionPreviews previews, ILoggerFactory loggers) =>
        {
            if (!TryRange(body, out long fromTicks, out long toTicks, out string? rangeError))
                return Results.BadRequest(new { error = rangeError, field = "range" });

            if (body.Filter is { Length: > MaxFilterLength })
                return Results.BadRequest(new { error = $"A filter has at most {MaxFilterLength} characters.", field = "filter" });
            FilterVeil veil;
            try { veil = FilterVeil.Of(body.Filter, fromTicks, toTicks); }
            catch (FormatException ex) { return Results.BadRequest(new { error = ex.Message, field = "filter" }); }
            // Refused here and not by the veil: a deletion begun before this was refused is asked for its veil again
            // after a restart, and ends as it began.
            if (veil.Filter.MayRunOutOfTime)
                return Results.BadRequest(new { error = MayDependOnTheLoad, field = "filter" });

            if (LogStoreGate.IsClosed(storage)) return LogStoreGate.Closed;
            // A count of the files read so far would be confirmed as the count of all of them.
            if (storage.Availability == QueryAvailability.Loading)
                return Results.Json(
                    new { error = "The server is still reading its log files after a start. Try again in a moment." },
                    statusCode: StatusCodes.Status503ServiceUnavailable);
            // Which files a deletion holds is not known: a preview would count beside it.
            if (storage.DeletionsUnread)
                return Results.Json(
                    new { error = "The server could not read its record of deletions. Try again in a moment." },
                    statusCode: StatusCodes.Status503ServiceUnavailable);
            if (storage.DeletionRunning)
                return Results.Conflict(new { error = "Another deletion is still running. Wait until it is done." });

            // A preview reads as a search does, and waits for its turn as one.
            QueryGuard.Lease? lease;
            QueryGuard.Claim? claim = null;
            try { lease = await guard.TryEnterAsync(ctx.RequestAborted, out claim); }
            catch (Exception e)
            {
                claim?.Abandon();   // a wait whose caller's await threw owes the guard its slot (see /api/events)
                if (e is OperationCanceledException) return Results.Empty;
                throw;
            }
            if (lease is null) return EndpointMapper.Refused(ctx);
            using var slot = lease;

            long? token = null;
            // Its own source, so that a limit of no time is over as it begins and not at a timer's turn.
            using var limit    = new CancellationTokenSource(PreviewTimeout);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted, limit.Token);
            // The last step before the try whose finally ends it: a preview begun and never ended
            // would refuse every preview after it.
            if (!previews.TryBegin())
                return Results.Conflict(new { error = "Another preview is being counted. Wait until it is done." });
            try
            {
                var ct = deadline.Token;
                // What is still in memory becomes files: a deletion is of files, and "stored" is
                // everything the server has taken by now. Where it cannot be — a server that is
                // behind with its writing — there is no preview: one that counted without those
                // events would leave them behind, shown.
                if (!await storage.DrainToFilesAsync(ct))
                    return Results.Json(
                        new { error = "The server is busy writing the events it holds in memory to files. Try again in a moment." },
                        statusCode: StatusCodes.Status503ServiceUnavailable);

                var from = new DateTimeOffset(fromTicks, TimeSpan.Zero);
                var to   = new DateTimeOffset(toTicks, TimeSpan.Zero);
                if (await storage.HoldForPreviewAsync(veil, from, to, ct) is not { } held)
                    return Results.Json(
                        new { error = "The store is busy merging files. Try again in a few minutes." },
                        statusCode: StatusCodes.Status503ServiceUnavailable);
                token = held.Token;

                var count = await CountAsync(storage, veil, body.Filter!, from, to, held.Files, loggers, ct);
                // Nothing to confirm holds nothing: its files — ones whose matches are all hidden
                // already — are the merges' again at once, not when the preview is old.
                if (count.Events == 0) storage.ReleasePreview(held.Token);
                else if (!storage.NarrowPreview(held.Token, count.Files))
                    return Results.Conflict(new { error = "The preview was replaced by another. Preview again." });

                var preview = new LogDeletionPreview(
                    held.Token, body.Filter!, fromTicks, toTicks, body.AllStored == true, count.Events);
                previews.Keep(preview);
                token = null;   // kept: it is let go by its confirmation, by the next preview, or by its age

                long bytes = 0;
                foreach (var file in count.Files) bytes += file.Bytes;
                return Results.Ok(new
                {
                    preview       = preview.Token,
                    filter        = preview.Filter,
                    from          = from,
                    to            = to,
                    allStored     = preview.AllStored,
                    events        = count.Events,
                    services      = count.Services,
                    firstEvent    = count.FirstTicks is long first ? new DateTimeOffset(first, TimeSpan.Zero) : (DateTimeOffset?)null,
                    lastEvent     = count.LastTicks is long last ? new DateTimeOffset(last, TimeSpan.Zero) : (DateTimeOffset?)null,
                    files         = count.Files.Count,
                    bytes,
                    seconds       = count.Files.Count == 0 ? 0 : Math.Max(1, bytes / RewriteBytesPerSecond + count.Files.Count / 2),
                    chartFrom     = new DateTimeOffset(count.ChartFromTicks, TimeSpan.Zero),
                    bucketSeconds = count.BucketTicks / (double)TimeSpan.TicksPerSecond,
                    counts        = count.Bars,
                    samples       = count.Samples,
                });
            }
            catch (FormatException ex) { return Results.BadRequest(new { error = ex.Message, field = "filter" }); }
            catch (LogDeletionRefusedException ex)
            {
                return Results.Json(new { error = ex.Message }, statusCode: StatusCodes.Status503ServiceUnavailable);
            }
            catch (OperationCanceledException) when (!ctx.RequestAborted.IsCancellationRequested)
            {
                return Results.Json(
                    new { error = $"The preview took longer than {PreviewTimeout.TotalMinutes:0} minutes. Narrow the range or the filter." },
                    statusCode: StatusCodes.Status504GatewayTimeout);
            }
            catch (OperationCanceledException) { return Results.Empty; }   // client left
            catch (ObjectDisposedException) when (LogStoreGate.IsClosed(storage)) { return LogStoreGate.Closed; }
            finally
            {
                if (token is long abandoned) storage.ReleasePreview(abandoned);
                previews.End();
            }
        }).RequireAuthorization(AuthServiceExtensions.PolicyAdmin);

        app.MapPost("/api/events/deletions", IResult (
            HttpContext ctx, ConfirmBody body, StorageEngine storage, LogDeletionPreviews previews, LogVolumeCountsCache charts) =>
        {
            if (previews.Last is not { } preview || preview.Token != body.Preview)
                return Results.Conflict(new { error = "The preview is no longer kept. Preview again." });
            if (preview.Events <= 0)
                return Results.BadRequest(new { error = "The preview matched no events: there is nothing to delete." });
            // The count typed by whoever confirms, as the preview gave it: a deletion asked for by
            // anything that has not seen the number is refused.
            if (body.Events != preview.Events)
                return Results.BadRequest(new { error = $"The count does not match the preview: {preview.Events} events.", field = "events" });
            if (LogStoreGate.IsClosed(storage)) return LogStoreGate.Closed;

            LogDeletion deletion;
            try
            {
                deletion = storage.BeginDeletion(
                    preview.Token, ctx.User.FindFirst(ClaimTypes.Name)?.Value ?? "unknown",
                    preview.Filter, preview.FromTicks, preview.ToTicks, preview.AllStored, preview.Events, DateTimeOffset.UtcNow);
            }
            catch (LogDeletionRefusedException ex) { return Results.Conflict(new { error = ex.Message }); }

            previews.Forget(preview.Token);
            charts.Clear();   // a chart counted a moment ago counts what is now hidden
            return Results.Ok(Row(deletion));
        }).RequireAuthorization(AuthServiceExtensions.PolicyAdmin);

        app.MapGet("/api/events/deletions", IResult (StorageEngine storage) =>
            Results.Ok(new { deletions = storage.Deletions().Select(Row) }))
            .RequireAuthorization(AuthServiceExtensions.PolicyAdmin);
    }

    /// <summary>What <c>POST /api/events/deletions/preview</c> takes. A range is its two ends, or everything stored.</summary>
    [System.Text.Json.Serialization.JsonUnmappedMemberHandling(System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow)]
    public sealed record PreviewBody(string? Filter, DateTimeOffset? From, DateTimeOffset? To, bool? AllStored);

    /// <summary>What <c>POST /api/events/deletions</c> takes: the preview it confirms and the count that preview gave.</summary>
    [System.Text.Json.Serialization.JsonUnmappedMemberHandling(System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow)]
    public sealed record ConfirmBody(long Preview, long Events);

    private static object Row(LogDeletion d) => new
    {
        id         = d.Id,
        at         = d.At,
        user       = d.User,
        filter     = d.Filter,
        from       = new DateTimeOffset(d.FromTicks, TimeSpan.Zero),
        to         = new DateTimeOffset(d.ToTicks, TimeSpan.Zero),
        allStored  = d.AllStored,
        events     = d.Events,
        filesTotal = d.FilesTotal,
        filesDone  = d.FilesDone,
        filesLeft  = d.FilesLeft,
        state      = d.State switch
        {
            LogDeletionState.Running    => "running",
            LogDeletionState.Done       => "done",
            LogDeletionState.Incomplete => "incomplete",
            _                           => "stopped",
        },
        finishedAt = d.FinishedAt,
    };

    /// <summary>The range of a preview, in ticks, both ends inclusive: its two ends, or from the first tick to now.</summary>
    private static bool TryRange(PreviewBody body, out long fromTicks, out long toTicks, out string? error)
    {
        fromTicks = toTicks = 0;
        error     = null;
        long now  = DateTimeOffset.UtcNow.UtcTicks;
        if (body.AllStored == true)
        {
            if (body.From is not null || body.To is not null)
            {
                error = "A range is its two ends or everything stored, not both.";
                return false;
            }
            toTicks = now;
            return true;
        }
        if (body.From is not { } from || body.To is not { } to)
        {
            error = "A range needs both its ends, 'from' and 'to'.";
            return false;
        }
        if (from > to)
        {
            error = "'from' is later than 'to'.";
            return false;
        }
        fromTicks = from.UtcTicks;
        // Not past now: what has not arrived yet is not deleted ahead of time.
        toTicks   = Math.Min(to.UtcTicks, now);
        if (fromTicks > toTicks)
        {
            error = "The range has not begun yet.";
            return false;
        }
        return true;
    }

    /// <param name="Files">The files that hold a match, each with how many of its rows match.</param>
    /// <param name="Events">The matches a reader is shown now: the number to confirm.</param>
    private sealed record Counted(
        List<HeldFile> Files, long Events, int Services, long? FirstTicks, long? LastTicks,
        long ChartFromTicks, long BucketTicks, long[] Bars, List<JsonElement> Samples);

    /// <summary>
    /// Counts what the veil hides, a file at a time — which files hold a match is what a deletion
    /// begins with. Each file is read as a search reads it, by the query executor with the
    /// filter's own indexes, and every match is counted for its file; the matches a reader would
    /// be shown — not already hidden by a service's term or by a deletion before this one — are
    /// the ones counted for the page.
    /// </summary>
    private static async Task<Counted> CountAsync(
        StorageEngine storage, FilterVeil veil, string filter, DateTimeOffset from, DateTimeOffset to,
        IReadOnlyList<SegmentInfo> files, ILoggerFactory loggers, CancellationToken ct)
    {
        // The chart spans what is stored of the range, not the range: "everything stored" begins in year 1.
        long lo = long.MaxValue, hi = long.MinValue;
        foreach (var seg in files)
        {
            lo = Math.Min(lo, seg.MinTimestampTicks);
            hi = Math.Max(hi, seg.MaxTimestampTicks);
        }
        lo = files.Count == 0 ? from.UtcTicks : Math.Max(lo, from.UtcTicks);
        hi = files.Count == 0 ? to.UtcTicks : Math.Min(hi, to.UtcTicks);
        if (hi < lo) hi = lo;
        long bucket = Math.Max(1, (hi - lo) / Bars + 1);
        var  bars   = new long[Bars];

        var one      = new OneFile();
        var executor = new QueryExecutor(one, loggers.CreateLogger<QueryExecutor>());
        var request  = new QueryRequest
        {
            Filter = filter, Prepared = veil.Filter, FromUtc = from, ToUtc = to, Count = int.MaxValue, Direction = QueryDirection.Backward,
        };

        var  held     = new List<HeldFile>();
        var  services = new HashSet<string>(StringComparer.Ordinal);
        var  newest   = new List<LogEvent>(Samples + 1);
        long events = 0;
        long? first = null, last = null;
        bool unnamed = false;
        foreach (var seg in files)
        {
            ct.ThrowIfCancellationRequested();
            one.File = seg;
            var  shown   = storage.VeilsOf([seg])?[0];
            long matches = 0;
            await foreach (var ev in executor.ExecuteAsync(request, ct))
            {
                matches++;
                if (shown is not null && shown.Hides(ev)) continue;

                events++;
                long ticks = ev.Timestamp.UtcTicks;
                if (first is null || ticks < first) first = ticks;
                if (last is null || ticks > last) last = ticks;
                if (ev.ServiceName is { Length: > 0 } service) services.Add(service);
                else unnamed = true;
                bars[Math.Clamp((ticks - lo) / bucket, 0, Bars - 1)]++;

                if (newest.Count < Samples || Newer(ev, newest[^1]))
                {
                    newest.Add(ev);
                    newest.Sort(static (a, b) => Newer(a, b) ? -1 : Newer(b, a) ? 1 : 0);
                    if (newest.Count > Samples) newest.RemoveAt(Samples);
                }
            }
            if (matches > 0) held.Add(HeldFile.Of(seg, matches));
        }

        var samples = new List<JsonElement>(newest.Count);
        var buffer  = new ArrayBufferWriter<byte>(1024);
        foreach (var ev in newest)
        {
            buffer.Clear();
            using (var writer = new Utf8JsonWriter(buffer)) LogEventJsonWriter.Write(writer, ev);
            using var doc = JsonDocument.Parse(buffer.WrittenMemory);
            samples.Add(doc.RootElement.Clone());
        }
        return new Counted(held, events, services.Count + (unnamed ? 1 : 0), first, last, lo, bucket, bars, samples);

        static bool Newer(LogEvent a, LogEvent b) =>
            a.Timestamp.UtcTicks != b.Timestamp.UtcTicks ? a.Timestamp.UtcTicks > b.Timestamp.UtcTicks : a.Id.RawValue > b.Id.RawValue;
    }

    /// <summary>
    /// The store as one of its files, for a count of that file alone: no hot tier (a preview has
    /// flushed it, and counts files), and no veil — a deletion writes a file again without every
    /// row its filter matches, hidden already or not, so that is what is counted for the file.
    /// </summary>
    private sealed class OneFile : ISegmentProvider
    {
        public SegmentInfo? File;

        // Asked for the range the file was held for: it is one of that range's files.
        public IReadOnlyList<SegmentInfo> GetSegments(DateTimeOffset? from, DateTimeOffset? to) => File is { } seg ? [seg] : [];

        public IHotTierReader OpenHotTierReader() => Nothing.Instance;

        private sealed class Nothing : IHotTierReader
        {
            public static readonly Nothing Instance = new();
            public IEnumerable<LogEvent> ReadAll() => [];
            public IReadOnlySet<SegmentKey> CoveredSegmentKeys => EmptyCoveredSet.Instance;
            public void Dispose() { }
        }
    }
}

/// <summary>What the last preview of a deletion counted, kept for its confirmation.</summary>
public sealed record LogDeletionPreview(long Token, string Filter, long FromTicks, long ToTicks, bool AllStored, long Events);

/// <summary>
/// The preview a confirmation may name: the last one, and only one is counted at a time. In memory —
/// a restart forgets it, and its files with it.
/// </summary>
public sealed class LogDeletionPreviews
{
    private int _counting;
    private volatile LogDeletionPreview? _last;

    public LogDeletionPreview? Last => _last;

    public bool TryBegin() => Interlocked.CompareExchange(ref _counting, 1, 0) == 0;
    public void End() => Volatile.Write(ref _counting, 0);

    public void Keep(LogDeletionPreview preview) => _last = preview;

    public void Forget(long token)
    {
        if (_last is { } last && last.Token == token) _last = null;
    }
}
