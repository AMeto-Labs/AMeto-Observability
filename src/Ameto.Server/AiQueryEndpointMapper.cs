using Ameto.Mcp;
using Ameto.Query.Filtering;
using Ameto.Server.Auth;

namespace Ameto.Server;

/// <summary>
/// The queries the AI saved for people (<c>queries_save</c>), as the Query page lists them: <c>/api/query/ai</c>. One list for
/// everybody, of which each sees the queries over what they may read. They are the AI's to write and an admin's to remove; a
/// user who wants one of their own saves a copy (<c>/api/query/saved</c>, whose callers these are too: users, and no API key).
/// </summary>
internal static class AiQueryEndpointMapper
{
    public static void MapAiQueryEndpoints(this WebApplication app)
    {
        var queries = app.MapGroup("/api/query/ai")
            .RequireAuthorization()
            .RequireAuthorization(static p => p.RequireAssertion(static c => c.User.MayQuery()));

        queries.MapGet("", (HttpContext ctx, AiQueryStore store, McpStore profiles) =>
        {
            var snapshot = profiles.Current;
            return Results.Ok(store.List().Where(query => MaySee(ctx, query.Reads)).Select(query => new
            {
                id      = query.Id,
                name    = query.Name,
                query   = query.Query,
                profile = snapshot.FindProfile(query.ProfileId)?.Name ?? query.ProfileName,
                savedAt = query.SavedAt,
            }));
        });

        queries.MapDelete("/{id}", (string id, AiQueryStore store) =>
            store.Delete(id) ? Results.NoContent() : Results.NotFound(new { error = "There is no such query." }))
            .RequireAuthorization(AuthServiceExtensions.PolicyAdmin);
    }

    /// <summary>The right <c>/api/query</c> asks of whoever runs it: to all that the query reads.</summary>
    private static bool MaySee(HttpContext ctx, QuerySource reads) =>
        (!reads.HasFlag(QuerySource.Events) || ctx.User.HasView(ViewPermissions.Logs))
        && (!reads.HasFlag(QuerySource.Spans) || ctx.User.HasView(ViewPermissions.Traces));
}
