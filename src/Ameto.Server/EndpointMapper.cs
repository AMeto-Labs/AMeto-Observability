using System.Globalization;
using System.Linq;
using System.Text.Json;
using Ameto.Core;
using Ameto.Ingestion;
using Ameto.Query;
using Ameto.Query.Filtering;
using Ameto.Server.Auth;
using Ameto.Storage;
using Ameto.Tracing;
using Microsoft.AspNetCore.Mvc;

namespace Ameto.Server;

/// <summary>Wire all Ameto HTTP endpoints onto the application.</summary>
public static class EndpointMapper
{
    public static void MapAmetoEndpoints(this WebApplication app)
    {        // ── Health ────────────────────────────────────────────────────────────
        app.MapGet("/health", () => Results.Ok(new { status = "ok", utc = DateTimeOffset.UtcNow }));

        // ── Stats ─────────────────────────────────────────────────────────────
        // The log store's counters for the Statistics page: the segment catalogue summed, with the
        // span of time it covers. A closed store (#95) is refused like every other read of it, so
        // the page shows the store's own sentence rather than zeros.
        app.MapGet("/api/stats", (StorageEngine storage) =>
        {
            if (LogStoreGate.IsClosed(storage)) return LogStoreGate.Closed;

            var  segs = storage.GetSegments(null, null);
            var  counts = storage.CountsSummaries;   // once, so its three numbers belong to one pass
            long events = 0, compressed = 0, uncompressed = 0, oldest = long.MaxValue, newest = long.MinValue;
            for (int i = 0; i < segs.Count; i++)
            {
                var s = segs[i];
                events       += s.EventCount;
                compressed   += s.CompressedBytes;
                uncompressed += s.UncompressedBytes;
                if (s.MinTimestampTicks < oldest) oldest = s.MinTimestampTicks;
                if (s.MaxTimestampTicks > newest) newest = s.MaxTimestampTicks;
            }
            return Results.Ok(new
            {
                segments          = segs.Count,
                totalEvents       = events,
                compressedBytes   = compressed,
                uncompressedBytes = uncompressed,
                // The earliest and latest event any segment holds — null with no segments.
                oldestTimestamp   = segs.Count == 0 ? null : new DateTimeOffset(oldest, TimeSpan.Zero).ToString("O"),
                newestTimestamp   = segs.Count == 0 ? null : new DateTimeOffset(newest, TimeSpan.Zero).ToString("O"),
                // The counts backfill (counts.db) as of its last pass over a whole catalog.
                countsSummaries   = new
                {
                    segments   = counts.Segments,
                    summarised = counts.Summarised,
                    asOf       = counts.AsOf?.ToString("O"),
                },
            });
        }).RequireAuthorization(AuthServiceExtensions.PolicyViewStats);

        // ── Ingest: POST /api/events  (CLEF msgpack batch) ───────────────────
        // Hot path: validated via in-memory ApiKeyCache (no JWT, no DB hit).
        //
        // NOT an async lambda: it hands back the handler's own task (round-6 review, the LOW on the frames above
        // a log request). The handler yields first (round-5 H-G), so every request now suspends, and an async
        // frame here was boxed on every one: a box that could not be allocated answered 500 while the handler,
        // already queued by its yield, went on to write the batch — which a Seq client's retry stored again.
        // The frames above this one are ASP.NET Core's and the app's middleware: see IngestionEndpoint.HandleAsync.
        app.MapPost("/api/events", (HttpContext ctx, IngestionEndpoint ingestion, ApiKeyCache cache) =>
        {
            var key = Ameto.Ingestion.ApiKeyHeader.Extract(ctx.Request);
            if (key is null || !cache.Validate(key.AsSpan(), Ameto.Ingestion.ApiKeyPermissions.Logs))
            {
                ctx.Response.StatusCode  = StatusCodes.Status401Unauthorized;
                ctx.Response.ContentType = "application/json";
                return ctx.Response.WriteAsync("{\"error\":\"Valid API key with Logs permission required.\"}");
            }
            return ingestion.HandleAsync(ctx);
        });

        // ── Query: GET /api/events  (SSE stream) ─────────────────────────────
        // Streams matching events as Server-Sent Events (one per data: line),
        // then signals completion with "event: done".
        // Query parameters:
        //   filter — Seq Filter Expression
        //   from   — ISO-8601 lower bound (inclusive)
        //   to     — ISO-8601 upper bound (inclusive)
        //   count  — max results (default 500)
        //   dir    — forward | backward (default backward)
        //   levels — comma-separated level names (omit = all levels)
        app.MapGet("/api/events", async (
            HttpContext           ctx,
            IQueryExecutor        executor,
            StorageEngine         storage,
            [FromServices] ITraceProvider? traces,
            QueryGuard            guard,
            ILoggerFactory        loggerFactory,
            string?               filter   = null,
            string?               from     = null,
            string?               to       = null,
            int                   count    = 500,
            string?               dir      = null,
            string?               afterId  = null,
            long?                 afterTs  = null,
            string?               levels   = null) =>
        {
            // EVERYTHING THAT CAN BE REJECTED IS CHECKED BEFORE THE RESPONSE IS COMMITTED.
            // The stream used to open first and parse afterwards, so a malformed date or a
            // filter with a syntax error produced 200 OK followed by a stream that just
            // died — no status, no message, indistinguishable from "no results" — while a
            // 400 with the parser's own diagnostic was sitting right there.
            if (!TryParseWindow(from, to, out var fromUtc, out var toUtc, out string? windowError))
                return Results.BadRequest(new { error = windowError });

            if (!TryCompileFilter(filter, out string? filterError, subqueries: true))
                return Results.BadRequest(new { error = filterError });

            // The rows are events, and a subquery may be asked of the spans: that takes the right to them too.
            var alsoReads = FilterScan.SourcesOf(filter);
            if (QueryEndpointMapper.Refusal(ctx.User, alsoReads, traces) is { } notTheirs) return notTheirs;

            // afterId is the raw 64-bit Snowflake EventId; combined with afterTs it forms
            // the (ts, id) cursor used by the keyset pagination in QueryExecutor.
            Ameto.Core.EventId? cursor = null;
            if (!string.IsNullOrEmpty(afterId) && ulong.TryParse(afterId, out var raw))
                cursor = new Ameto.Core.EventId(raw);

            var levelSet = ParseLevels(levels);

            var request = new QueryRequest
            {
                Filter              = filter,
                FromUtc             = fromUtc,
                ToUtc               = toUtc,
                Count               = Math.Clamp(count, 1, 10_000),
                Direction           = "forward".Equals(dir, StringComparison.OrdinalIgnoreCase)
                                          ? QueryDirection.Forward : QueryDirection.Backward,
                AfterEventId        = cursor,
                AfterTimestampTicks = afterTs,
                Levels              = levelSet,
            };

            // A closed log store (#95), refused before the stream opens: once it has, the only
            // answer left is a stream that dies.
            if (LogStoreGate.IsClosed(storage)) return LogStoreGate.Closed;

            QueryGuard.Lease? lease;
            QueryGuard.Claim? claim = null;
            try { lease = await guard.TryEnterAsync(ctx.RequestAborted, out claim); }
            catch (Exception e)
            {
                // This await can be this endpoint's first real suspension, where its state machine is
                // boxed: a box that cannot be allocated throws here with the guard's wait still pending
                // (round-5 H-G). Abandoned, a slot that wait takes goes back to the guard; a cancelled
                // wait took none. A catch, not a finally: that throw skips finallys.
                claim?.Abandon();
                if (e is OperationCanceledException) return Results.Empty;   // client left the queue
                throw;
            }
            if (lease is null)
                return Refused(ctx);

            using (lease)
            {
                // AND AFTER THE QUEUE: a search that waited for its slot while the store closed
                // would otherwise open a 200 stream and fail inside it.
                if (QueryEndpointMapper.Closed(QuerySource.Events | alsoReads, storage, traces) is { } closed) return closed;

                ctx.Response.ContentType = "text/event-stream";
                ctx.Response.Headers.CacheControl = "no-store";   // log rows are not kept in the browser's cache
                ctx.Response.Headers.Connection   = "keep-alive";
                using var packed = GzipResponseStream.For(ctx);
                await ctx.Response.Body.FlushAsync(ctx.RequestAborted);

                using var deadline = guard.StartDeadline(ctx.RequestAborted);
                using var sse      = new SseJsonWriter(packed ?? ctx.Response.Body);
                try
                {
                    // Straight from the event: no DTO, no reflection resolver, no
                    // Timestamp/Id/trace/span ToString per row, and the frames coalesce in
                    // the writer's buffer instead of taking a socket send each. The writer
                    // drives the enumerator itself so it can send the rows found so far
                    // whenever the scan makes it wait. Nothing under the executor waits on its
                    // own — the reader decodes inline, the hot tier is RAM, the merge never
                    // blocks — so the executor makes the scan wait on purpose, at least every
                    // 50 ms of synchronous work (ScanPace). Rows found together still share a
                    // send, and a sparse search shows each row within about that much scanning
                    // of finding it rather than at `done`. The terminal frame below puts whatever
                    // is still buffered on the wire with it, which is why there is no explicit
                    // flush here — every exit from this block except a client disconnect writes one.
                    //
                    // A filter with `in (select …)` in it asks the events a question of its own first,
                    // under the same budget. What it could not find in full is said after the rows.
                    IQueryExecutor source  = executor;
                    string?        missing = null;
                    if (alsoReads != 0)
                    {
                        var scan = await FilterScan.PrepareAsync(
                            executor, filter, fromUtc, toUtc, deadline.Token, spans: QueryEndpointMapper.SpansOf(traces));
                        // A trace store that closed under the subquery found nothing and does not say so: "not in" that is everything.
                        if (QueryEndpointMapper.Closed(alsoReads & QuerySource.Spans, storage, traces) is not null)
                        {
                            await SafeErrorAsync(sse, QueryEndpointMapper.ClosedTracesMessage, ctx);
                            return Results.Empty;
                        }
                        source  = scan;
                        missing = scan.PartialReason;
                    }
                    await sse.WriteLogEventsAsync(source.ExecuteAsync(request, deadline.Token), deadline.Token);

                    // CHECKED AFTER THE LOOP, not only in a catch filter: the executor turns
                    // cancellation into a normal end-of-stream on its hot paths (a
                    // `yield break` per event and per merge step), so a budget that expires
                    // while rows are actually flowing raises nothing at all — and writing
                    // `done` there would report a truncated result as a complete one, which
                    // is the exact failure this budget exists to make visible.
                    if (deadline.TimedOut)      await TimedOutAsync(sse, guard, ctx);
                    else if (missing is not null) await SafeErrorAsync(sse, $"Results shown are partial: {missing}.", ctx);
                    else                        await sse.WriteDoneAsync(ctx.RequestAborted);
                }
                catch (OperationCanceledException) when (deadline.TimedOut)
                {
                    await TimedOutAsync(sse, guard, ctx);
                }
                catch (OperationCanceledException) { /* client disconnected */ }
                catch (ObjectDisposedException) when (LogStoreGate.IsClosed(storage))
                {
                    await SafeErrorAsync(sse, LogStoreGate.ClosedMessage, ctx);   // the store closed under the scan
                }
                catch (Exception ex)
                {
                    loggerFactory.CreateLogger(QueryLogCategory)
                                 .LogError(ex, "Search failed after the stream had opened");
                    // The client gets a stable sentence; the exception text can name segment
                    // paths and internals, and it is already in the log where it belongs.
                    await SafeErrorAsync(sse, "The search failed while streaming results. See the server log for details.", ctx);
                }
            }
            return Results.Empty;
        }).RequireAuthorization(AuthServiceExtensions.PolicyViewLogs);

        // ── Single event: GET /api/events/{id} ────────────────────────────────
        // Returns one event by its 64-bit Snowflake EventId (decimal string), as CLEF JSON.
        app.MapGet("/api/events/{id}", async (
            HttpContext     ctx,
            IQueryExecutor  executor,
            StorageEngine   storage,
            QueryGuard      guard,
            string          id) =>
        {
            if (!ulong.TryParse(id, out var raw))
                return Results.BadRequest(new { error = $"'{id}' is not a valid event id." });

            var filter = $"@id = {raw}";
            if (!TryCompileFilter(filter, out string? filterError))
                return Results.BadRequest(new { error = filterError });

            var request = new QueryRequest
            {
                Filter    = filter,
                Count     = 1,
                Direction = QueryDirection.Backward,
            };

            QueryGuard.Lease? lease;
            QueryGuard.Claim? claim = null;
            try { lease = await guard.TryEnterAsync(ctx.RequestAborted, out claim); }
            catch (Exception e)
            {
                claim?.Abandon();
                if (e is OperationCanceledException) return Results.Empty;
                throw;
            }
            if (lease is null) return Refused(ctx);

            using (lease)
            {
                if (LogStoreGate.IsClosed(storage)) return LogStoreGate.Closed;
                using var deadline = guard.StartDeadline(ctx.RequestAborted);
                try
                {
                    var found = await executor.ExecuteAsync(request, deadline.Token)
                        .FirstOrDefaultAsync(ctx.RequestAborted);
                    if (found is null)
                        return Results.Json(new { error = "Event not found." }, statusCode: StatusCodes.Status404NotFound);

                    ctx.Response.ContentType = "application/json; charset=utf-8";
                    var writer = new Utf8JsonWriter(ctx.Response.BodyWriter);
                    await using (writer.ConfigureAwait(false))
                    {
                        LogEventJsonWriter.Write(writer, found);
                        await writer.FlushAsync(ctx.RequestAborted);
                    }
                    await ctx.Response.BodyWriter.FlushAsync(ctx.RequestAborted);
                    return Results.Empty;
                }
                catch (OperationCanceledException) when (deadline.TimedOut) { return TimedOutJson(guard); }
                catch (OperationCanceledException) { return Results.Empty; }
                catch (ObjectDisposedException) when (LogStoreGate.IsClosed(storage)) { return LogStoreGate.Closed; }
            }
        }).RequireAuthorization(AuthServiceExtensions.PolicyViewLogs);

        // ── Export: GET /api/events/export ────────────────────────────────────
        // Exports selected events by id in json / jsonl / csv.
        //   ids   — comma-separated event ids (decimal)
        //   format — json | jsonl | csv  (default json)
        app.MapGet("/api/events/export", async (
            HttpContext     ctx,
            IQueryExecutor  executor,
            StorageEngine   storage,
            QueryGuard      guard,
            string?         ids,
            string?         format) =>
        {
            if (string.IsNullOrWhiteSpace(ids))
                return Results.BadRequest(new { error = "ids is required." });

            var idList = ids.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(s => ulong.TryParse(s, out _))
                .ToList();
            if (idList.Count == 0)
                return Results.BadRequest(new { error = "No valid event ids in 'ids'." });

            var fmt = (format ?? "json").ToLowerInvariant();
            if (fmt is not "json" and not "jsonl" and not "csv")
                return Results.BadRequest(new { error = "format must be json, jsonl or csv." });

            var filter = string.Join(" or ", idList.Select(raw => $"@id = {raw}"));
            if (!TryCompileFilter(filter, out string? filterError))
                return Results.BadRequest(new { error = filterError });

            var request = new QueryRequest
            {
                Filter    = filter,
                Count     = idList.Count,
                Direction = QueryDirection.Backward,
            };

            QueryGuard.Lease? lease;
            QueryGuard.Claim? claim = null;
            try { lease = await guard.TryEnterAsync(ctx.RequestAborted, out claim); }
            catch (Exception e)
            {
                claim?.Abandon();
                if (e is OperationCanceledException) return Results.Empty;
                throw;
            }
            if (lease is null) return Refused(ctx);

            using (lease)
            {
                if (LogStoreGate.IsClosed(storage)) return LogStoreGate.Closed;
                using var deadline = guard.StartDeadline(ctx.RequestAborted);
                var results = new List<LogEvent>();
                try
                {
                    await foreach (var ev in executor.ExecuteAsync(request, deadline.Token))
                        results.Add(ev);
                }
                catch (ObjectDisposedException) when (LogStoreGate.IsClosed(storage))
                {
                    await LogStoreGate.Closed.ExecuteAsync(ctx);
                    return Results.Empty;
                }
                catch (OperationCanceledException) when (deadline.TimedOut) { return TimedOutJson(guard); }
                catch (OperationCanceledException) { return Results.Empty; }

                if (fmt == "csv")
                {
                    ctx.Response.ContentType = "text/csv; charset=utf-8";
                    await using var writer = new StreamWriter(ctx.Response.Body, leaveOpen: true);
                    writer.WriteLine("\"@t\",\"@mt\",\"@l\",\"@service\",\"id\",\"props\"");
                    foreach (var ev in results)
                    {
                        var props = ev.Properties is { } p
                            ? $"\"{string.Join("; ", p.Select(kv => $"{kv.Key}={kv.Value}"))}\""
                            : "\"\"";
                        writer.WriteLine($"\"{ev.Timestamp:O}\",\"{ev.MessageTemplate}\",\"{ev.Level}\",\"{ev.ServiceName ?? ""}\",{ev.Id.RawValue},{props}");
                    }
                    await writer.FlushAsync(ctx.RequestAborted);
                    return Results.Empty;
                }

                ctx.Response.ContentType = fmt == "jsonl" ? "application/jsonl; charset=utf-8" : "application/json; charset=utf-8";
                var json = new Utf8JsonWriter(ctx.Response.BodyWriter);
                await using (json.ConfigureAwait(false))
                {
                    if (fmt == "json")
                        json.WriteStartArray();
                    foreach (var ev in results)
                        LogEventJsonWriter.Write(json, ev);
                    if (fmt == "json")
                        json.WriteEndArray();
                    await json.FlushAsync(ctx.RequestAborted);
                }
                await ctx.Response.BodyWriter.FlushAsync(ctx.RequestAborted);
                return Results.Empty;
            }
        }).RequireAuthorization(AuthServiceExtensions.PolicyViewLogs);

        // ── Aggregation: GET /api/events/aggregate ────────────────────────────
        // `select count(*) where @l = 'Error' group by @service limit 20`.
        //
        // A separate endpoint because the answer is a different SHAPE: a table with its own
        // columns, not a stream of events, so it cannot arrive on the SSE channel the search
        // uses. The scan underneath is the ordinary one — same compilation of the where-clause,
        // same index hints, same tier merge — and it is guarded like any other search.
        app.MapGet("/api/events/aggregate", async (
            HttpContext    ctx,
            IQueryExecutor executor,
            StorageEngine  storage,
            QueryGuard     guard,
            ILoggerFactory loggerFactory,
            string?        filter = null,
            string?        from   = null,
            string?        to     = null) =>
        {
            if (!TryParseWindow(from, to, out var fromUtc, out var toUtc, out string? windowError))
                return Results.BadRequest(new { error = windowError });

            // Parse, not TryParse: the caller came to THIS endpoint, so anything that is not an
            // aggregation is their mistake and deserves to be named. TryParse's job is the
            // opposite — to decline quietly so free text stays free text — and it belongs on
            // the search path, not here.
            Ameto.Query.Filtering.AggregationQuery query;
            try
            {
                query = Ameto.Query.Filtering.AggregationParser.Parse(filter);
            }
            catch (Exception ex)
            {
                return Results.BadRequest(new { error = $"Invalid aggregation: {ex.Message}" });
            }

            QueryGuard.Lease? lease;
            QueryGuard.Claim? claim = null;
            try { lease = await guard.TryEnterAsync(ctx.RequestAborted, out claim); }
            catch (Exception e)
            {
                claim?.Abandon();   // a wait whose caller's await threw owes the guard its slot (see /api/events)
                if (e is OperationCanceledException) return Results.Empty;
                throw;
            }
            if (lease is null) return Refused(ctx);

            var now     = DateTimeOffset.UtcNow;
            var toBound = toUtc   ?? now;
            var fromBnd = fromUtc ?? toBound.AddDays(-1);

            using (lease)
            {
                if (LogStoreGate.IsClosed(storage)) return LogStoreGate.Closed;   // #95, after the queue
                using var deadline = guard.StartDeadline(ctx.RequestAborted);
                try
                {
                    var result = await new Ameto.Query.AggregationExecutor(executor, headerScan: storage)
                        .ExecuteAsync(query, fromBnd, toBound, deadline.Token);

                    var rows = new AggregationRowDto[result.Rows.Count];
                    for (int i = 0; i < rows.Length; i++)
                        rows[i] = new AggregationRowDto { Key = result.Rows[i].Key, Values = result.Rows[i].Values };

                    return Results.Json(new AggregationResponse
                    {
                        From          = fromBnd.ToString("O"),
                        To            = toBound.ToString("O"),
                        KeyColumns    = [.. result.KeyColumns],
                        ValueColumns  = [.. result.ValueColumns],
                        Rows          = rows,
                        Scanned       = result.Scanned,
                        GroupsFound   = result.GroupsFound,
                        Partial       = result.Partial,
                        PartialReason = result.PartialReason,
                    }, AggregationJsonContext.Default.AggregationResponse);
                }
                catch (OperationCanceledException) when (deadline.TimedOut) { return TimedOutJson(guard); }
                catch (OperationCanceledException) { return Results.Empty; }   // client left
                catch (ObjectDisposedException) when (LogStoreGate.IsClosed(storage)) { return LogStoreGate.Closed; }
                catch (Exception ex)
                {
                    loggerFactory.CreateLogger(QueryLogCategory).LogError(ex, "Aggregation failed");
                    return Results.Json(
                        new { error = "The aggregation failed. See the server log for details." },
                        statusCode: StatusCodes.Status500InternalServerError);
                }
            }
        }).RequireAuthorization(AuthServiceExtensions.PolicyViewLogs);

        // ── Query validation: GET /api/events/validate ────────────────────────
        // Why this exists: EventSource cannot read the BODY of a non-200 response — a
        // browser sees only "connection failed" — so the 400 the stream endpoints now
        // return is invisible to the one client that most needs the message. The UI asks
        // here when a stream dies before delivering anything, and gets the diagnostic the
        // stream could not hand it. Any other HTTP client just reads the 400 directly.
        // live=true asks for the live tail, which takes no subquery where a search does.
        app.MapGet("/api/events/validate", (
            HttpContext ctx,
            [FromServices] ITraceProvider? traces,
            string? filter = null,
            string? from   = null,
            string? to     = null,
            bool    live   = false) =>
        {
            if (!TryParseWindow(from, to, out _, out _, out string? windowError))
                return Results.BadRequest(new { error = windowError });
            if (!TryCompileFilter(filter, out string? filterError, subqueries: !live))
                return Results.BadRequest(new { error = filterError });
            return QueryEndpointMapper.Refusal(ctx.User, FilterScan.SourcesOf(filter), traces) ?? Results.Ok(new { ok = true });
        }).RequireAuthorization(AuthServiceExtensions.PolicyViewLogs);

        // ── Distinct property names: GET /api/events/props ───────────────────
        // Returns sorted unique property keys from the last 24 h (up to 5 000 events sampled).
        app.MapGet("/api/events/props", async (HttpContext ctx, IQueryExecutor executor, StorageEngine storage, QueryGuard guard) =>
        {
            var request = new QueryRequest
            {
                FromUtc   = DateTimeOffset.UtcNow.AddDays(-1),
                Count     = 5_000,
                Direction = QueryDirection.Backward,
            };

            // Guarded like the search it is: this scans up to 5 000 events over a day and
            // competes for exactly the mmap and decompression the limit exists to ration.
            QueryGuard.Lease? lease;
            QueryGuard.Claim? claim = null;
            try { lease = await guard.TryEnterAsync(ctx.RequestAborted, out claim); }
            catch (Exception e)
            {
                claim?.Abandon();   // a wait whose caller's await threw owes the guard its slot (see /api/events)
                if (e is OperationCanceledException) return Results.Empty;
                throw;
            }
            if (lease is null) return Refused(ctx);

            using (lease)
            {
                if (LogStoreGate.IsClosed(storage)) return LogStoreGate.Closed;   // #95, after the queue
                using var deadline = guard.StartDeadline(ctx.RequestAborted);
                var props = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
                try
                {
                    await foreach (var ev in executor.ExecuteAsync(request, deadline.Token))
                    {
                        if (ev.Properties is null) continue;
                        foreach (var key in ev.Properties.Keys)
                            props.Add(key);
                    }
                }
                catch (ObjectDisposedException) when (LogStoreGate.IsClosed(storage)) { return LogStoreGate.Closed; }
                catch (OperationCanceledException) when (deadline.TimedOut) { return TimedOutJson(guard); }
                // The unfiltered partner the other guarded endpoints all have. A closed tab
                // cancels the linked token while TimedOut stays FALSE — it is a disconnect, not
                // a budget — so the filter above does not match and there was nothing left to
                // catch it: an ordinary client going away threw out of the delegate.
                catch (OperationCanceledException) { return Results.Empty; }
                if (deadline.TimedOut) return TimedOutJson(guard);
                return Results.Ok(props.ToArray());
            }
        }).RequireAuthorization(AuthServiceExtensions.PolicyViewLogs);

        // ── Distinct services: GET /api/events/services ───────────────────────
        // Returns sorted unique values of the events' @service (or, failing that, their
        // ApplicationContext property) from the last 7 days (up to 10 000 events sampled) —
        // fast index-friendly scan.
        app.MapGet("/api/events/services", async (HttpContext ctx, IQueryExecutor executor, StorageEngine storage, QueryGuard guard,
            int days = 7) =>
        {
            var request = new QueryRequest
            {
                FromUtc   = DateTimeOffset.UtcNow.AddDays(-Math.Clamp(days, 1, 90)),
                Count     = 10_000,
                Direction = QueryDirection.Backward,
            };

            QueryGuard.Lease? lease;
            QueryGuard.Claim? claim = null;
            try { lease = await guard.TryEnterAsync(ctx.RequestAborted, out claim); }
            catch (Exception e)
            {
                claim?.Abandon();   // a wait whose caller's await threw owes the guard its slot (see /api/events)
                if (e is OperationCanceledException) return Results.Empty;
                throw;
            }
            if (lease is null) return Refused(ctx);

            using (lease)
            {
                if (LogStoreGate.IsClosed(storage)) return LogStoreGate.Closed;   // #95, after the queue
                using var deadline = guard.StartDeadline(ctx.RequestAborted);
                var services = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
                try
                {
                    await foreach (var ev in executor.ExecuteAsync(request, deadline.Token))
                    {
                        // Prefer the @service header, fall back to ApplicationContext (Serilog)
                        var svc = ev.ServiceName
                            ?? (ev.Properties?.TryGetValue("ApplicationContext", out var v) == true
                                ? v?.ToString() : null);
                        if (!string.IsNullOrWhiteSpace(svc))
                            services.Add(svc);
                    }
                }
                catch (ObjectDisposedException) when (LogStoreGate.IsClosed(storage)) { return LogStoreGate.Closed; }
                catch (OperationCanceledException) when (deadline.TimedOut) { return TimedOutJson(guard); }
                // The unfiltered partner the other guarded endpoints all have. A closed tab
                // cancels the linked token while TimedOut stays FALSE — it is a disconnect, not
                // a budget — so the filter above does not match and there was nothing left to
                // catch it: an ordinary client going away threw out of the delegate.
                catch (OperationCanceledException) { return Results.Empty; }
                if (deadline.TimedOut) return TimedOutJson(guard);
                return Results.Ok(services.ToArray());
            }
        }).RequireAuthorization(AuthServiceExtensions.PolicyViewLogs);

        // ── Event counts by service + level over time: GET /api/events/counts ─
        // Powers the "Log events" chart / stats. Buckets per-service AND per-level
        // event counts over [from, to] by scanning event HEADERS only — no LogEvent,
        // Properties, message or exception is ever materialised (see
        // StorageEngine.AggregateLogVolumeAsync). Results are dense, chart-ready arrays.
        //   from    — ISO-8601 lower bound (default: now - 24h)
        //   to      — ISO-8601 upper bound (default: now)
        //   bucket  — bucket size in seconds (default: auto from the range)
        //   limit   — accepted for backward compatibility; the header scan is cheap
        //             enough to always cover the full window, so it no longer bounds it.
        //   service — restrict to a single service (case-insensitive)
        //
        // Cheap is relative. A segment wholly inside the window is counted from its summary in
        // counts.db when the bucket is a whole number of 15-minute slots (every Statistics
        // preset's is; see SegmentCountsSummary and SegmentCountsStore), so a wide window decodes
        // only the segments its edges cut and walks the hot tier. But a scan LZ4-decodes every
        // block it reads, and it still reads everything for a grid that is not whole slots, once
        // EVER for a segment written before summaries existed that the backfill has not reached
        // yet (the first wide windows after the upgrade), and every time for a segment whose
        // summary could not be built. That can be a search's worth over a busy store, so a
        // window wider than WideCountsWindow takes a search slot and runs
        // under the search budget, exactly as /api/events/aggregate does — 503 when the guard is
        // full, 504 when the budget runs out. A window of seven days or less keeps the unguarded
        // path. The client's one caller is the Statistics page's Logs band, whose 1d and 3d stay
        // under the threshold; its 7d asks from the bucket grid, so that window is seven days plus
        // up to one 2-hour step and takes a slot like 14d, 1m and 3m.
        app.MapGet("/api/events/counts", async (
            HttpContext           ctx,
            StorageEngine         storage,
            LogVolumeCountsCache  cache,
            QueryGuard            guard,
            string?               from    = null,
            string?               to      = null,
            int?                  bucket  = null,
            int                   limit   = 50_000,
            string?               service = null) =>
        {
            _ = limit; // retained for API compatibility; no longer caps the scan.

            // A malformed date is a 400 with the parameter named, not an unhandled parse
            // exception surfacing as a 500 on a dashboard poll.
            if (!TryParseInstant(to,   "to",   out var toParsed,   out string? toError))   return Results.BadRequest(new { error = toError });
            if (!TryParseInstant(from, "from", out var fromParsed, out string? fromError)) return Results.BadRequest(new { error = fromError });

            var now     = DateTimeOffset.UtcNow;
            var toUtc   = toParsed   ?? now;
            var fromUtc = fromParsed ?? toUtc.AddDays(-1);
            // Rejected rather than silently swapped, like every other query endpoint: a
            // chart that quietly answers a different question than the one asked is the
            // harder bug to notice.
            if (fromUtc > toUtc)
                return Results.BadRequest(new { error = "'from' is later than 'to'." });

            CountsAxis(fromUtc, toUtc, bucket, out int bucketSeconds, out long minB, out int nBuckets);
            long maxB = minB + nBuckets - 1;

            var svcFilter = string.IsNullOrEmpty(service) ? null : service;

            // A closed log store (#95) — asked BEFORE the cache, so a closed store is refused rather
            // than served the last answer it gave while open for as long as that stays cached.
            if (LogStoreGate.IsClosed(storage)) return LogStoreGate.Closed;

            // Cache keyed on the bucket grid so drifting "now" bounds still hit within a TTL. Asked
            // before the guard: a cached answer costs nothing and should take no slot.
            var cacheKey = new CountsCacheKey(minB, maxB, bucketSeconds, svcFilter);
            if (cache.TryGet(cacheKey, out var cached))
                return Results.Json(cached, EventCountsJsonContext.Default.EventCountsResponse);
            int counting = cache.Generation;   // an answer counted across a clearing of the cache is not kept

            // AND AFTER THE READ, before anything is cached: a store that closed during it either
            // threw (its snapshot refuses once the teardown has collected its tiers) or answered
            // from a teardown in progress. Neither is a count to serve, or to keep serving.
            LogVolumeCounts result;
            if (toUtc - fromUtc > WideCountsWindow)
            {
                QueryGuard.Lease? lease;
                QueryGuard.Claim? claim = null;
                try { lease = await guard.TryEnterAsync(ctx.RequestAborted, out claim); }
                catch (Exception e)
                {
                    claim?.Abandon();   // a wait whose caller's await threw owes the guard its slot (see /api/events)
                    if (e is OperationCanceledException) return Results.Empty;
                    throw;
                }
                if (lease is null) return Refused(ctx);

                using (lease)
                {
                    if (LogStoreGate.IsClosed(storage)) return LogStoreGate.Closed;   // #95, after the queue
                    using var deadline = guard.StartDeadline(ctx.RequestAborted);
                    try
                    {
                        result = await storage.AggregateLogVolumeAsync(
                            fromUtc, toUtc, minB, bucketSeconds, nBuckets, svcFilter, deadline.Token);
                    }
                    catch (OperationCanceledException) when (deadline.TimedOut) { return TimedOutJson(guard); }
                    catch (OperationCanceledException) { return Results.Empty; }   // client left
                    catch (ObjectDisposedException) when (LogStoreGate.IsClosed(storage)) { return LogStoreGate.Closed; }
                }
            }
            else
            {
                try
                {
                    result = await storage.AggregateLogVolumeAsync(
                        fromUtc, toUtc, minB, bucketSeconds, nBuckets, svcFilter, ctx.RequestAborted);
                }
                catch (ObjectDisposedException) when (LogStoreGate.IsClosed(storage)) { return LogStoreGate.Closed; }
            }
            if (LogStoreGate.IsClosed(storage)) return LogStoreGate.Closed;

            var buckets = new long[nBuckets];
            for (int i = 0; i < nBuckets; i++)
                buckets[i] = (minB + i) * bucketSeconds * 1000L; // bucket start, unix ms

            // Top services by count (cap to 25 to bound payload / chart noise). Services
            // are already sorted descending by the aggregator.
            const int maxServices = 25;
            int svcTake = Math.Min(maxServices, result.Services.Count);
            var servicesOut = new CountSeriesDto[svcTake];
            for (int i = 0; i < svcTake; i++)
            {
                var s = result.Services[i];
                servicesOut[i] = new CountSeriesDto { Service = s.Name, Count = s.Count, Points = s.Points };
            }

            var levelsOut = new CountSeriesDto[result.Levels.Count];
            for (int i = 0; i < result.Levels.Count; i++)
            {
                var l = result.Levels[i];
                levelsOut[i] = new CountSeriesDto { Level = l.Name, Count = l.Count, Points = l.Points };
            }

            var response = new EventCountsResponse
            {
                From          = fromUtc.ToString("O"),
                To            = toUtc.ToString("O"),
                BucketSeconds = bucketSeconds,
                Total         = result.Total,
                Sampled       = result.Scanned,
                Truncated     = false, // full-window header scan — never sampled/truncated
                Buckets       = buckets,
                Services      = servicesOut,
                Levels        = levelsOut,
            };

            cache.Set(cacheKey, response, counting);
            return Results.Json(response, EventCountsJsonContext.Default.EventCountsResponse);
        }).RequireAuthorization(AuthServiceExtensions.PolicyViewLogs);

        // ── Counts under a filter: GET /api/events/counts/stream  (SSE) ───────
        // The chart above the log list: the same buckets and levels as /api/events/counts, for
        // the events a FILTER matches. Parameters: filter, from, to, bucket.
        //
        // Every frame is the whole answer so far; the last one before `done` is the answer.
        //
        // A filter the headers can answer — none, levels, one service — is the header count the
        // endpoint above runs, in one frame, and takes a slot only where that one does.
        //
        // Any other filter is a search of the whole window, so it is guarded like one: a slot and
        // the search budget — and, because the page starts one beside every search and it reads
        // far more than the search does, counts hold at most half of the slots between them
        // (QueryGuard.TryEnterCountNow). It is read in slices from the newest end, a frame after each, so the
        // bars appear newest first, and a count the budget stops still says exactly how far back
        // it got (`partial`, with `countedFrom` at the last whole slice) instead of losing what it
        // had. A count stopped before its first slice has nothing to show and ends in
        // `query-error`.
        app.MapGet("/api/events/counts/stream", async (
            HttpContext           ctx,
            IQueryExecutor        executor,
            StorageEngine         storage,
            QueryGuard            guard,
            ILoggerFactory        loggerFactory,
            string?               filter = null,
            string?               from   = null,
            string?               to     = null,
            int?                  bucket = null) =>
        {
            if (!TryParseInstant(to,   "to",   out var toParsed,   out string? toError))   return Results.BadRequest(new { error = toError });
            if (!TryParseInstant(from, "from", out var fromParsed, out string? fromError)) return Results.BadRequest(new { error = fromError });
            if (!TryCompileFilter(filter, out string? filterError))
                return Results.BadRequest(new { error = filterError });

            // The window's defaults are the counts endpoint's, not the list's: a chart has to have
            // two ends. A caller that draws it beside a list sends the list's own bounds.
            var now     = DateTimeOffset.UtcNow;
            var toUtc   = toParsed   ?? now;
            var fromUtc = fromParsed ?? toUtc.AddDays(-1);
            if (fromUtc > toUtc)
                return Results.BadRequest(new { error = "'from' is later than 'to'." });

            CountsAxis(fromUtc, toUtc, bucket, out int bucketSeconds, out long minB, out int nBuckets);
            var buckets = new long[nBuckets];
            for (int i = 0; i < nBuckets; i++)
                buckets[i] = (minB + i) * bucketSeconds * 1000L;

            var  compiled   = Ameto.Query.Filtering.CompiledFilter.Compile(filter);
            bool headerOnly = compiled.TryGetHeaderOnlyShape(out var headerLevels, out string? headerService);

            if (LogStoreGate.IsClosed(storage)) return LogStoreGate.Closed;

            QueryGuard.Lease? lease = null;
            if (!headerOnly)
            {
                // The wait is this loop, in this frame: a try and a pause, the guard's own cadence,
                // for as long as a search would queue. Nothing is held across a pause, so a request
                // that goes away, or a pause that cannot be set up, leaves nothing behind.
                long until = Environment.TickCount64 + (long)guard.QueueWait.TotalMilliseconds;
                for (int pause = 1; ; pause = Math.Min(2 * pause, QueryGuard.QueuePollMaxMs))
                {
                    if (guard.TryEnterCountNow(out var held)) { lease = held; break; }
                    long left = until - Environment.TickCount64;
                    if (left <= 0) return Refused(ctx);
                    try { await Task.Delay((int)Math.Min(pause, left), ctx.RequestAborted); }
                    catch (OperationCanceledException) { return Results.Empty; }
                }
            }
            else if (toUtc - fromUtc > WideCountsWindow)
            {
                QueryGuard.Claim? claim = null;
                try { lease = await guard.TryEnterAsync(ctx.RequestAborted, out claim); }
                catch (Exception e)
                {
                    claim?.Abandon();   // a wait whose caller's await threw owes the guard its slot (see /api/events)
                    if (e is OperationCanceledException) return Results.Empty;
                    throw;
                }
                if (lease is null) return Refused(ctx);
            }

            using (lease)
            {
                if (LogStoreGate.IsClosed(storage)) return LogStoreGate.Closed;   // #95, after the queue (the count's)

                ctx.Response.ContentType = "text/event-stream";
                ctx.Response.Headers.CacheControl = "no-cache";
                ctx.Response.Headers.Connection   = "keep-alive";
                await ctx.Response.Body.FlushAsync(ctx.RequestAborted);

                using var deadline = guard.StartDeadline(ctx.RequestAborted);
                using var sse      = new SseJsonWriter(ctx.Response.Body);
                string outOfTime   = $"The count exceeded its {guard.Timeout.TotalSeconds:0}s budget — narrow the time range or the filter.";
                try
                {
                    if (headerOnly)
                    {
                        var counts = await storage.AggregateLogVolumeAsync(
                            fromUtc, toUtc, minB, bucketSeconds, nBuckets, headerService, deadline.Token);
                        if (LogStoreGate.IsClosed(storage))
                        {
                            await SafeErrorAsync(sse, LogStoreGate.ClosedMessage, ctx);
                            return Results.Empty;
                        }
                        // Under the budget, as every frame below is.
                        await sse.WriteEventAsync(
                            CountsFrame(counts, headerLevels, buckets, bucketSeconds),
                            EventCountsJsonContext.Default.EventCountsFrame, deadline.Token);
                        await SafeDoneAsync(sse, ctx);
                        return Results.Empty;
                    }

                    var scan    = new Ameto.Query.LogVolumeScan(executor, filter, compiled, minB, bucketSeconds, nBuckets);
                    int step    = Math.Max(1, (nBuckets + CountSlices - 1) / CountSlices);
                    int counted = nBuckets;   // the oldest bucket that is whole; nBuckets while none is
                    for (int hi = nBuckets - 1; hi >= 0; hi -= step)
                    {
                        int lo = Math.Max(0, hi - step + 1);

                        // A slice is whole buckets, cut at the window's own ends: the axis starts at
                        // or before `from` and ends at or after `to`. One tick short of the next
                        // bucket, so no instant is in two slices.
                        // The last bucket may end after the last date there is: the window's own end
                        // stands in for an edge that is not a date. (A bucket never begins before the
                        // first one: the axis starts at the bucket `from` is in.)
                        long endSec   = (minB + hi + 1) * bucketSeconds;
                        var sliceFrom = DateTimeOffset.FromUnixTimeSeconds((minB + lo) * bucketSeconds);
                        var sliceTo   = endSec > MaxUnixSeconds ? toUtc : DateTimeOffset.FromUnixTimeSeconds(endSec).AddTicks(-1);
                        if (sliceFrom < fromUtc) sliceFrom = fromUtc;
                        if (sliceTo   > toUtc)   sliceTo   = toUtc;

                        if (!await scan.CountAsync(sliceFrom, sliceTo, deadline.Token)) break;
                        counted = lo;

                        // Under the budget, as the rows of a search are sent: the time a reader takes
                        // to accept a frame is the request's time too. A frame the budget cuts short
                        // does not take the slices already counted with it: the ending below says
                        // how far the count got.
                        try
                        {
                            await sse.WriteEventAsync(
                                CountsFrame(scan, buckets, bucketSeconds, buckets[lo], partial: null),
                                EventCountsJsonContext.Default.EventCountsFrame, deadline.Token);
                        }
                        catch (OperationCanceledException) when (deadline.TimedOut) { break; }
                    }

                    if (counted == 0)
                        await SafeDoneAsync(sse, ctx);
                    else if (!deadline.TimedOut)
                        { /* the client left between two slices */ }
                    else if (counted == nBuckets)
                        await SafeErrorAsync(sse, outOfTime, ctx);
                    else
                        await SafePartialCountAsync(sse, CountsFrame(scan, buckets, bucketSeconds, buckets[counted], outOfTime), ctx);
                }
                catch (OperationCanceledException) when (deadline.TimedOut)
                {
                    await SafeErrorAsync(sse, outOfTime, ctx);
                }
                catch (OperationCanceledException) { /* client disconnected */ }
                catch (ObjectDisposedException) when (LogStoreGate.IsClosed(storage))
                {
                    await SafeErrorAsync(sse, LogStoreGate.ClosedMessage, ctx);   // the store closed under the count
                }
                catch (Exception ex)
                {
                    loggerFactory.CreateLogger(QueryLogCategory)
                                 .LogError(ex, "Count failed after the stream had opened");
                    await SafeErrorAsync(sse, "The count failed. See the server log for details.", ctx);
                }
            }
            return Results.Empty;
        }).RequireAuthorization(AuthServiceExtensions.PolicyViewLogs);

        // ── Live tail: GET /api/events/live  (SSE) ────────────────────────────
        // Streams new events as Server-Sent Events in CLEF JSON format.
        // Parameters: filter, from (default = now).
        //
        // The tail WAITS to be told that something was written — LiveEventSignal, fed by the
        // storage engine's write hook — instead of re-querying on a timer. The old loop ran a
        // forward catalog scan four times a second per open tab and almost always found
        // nothing, each attempt taking a search slot, while the writer knew the exact moment
        // there was anything to find. What a tail may SEE is unchanged: the same query, the
        // same filter, the same (timestamp, id) cursor. An idle tail now costs one poll per
        // LiveTail.MaxWait instead of four a second, and a new event is delivered as soon as
        // the coalescing floor allows rather than up to 250 ms later.
        app.MapGet("/api/events/live", async (
            HttpContext     ctx,
            IQueryExecutor  executor,
            StorageEngine   storage,
            QueryGuard      guard,
            LiveEventSignal signal,
            ServerOptions   options,
            ILoggerFactory  loggerFactory,
            string?         filter  = null,
            string?         from    = null,
            string?         levels  = null) =>
        {
            // Validated before the stream opens, for the same reason as /api/events: a
            // tail that dies on its first poll because of a typo in the filter looked
            // exactly like a tail with nothing to show.
            if (!TryParseInstant(from, "from", out var fromParsed, out string? windowError))
                return Results.BadRequest(new { error = windowError });
            if (!TryCompileFilter(filter, out string? filterError))
                return Results.BadRequest(new { error = filterError });

            // A closed log store (#95), refused while there is still a status line to refuse on.
            if (LogStoreGate.IsClosed(storage)) return LogStoreGate.Closed;

            ctx.Response.ContentType = "text/event-stream";
            ctx.Response.Headers.CacheControl = "no-cache";
            ctx.Response.Headers.Connection    = "keep-alive";
            await ctx.Response.Body.FlushAsync(ctx.RequestAborted);

            // Tail starts from 'from' or now, forward direction, unlimited.
            var fromDt = fromParsed ?? DateTimeOffset.UtcNow;

            // Same parameter, same meaning as on the search: the level selector used to apply
            // to the page's history and be dropped the moment the tail started, so switching
            // to live silently widened the view back to every level.
            var levelSet = ParseLevels(levels);

            var tail     = options.LiveTail;
            int pageSize = Math.Clamp(tail.PageSize, 1, 10_000);
            var maxWait  = tail.MaxWait > TimeSpan.Zero ? tail.MaxWait : TimeSpan.FromSeconds(5);

            Ameto.Core.EventId? cursor = null;
            long?                cursorTs = null;
            int                  refusedInARow = 0;
            bool                 behind        = false;   // the last poll came back full
            // Stamped one second back so the first poll runs immediately.
            long lastPollStamp = System.Diagnostics.Stopwatch.GetTimestamp() - System.Diagnostics.Stopwatch.Frequency;
            long lastFrameStamp = System.Diagnostics.Stopwatch.GetTimestamp();

            // Per-CONNECTION, not per poll: the filter is the same text every time round,
            // so it is compiled once and carried on each request (the executor checks the
            // text matches before trusting it); the deadline's linked source and timer are
            // re-armed per poll instead of rebuilt — a tail polls up to ten times a second.
            var prepared = Ameto.Query.Filtering.CompiledFilter.Compile(filter);
            using var deadline = guard.StartDeadline(ctx.RequestAborted);
            deadline.Disarm();

            using var sse = new SseJsonWriter(ctx.Response.Body);
            try
            {
                // One frame up front, so the stream proves itself open immediately. It used
                // to fall out of the 250 ms poll; now a quiet tail says nothing until its
                // first wait expires, and "connected" should not have to wait that long.
                await sse.WriteKeepaliveAsync(ctx.RequestAborted);
                lastFrameStamp = System.Diagnostics.Stopwatch.GetTimestamp();

                while (!ctx.RequestAborted.IsCancellationRequested)
                {
                    // Coalescing floor. On a busy server the signal fires continuously, and
                    // without this a tail would re-query as fast as searches complete —
                    // taking a slot each time. Events arriving inside the window are simply
                    // delivered together by the next poll.
                    var since = System.Diagnostics.Stopwatch.GetElapsedTime(lastPollStamp);
                    if (since < tail.MinInterval)
                        await Task.Delay(tail.MinInterval - since, ctx.RequestAborted);

                    // THE STREAM NEVER GOES QUIET FOR LONGER THAN MaxWait, whichever way the
                    // loop went round. Tying the keepalive to the park alone was wrong: a
                    // refused poll costs the full queue wait and a tail whose filter matches
                    // nothing on a busy server never parks at all, so either could hold a
                    // connection open for tens of seconds without a byte — long enough for a
                    // proxy to tear it down, and the client has no reconnect.
                    if (System.Diagnostics.Stopwatch.GetElapsedTime(lastFrameStamp) >= maxWait)
                    {
                        await sse.WriteKeepaliveAsync(ctx.RequestAborted);
                        lastFrameStamp = System.Diagnostics.Stopwatch.GetTimestamp();
                    }

                    // Read the version BEFORE polling. An event committed while the poll runs
                    // either appears in its own results or leaves this value behind — never
                    // neither. Reading it afterwards would swallow exactly that window and
                    // the tail would sit still until the next unrelated write.
                    long seen = signal.Version;
                    lastPollStamp = System.Diagnostics.Stopwatch.GetTimestamp();

                    // A tail that is behind drains in BIGGER GULPS, not more often. The floor
                    // above bounds how often a tail may take a search slot, so catching up by
                    // polling faster would trade a lagging tail for starved interactive
                    // searches; and the expensive part of a poll is per-POLL, not per-event —
                    // the hot-tier scan walks and sorts the whole post-cursor match set to
                    // yield one page either way. Without this the drain rate is capped at
                    // PageSize/MinInterval however fast the machine is.
                    int wanted = behind ? Math.Min(pageSize * CatchUpPageFactor, 10_000) : pageSize;

                    var request = new QueryRequest
                    {
                        Filter              = filter,
                        FromUtc             = fromDt,
                        Count               = wanted,
                        Direction           = QueryDirection.Forward,
                        AfterEventId        = cursor,
                        AfterTimestampTicks = cursorTs,
                        Levels              = levelSet,
                        Prepared            = prepared,
                    };

                    int newCount = 0;
                    // A slot per POLL, never for the life of the connection: a tail is open
                    // for hours and would otherwise hold a search slot the whole time.
                    QueryGuard.Lease? lease;
                    QueryGuard.Claim? claim = null;
                    try { lease = await guard.TryEnterAsync(ctx.RequestAborted, out claim); }
                    catch { claim?.Abandon(); throw; }   // a wait whose caller's await threw owes the guard its slot (see /api/events)
                    if (lease is null)
                    {
                        // The server is at its limit. A tail can wait — but not silently
                        // for ever, or the page shows a live view that stopped being live
                        // without ever saying so. It does NOT park on the signal here:
                        // nothing was read, so whatever it would announce is already waiting.
                        if (++refusedInARow >= RefusalsBeforeGivingUp)
                        {
                            await SafeErrorAsync(sse,
                                "The server is busy and the live tail could not keep up. Reconnect in a moment.", ctx);
                            break;
                        }
                        continue;
                    }

                    refusedInARow = 0;
                    using (lease)
                    {
                        // The store closed under an open tail (#95): say so and end, rather than
                        // poll a closed store into an ObjectDisposedException and a "failed" frame.
                        if (LogStoreGate.IsClosed(storage))
                        {
                            await SafeErrorAsync(sse, LogStoreGate.ClosedMessage, ctx);
                            break;
                        }
                        // Bounded like any other search: an unfiltered forward poll over
                        // a wide window is a full-catalog scan, and without a budget it
                        // would hold the slot it took for as long as that takes. A source
                        // that cannot be re-armed is one the client's leaving cancelled, or
                        // one the last budget cancelled — or has only queued the timer that
                        // will: a budget that ran out in the instant between the poll
                        // completing and Disarm, which neither the catch nor the post-poll
                        // check below saw. TimedOut counts that refusal as the timeout it is,
                        // so it is still owed the frame.
                        if (!deadline.TryRearm())
                        {
                            if (deadline.TimedOut)
                                await SafeErrorAsync(sse,
                                    $"The live tail's poll exceeded its {guard.Timeout.TotalSeconds:0}s budget — narrow the filter.", ctx);
                            break;
                        }
                        long rowsBefore = sse.RowsWritten;
                        try
                        {
                            // Straight from the event, as /api/events writes them: no DTO, no
                            // reflection resolver, no Timestamp/Id/trace/span ToString per row,
                            // and the rows of one poll share socket sends instead of taking one
                            // each. The writer drives the enumerator, so the rows found so far go
                            // out whenever the scan makes it wait (ScanPace), and a slow poll
                            // shows each row about as soon as the per-row sends did.
                            await sse.WriteLogEventsAsync(executor.ExecuteAsync(request, deadline.Token), deadline.Token);

                            // THE POLL'S LAST ROWS GO OUT NOW. Coalesced rows left in the buffer
                            // would otherwise wait for whatever the loop writes next — and the
                            // next thing it does is park on the signal, so they would arrive with
                            // the keepalive up to MaxWait later. Every wait in this loop (the
                            // floor, the slot queue, the park) comes after this line, and every
                            // road that skips it leaves the loop: through a query-error frame,
                            // which carries the backlog out with it, or with no client left.
                            await sse.FlushFramesAsync(deadline.Token);
                        }
                        // The executor ends its own scan by yielding when the budget expires,
                        // so the check below is normally reached with no exception at all. The
                        // sends do not end that way: the same token is handed to Body.WriteAsync,
                        // and a client too slow to drain a batch, or a scan step that goes
                        // asynchronous after the budget ran out, turns the expiry into a throw.
                        // Both endings are the same timeout and both owe the client the terminal
                        // query-error below — without this the throw would carry on out to the
                        // outer catch written for a plain disconnect, and the stream would simply
                        // stop instead. A send the spent token refused before the body took
                        // anything leaves its rows buffered, and that query-error carries them
                        // out: nothing here writes them again.
                        catch (OperationCanceledException) when (deadline.TimedOut) { }
                        deadline.Disarm();   // the budget is per poll: stop the clock while parked

                        // The cursor follows the WRITER, not the enumerator: it moves past every
                        // row whose frame was accepted — a refused send's rows included, since
                        // they are still on their way out — and past no row whose frame was not.
                        //
                        // On the TAIL this ordering never decides anything, and saying so is worth
                        // more than implying otherwise: every road that leaves rows unsent also
                        // ends the stream. A refusal arrives as an OperationCanceledException,
                        // TimedOut is sticky, so either the break below or the outer catch follows
                        // it — the cursor set here is never read by another poll. It is the
                        // WRITER's contract that this pins, for the other keyset callers of it,
                        // which do go round again.
                        newCount = (int)(sse.RowsWritten - rowsBefore);
                        if (newCount > 0)
                        {
                            cursor   = sse.LastRowId;
                            cursorTs = sse.LastRowTimestampTicks;
                        }

                        if (deadline.TimedOut)
                        {
                            await SafeErrorAsync(sse,
                                $"The live tail's poll exceeded its {guard.Timeout.TotalSeconds:0}s budget — narrow the filter.", ctx);
                            break;
                        }
                    }

                    if (newCount > 0) lastFrameStamp = System.Diagnostics.Stopwatch.GetTimestamp();

                    // A full page means the cursor stopped short of the backlog, not that the
                    // backlog ended — go round again rather than parking on a tail that is
                    // behind, and ask for more next time. Same for a write that landed while
                    // this poll was reading.
                    behind = newCount >= wanted;
                    if (behind || signal.Version != seen)
                        continue;

                    // Caught up. Park until the writer says otherwise; the timeout is what
                    // keeps the loop turning over for the keepalive above, and the safety net
                    // should a wake-up ever be missed.
                    await signal.WaitAsync(seen, maxWait, ctx.RequestAborted);
                }
            }
            catch (OperationCanceledException) { /* client disconnected */ }
            catch (ObjectDisposedException) when (LogStoreGate.IsClosed(storage))
            {
                await SafeErrorAsync(sse, LogStoreGate.ClosedMessage, ctx);   // the store closed inside a poll
            }
            catch (Exception ex)
            {
                loggerFactory.CreateLogger(QueryLogCategory)
                             .LogError(ex, "Live tail failed after the stream had opened");
                await SafeErrorAsync(sse, "The live tail failed. See the server log for details.", ctx);
            }
            return Results.Empty;
        }).RequireAuthorization(AuthServiceExtensions.PolicyViewLogs);

        // ── Span logs: GET /api/spans/{spanId}/logs ───────────────────────────
        // Returns up to 500 log events that were emitted within the given span.
        // spanId must be a 16-char lowercase hex string (W3C 64-bit span id).
        app.MapGet("/api/spans/{spanId}/logs", async (
            HttpContext    ctx,
            IQueryExecutor executor,
            StorageEngine  storage,
            QueryGuard     guard,
            string         spanId,
            string?        from  = null,
            string?        to    = null,
            int            count = 500) =>
        {
            if (!Ameto.Core.TraceIdHelper.TryParseSpanId(spanId, out _))
            {
                ctx.Response.StatusCode = 400;
                await ctx.Response.WriteAsync("spanId must be a 16-char hex string");
                return;
            }

            if (!TryParseWindow(from, to, out var fromUtc, out var toUtc, out string? windowError))
            {
                ctx.Response.StatusCode = 400;
                await ctx.Response.WriteAsJsonAsync(new { error = windowError }, ctx.RequestAborted);
                return;
            }

            // A filter a segment's page index answers for: an equality on @sp
            string spanFilter = $"@sp = '{spanId}'";

            var request = new QueryRequest
            {
                Filter    = spanFilter,
                FromUtc   = fromUtc,
                ToUtc     = toUtc,
                Count     = Math.Clamp(count, 1, 5_000),
                Direction = QueryDirection.Forward,
            };

            // Guarded and bounded: from/to are optional here, so this is routinely an
            // unbounded-window scan — the shape the budget exists for.
            await WriteGuardedListAsync(ctx, executor, storage, guard, request);
        }).RequireAuthorization(AuthServiceExtensions.PolicyViewLogs);

        // ── Trace logs: GET /api/traces/{traceId}/logs ────────────────────────
        // Returns every log event correlated to the trace (filtered on @tr). This is
        // the primary trace↔logs correlation: logs are written under child spans, so
        // a trace-wide query is what actually surfaces them. The client narrows to a
        // single span by matching @sp on its side.
        // traceId must be a 32-char lowercase hex string (W3C 128-bit trace id).
        app.MapGet("/api/traces/{traceId}/logs", async (
            HttpContext    ctx,
            IQueryExecutor executor,
            StorageEngine  storage,
            QueryGuard     guard,
            string         traceId,
            string?        from  = null,
            string?        to    = null,
            int            count = 2000) =>
        {
            if (!Ameto.Core.TraceIdHelper.TryParseTraceId(traceId, out _, out _))
            {
                ctx.Response.StatusCode = 400;
                await ctx.Response.WriteAsync("traceId must be a 32-char hex string");
                return;
            }

            if (!TryParseWindow(from, to, out var fromUtc, out var toUtc, out string? windowError))
            {
                ctx.Response.StatusCode = 400;
                await ctx.Response.WriteAsJsonAsync(new { error = windowError }, ctx.RequestAborted);
                return;
            }

            // A filter a segment's page index answers for: an equality on @tr
            string traceFilter = $"@tr = '{traceId}'";

            var request = new QueryRequest
            {
                Filter    = traceFilter,
                FromUtc   = fromUtc,
                ToUtc     = toUtc,
                Count     = Math.Clamp(count, 1, 5_000),
                Direction = QueryDirection.Forward,
            };

            await WriteGuardedListAsync(ctx, executor, storage, guard, request);
        }).RequireAuthorization(AuthServiceExtensions.PolicyViewLogs);
    }

    /// <summary>
    /// Runs a bounded query under the search limit and the time budget, and writes the
    /// result as a JSON array. Refusal is 503, an expired budget is 504 — a JSON list
    /// cannot admit to being partial the way a stream can, so it does not pretend.
    /// </summary>
    private static async Task WriteGuardedListAsync(
        HttpContext ctx, IQueryExecutor executor, IQueryAvailability store, QueryGuard guard, QueryRequest request)
    {
        QueryGuard.Lease? lease;
        QueryGuard.Claim? claim = null;
        try { lease = await guard.TryEnterAsync(ctx.RequestAborted, out claim); }
        catch (Exception e)
        {
            claim?.Abandon();   // a wait whose caller's await threw owes the guard its slot (see /api/events)
            if (e is OperationCanceledException) return;
            throw;
        }
        if (lease is null)
        {
            ctx.Response.StatusCode         = StatusCodes.Status503ServiceUnavailable;
            ctx.Response.Headers.RetryAfter = "5";
            await ctx.Response.WriteAsJsonAsync(
                new { error = "Too many searches are running. Try again in a moment." }, ctx.RequestAborted);
            return;
        }

        using (lease)
        {
            // A closed log store (#95), asked after the queue so a request that waited out the
            // close is refused too.
            if (LogStoreGate.IsClosed(store)) { await LogStoreGate.Closed.ExecuteAsync(ctx); return; }

            using var deadline = guard.StartDeadline(ctx.RequestAborted);
            var results = new List<LogEvent>();
            try
            {
                await foreach (var ev in executor.ExecuteAsync(request, deadline.Token))
                    results.Add(ev);
            }
            catch (ObjectDisposedException) when (LogStoreGate.IsClosed(store))
            {
                await LogStoreGate.Closed.ExecuteAsync(ctx);
                return;
            }
            catch (OperationCanceledException) when (deadline.TimedOut) { }
            catch (OperationCanceledException) { return; }   // client disconnected

            if (deadline.TimedOut)
            {
                ctx.Response.StatusCode = StatusCodes.Status504GatewayTimeout;
                await ctx.Response.WriteAsJsonAsync(
                    new { error = $"The query exceeded its {guard.Timeout.TotalSeconds:0}s budget. Narrow the time range." },
                    ctx.RequestAborted);
                return;
            }

            // Same array, same element bytes, written straight from the events — the DTO
            // list this used to build existed only to be walked back out by the reflection
            // serialiser. Content type spelled out because WriteAsJsonAsync set it.
            ctx.Response.ContentType = "application/json; charset=utf-8";
            var writer = new Utf8JsonWriter(ctx.Response.BodyWriter);
            await using (writer.ConfigureAwait(false))
            {
                writer.WriteStartArray();
                foreach (var ev in results) LogEventJsonWriter.Write(writer, ev);
                writer.WriteEndArray();
                await writer.FlushAsync(ctx.RequestAborted);
            }
            await ctx.Response.BodyWriter.FlushAsync(ctx.RequestAborted);
        }
    }

    // ── API-key extraction (ingest path only) ─────────────────────────────────

    /// <summary>
    /// Picks a "nice" time-bucket size (in seconds) for a given range so the
    /// resulting chart has ~120 columns. Used by GET /api/events/counts when no
    /// explicit <c>bucket</c> is supplied.
    /// </summary>
    private static int AutoBucketSeconds(double rangeSeconds)
    {
        const int target = 120;
        double raw = rangeSeconds / target;
        int[] steps = { 15, 30, 60, 120, 300, 600, 900, 1800, 3600, 7200, 14_400, 21_600, 43_200, 86_400, 172_800, 604_800 };
        foreach (var s in steps)
            if (s >= raw) return s;
        // Whole weeks, and no more of them than an int of seconds holds (about 68 years): a window
        // of every date there is then has some 150 columns, not a width that wrapped round.
        return (int)Math.Min(Math.Ceiling(raw / 604_800.0), int.MaxValue / 604_800) * 604_800;
    }

    /// <summary>
    /// The bucket axis of a counts request: buckets of <paramref name="bucketSeconds"/> aligned to
    /// the Unix epoch, the first holding <paramref name="fromUtc"/> and the last
    /// <paramref name="toUtc"/>. The width is the caller's, or one that gives about 120 columns;
    /// a width that would give more than 2 000 is widened to that one too.
    /// </summary>
    private static void CountsAxis(
        DateTimeOffset fromUtc, DateTimeOffset toUtc, int? bucket,
        out int bucketSeconds, out long minBucket, out int nBuckets)
    {
        double rangeSec = Math.Max(1, (toUtc - fromUtc).TotalSeconds);
        bucketSeconds = bucket is > 0 ? bucket.Value : AutoBucketSeconds(rangeSec);

        minBucket = fromUtc.ToUnixTimeSeconds() / bucketSeconds;
        long maxBucket = toUtc.ToUnixTimeSeconds() / bucketSeconds;
        if (maxBucket - minBucket + 1 > 2_000)
        {
            bucketSeconds = AutoBucketSeconds(rangeSec);
            minBucket = fromUtc.ToUnixTimeSeconds() / bucketSeconds;
            maxBucket = toUtc.ToUnixTimeSeconds()   / bucketSeconds;
        }
        nBuckets = (int)(maxBucket - minBucket + 1);
    }

    /// <summary>
    /// How many windows a filtered count is read in, newest first
    /// (<c>GET /api/events/counts/stream</c>). Each one is a frame the chart can draw and, when
    /// the budget runs out, a true edge to say "counted back to here" at; each one is also a
    /// snapshot, a pin and a prefilter of its own, so not more of them than a chart needs.
    /// </summary>
    private const int CountSlices = 12;

    /// <summary>A frame of the filtered count: the levels that have an event so far, off the scan's own arrays.</summary>
    private static EventCountsFrame CountsFrame(
        Ameto.Query.LogVolumeScan scan, long[] buckets, int bucketSeconds, long countedFromMs, string? partial)
    {
        int n = 0;
        for (int l = 0; l < Ameto.Query.LogVolumeScan.LevelCount; l++)
            if (scan.LevelTotal((Ameto.Core.LogLevel)l) > 0) n++;

        var levels = new CountSeriesDto[n];
        for (int l = 0, i = 0; l < Ameto.Query.LogVolumeScan.LevelCount; l++)
        {
            var  level = (Ameto.Core.LogLevel)l;
            long count = scan.LevelTotal(level);
            if (count > 0)
                levels[i++] = new CountSeriesDto { Level = Ameto.Core.LogLevelExtensions.ToSeqString(level), Count = count, Points = scan.Points(level) };
        }
        return new EventCountsFrame
        {
            BucketSeconds = bucketSeconds,
            Buckets       = buckets,
            CountedFrom   = countedFromMs,
            Total         = scan.Total,
            Levels        = levels,
            Partial       = partial,
        };
    }

    /// <summary>
    /// A frame of the header count: the same levels the aggregator found, less the ones the
    /// filter leaves out. It is the whole window, so it is the only frame.
    /// </summary>
    private static EventCountsFrame CountsFrame(
        LogVolumeCounts counts, HashSet<Ameto.Core.LogLevel>? wanted, long[] buckets, int bucketSeconds)
    {
        var  levels = new List<CountSeriesDto>(counts.Levels.Count);
        long total  = 0;
        foreach (var series in counts.Levels)
        {
            if (wanted is not null
                && !(Ameto.Core.LogLevelExtensions.TryParse(series.Name.AsSpan(), out var level) && wanted.Contains(level)))
                continue;
            levels.Add(new CountSeriesDto { Level = series.Name, Count = series.Count, Points = series.Points });
            total += series.Count;
        }
        return new EventCountsFrame
        {
            BucketSeconds = bucketSeconds,
            Buckets       = buckets,
            CountedFrom   = buckets.Length > 0 ? buckets[0] : 0,
            Total         = total,
            Levels        = [.. levels],
        };
    }

    /// <summary>The last second a <see cref="DateTimeOffset"/> can hold, as Unix seconds.</summary>
    private const long MaxUnixSeconds = 253_402_300_799;

    /// <summary>
    /// The <c>done</c> that ends a count. Bounded by a deadline of its own, like
    /// <see cref="SafeErrorAsync"/>: the budget may be spent by the time it is written.
    /// </summary>
    private static async Task SafeDoneAsync(SseJsonWriter sse, HttpContext ctx)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted);
        cts.CancelAfter(TimeSpan.FromSeconds(5));
        try { await sse.WriteDoneAsync(cts.Token); }
        catch { /* the client is gone, or will not read — nothing left to tell */ }
    }

    /// <summary>
    /// The last frame of a count its budget stopped, and the <c>done</c> after it. Bounded by a
    /// deadline of its own, like <see cref="SafeErrorAsync"/>: the request's budget is spent.
    /// </summary>
    private static async Task SafePartialCountAsync(SseJsonWriter sse, EventCountsFrame frame, HttpContext ctx)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted);
        cts.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            await sse.WriteEventAsync(frame, EventCountsJsonContext.Default.EventCountsFrame, cts.Token);
            await sse.WriteDoneAsync(cts.Token);
        }
        catch { /* the client is gone, or will not read — nothing left to tell */ }
    }

    // ── Request validation (runs BEFORE the response is committed) ─────────────

    /// <summary>
    /// Parses the time window, naming the offending parameter. <c>DateTimeOffset.Parse</c>
    /// threw straight out of the handler, which — after the SSE headers had been flushed —
    /// the client saw as a stream that stopped for no reason.
    /// </summary>
    internal static bool TryParseWindow(
        string? from, string? to,
        out DateTimeOffset? fromUtc, out DateTimeOffset? toUtc, out string? error)
    {
        fromUtc = toUtc = null;
        error   = null;

        if (!TryParseInstant(from, "from", out fromUtc, out error)) return false;
        if (!TryParseInstant(to,   "to",   out toUtc,   out error)) return false;

        if (fromUtc is { } f && toUtc is { } t && f > t)
        {
            error = "'from' is later than 'to'.";
            return false;
        }
        return true;
    }

    /// <summary>
    /// The <c>levels</c> query parameter — a comma-separated list — as the executor wants it.
    /// Unparseable names are ignored rather than rejected, and both "none of them" and "all
    /// six" mean the same thing as omitting the parameter: no constraint. Shared by the search
    /// and the live tail so the level selector means one thing in both.
    /// </summary>
    private static HashSet<Ameto.Core.LogLevel>? ParseLevels(string? levels)
    {
        if (string.IsNullOrEmpty(levels)) return null;

        var set = new HashSet<Ameto.Core.LogLevel>();
        foreach (var part in levels.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (Ameto.Core.LogLevelExtensions.TryParse(part.AsSpan(), out var lvl))
                set.Add(lvl);
        }
        return set.Count is 0 or 6 ? null : set;
    }

    private static bool TryParseInstant(string? raw, string name, out DateTimeOffset? value, out string? error)
    {
        value = null;
        error = null;
        if (string.IsNullOrEmpty(raw)) return true;

        if (!DateTimeOffset.TryParse(raw, null, System.Globalization.DateTimeStyles.RoundtripKind, out var parsed))
        {
            error = $"'{name}' is not a valid ISO-8601 timestamp: '{raw}'.";
            return false;
        }
        value = parsed.ToUniversalTime();
        return true;
    }

    /// <summary>
    /// Compiles the filter here so a syntax error is a 400 with the parser's own message,
    /// rather than an exception thrown from inside the result stream. The compiled form is
    /// discarded — the executor compiles it again — which costs one parse of a short string
    /// per query and buys the client an answer it can act on.
    /// </summary>
    /// <param name="subqueries">
    /// Whether the caller runs the filter through <see cref="FilterScan"/>. Without it a subquery is
    /// refused here, in the parser's words.
    /// </param>
    internal static bool TryCompileFilter(string? filter, out string? error, bool subqueries = false)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(filter)) return true;

        // An aggregation is a valid query, just not one this endpoint can answer: its result
        // is a table and this channel carries events. Saying so beats the parser's own report,
        // which would be about a `select` it has never heard of.
        try
        {
            if (Ameto.Query.Filtering.AggregationParser.TryParse(filter, out _))
            {
                error = "This is an aggregation — ask GET /api/events/aggregate for it.";
                return false;
            }
        }
        catch (Exception ex)
        {
            error = $"Invalid aggregation: {ex.Message}";
            return false;
        }

        try
        {
            if (!subqueries || !FilterScan.HasSubquery(filter)) Ameto.Query.Filtering.CompiledFilter.Compile(filter);
            return true;
        }
        catch (Exception ex)
        {
            error = $"Invalid filter: {ex.Message}";
            return false;
        }
    }

    /// <summary>
    /// Best-effort error frame. The stream may already be half-written or the socket gone;
    /// failing to report a failure must not itself throw out of the handler.
    ///
    /// <para>Bounded by its own short deadline, not by the request token alone: the write
    /// goes to a socket the search may have just timed out ON, and a caller that parks
    /// here goes on holding its search slot for as long as the stuck client lives.</para>
    /// </summary>
    private static async Task SafeErrorAsync(SseJsonWriter sse, string message, HttpContext ctx)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted);
        cts.CancelAfter(TimeSpan.FromSeconds(5));
        try { await sse.WriteErrorAsync(message, cts.Token); }
        catch { /* the client is gone, or will not read — nothing left to tell */ }
    }

    /// <summary>The terminal frame for a search stopped by its budget.</summary>
    private static Task TimedOutAsync(SseJsonWriter sse, QueryGuard guard, HttpContext ctx) =>
        SafeErrorAsync(
            sse,
            $"Search exceeded its {guard.Timeout.TotalSeconds:0}s budget — narrow the time range or the filter. Results shown are partial.",
            ctx);

    /// <summary>503 with Retry-After: the server is at its search limit right now.</summary>
    internal static IResult Refused(HttpContext ctx)
    {
        ctx.Response.Headers.RetryAfter = "5";
        return Results.Json(
            new { error = "Too many searches are running. Try again in a moment." },
            statusCode: StatusCodes.Status503ServiceUnavailable);
    }

    /// <summary>Log category for query-path failures reported to clients only in summary.</summary>
    internal const string QueryLogCategory = "Ameto.Server.Query";

    /// <summary>
    /// Consecutive refused polls after which a live tail stops pretending. A refusal costs
    /// the full queue wait before it is reported, so this is tens of seconds of a genuinely
    /// saturated server — long enough not to fire on a burst, short enough that the page does
    /// not keep showing a live view that is not live.
    /// </summary>
    private const int RefusalsBeforeGivingUp = 8;

    /// <summary>
    /// How much bigger a live tail's page gets while it is behind. Catching up by polling
    /// more often is not an option — the coalescing floor is what stops a tail from holding a
    /// search slot continuously — so it catches up by asking for more per poll instead, which
    /// also amortises the fixed per-poll cost (the hot-tier scan walks and sorts the whole
    /// post-cursor match set whatever the page size).
    /// </summary>
    private const int CatchUpPageFactor = 8;

    /// <summary>
    /// The widest <c>/api/events/counts</c> window that runs unguarded. Segments wholly inside a
    /// window on a grid of whole 15-minute slots are counted from their summaries in counts.db, but
    /// the header scan still decodes every block it reads — every segment for any other grid, once
    /// ever every segment written before the summaries existed that the backfill has not reached,
    /// and every segment whose summary could not be built — so its worst case is the
    /// window's events: a day or three is a poll's worth of work and stays a poll; a month or a
    /// quarter can be a search's worth on a busy store and is treated as one — a
    /// <see cref="QueryGuard"/> slot and the search budget,
    /// like <c>/api/events/aggregate</c>. The client's one caller is the Statistics page's Logs
    /// band: its 1d and 3d are under the threshold, its 7d is not — it asks from the bucket grid,
    /// so that window is seven days plus up to one 2-hour step — and takes a slot like 14d, 1m and 3m.
    /// </summary>
    private static readonly TimeSpan WideCountsWindow = TimeSpan.FromDays(7);

    /// <summary>504 for the non-streaming endpoints, which cannot report a partial answer.</summary>
    internal static IResult TimedOutJson(QueryGuard guard) =>
        Results.Json(
            new { error = $"The query exceeded its {guard.Timeout.TotalSeconds:0}s budget. Narrow the time range." },
            statusCode: StatusCodes.Status504GatewayTimeout);
}
