using Ameto.Core;
using Ameto.Server.Auth;
using Ameto.Storage;

namespace Ameto.Server;

/// <summary>
/// Maps retention policy endpoints:
///   GET  /api/retention       — returns current per-level retention settings (admin)
///   PUT  /api/retention       — updates and persists settings (admin)
///   POST /api/retention/run   — immediately runs enforcement and returns result (admin)
///   GET  /api/retention/services — the terms of services' own, with what each has stored (admin)
///   PUT  /api/retention/services — replaces the whole table (admin)
///
/// All of it is the administrator's. The mutations delete stored signal data irreversibly — shortening
/// a window and running enforcement drops every segment past the new horizon, and a shorter term in the
/// table of services removes events that are already stored — and what reads them is the page that sets them.
/// </summary>
public static class RetentionEndpointMapper
{
    public static void MapRetentionEndpoints(this WebApplication app)
    {
        app.MapGet("/api/retention", (RetentionStore store) =>
            Results.Ok(store.Get()))
            .RequireAuthorization(AuthServiceExtensions.PolicyAdmin);

        app.MapPut("/api/retention", IResult (RetentionDto dto, RetentionStore store) =>
        {
            // #130: a window outside the bounds — "forever" typed as 200 000 days, which overflowed
            // the trace cutoff — is refused whole, naming the field. The store refuses it too; this
            // answer says why in the body instead of a 500.
            var field = dto.FirstInvalidField();
            if (field is not null)
                return Results.BadRequest(new
                {
                    error = $"{field} must be between {RetentionMath.MinDays} and {RetentionMath.MaxDays} days",
                    field,
                });

            store.Set(dto);
            return Results.Ok(store.Get());
        }).RequireAuthorization(AuthServiceExtensions.PolicyAdmin);

        app.MapPost("/api/retention/run", async (
            StorageEngine storage,
            RetentionStore store,
            IEnumerable<IRetentionTarget> targets) =>
        {
            var logResult = await storage.EnforceRetentionAsync();
            var dto = store.Get();
            var metricFiles = 0;
            var traceFiles  = 0;
            foreach (var target in targets)
            {
                var days = target.RetentionKey switch
                {
                    "metrics" => dto.MetricsDays,
                    "traces"  => dto.TracesDays,
                    _         => 30,
                };
                var pruned = await target.PruneAsync(RetentionMath.TtlOf(days));
                if (target.RetentionKey == "metrics") metricFiles += pruned;
                else if (target.RetentionKey == "traces") traceFiles += pruned;
            }
            return Results.Ok(new RetentionRunResult(
                logResult.DeletedSegments, logResult.FreedBytes,
                metricFiles, traceFiles,
                logResult.RanAt));
        }).RequireAuthorization(AuthServiceExtensions.PolicyAdmin);

        app.MapGet("/api/retention/services", IResult (ServiceTermsStore terms, StorageEngine storage, CancellationToken ct) =>
        {
            try { return Results.Ok(ServiceTermsAnswer(terms.Get(), storage, ct)); }
            catch (OperationCanceledException) { return Results.Empty; }   // client left
        }).RequireAuthorization(AuthServiceExtensions.PolicyAdmin);

        app.MapPut("/api/retention/services", IResult (
            ServiceTermsBody body, ServiceTermsStore terms, StorageEngine storage, CancellationToken ct) =>
        {
            // Refused whole, naming the cell: a table that is half saved is nobody's terms.
            if (ServiceTerms.FirstInvalid(body.Services) is { } invalid)
                return Results.BadRequest(new { error = invalid.Error, field = invalid.Field });

            try { terms.Set(body.Services!); }
            catch (ServiceTermsReadAgainException)
            {
                // The page showed a table that could not be read, as an empty one. It reads now:
                // this save, made without its terms, would have replaced them.
                return Results.Conflict(new
                {
                    error = "The terms by service can be read again. Reload the page to see them, then make your changes.",
                });
            }

            try { return Results.Ok(ServiceTermsAnswer(terms.Get(), storage, ct)); }
            catch (OperationCanceledException) { return Results.Empty; }   // client left; the table is saved
        }).RequireAuthorization(AuthServiceExtensions.PolicyAdmin);
    }

    /// <summary>What <c>PUT /api/retention/services</c> takes: every listed service, in the table's order.</summary>
    [System.Text.Json.Serialization.JsonUnmappedMemberHandling(System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow)]
    public sealed record ServiceTermsBody(List<ServiceTermsRow>? Services);

    /// <summary>
    /// The table as the page shows it: each service's own days by level (null for an empty cell,
    /// which uses the level's term), and what the service has in segment files — its events and
    /// the quarter-hour its oldest lies in. What is still in memory is not counted, and a file
    /// that cannot be read just now is left out, so the count is a floor.
    /// </summary>
    private static object ServiceTermsAnswer(ServiceTerms terms, StorageEngine storage, CancellationToken ct)
    {
        var stored = storage.MeasureServices(terms, ct);
        return new
        {
            // The table in the database could not be read: until it is saved again nothing is
            // removed for a term, the level's own included.
            unreadable = terms.IsUnreadable,
            services = terms.Rows.Select(r => new
            {
                service         = r.Service,
                verboseDays     = r.VerboseDays,
                debugDays       = r.DebugDays,
                informationDays = r.InformationDays,
                warningDays     = r.WarningDays,
                errorDays       = r.ErrorDays,
                fatalDays       = r.FatalDays,
                storedEvents    = stored[r.Service].Events,
                oldestEvent     = stored[r.Service].OldestTicks == 0
                    ? (DateTimeOffset?)null
                    : new DateTimeOffset(stored[r.Service].OldestTicks, TimeSpan.Zero),
            }).ToArray(),
        };
    }
}
