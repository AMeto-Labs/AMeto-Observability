using System.Diagnostics.CodeAnalysis;
using System.Security.Claims;
using System.Text.Json;
using Ameto.Core;
using Ameto.Query;
using Ameto.Query.Filtering;
using Ameto.Server.Auth;
using Ameto.Storage;
using Ameto.Tracing;
using Microsoft.AspNetCore.Mvc;

namespace Ameto.Server;

/// <summary>
/// The query console: <c>GET /api/query</c>, one address for every kind of query the language has.
///
/// <para>It answers with ONE shape, a table — named columns and rows of values — whether a row is an
/// event, a group of events or the total of them, so that a client draws, exports and charts all three
/// with the same code. <c>GET /api/events/aggregate</c> keeps its narrower shape for the clients that
/// have it.</para>
///
/// <para>A query reads the logs, the traces or both, in its <c>from</c> and in every subquery, and the caller needs the right to
/// each (<see cref="Refusal"/>).</para>
/// </summary>
public static class QueryEndpointMapper
{
    public static void MapQueryEndpoints(this WebApplication app)
    {
        // Query parameters:
        //   q    — the query, e.g. select @t, @mt from events where @l = 'Error' limit 20
        //   from — ISO-8601 lower bound (inclusive; default a day before `to`)
        //   to   — ISO-8601 upper bound (inclusive; default now)
        app.MapGet("/api/query", async (
            HttpContext    ctx,
            IQueryExecutor executor,
            StorageEngine  storage,
            [FromServices] ITraceProvider? traces,
            QueryGuard     guard,
            ILoggerFactory loggerFactory,
            string?        q    = null,
            string?        from = null,
            string?        to   = null) =>
        {
            if (!EndpointMapper.TryParseWindow(from, to, out var fromUtc, out var toUtc, out string? windowError))
                return Results.BadRequest(new { error = windowError });

            QueryStatement statement;
            try { statement = AggregationParser.ParseStatement(q); }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                return Results.BadRequest(new { error = $"Invalid query: {ex.Message}" });
            }
            if (Refusal(ctx.User, statement.Reads, traces) is { } refused) return refused;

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

            var toBound   = toUtc   ?? DateTimeOffset.UtcNow;
            var fromBound = fromUtc ?? QueryWindow.DayBefore(toBound);

            using (lease)
            {
                if (Closed(statement.Reads, storage, traces) is { } closed) return closed;   // #95, after the queue
                using var deadline = guard.StartDeadline(ctx.RequestAborted);
                try
                {
                    var table = await new StatementExecutor(executor, storage, SpansOf(traces))
                        .ExecuteAsync(statement, fromBound, toBound, deadline.Token);
                    // A trace store that closes under a read answers it with what it had, and says nothing.
                    if (Closed(statement.Reads, storage, traces) is { } closing) return closing;
                    // Written after the slot is given back: a slow reader of a finished answer holds none.
                    return new TableResult(table, fromBound, toBound);
                }
                catch (OperationCanceledException) when (deadline.TimedOut) { return EndpointMapper.TimedOutJson(guard); }
                catch (OperationCanceledException) { return Results.Empty; }   // client left
                catch (ObjectDisposedException) when (LogStoreGate.IsClosed(storage)) { return LogStoreGate.Closed; }
                catch (Exception ex)
                {
                    loggerFactory.CreateLogger(EndpointMapper.QueryLogCategory).LogError(ex, "Query failed");
                    return Results.Json(
                        new { error = "The query failed. See the server log for details." },
                        statusCode: StatusCodes.Status500InternalServerError);
                }
            }
        }).RequireAuthorization(AuthServiceExtensions.PolicyQuery);

        // ── The fields there are to ask for ───────────────────────────────────
        // Those of the newest events of the last day — or, with source=spans, of the newest spans — with a type, how many
        // of them have each, and for a text that holds JSON or XML a few of those documents. The Query page lists and
        // suggests them.
        app.MapGet("/api/query/fields", async (
            HttpContext ctx, IQueryExecutor executor, StorageEngine storage, [FromServices] ITraceProvider? traces, QueryGuard guard, string? source = null) =>
        {
            QuerySource? of = source?.ToLowerInvariant() switch
            {
                null or "events" => QuerySource.Events,
                "spans"          => QuerySource.Spans,
                _                => null,
            };
            if (of is not { } reads) return Results.BadRequest(new { error = "'source' is events or spans." });
            if (Refusal(ctx.User, reads, traces) is { } refused) return refused;

            QueryGuard.Lease? lease;
            QueryGuard.Claim? claim = null;
            try { lease = await guard.TryEnterAsync(ctx.RequestAborted, out claim); }
            catch (Exception e)
            {
                claim?.Abandon();
                if (e is OperationCanceledException) return Results.Empty;
                throw;
            }
            if (lease is null) return EndpointMapper.Refused(ctx);

            using (lease)
            {
                if (Closed(reads, storage, traces) is { } closed) return closed;
                using var deadline = guard.StartDeadline(ctx.RequestAborted);
                var sample = new QueryFieldSample(reads);
                var since  = DateTimeOffset.UtcNow.AddDays(-1);
                try
                {
                    if (reads == QuerySource.Spans)
                    {
                        var all = SpansOf(traces)!.ScanAsync(
                            CompiledFilter.Compile(null), reads: null, since, null, FieldSample, new SpanScanReport(), deadline.Token);
                        await foreach (var span in all) sample.Add(span);
                    }
                    else
                    {
                        var newest = new QueryRequest { FromUtc = since, Count = FieldSample, Direction = QueryDirection.Backward };
                        await foreach (var ev in executor.ExecuteAsync(newest, deadline.Token)) sample.Add(ev);
                    }
                }
                catch (OperationCanceledException) when (deadline.TimedOut) { }   // what was read by then is a sample too
                catch (OperationCanceledException) { return Results.Empty; }
                catch (ObjectDisposedException) when (LogStoreGate.IsClosed(storage)) { return LogStoreGate.Closed; }
                return Results.Ok(new { events = sample.Events, fields = sample.ToList() });
            }
        }).RequireAuthorization(AuthServiceExtensions.PolicyQuery);
    }

    private const int FieldSample = 2_000;

    /// <summary>
    /// The answer to a query that reads what its caller may not see, or spans where there are none to come: with
    /// <c>Ameto:Tracing:Enabled</c> off there is no trace store. Null when all of it is there and theirs to read.
    /// </summary>
    internal static IResult? Refusal(ClaimsPrincipal user, QuerySource reads, ITraceProvider? traces)
    {
        string? what =
            reads.HasFlag(QuerySource.Events) && !user.HasView(ViewPermissions.Logs)   ? "log events, and you have no access to the logs" :
            reads.HasFlag(QuerySource.Spans)  && !user.HasView(ViewPermissions.Traces) ? "spans, and you have no access to the traces" :
            null;
        if (what is not null) return Results.Json(new { error = $"The query reads {what}." }, statusCode: StatusCodes.Status403Forbidden);
        return reads.HasFlag(QuerySource.Spans) && traces is null
            ? Results.BadRequest(new { error = "The query reads spans, and tracing is turned off on this server." })
            : null;
    }

    /// <summary>The spans a query reads; null with tracing off.</summary>
    [return: NotNullIfNotNull(nameof(traces))]
    internal static ISpanSource? SpansOf(ITraceProvider? traces) => traces is null ? null : new TraceSpanSource(traces);

    /// <summary>The answer when a store the query reads has shut down (#95), or null.</summary>
    internal static IResult? Closed(QuerySource reads, StorageEngine storage, ITraceProvider? traces) =>
        reads.HasFlag(QuerySource.Events) && LogStoreGate.IsClosed(storage) ? LogStoreGate.Closed :
        reads.HasFlag(QuerySource.Spans)  && traces is not null && LogStoreGate.IsClosed(traces) ? ClosedTraces : null;

    internal const string ClosedTracesMessage =
        "The trace store has shut down and cannot answer. Traces are available again once the server has restarted.";

    private static readonly IResult ClosedTraces = Results.Json(
        new { error = ClosedTracesMessage }, statusCode: StatusCodes.Status503ServiceUnavailable);

    /// <summary>
    /// The table as JSON, written straight to the response. No DTO: a cell is whatever the event had
    /// there, down to a piece of a JSON document that goes out in the bytes it came in.
    /// </summary>
    private sealed class TableResult(QueryTable table, DateTimeOffset from, DateTimeOffset to) : IResult
    {
        /// <summary>Written before the socket gets any of it. Rows are bounded, their size less so.</summary>
        private const int FlushAt = 64 * 1024;

        public async Task ExecuteAsync(HttpContext ctx)
        {
            ctx.Response.ContentType = "application/json; charset=utf-8";
            await using var json = new Utf8JsonWriter(ctx.Response.BodyWriter);
            long flushedAt = 0;

            json.WriteStartObject();
            json.WriteString("from", from.ToString("O"));
            json.WriteString("to",   to.ToString("O"));
            json.WriteString("kind", table.Grouped ? "groups" : "rows");

            json.WriteStartArray("columns");
            foreach (var (name, role) in table.Columns)
            {
                json.WriteStartObject();
                json.WriteString("name", name);
                json.WriteString("role", role switch
                {
                    TableColumnRole.Key   => "key",
                    TableColumnRole.Value => "value",
                    _                     => "field",
                });
                json.WriteEndObject();
            }
            json.WriteEndArray();

            json.WriteStartArray("rows");
            foreach (object?[] row in table.Rows)
            {
                WriteCell(json, row);
                // Both: over a pipe the writer hands on each piece of its buffer as it fills, and
                // BytesPending alone never gets anywhere (see MetricJson).
                if (json.BytesCommitted + json.BytesPending - flushedAt < FlushAt) continue;
                try
                {
                    await json.FlushAsync(ctx.RequestAborted);
                    await ctx.Response.BodyWriter.FlushAsync(ctx.RequestAborted);
                }
                catch (OperationCanceledException) { return; }   // client left
                flushedAt = json.BytesCommitted;
            }
            json.WriteEndArray();

            json.WriteNumber("scanned", table.Scanned);
            json.WriteBoolean("more", table.More);
            if (table.Grouped) json.WriteNumber("groupsFound", table.GroupsFound);
            if (table.OmittedColumns > 0) json.WriteNumber("omittedColumns", table.OmittedColumns);
            json.WriteBoolean("partial", table.PartialReason is not null);
            if (table.PartialReason is { } reason) json.WriteString("partialReason", reason);
            json.WriteEndObject();
        }

        private static void WriteCell(Utf8JsonWriter json, object? value)
        {
            switch (value)
            {
                case null: json.WriteNullValue(); break;
                // The document's own bytes: it was parsed to get here, so they are JSON.
                case JsonElement element:
                    json.WriteRawValue(System.Runtime.InteropServices.JsonMarshal.GetRawUtf8Value(element), skipInputValidation: true);
                    break;
                case object?[] array:       // a row, a list(…), an array property
                    json.WriteStartArray();
                    foreach (object? item in array) WriteCell(json, item);
                    json.WriteEndArray();
                    break;
                default: LogEventJsonWriter.WriteDynamicValue(json, value); break;
            }
        }
    }
}
