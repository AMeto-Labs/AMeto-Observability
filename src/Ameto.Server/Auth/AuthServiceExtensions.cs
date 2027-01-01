using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Google;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authentication.MicrosoftAccount;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Ameto.Server.Auth;

/// <summary>
/// Configuration model for auth providers (read from config.yml).
/// </summary>
public sealed class AuthOptions
{
    /// <summary>Allow local username/password login. Defaults to true.</summary>
    public bool LocalEnabled { get; init; } = true;

    /// <summary>
    /// Password for the auto-seeded initial <c>admin</c> account. When unset, a
    /// random one is generated and logged once at first start — so a fresh
    /// install is never reachable with a well-known default credential.
    /// </summary>
    public string? AdminPassword { get; init; }

    public GoogleAuthOptions? Google   { get; init; }
    public MicrosoftAuthOptions? Microsoft { get; init; }
}

public sealed class GoogleAuthOptions
{
    public string ClientId     { get; init; } = "";
    public string ClientSecret { get; init; } = "";

    /// <summary>True when the provider is configured well enough to register.</summary>
    public bool IsUsable => ClientId.Length > 0 && ClientSecret.Length > 0;
}

public sealed class MicrosoftAuthOptions
{
    public string ClientId     { get; init; } = "";
    public string ClientSecret { get; init; } = "";

    /// <summary>
    /// Azure AD tenant ID. There is deliberately no default: a tenant-scoped endpoint is what
    /// makes the <c>email</c> claim trustworthy, because only that tenant's directory can mint
    /// it. See <see cref="AllowMultiTenant"/>.
    /// </summary>
    public string TenantId     { get; init; } = "";

    /// <summary>
    /// Opt in to a tenant-agnostic endpoint (<c>common</c> / <c>organizations</c> /
    /// <c>consumers</c>, or an unset <see cref="TenantId"/>).
    /// <para>
    /// Off by default, and the provider stays unregistered without it, because the email claim
    /// from an arbitrary tenant is an attribute that tenant's own admin controls — anyone can
    /// register a tenant and assert any address in it. Combined with an email-keyed allowlist
    /// that is an account takeover of the matching Ameto user. Subject binding in
    /// <see cref="AuthStore.FindOrCreateOAuthUser"/> blocks the takeover of an already-bound
    /// row; pinning the tenant is what stops the claim being forgeable in the first place.
    /// </para>
    /// </summary>
    public bool AllowMultiTenant { get; init; }

    /// <summary>True when <see cref="TenantId"/> is unset or names a tenant-agnostic endpoint.</summary>
    public bool IsMultiTenant =>
        TenantId.Length == 0
        || TenantId.Equals("common",        StringComparison.OrdinalIgnoreCase)
        || TenantId.Equals("organizations", StringComparison.OrdinalIgnoreCase)
        || TenantId.Equals("consumers",     StringComparison.OrdinalIgnoreCase);

    /// <summary>True when the provider is configured and safe to register.</summary>
    public bool IsUsable =>
        ClientId.Length > 0 && ClientSecret.Length > 0 && (!IsMultiTenant || AllowMultiTenant);

    /// <summary>Set but refused — used to explain the missing sign-in button at startup.</summary>
    public bool IsMisconfigured =>
        ClientId.Length > 0 && ClientSecret.Length > 0 && IsMultiTenant && !AllowMultiTenant;
}

internal static class AuthServiceExtensions
{
    // Authorization policy names
    public const string PolicyAdmin   = "RequireAdmin";
    public const string PolicyManager = "RequireManager";
    public const string PolicyViewer  = "RequireViewer";

    // Per-view read scopes (admin bypasses; see ClaimsPrincipalExtensions.HasView).
    // Names live in Ameto.Core so cross-assembly mappers gate on the same strings.
    public const string PolicyViewLogs    = Ameto.Core.ViewPolicies.Logs;
    public const string PolicyViewMetrics = Ameto.Core.ViewPolicies.Metrics;
    public const string PolicyViewTraces  = Ameto.Core.ViewPolicies.Traces;
    public const string PolicyViewStats   = Ameto.Core.ViewPolicies.Stats;

    /// <summary>The query console, for whoever may see the logs or the traces: which of them a query reads is known when it is read.</summary>
    public const string PolicyQuery       = "Query";

    /// <summary>
    /// Registers JWT Bearer authentication, OAuth providers (optional),
    /// authorization policies and all auth-related services into DI.
    /// </summary>
    public static IServiceCollection AddAmetoAuth(
        this IServiceCollection services,
        string                  dataDirectory,
        AuthOptions?            authOptions = null)
    {
        authOptions ??= new AuthOptions();
        Directory.CreateDirectory(dataDirectory);

        // ── JWT secret ─────────────────────────────────────────────────────────
        var secretPath = Path.Combine(dataDirectory, "jwt-secret.bin");
        string secret;
        // Read first; generate only when the file system says there is no file (#138 item 7). File.Exists
        // answered false for a file it could not look at too, and a new secret then overwrote the one that
        // existed: every session invalidated. A read that fails otherwise fails the start instead, and the
        // new file is written owner-only, flushed to disk and moved into place without overwrite
        // (KeyFile.WriteNew), never over one that appeared meanwhile.
        try
        {
            secret = File.ReadAllText(secretPath, Encoding.UTF8);
        }
        catch (FileNotFoundException)
        {
            secret = Convert.ToBase64String(RandomNumberGenerator.GetBytes(64));
            Ameto.Core.KeyFile.WriteNew(secretPath, Encoding.UTF8.GetBytes(secret));
        }

        var issuer = new JwtIssuer(secret);
        services.AddSingleton(new AuthDatabase(dataDirectory));
        services.AddSingleton<AuthStore>();
        services.AddSingleton<SearchHistoryStore>();
        services.AddSingleton<SavedQueryStore>();
        services.AddSingleton(issuer);
        services.AddSingleton<ApiKeyCache>();
        services.AddSingleton<SseTicketStore>();

        // Sessions: the refresh cookie, its rotation, revocation, and the provider check.
        services.AddKeyedSingleton(AuthSessions.ClockKey, TimeProvider.System);
        services.AddSingleton(SessionTokenCodec.FromJwtSecret(secret));
        services.AddSingleton<AuthRevocations>();
        services.AddSingleton<ProviderAccessCheck>();
        services.AddSingleton<AuthSessions>();
        // Program registers the configured protector (Ameto:MasterKey) ahead of this; a host that
        // does not still gets one, keyed by a file in the data directory.
        services.TryAddSingleton<Ameto.Core.ISecretProtector>(_ =>
            Ameto.Core.SecretProtectorFactory.Create(dataDirectory, configuredKey: null));
        // Expose the cache as the ingest-path validator (used by OTLP endpoints in Ameto.Otel).
        services.AddSingleton<Ameto.Ingestion.IApiKeyValidator>(sp => sp.GetRequiredService<ApiKeyCache>());
        services.AddSingleton(authOptions);

        // ── Authentication ─────────────────────────────────────────────────────
        // Cookie scheme is needed as the temporary sign-in scheme for the OAuth
        // callback flow. JwtBearer remains the default for API requests.
        const string ExternalCookieScheme = "ExternalOAuth";

        var authBuilder = services
            .AddAuthentication(o =>
            {
                o.DefaultAuthenticateScheme = JwtBearerDefaults.AuthenticationScheme;
                o.DefaultChallengeScheme    = JwtBearerDefaults.AuthenticationScheme;
                // OAuth middleware uses this scheme to temporarily persist the
                // external identity between the redirect and the callback.
                o.DefaultSignInScheme       = ExternalCookieScheme;
            })
            .AddCookie(ExternalCookieScheme, o =>
            {
                o.Cookie.Name     = "rd_oauth_tmp";
                o.Cookie.HttpOnly = true;
                o.Cookie.SameSite = Microsoft.AspNetCore.Http.SameSiteMode.Lax;
                o.Cookie.SecurePolicy = Microsoft.AspNetCore.Http.CookieSecurePolicy.SameAsRequest;
                o.ExpireTimeSpan  = TimeSpan.FromMinutes(10);
            })
            .AddJwtBearer(o =>
            {
                o.TokenValidationParameters = issuer.ValidationParameters;
                // Support ?access_token= query param for SSE (EventSource API
                // cannot set Authorization headers in browsers).
                o.Events = new JwtBearerEvents
                {
                    OnMessageReceived = static ctx =>
                    {
                        // EventSource can't set Authorization, so SSE requests carry
                        // a single-use ticket (not the JWT) in the query string; redeem
                        // it back to the token here. No raw JWT ever rides in the URL.
                        if (ctx.Request.Query.TryGetValue("ticket", out var ticket) && ticket.Count > 0)
                        {
                            var store = ctx.HttpContext.RequestServices.GetService<SseTicketStore>();
                            var jwt   = store?.Consume(ticket[0]!);
                            if (jwt is not null) ctx.Token = jwt;
                        }
                        return Task.CompletedTask;
                    },
                    // A valid signature and expiry are not enough: the token's session may have
                    // been ended, its user blocked, or a right it carries taken from them, since it
                    // was issued. See AuthRevocations.
                    OnTokenValidated = static ctx =>
                    {
                        if (ctx.Principal is { } principal
                            && ctx.HttpContext.RequestServices.GetRequiredService<AuthRevocations>().IsRefused(principal))
                            ctx.Fail("The session has ended, or the token carries more than its user has now.");
                        return Task.CompletedTask;
                    },
                };
            })
            // Read-path API-key scheme: a query request carrying an ingest-style
            // key with the right Read bit authorizes the per-view policies below.
            .AddScheme<Microsoft.AspNetCore.Authentication.AuthenticationSchemeOptions, ApiKeyAuthenticationHandler>(
                ApiKeyAuthenticationHandler.SchemeName, _ => { });

        // ── Google OAuth ───────────────────────────────────────────────────────
        if (authOptions.Google is { IsUsable: true } google)
        {
            authBuilder.AddGoogle(o =>
            {
                o.ClientId     = google.ClientId;
                o.ClientSecret = google.ClientSecret;
                o.CallbackPath = "/api/auth/oauth/google/callback";
                // A refresh token, so the account can be re-checked later (ProviderAccessCheck).
                o.AccessType   = "offline";
                // Saved into the ticket's properties so HandleOAuthTicket can read the refresh
                // token. They go no further: it ends the request before any sign-in cookie is written.
                o.SaveTokens   = true;
                // Google reports whether it verified the address; without this claim
                // HandleOAuthTicket cannot tell a proven address from a self-asserted one.
                o.ClaimActions.MapJsonKey(VerifiedEmailClaim, "email_verified");
                // Allow correlation cookie to work over plain HTTP (development / self-hosted)
                o.CorrelationCookie.SameSite     = Microsoft.AspNetCore.Http.SameSiteMode.Lax;
                o.CorrelationCookie.SecurePolicy = Microsoft.AspNetCore.Http.CookieSecurePolicy.SameAsRequest;
                // Handle the result directly in the event so we never redirect back
                // to CallbackPath a second time (which would lose the `state` param).
                o.Events.OnTicketReceived = ctx => HandleOAuthTicket(ctx, "google");
                o.Events.OnRemoteFailure  = ctx => HandleOAuthFailure(ctx);
            });
        }

        // ── Microsoft OAuth ────────────────────────────────────────────────────
        // A multi-tenant endpoint without an explicit opt-in leaves the provider
        // unregistered rather than trusting an email any tenant admin can set;
        // Program.cs logs why at startup so the missing button is not a mystery.
        if (authOptions.Microsoft is { IsUsable: true } ms)
        {
            authBuilder.AddMicrosoftAccount(o =>
            {
                o.ClientId     = ms.ClientId;
                o.ClientSecret = ms.ClientSecret;
                o.CallbackPath = "/api/auth/oauth/microsoft/callback";
                o.AuthorizationEndpoint =
                    $"https://login.microsoftonline.com/{ms.TenantId}/oauth2/v2.0/authorize";
                o.TokenEndpoint =
                    $"https://login.microsoftonline.com/{ms.TenantId}/oauth2/v2.0/token";
                // As for Google: a refresh token to re-check the account with, read off the ticket.
                o.Scope.Add("offline_access");
                o.SaveTokens = true;
                o.CorrelationCookie.SameSite     = Microsoft.AspNetCore.Http.SameSiteMode.Lax;
                o.CorrelationCookie.SecurePolicy = Microsoft.AspNetCore.Http.CookieSecurePolicy.SameAsRequest;
                o.Events.OnTicketReceived = ctx => HandleOAuthTicket(ctx, "microsoft");
                o.Events.OnRemoteFailure  = ctx => HandleOAuthFailure(ctx);
            });
        }

        // ── Authorization policies ─────────────────────────────────────────────
        services.AddAuthorization(o =>
        {
            // Who may do what is one table: docs/ROLES.md.
            // Admin: full access
            o.AddPolicy(PolicyAdmin, p =>
                p.RequireAuthenticatedUser().RequireRole("admin"));

            // Manager: the alert operations, the server state, and API keys within their own scopes
            o.AddPolicy(PolicyManager, p =>
                p.RequireAuthenticatedUser().RequireRole("admin", "manager"));

            // Viewer: any signed-in user — the alerts as they stand, and what is the user's own
            o.AddPolicy(PolicyViewer, p =>
                p.RequireAuthenticatedUser().RequireRole("admin", "manager", "viewer"));

            // Per-view read scopes — admin bypasses, otherwise the 'perm' bit is
            // required. Both the JWT (users) and the ApiKey scheme (read keys)
            // can satisfy them; the api-key identity is non-admin so it only ever
            // gets the exact scopes its Read bits map to.
            var readSchemes = new[] { JwtBearerDefaults.AuthenticationScheme, ApiKeyAuthenticationHandler.SchemeName };
            o.AddPolicy(PolicyViewLogs, p => p.AddAuthenticationSchemes(readSchemes).RequireAuthenticatedUser()
                .RequireAssertion(static c => c.User.HasView(ViewPermissions.Logs)));
            o.AddPolicy(PolicyViewMetrics, p => p.AddAuthenticationSchemes(readSchemes).RequireAuthenticatedUser()
                .RequireAssertion(static c => c.User.HasView(ViewPermissions.Metrics)));
            o.AddPolicy(PolicyViewTraces, p => p.AddAuthenticationSchemes(readSchemes).RequireAuthenticatedUser()
                .RequireAssertion(static c => c.User.HasView(ViewPermissions.Traces)));
            o.AddPolicy(PolicyViewStats, p => p.AddAuthenticationSchemes(readSchemes).RequireAuthenticatedUser()
                .RequireAssertion(static c => c.User.HasView(ViewPermissions.Stats)));

            o.AddPolicy(PolicyQuery, p => p.AddAuthenticationSchemes(readSchemes).RequireAuthenticatedUser()
                .RequireAssertion(static c => c.User.MayQuery()));

            // Default policy requires at least viewer
            o.DefaultPolicy = o.GetPolicy(PolicyViewer)!;
        });

        return services;
    }

    // ── OAuth ticket event handlers ────────────────────────────────────────────

    /// <summary>Claim holding the provider's assertion that it verified the email address.</summary>
    internal const string VerifiedEmailClaim = "email_verified";

    /// <summary>
    /// Authentication-properties item marking a challenge sent with <c>prompt=consent</c>. It rides
    /// the protected <c>state</c> to the callback, so a second missing refresh token does not send
    /// the browser round again.
    /// </summary>
    internal const string ConsentAskedItem = "ameto.consent";

    /// <summary>
    /// Called by the OAuth middleware after it has validated the code, obtained
    /// the access token, and built the ClaimsPrincipal.
    /// We check the email against our allowlist, open a session (its cookie on this
    /// response), and redirect to the SPA — then call HandleResponse() so the
    /// middleware does nothing further. This avoids the double-redirect to
    /// CallbackPath that causes the state error.
    /// </summary>
    private static async Task HandleOAuthTicket(
        Microsoft.AspNetCore.Authentication.TicketReceivedContext ctx,
        string provider)
    {
        // Every redirect below is app-absolute (an SPA route, or back to the challenge for
        // consent), so it goes through AppUrl.
        // Response.Redirect does not add it: under Ameto:BasePath the prefix has already been
        // stripped from Request.Path by the time this runs, and a bare "/login" would send the
        // browser to the host root — where the SPA loads but its router sees a path that does
        // not start with its own base href. PathBase is empty at the default root, so this is
        // the same string it always was there.
        var services = ctx.HttpContext.RequestServices;
        var store    = services.GetRequiredService<AuthStore>();

        var email = ctx.Principal?.FindFirst(System.Security.Claims.ClaimTypes.Email)?.Value
                 ?? ctx.Principal?.FindFirst("email")?.Value;

        if (string.IsNullOrWhiteSpace(email))
        {
            Finish(ctx, "/login?error=no_email");
            return;
        }

        // Google states whether it verified the address. An unverified one is a string the
        // signer-in typed, and the allowlist is keyed on the address — so refuse it.
        // Microsoft has no equivalent claim; there the tenant pin carries that weight.
        if (provider == "google" && !string.Equals(
                ctx.Principal?.FindFirst(VerifiedEmailClaim)?.Value, "true", StringComparison.OrdinalIgnoreCase))
        {
            Finish(ctx, "/login?error=email_unverified");
            return;
        }

        // The immutable subject id — the identity the account is actually bound to.
        var subject = ctx.Principal?.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value;
        if (string.IsNullOrWhiteSpace(subject))
        {
            Finish(ctx, "/login?error=no_subject");
            return;
        }

        var displayName = ctx.Principal?.FindFirst(System.Security.Claims.ClaimTypes.Name)?.Value ?? email;
        // Per-email allowlist first, then domain allowlist (auto-provisions on first match).
        var user = store.FindOrCreateOAuthUser(email, displayName, provider, subject);
        if (user is null)
        {
            Finish(ctx, $"/login?error=access_denied&email={Uri.EscapeDataString(email)}");
            return;
        }
        if (user.Disabled)
        {
            Finish(ctx, "/login?error=blocked");
            return;
        }

        // SaveTokens put the provider's tokens in the properties; only the refresh token is kept.
        var step = await services.GetRequiredService<ProviderAccessCheck>().OnSignInAsync(
            user,
            ctx.Properties?.GetTokenValue("refresh_token"),
            consentAsked: ctx.Properties?.Items.ContainsKey(ConsentAskedItem) == true,
            ctx.HttpContext.RequestAborted);
        if (step == SignInStep.AskConsent)
        {
            Finish(ctx, $"/api/auth/oauth/{provider}?consent=1");
            return;
        }

        // The session cookie rides this redirect; the page trades it for an access token. No
        // token in the URL any more, where it reached the browser history and proxy logs.
        services.GetRequiredService<AuthSessions>().Start(ctx.HttpContext, user);
        Finish(ctx, "/oauth-callback");
    }

    /// <summary>Ends the callback with a redirect to an app-absolute path.</summary>
    private static void Finish(Microsoft.AspNetCore.Authentication.TicketReceivedContext ctx, string appPath)
    {
        ctx.Response.Redirect(ctx.HttpContext.AppUrl(appPath));
        ctx.HandleResponse();
    }

    private static Task HandleOAuthFailure(
        Microsoft.AspNetCore.Authentication.RemoteFailureContext ctx)
    {
        ctx.Response.Redirect(ctx.HttpContext.AppUrl("/login?error=oauth_failed"));
        ctx.HandleResponse();
        return Task.CompletedTask;
    }
}
