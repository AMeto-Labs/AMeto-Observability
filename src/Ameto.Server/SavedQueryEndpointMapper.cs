using System.Security.Claims;
using Ameto.Server.Auth;

namespace Ameto.Server;

/// <summary>
/// The queries a user keeps by name: <c>/api/query/saved</c>. Each route is held to the caller's own, by
/// the name in the token, as the search history is, and is for those who have something to query.
/// </summary>
internal static class SavedQueryEndpointMapper
{
    private const int MaxNameLength = 120;

    /// <summary>A longer one could not be run: it goes in an address, whose line the server cuts off at 8 KB.</summary>
    private const int MaxQueryLength = 8000;

    public static void MapSavedQueryEndpoints(this WebApplication app)
    {
        var saved = app.MapGroup("/api/query/saved")
            .RequireAuthorization()
            .RequireAuthorization(static p => p.RequireAssertion(static c => c.User.MayQuery()));

        saved.MapGet("", (HttpContext ctx, SavedQueryStore store) => Results.Ok(store.List(CurrentUser(ctx))));

        saved.MapPost("", (HttpContext ctx, SaveQueryRequest request, SavedQueryStore store) =>
            Read(request, out string name, out string query) is { } refused
                ? refused
                : Answer(store.Create(CurrentUser(ctx), name, query), name));

        saved.MapPut("/{id}", (HttpContext ctx, string id, SaveQueryRequest request, SavedQueryStore store) =>
            Read(request, out string name, out string query) is { } refused
                ? refused
                : Answer(store.Update(CurrentUser(ctx), id, name, query), name));

        saved.MapDelete("/{id}", (HttpContext ctx, string id, SavedQueryStore store) =>
            store.Delete(CurrentUser(ctx), id) ? Results.NoContent() : NotFound());
    }

    private static string CurrentUser(HttpContext ctx) => ctx.User.FindFirst(ClaimTypes.Name)?.Value ?? "unknown";

    private static IResult Answer((SavedQueryStore.Outcome Outcome, SavedQuery? Saved) result, string name) => result.Outcome switch
    {
        SavedQueryStore.Outcome.Saved     => Results.Ok(result.Saved),
        SavedQueryStore.Outcome.NameTaken => Results.Conflict(new { error = $"You already have a query called '{name}'." }),
        SavedQueryStore.Outcome.TooMany   => Results.Conflict(new { error = $"You have {SavedQueryStore.MaxPerUser} saved queries, the most there may be. Delete one first." }),
        _                                 => NotFound(),
    };

    private static IResult NotFound() => Results.NotFound(new { error = "There is no such saved query." });

    /// <summary>The refusal when a name or a text is missing or too long; null when both will do.</summary>
    private static IResult? Read(SaveQueryRequest request, out string name, out string query)
    {
        name  = request.Name?.Trim()  ?? "";
        query = request.Query?.Trim() ?? "";
        string? error =
            name.Length  == 0             ? "A saved query needs a name." :
            query.Length == 0             ? "There is no query to save." :
            name.Length  > MaxNameLength  ? $"A name has at most {MaxNameLength} characters." :
            query.Length > MaxQueryLength ? $"A query has at most {MaxQueryLength} characters." :
            null;
        return error is null ? null : Results.BadRequest(new { error });
    }
}

internal sealed record SaveQueryRequest(string? Name, string? Query);
