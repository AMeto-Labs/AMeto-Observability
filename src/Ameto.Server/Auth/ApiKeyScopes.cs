using System.Security.Claims;
using Ameto.Ingestion;

namespace Ameto.Server.Auth;

/// <summary>
/// An API key's rights beside its maker's: what a key opens, and who may give such a key out,
/// change it or delete it.
///
/// <para>A manager deals in keys within their own view scopes only, signal by signal: to give a
/// key the writing or the reading of a signal they must be allowed to see that signal themselves.
/// A key that covers more is an administrator's to change and to delete. An administrator holds
/// every scope, so nothing here limits them.</para>
/// </summary>
internal static class ApiKeyScopes
{
    /// <summary>
    /// What a key shows its holder: the view scopes the read API grants it. Reading the logs
    /// includes the statistics, which are counted from the logs.
    /// </summary>
    public static ViewPermissions Opens(ApiKeyPermissions key)
    {
        var v = ViewPermissions.None;
        if (key.HasFlag(ApiKeyPermissions.ReadLogs))    v |= ViewPermissions.Logs | ViewPermissions.Stats;
        if (key.HasFlag(ApiKeyPermissions.ReadMetrics)) v |= ViewPermissions.Metrics;
        if (key.HasFlag(ApiKeyPermissions.ReadTraces))  v |= ViewPermissions.Traces;
        return v;
    }

    /// <summary>
    /// The view scopes a user must hold to deal in a key with these rights: what the key opens,
    /// so that it never shows more than its maker sees, and each signal it writes.
    /// </summary>
    public static ViewPermissions Needs(ApiKeyPermissions key)
    {
        var v = Opens(key);
        if (key.HasFlag(ApiKeyPermissions.Logs))    v |= ViewPermissions.Logs;
        if (key.HasFlag(ApiKeyPermissions.Metrics)) v |= ViewPermissions.Metrics;
        if (key.HasFlag(ApiKeyPermissions.Traces))  v |= ViewPermissions.Traces;
        return v;
    }

    /// <summary>
    /// The scopes within which the caller may deal in keys, or null for one who may not at all.
    ///
    /// <para>Read from the database and not from the access token. A token is up to fifteen minutes
    /// behind what an administrator has set, and that is all the harm a stale one does elsewhere;
    /// a key made with it would go on working after the token is gone.</para>
    /// </summary>
    public static ViewPermissions? Of(ClaimsPrincipal caller, AuthStore store)
    {
        var name = caller.FindFirst(ClaimTypes.Name)?.Value;
        if (string.IsNullOrEmpty(name)) return null;

        return store.FindByUsernameOrEmail(name, "") switch
        {
            { Role: "admin" }                => ViewPermissions.All,
            { Role: "manager" } manager      => manager.Permissions,
            _                                => null,
        };
    }

    /// <summary>
    /// The refusal of a key that needs more than <paramref name="own"/>, naming what is missing,
    /// or null when there is nothing to refuse.
    /// </summary>
    /// <param name="stored">True for a key that exists already, false for the rights asked for.</param>
    public static IResult? Refusal(ViewPermissions? own, ApiKeyPermissions key, bool stored)
    {
        if (own is not { } held)
            return Results.Json(new { error = "Your role does not manage API keys." }, statusCode: StatusCodes.Status403Forbidden);

        var missing = Needs(key) & ~held;
        if (missing == ViewPermissions.None) return null;

        return Results.Json(new
        {
            error = stored
                ? $"This key covers what you may not see yourself ({missing}). Only an administrator can change or delete it."
                : $"A key can cover only what you may see yourself. This one also needs: {missing}.",
        }, statusCode: StatusCodes.Status403Forbidden);
    }
}
