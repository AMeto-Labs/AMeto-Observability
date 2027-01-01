using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Google;
using Microsoft.AspNetCore.Authentication.MicrosoftAccount;
using Ameto.Ingestion;

namespace Ameto.Server.Auth;

internal static class AuthEndpoints
{
    public static void MapAuthEndpoints(this WebApplication app)
    {
        // ── Local login (open) ────────────────────────────────────────────────
        app.MapPost("/api/auth/login", (
            LoginRequest req, HttpContext ctx, AuthStore store, AuthSessions sessions, JwtIssuer issuer, AuthOptions opts) =>
        {
            if (!opts.LocalEnabled)
                return Results.BadRequest(new { error = "Local authentication is disabled." });

            if (string.IsNullOrWhiteSpace(req.Username) || string.IsNullOrWhiteSpace(req.Password))
                return Results.BadRequest(new { error = "Username and password required." });

            if (!store.ValidateUser(req.Username.Trim(), req.Password))
                return Results.Unauthorized();

            // Null only if the account was deleted between the two statements.
            var user = store.FindByUsernameOrEmail(req.Username.Trim(), "");
            if (user is null)
                return Results.Unauthorized();
            // Said only after the password checked out, so it tells nobody else the account exists.
            if (user.Disabled)
                return Results.Json(new { error = "This account is blocked." }, statusCode: StatusCodes.Status403Forbidden);

            // The session cookie goes out on this response; the token comes back in the body.
            var sessionId = sessions.Start(ctx, user);
            return Results.Ok(TokenResponse(issuer, user, sessionId));
        }).RequireRateLimiting("auth-login");

        // ── SSE ticket: exchange the bearer token for a single-use URL ticket ──
        // EventSource can't send Authorization, so instead of putting the JWT in
        // the query string (leaks into proxy logs), the SPA gets a short-lived
        // ticket here and passes that. Auth is the normal bearer flow.
        app.MapPost("/api/auth/sse-ticket", (HttpContext ctx, SseTicketStore store) =>
        {
            var auth = ctx.Request.Headers.Authorization.ToString();
            if (!auth.StartsWith("Bearer ", StringComparison.Ordinal))
                return Results.Unauthorized();
            var ticket = store.Issue(auth["Bearer ".Length..]);
            return Results.Ok(new { ticket, expiresInSeconds = SseTicketStore.TicketTtlSeconds });
        }).RequireAuthorization();

        // ── OAuth: initiate ───────────────────────────────────────────────────
        // GET /api/auth/oauth/google   → redirects to Google consent screen
        // GET /api/auth/oauth/microsoft → redirects to Microsoft login
        // The actual callback is handled by the OAuth middleware (OnTicketReceived
        // event in AuthServiceExtensions), not by a separate endpoint here.
        // ?consent=1 is the callback sending the browser back for a refresh token the provider
        // withheld (see ProviderAccessCheck.OnSignInAsync); the consent screen is what releases one.
        app.MapGet("/api/auth/oauth/{provider}", async (string provider, HttpContext ctx, AuthOptions opts, string? consent) =>
        {
            // IsUsable, not merely "configured": a provider refused at registration
            // (e.g. multi-tenant Microsoft without an opt-in) has no scheme to challenge.
            var scheme = provider.ToLowerInvariant() switch
            {
                "google"    when opts.Google    is { IsUsable: true } => GoogleDefaults.AuthenticationScheme,
                "microsoft" when opts.Microsoft is { IsUsable: true } => MicrosoftAccountDefaults.AuthenticationScheme,
                _ => null,
            };

            if (scheme is null)
                return Results.BadRequest(new { error = $"OAuth provider '{provider}' is not configured." });

            // RedirectUri here is the ASP.NET Core post-auth destination, but it is overridden
            // by HandleResponse() in the OnTicketReceived event — so this value is inert today.
            // It still carries PathBase: inert is not the same as correct, and the day someone
            // lets OnTicketReceived fall through, a bare "/" would drop the deployment prefix.
            var properties = new AuthenticationProperties { RedirectUri = ctx.AppUrl("/") };
            if (consent == "1")
            {
                // A parameter is put on the provider's URL by the handler; an item travels in the
                // protected state back to the callback, which must not ask a second time.
                properties.SetParameter("prompt", "consent");
                properties.Items[AuthServiceExtensions.ConsentAskedItem] = "1";
            }
            await ctx.ChallengeAsync(scheme, properties);
            return Results.Empty;
        });

        // ── OAuth providers info (open) ────────────────────────────────────────
        // SPA reads this to know which buttons to show on the login page
        app.MapGet("/api/auth/providers", (AuthOptions opts) => Results.Ok(new
        {
            local     = opts.LocalEnabled,
            google    = opts.Google    is { IsUsable: true },
            microsoft = opts.Microsoft is { IsUsable: true },
        }));

        // ── Refresh ───────────────────────────────────────────────────────────
        // The session cookie is the credential, not the bearer token: this is what runs when
        // the access token has already expired, so it cannot require one. AuthSessions decides
        // whether the session may continue (revoked, blocked, deleted, provider refusal) and
        // rotates the cookie. Role and permissions come from the database each time: what an admin
        // added reaches the user with the next token, and what they took away ends the current one
        // at once (AuthRevocations), which brings the page here for the next.
        app.MapPost("/api/auth/refresh", async (HttpContext ctx, AuthSessions sessions, JwtIssuer issuer) =>
        {
            var session = await sessions.RefreshAsync(ctx, ctx.RequestAborted);
            return session is { } s
                ? Results.Ok(TokenResponse(issuer, s.User, s.SessionId))
                : Results.Unauthorized();
        });

        // ── Users: list ───────────────────────────────────────────────────────
        app.MapGet("/api/users", (HttpContext ctx, AuthStore store) =>
        {
            if (!IsAdmin(ctx)) return Results.Forbid();
            return Results.Ok(store.ListUsers().Select(u => new
            {
                u.Id, u.Username, u.DisplayName, u.Email, u.Provider, u.Role,
                Permissions = (int)u.Permissions,
                CreatedAt = u.CreatedAt.ToString("O"),
                Blocked   = u.Disabled,
            }));
        }).RequireAuthorization();

        // ── Users: get one (detail page) ───────────────────────────────────────
        app.MapGet("/api/users/{id}", (HttpContext ctx, string id, AuthStore store, AuthSessions sessions) =>
        {
            if (!IsAdmin(ctx)) return Results.Forbid();
            var u = store.GetUser(id);
            return u is null
                ? Results.NotFound()
                : Results.Ok(new
                {
                    u.Id, u.Username, u.DisplayName, u.Email, u.Provider, u.Role,
                    Permissions = (int)u.Permissions,
                    CreatedAt = u.CreatedAt.ToString("O"),
                    Blocked   = u.Disabled,
                    Sessions  = sessions.ListActive(u.Id).Select(s => new
                    {
                        CreatedAt  = s.CreatedAt.ToString("O"),
                        LastUsedAt = s.LastUsedAt.ToString("O"),
                        ExpiresAt  = s.ExpiresAt.ToString("O"),
                        s.UserAgent, s.Ip,
                    }),
                });
        }).RequireAuthorization();

        // ── Users: create local ───────────────────────────────────────────────
        app.MapPost("/api/users", (HttpContext ctx, CreateUserRequest req, AuthStore store) =>
        {
            if (!IsAdmin(ctx)) return Results.Forbid();
            if (string.IsNullOrWhiteSpace(req.Username) || string.IsNullOrWhiteSpace(req.Password))
                return Results.BadRequest(new { error = "Username and password required." });

            var role = AuthStore.NormaliseRole(req.Role);
            var perms = req.Permissions is int p ? (ViewPermissions)p & ViewPermissions.All : ViewPermissions.All;
            try
            {
                var user = store.CreateUser(req.Username.Trim(), req.Password, role, perms);
                return Results.Ok(new { user.Id, user.Username, user.DisplayName,
                                        user.Email, user.Provider, user.Role,
                                        Permissions = (int)user.Permissions,
                                        CreatedAt = user.CreatedAt.ToString("O") });
            }
            catch (Microsoft.Data.Sqlite.SqliteException ex) when (ex.SqliteErrorCode == 19)
            {
                return Results.Conflict(new { error = "Username already exists." });
            }
        }).RequireAuthorization();

        // ── Users: create OAuth allowlist entry ────────────────────────────────
        app.MapPost("/api/users/oauth", (HttpContext ctx, CreateOAuthUserRequest req, AuthStore store) =>
        {
            if (!IsAdmin(ctx)) return Results.Forbid();
            if (string.IsNullOrWhiteSpace(req.Email))
                return Results.BadRequest(new { error = "Email is required." });

            var providerRaw = req.Provider?.ToLowerInvariant();
            var provider = providerRaw is "google" or "microsoft" ? providerRaw : "google";
            var role     = AuthStore.NormaliseRole(req.Role ?? "viewer");
            var perms    = req.Permissions is int p ? (ViewPermissions)p & ViewPermissions.All : ViewPermissions.All;
            try
            {
                var user = store.CreateOAuthUser(req.Email.Trim(), req.DisplayName?.Trim() ?? req.Email.Trim(), provider, role, perms);
                return Results.Ok(new { user.Id, user.Username, user.DisplayName,
                                        user.Email, user.Provider, user.Role,
                                        Permissions = (int)user.Permissions,
                                        CreatedAt = user.CreatedAt.ToString("O") });
            }
            catch (Microsoft.Data.Sqlite.SqliteException ex) when (ex.SqliteErrorCode == 19)
            {
                return Results.Conflict(new { error = "User with this email and provider already exists." });
            }
        }).RequireAuthorization();

        // ── Users: update role ────────────────────────────────────────────────
        // Here and below: the database first, then the tokens that carry more than it says.
        app.MapPatch("/api/users/{id}/role", (
            HttpContext ctx, string id, UpdateRoleRequest req, AuthStore store, AuthRevocations revocations) =>
        {
            if (!IsAdmin(ctx)) return Results.Forbid();
            var role = AuthStore.NormaliseRole(req.Role);
            if (!store.UpdateUserRole(id, role)) return Results.NotFound();
            revocations.RightsChanged(id);
            return Results.NoContent();
        }).RequireAuthorization();

        // ── Users: update display name + role (detail page) ───────────────────
        app.MapPatch("/api/users/{id}", (
            HttpContext ctx, string id, UpdateUserRequest req, AuthStore store, AuthRevocations revocations) =>
        {
            if (!IsAdmin(ctx)) return Results.Forbid();
            var name = req.DisplayName?.Trim();
            if (string.IsNullOrEmpty(name))
                return Results.BadRequest(new { error = "Display name is required." });
            var role = AuthStore.NormaliseRole(req.Role ?? "viewer");
            // Mask to known bits; when omitted, keep the user's current scopes.
            var perms = req.Permissions is int p
                ? (ViewPermissions)p & ViewPermissions.All
                : (store.GetUser(id)?.Permissions ?? ViewPermissions.All);
            if (!store.UpdateUser(id, name, role, perms)) return Results.NotFound();
            revocations.RightsChanged(id);
            return Results.NoContent();
        }).RequireAuthorization();

        // ── Users: reset password (admin, local users only) ───────────────────
        app.MapPatch("/api/users/{id}/password", (HttpContext ctx, string id, ChangePasswordRequest req, AuthStore store) =>
        {
            if (!IsAdmin(ctx)) return Results.Forbid();
            // Passwords are not trimmed (leading/trailing spaces are significant);
            // reject only all-whitespace/empty and anything under the minimum length.
            if (string.IsNullOrWhiteSpace(req.Password) || req.Password.Length < 6)
                return Results.BadRequest(new { error = "Password must be at least 6 characters." });

            var user = store.GetUser(id);
            if (user is null) return Results.NotFound();
            if (user.Provider != "local")
                return Results.BadRequest(new { error = "Only local users have a password." });

            return store.SetPassword(id, req.Password) ? Results.NoContent() : Results.NotFound();
        }).RequireAuthorization();

        // ── OAuth domain allowlist: list / create / delete ────────────────────
        app.MapGet("/api/users/oauth-domains", (HttpContext ctx, AuthStore store) =>
        {
            if (!IsAdmin(ctx)) return Results.Forbid();
            return Results.Ok(store.ListOAuthDomains().Select(d => new
            {
                d.Id, d.Provider, d.Domain, d.Role,
                Permissions = (int)d.Permissions,
                CreatedAt = d.CreatedAt.ToString("O"),
            }));
        }).RequireAuthorization();

        app.MapPost("/api/users/oauth-domains", (HttpContext ctx, CreateOAuthDomainRequest req, AuthStore store) =>
        {
            if (!IsAdmin(ctx)) return Results.Forbid();
            var domain = req.Domain?.Trim().TrimStart('@').ToLowerInvariant();
            if (string.IsNullOrEmpty(domain) || domain.IndexOf('@') >= 0)
                return Results.BadRequest(new { error = "A valid domain (e.g. ameto.com) is required." });

            var provider = req.Provider?.ToLowerInvariant() is "google" or "microsoft"
                ? req.Provider.ToLowerInvariant() : "google";
            var role  = AuthStore.NormaliseRole(req.Role ?? "viewer");
            var perms = req.Permissions is int p ? (ViewPermissions)p & ViewPermissions.All : ViewPermissions.All;

            try
            {
                var d = store.CreateOAuthDomain(provider, domain, role, perms);
                return Results.Ok(new
                {
                    d.Id, d.Provider, d.Domain, d.Role,
                    Permissions = (int)d.Permissions,
                    CreatedAt = d.CreatedAt.ToString("O"),
                });
            }
            catch (Microsoft.Data.Sqlite.SqliteException ex) when (ex.SqliteErrorCode == 19)
            {
                return Results.Conflict(new { error = "Domain rule already exists for this provider." });
            }
        }).RequireAuthorization();

        // Update a domain rule's default role + permissions.
        app.MapPatch("/api/users/oauth-domains/{id}", (HttpContext ctx, string id, UpdateOAuthDomainRequest req, AuthStore store) =>
        {
            if (!IsAdmin(ctx)) return Results.Forbid();
            var role  = AuthStore.NormaliseRole(req.Role ?? "viewer");
            var perms = req.Permissions is int p ? (ViewPermissions)p & ViewPermissions.All : ViewPermissions.All;
            return store.UpdateOAuthDomain(id, role, perms) ? Results.NoContent() : Results.NotFound();
        }).RequireAuthorization();

        app.MapDelete("/api/users/oauth-domains/{id}", (HttpContext ctx, string id, AuthStore store) =>
        {
            if (!IsAdmin(ctx)) return Results.Forbid();
            return store.DeleteOAuthDomain(id) ? Results.NoContent() : Results.NotFound();
        }).RequireAuthorization();

        // ── Users: delete ─────────────────────────────────────────────────────
        app.MapDelete("/api/users/{id}", (
            HttpContext ctx, string id, AuthStore store, AuthSessions sessions, AuthRevocations revocations) =>
        {
            if (!IsAdmin(ctx)) return Results.Forbid();
            var self   = ctx.User.FindFirst(ClaimTypes.Name)?.Value;
            var target = store.GetUser(id);
            if (target?.Username.Equals(self, StringComparison.OrdinalIgnoreCase) == true)
                return Results.BadRequest(new { error = "Cannot delete your own account." });

            if (!store.DeleteUser(id)) return Results.NotFound();
            // Its open tabs stop now, not when their access tokens run out. And the username is
            // free again — an OAuth domain rule may provision the same person afresh — so nothing
            // remembered of the old account may hold for the new one.
            sessions.RevokeAllForUser(id, "deleted");
            if (target is not null) revocations.UserDeleted(target.Username);
            return Results.NoContent();
        }).RequireAuthorization();

        // ── API keys: list (manager+) ─────────────────────────────────────────
        // Every key, also one that covers more than the manager sees: the list holds no secret, and
        // whoever is on duty has to see which keys there are. Such a key can be looked at only.
        app.MapGet("/api/auth/keys", (AuthStore store) =>
            Results.Ok(store.ListApiKeys().Select(k => new
            {
                k.Id, k.Name, k.Description,
                Permissions = (int)k.Permissions,
                k.CreatedBy,
                KeyPreview = k.KeyHash[..8] + "…",
                CreatedAt  = k.CreatedAt.ToString("O"),
            })))
            .RequireAuthorization(AuthServiceExtensions.PolicyManager);

        // ── API keys: create (manager+, within their own scopes) ──────────────
        app.MapPost("/api/auth/keys", (
            HttpContext ctx, CreateApiKeyRequest req, AuthStore store, ApiKeyCache cache) =>
        {
            if (string.IsNullOrWhiteSpace(req.Name))
                return Results.BadRequest(new { error = "Name is required." });

            var createdBy = ctx.User.FindFirst(ClaimTypes.Name)?.Value ?? "unknown";
            // Mask to known bits; empty/None defaults to ingest-all (back-compat — a
            // key with no scope is useless, and read is opt-in so it stays off unless asked).
            var permissions = (ApiKeyPermissions)(req.Permissions ?? 0) & ApiKeyPermissions.All;
            if (permissions == ApiKeyPermissions.None) permissions = ApiKeyPermissions.Ingest;
            // After the default, so that rights left out of the request are held to the same measure.
            if (ApiKeyScopes.Refusal(ApiKeyScopes.Of(ctx.User, store), permissions, stored: false) is { } refused)
                return refused;
            try
            {
                var rec = store.CreateApiKey(
                    req.Name.Trim(), req.Description?.Trim() ?? string.Empty,
                    permissions, createdBy, req.Key?.Trim());
                cache.Invalidate();
                return Results.Ok(new
                {
                    rec.Id, rec.Name, rec.Description,
                    Permissions = (int)rec.Permissions,
                    rec.Key, rec.CreatedBy,
                    CreatedAt = rec.CreatedAt.ToString("O"),
                });
            }
            catch (Microsoft.Data.Sqlite.SqliteException ex) when (ex.SqliteErrorCode == 19)
            {
                // Not whose: the one who asks may be a manager, and the key one they have no say over.
                return Results.Conflict(new { error = "This key value is already in use. Enter another one, or leave it empty to have one generated." });
            }
        }).RequireAuthorization(AuthServiceExtensions.PolicyManager);

        // ── API keys: update name / description / permissions ──────────────────
        // (manager+, a key within their own scopes, to rights within them). A key that covers more
        // is refused whole, a narrower set of rights included: it may be one the manager made before
        // they lost a scope, and what is taken from it is taken from whoever uses it.
        app.MapPatch("/api/auth/keys/{id}", (
            HttpContext ctx, string id, UpdateApiKeyRequest req, AuthStore store, ApiKeyCache cache) =>
        {
            var existing = store.ListApiKeys().FirstOrDefault(k => k.Id == id);
            if (existing is null) return Results.NotFound();

            var own = ApiKeyScopes.Of(ctx.User, store);
            if (ApiKeyScopes.Refusal(own, existing.Permissions, stored: true) is { } notTheirs) return notTheirs;

            var name = string.IsNullOrWhiteSpace(req.Name) ? existing.Name : req.Name.Trim();
            var desc = req.Description?.Trim() ?? existing.Description;
            var permissions = req.Permissions is int p
                ? (ApiKeyPermissions)p & ApiKeyPermissions.All
                : existing.Permissions;
            if (permissions == ApiKeyPermissions.None) permissions = existing.Permissions;
            if (ApiKeyScopes.Refusal(own, permissions, stored: false) is { } refused) return refused;

            if (!store.UpdateApiKey(id, name, desc, permissions)) return Results.NotFound();
            cache.Invalidate();
            return Results.NoContent();
        }).RequireAuthorization(AuthServiceExtensions.PolicyManager);

        // ── API keys: delete (manager+, a key within their own scopes) ────────
        app.MapDelete("/api/auth/keys/{id}", (HttpContext ctx, string id, AuthStore store, ApiKeyCache cache) =>
        {
            var existing = store.ListApiKeys().FirstOrDefault(k => k.Id == id);
            if (existing is null) return Results.NotFound();
            if (ApiKeyScopes.Refusal(ApiKeyScopes.Of(ctx.User, store), existing.Permissions, stored: true) is { } refused)
                return refused;

            var deleted = store.DeleteApiKey(id);
            if (deleted) cache.Invalidate();
            return deleted ? Results.NoContent() : Results.NotFound();
        }).RequireAuthorization(AuthServiceExtensions.PolicyManager);
    }

    internal static bool IsAdmin(HttpContext ctx) =>
        ctx.User.FindFirst(ClaimTypes.Role)?.Value == "admin";

    /// <summary>The body login and refresh answer with: an access token under the session, and what the UI gates on.</summary>
    private static object TokenResponse(JwtIssuer issuer, UserRecord user, string sessionId) => new
    {
        token       = issuer.Issue(user, sessionId),
        expiresIn   = JwtIssuer.ExpiresInSeconds,
        role        = user.Role,
        permissions = (int)JwtIssuer.ScopesOf(user),
    };
}

internal sealed record LoginRequest(string Username, string Password);
internal sealed record CreateUserRequest(string Username, string Password, string Role = "viewer", int? Permissions = null);
internal sealed record CreateOAuthUserRequest(string Email, string? DisplayName, string? Provider, string? Role, int? Permissions = null);
internal sealed record UpdateRoleRequest(string Role);
internal sealed record UpdateUserRequest(string? DisplayName, string? Role, int? Permissions = null);
internal sealed record ChangePasswordRequest(string Password);
internal sealed record CreateOAuthDomainRequest(string? Domain, string? Provider, string? Role = "viewer", int? Permissions = null);
internal sealed record UpdateOAuthDomainRequest(string? Role, int? Permissions = null);
internal sealed record CreateApiKeyRequest(
    string Name,
    string? Key = null,
    string? Description = null,
    int? Permissions = null);
internal sealed record UpdateApiKeyRequest(
    string? Name = null,
    string? Description = null,
    int? Permissions = null);

