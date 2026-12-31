using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Ameto.Core;
using Ameto.Server.Auth;
using Ameto.Storage;

namespace Ameto.Server;

/// <summary>
/// Events by id: <c>GET /api/events/{id}</c> for one, <c>POST /api/events/export</c> for a selection.
///
/// <para>Both take each event's own <c>@t</c> beside its id. An id is written to no index, so an id
/// alone is a scan of everything stored; and its millisecond is only an upper bound on the event's
/// time, because an event that arrives late is given a later id.</para>
/// </summary>
public static class EventExportEndpointMapper
{
    /// <summary>The most events one export takes: the longest list a live tail keeps on the page.</summary>
    internal const int MaxEvents = 2_000;

    /// <summary>Events no further apart than this are read in one query rather than one each.</summary>
    private const long JoinTicks = 100 * TimeSpan.TicksPerMillisecond;

    /// <summary>How many of the selected events the file holds: some may have been deleted since they were listed.</summary>
    internal const string ExportedHeader = "X-Ameto-Exported";

    /// <summary>How much of an export is written before it is sent on.</summary>
    private const int SendBytes = 64 * 1024;

    /// <summary>
    /// How many exports are found and sent at once. An export gives its search slot back before it is
    /// sent, so that a slow download holds no search up, and the slots no longer bound how many
    /// selections are in memory: this does, and never by more than there are slots (<see cref="QueryGuard.Limit"/>).
    /// </summary>
    internal const int MaxAtOnce = 4;

    private static int _exports;

    private static readonly JsonWriterOptions PropsJson = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static void MapEventExportEndpoints(this WebApplication app)
    {
        // GET /api/events/{id}?t=<the event's @t> — the event as CLEF JSON, 404 when it is not stored.
        app.MapGet("/api/events/{id}", async (
            HttpContext ctx, IQueryExecutor executor, StorageEngine storage, QueryGuard guard, string id, string? t = null) =>
        {
            if (!TryParseId(id, out ulong raw))
                return Results.BadRequest(new { error = $"'{id}' is not a valid event id." });
            if (string.IsNullOrEmpty(t))
                return Results.BadRequest(new { error = "'t' is required: the event's own timestamp." });
            if (!EndpointMapper.TryParseWindow(t, null, out var at, out _, out _))
                return Results.BadRequest(new { error = $"'t' is not a valid ISO-8601 timestamp: '{t}'." });

            var wanted = new Dictionary<ulong, long> { [raw] = MillisecondOf(at!.Value) };
            var (found, refused) = await ReadAsync(ctx, executor, storage, guard, wanted);
            if (found is null) return refused!;

            ctx.Response.ContentType = "application/json; charset=utf-8";
            await WriteJsonAsync(ctx, json => LogEventJsonWriter.Write(json, found[0]));
            return Results.Empty;
        }).RequireAuthorization(AuthServiceExtensions.PolicyViewLogs);

        // POST /api/events/export — a body, not a query string: a selection of a few hundred events
        // does not fit in the 8 KB Kestrel allows a request line.
        app.MapPost("/api/events/export", async (
            HttpContext ctx, ExportBody body, IQueryExecutor executor, StorageEngine storage, QueryGuard guard) =>
        {
            string format = (body.Format ?? "json").ToLowerInvariant();
            if (format is not ("json" or "jsonl" or "csv"))
                return Results.BadRequest(new { error = "'format' must be json, jsonl or csv." });
            if (body.Events is not { Length: > 0 } events)
                return Results.BadRequest(new { error = "'events' is required." });
            if (events.Length > MaxEvents)
                return Results.BadRequest(new { error = $"An export takes at most {MaxEvents} events; {events.Length} were selected." });

            var wanted = new Dictionary<ulong, long>(events.Length);
            foreach (var ev in events)
            {
                if (ev is null || !TryParseId(ev.Id, out ulong raw) || ev.T is not { } at)
                    return Results.BadRequest(new { error = "Each of 'events' needs an event id and its timestamp 't'." });
                wanted[raw] = MillisecondOf(at);
            }

            try
            {
                if (Interlocked.Increment(ref _exports) > Math.Min(MaxAtOnce, guard.Limit)) return EndpointMapper.Refused(ctx);
                var (found, refused) = await ReadAsync(ctx, executor, storage, guard, wanted);
                if (found is null) return refused!;

                ctx.Response.Headers[ExportedHeader] = found.Count.ToString(CultureInfo.InvariantCulture);
                switch (format)
                {
                    case "csv":
                        ctx.Response.ContentType = "text/csv; charset=utf-8";
                        await WriteCsvAsync(ctx, found);
                        break;
                    case "jsonl":
                        ctx.Response.ContentType = "application/jsonl; charset=utf-8";
                        await WriteEventsAsync(ctx, found, lines: true);
                        break;
                    default:
                        ctx.Response.ContentType = "application/json; charset=utf-8";
                        await WriteEventsAsync(ctx, found, lines: false);
                        break;
                }
                return Results.Empty;
            }
            finally { Interlocked.Decrement(ref _exports); }
        }).RequireAuthorization(AuthServiceExtensions.PolicyViewLogs);
    }

    /// <summary>What <c>POST /api/events/export</c> takes.</summary>
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    public sealed record ExportBody(ExportRef?[]? Events, string? Format);

    /// <summary>One event of an export: its id, a decimal string, and its own <c>@t</c>.</summary>
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    public sealed record ExportRef(string? Id, DateTimeOffset? T);

    private static bool TryParseId(string? text, out ulong id) =>
        ulong.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out id);

    /// <summary>The start of the instant's millisecond, in UTC ticks: a caller's clock may hold no more than that.</summary>
    private static long MillisecondOf(DateTimeOffset at) => at.UtcTicks - at.UtcTicks % TimeSpan.TicksPerMillisecond;

    /// <summary>
    /// Finds the events under a search slot, given back once they are read. Nothing is written until
    /// all are, so every refusal is a status of its own.
    /// </summary>
    private static async Task<(List<LogEvent>? Found, IResult? Refused)> ReadAsync(
        HttpContext ctx, IQueryExecutor executor, StorageEngine storage, QueryGuard guard, Dictionary<ulong, long> wanted)
    {
        QueryGuard.Lease? lease;
        QueryGuard.Claim? claim = null;
        try { lease = await guard.TryEnterAsync(ctx.RequestAborted, out claim); }
        catch (Exception e)
        {
            claim?.Abandon();   // a wait whose caller's await threw owes the guard its slot (see /api/events)
            if (e is OperationCanceledException) return (null, Results.Empty);
            throw;
        }
        if (lease is null) return (null, EndpointMapper.Refused(ctx));

        using (lease)
        {
            if (LogStoreGate.IsClosed(storage)) return (null, LogStoreGate.Closed);
            using var deadline = guard.StartDeadline(ctx.RequestAborted);
            List<LogEvent> found;
            try { found = await FindAsync(executor, wanted, deadline.Token); }
            catch (OperationCanceledException) when (deadline.TimedOut) { return (null, EndpointMapper.TimedOutJson(guard)); }
            catch (OperationCanceledException) { return (null, Results.Empty); }
            catch (ObjectDisposedException) when (LogStoreGate.IsClosed(storage)) { return (null, LogStoreGate.Closed); }

            // The executor may end a cancelled stream as if it were whole (see /api/events).
            if (deadline.TimedOut) return (null, EndpointMapper.TimedOutJson(guard));
            if (ctx.RequestAborted.IsCancellationRequested) return (null, Results.Empty);
            if (found.Count == 0)
                return (null, Results.Json(
                    new { error = wanted.Count == 1 ? "Event not found." : "None of the selected events are stored any more." },
                    statusCode: StatusCodes.Status404NotFound));
            return (found, null);
        }
    }

    /// <summary>
    /// The wanted events, newest first, each read out of its own millisecond; neighbours share a
    /// window. Matched by a set rather than by a filter of <c>@id = … or …</c>, which would be
    /// evaluated clause by clause for every event of the window.
    /// </summary>
    private static async Task<List<LogEvent>> FindAsync(
        IQueryExecutor executor, Dictionary<ulong, long> wanted, CancellationToken ct)
    {
        var refs  = wanted.OrderByDescending(r => r.Value).ToList();
        var found = new List<LogEvent>(refs.Count);
        for (int i = 0; i < refs.Count && !ct.IsCancellationRequested;)
        {
            long newest = refs[i].Value, oldest;
            var  ids    = new HashSet<ulong>();
            do
            {
                oldest = refs[i].Value;
                ids.Add(refs[i].Key);
                i++;
            }
            while (i < refs.Count && oldest - refs[i].Value <= JoinTicks);

            var request = new QueryRequest
            {
                FromUtc   = new DateTimeOffset(oldest, TimeSpan.Zero),
                ToUtc     = new DateTimeOffset(newest + TimeSpan.TicksPerMillisecond - 1, TimeSpan.Zero),
                Count     = int.MaxValue,
                Direction = QueryDirection.Backward,
            };
            await foreach (var ev in executor.ExecuteAsync(request, ct))
            {
                if (!ids.Remove(ev.Id.RawValue)) continue;
                found.Add(ev);
                if (ids.Count == 0) break;
            }
        }
        return found;
    }

    private static async Task WriteJsonAsync(HttpContext ctx, Action<Utf8JsonWriter> write)
    {
        var json = new Utf8JsonWriter(ctx.Response.BodyWriter);
        await using (json.ConfigureAwait(false))
        {
            write(json);
            await json.FlushAsync(ctx.RequestAborted);
        }
        await ctx.Response.BodyWriter.FlushAsync(ctx.RequestAborted);
    }

    /// <summary>The events as one array, or each as a document on its own line; sent on as it is written.</summary>
    private static async Task WriteEventsAsync(HttpContext ctx, List<LogEvent> events, bool lines)
    {
        var  body   = ctx.Response.BodyWriter;
        long unsent = 0;
        var  json   = new Utf8JsonWriter(body);
        await using (json.ConfigureAwait(false))
        {
            if (!lines) json.WriteStartArray();
            foreach (var ev in events)
            {
                long before = json.BytesCommitted + json.BytesPending;
                LogEventJsonWriter.Write(json, ev);
                unsent += json.BytesCommitted + json.BytesPending - before;
                if (lines)
                {
                    // One document to a line, and to the writer: a second root is refused.
                    json.Flush();
                    body.Write("\n"u8);
                    json.Reset();
                }
                if (unsent < SendBytes) continue;
                json.Flush();
                await body.FlushAsync(ctx.RequestAborted);
                unsent = 0;
            }
            if (!lines) json.WriteEndArray();
        }
        await body.FlushAsync(ctx.RequestAborted);
    }

    private static async Task WriteCsvAsync(HttpContext ctx, List<LogEvent> events)
    {
        // With the mark a spreadsheet tells UTF-8 by. Asynchronous writes only: Kestrel refuses the others.
        await using var csv = new StreamWriter(ctx.Response.Body, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true), leaveOpen: true)
        {
            NewLine = "\r\n",
        };
        await csv.WriteLineAsync("\"@t\",\"@mt\",\"@l\",\"@service\",\"id\",\"props\"");
        foreach (var ev in events)
        {
            string row = string.Join(',',
                CsvField(ev.Timestamp.ToString("O", CultureInfo.InvariantCulture)),
                CsvField(ev.MessageTemplate),
                CsvField(LogLevelExtensions.ToSeqString(ev.Level)),
                CsvField(ev.ServiceName),
                CsvField(ev.Id.RawValue.ToString(CultureInfo.InvariantCulture)),
                CsvField(PropsOf(ev)));
            await csv.WriteLineAsync(row.AsMemory(), ctx.RequestAborted);
        }
        await csv.FlushAsync(ctx.RequestAborted);
    }

    private static string PropsOf(LogEvent ev)
    {
        if (ev.Properties is not { Count: > 0 } props) return "";
        var buffer = new ArrayBufferWriter<byte>();
        using (var json = new Utf8JsonWriter(buffer, PropsJson)) LogEventJsonWriter.WriteDynamicMap(json, props);
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    /// <summary>
    /// A quoted cell. A log holds text a stranger wrote, and one that starts so would be run as a
    /// formula: it gets an apostrophe, as in the client's own CSV (query-cells.ts, <c>csvField</c>).
    /// </summary>
    internal static string CsvField(string? value)
    {
        string text = value ?? "";
        if (text.Length > 0 && text[0] is '=' or '+' or '-' or '@' or '\t' or '\r'
            && !double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out _))
            text = "'" + text;
        return $"\"{text.Replace("\"", "\"\"")}\"";
    }
}
