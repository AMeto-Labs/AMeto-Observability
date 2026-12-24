using System.Text.Json;
using Ameto.Core;
using Ameto.Query;
using Ameto.Query.Filtering;
using Ameto.Server.Auth;
using Ameto.Storage;

namespace Ameto.Server;

/// <summary>
/// The query console: <c>GET /api/query</c>, one address for every kind of query the language has.
///
/// <para>It answers with ONE shape, a table — named columns and rows of values — whether a row is an
/// event, a group of events or the total of them, so that a client draws, exports and charts all three
/// with the same code. <c>GET /api/events/aggregate</c> keeps its narrower shape for the clients that
/// have it.</para>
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
            var fromBound = fromUtc ?? toBound.AddDays(-1);

            using (lease)
            {
                if (LogStoreGate.IsClosed(storage)) return LogStoreGate.Closed;   // #95, after the queue
                using var deadline = guard.StartDeadline(ctx.RequestAborted);
                try
                {
                    var table = await new StatementExecutor(executor, storage)
                        .ExecuteAsync(statement, fromBound, toBound, deadline.Token);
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
        }).RequireAuthorization(AuthServiceExtensions.PolicyViewLogs);

        // ── The fields there are to ask for ───────────────────────────────────
        // Those of the newest events of the last day, with a type, how many events have each, and for a
        // text that holds JSON or XML a few of those documents. The Query page lists and suggests them.
        app.MapGet("/api/query/fields", async (
            HttpContext ctx, IQueryExecutor executor, StorageEngine storage, QueryGuard guard) =>
        {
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
                if (LogStoreGate.IsClosed(storage)) return LogStoreGate.Closed;
                using var deadline = guard.StartDeadline(ctx.RequestAborted);
                var sample = new QueryFieldSample();
                try
                {
                    var newest = new QueryRequest
                    {
                        FromUtc   = DateTimeOffset.UtcNow.AddDays(-1),
                        Count     = FieldSampleEvents,
                        Direction = QueryDirection.Backward,
                    };
                    await foreach (var ev in executor.ExecuteAsync(newest, deadline.Token)) sample.Add(ev);
                }
                catch (OperationCanceledException) when (deadline.TimedOut) { }   // what was read by then is a sample too
                catch (OperationCanceledException) { return Results.Empty; }
                catch (ObjectDisposedException) when (LogStoreGate.IsClosed(storage)) { return LogStoreGate.Closed; }
                return Results.Ok(new { events = sample.Events, fields = sample.ToList() });
            }
        }).RequireAuthorization(AuthServiceExtensions.PolicyViewLogs);
    }

    private const int FieldSampleEvents = 2_000;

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
