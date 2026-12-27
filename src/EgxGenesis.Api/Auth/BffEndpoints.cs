using EgxGenesis.Modules.Access;
using EgxGenesis.Modules.Applications;
using EgxGenesis.Modules.Audit;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.DependencyInjection;

namespace EgxGenesis.Api.Auth;

/// <summary>
/// The BFF surface the Runtime SPA talks to (ADR-0025). Directory facts (department, manager) come
/// from the session's Keycloak claims (ADR-0016); the Application slug comes from the host
/// (ADR-0020).
/// </summary>
public static class BffEndpoints
{
    public static IEndpointRouteBuilder MapBffEndpoints(this IEndpointRouteBuilder app)
    {
        var sessionRequired = new AuthorizationPolicyBuilder(CookieAuthenticationDefaults.AuthenticationScheme)
            .RequireAuthenticatedUser().Build();

        app.MapGet("/bff/user", (HttpContext context, IConfiguration configuration) =>
        {
            if (context.User.Identity?.IsAuthenticated != true)
                return Results.Json(new { error = "unauthorized" }, statusCode: StatusCodes.Status401Unauthorized);

            context.Response.Headers.CacheControl = "no-store";
            var person = DirectoryProfile.From(context.User);
            // #358: the SPA links to the platform domain from here, never a hard-coded host: the
            // Admin menu needs the platform origin, the Studio its domain and Elsa Studio's port.
            var platformDomain = configuration["Platform:Domain"] ?? context.Request.Host.Host;
            var publicPort = configuration["Platform:PublicPort"];
            return Results.Ok(new
            {
                person.Name,
                person.Username,
                person.Department,
                person.Manager,
                // #215: the Runtime bundle shows the Admin area only to this group (ADR-0015).
                groups = context.User.FindAll("groups").Select(claim => claim.Value).ToArray(),
                applicationSlug = ApplicationHost.SlugOf(context),
                platformDomain,
                platformUrl = $"{context.Request.Scheme}://{platformDomain}"
                    + (string.IsNullOrWhiteSpace(publicPort) ? "" : $":{publicPort}"),
                elsaStudioPort = int.TryParse(configuration["Platform:ElsaStudioPort"], out var port)
                    ? port
                    : (int?)null,
            });
        }).AllowAnonymous(); // #190 allowlist: the handler answers its own 401 JSON contract.

        app.MapGet("/bff/login", (string? returnUrl) =>
        {
            // Only same-site return URLs: an open redirect through the login is a classic hole.
            if (!IsLocalReturnUrl(returnUrl))
                returnUrl = "/";

            return Results.Challenge(new AuthenticationProperties { RedirectUri = returnUrl },
                [BffAuthentication.OidcScheme]);
        }).AllowAnonymous(); // #190 allowlist: this IS the sign-in entry point; the fallback would loop it.

        // The SPA reads the request token from JSON and echoes it in the header.
        app.MapGet("/bff/csrf", (HttpContext context) =>
        {
            var tokens = context.RequestServices.GetRequiredService<IAntiforgery>()
                .GetAndStoreTokens(context);
            return Results.Ok(new { token = tokens.RequestToken });
        }).RequireAuthorization(sessionRequired);

        app.MapGet("/bff/preferences", async (HttpContext context, IUserPreferencesStore store,
            CancellationToken cancellationToken) =>
        {
            if (!TryUserId(context, out var userId))
                return Results.Json(new { error = "unauthorized" }, statusCode: StatusCodes.Status401Unauthorized);

            context.Response.Headers.CacheControl = "no-store";
            // null when nothing is saved: the browser then falls back to navigator.languages (#180).
            var language = await store.GetLanguageAsync(userId, cancellationToken);
            return Results.Ok(new { language });
        }).RequireAuthorization(sessionRequired);

        app.MapPut("/bff/preferences", async (PreferencesRequest? body, HttpContext context,
            IUserPreferencesStore store, CancellationToken cancellationToken) =>
        {
            if (!TryUserId(context, out var userId))
                return Results.Json(new { error = "unauthorized" }, statusCode: StatusCodes.Status401Unauthorized);
            if (body?.Language is not ("ar" or "en"))
                return Results.Json(new { error = "invalid_language" }, statusCode: StatusCodes.Status400BadRequest);

            await store.SetLanguageAsync(userId, body.Language, cancellationToken);
            return Results.NoContent();
        }).RequireAuthorization(sessionRequired);

        // Logout is a write, so antiforgery gates it like every other cookie-authenticated API
        // call (CsrfMiddleware); it ends the server-side session and Keycloak's SSO session.
        app.MapPost("/bff/logout", async (HttpContext context, IBffSessionStore sessions,
            CancellationToken cancellationToken) =>
        {
            await RecordAuditAsync(context, context.User, "logout");
            if (context.User.FindFirst("sid")?.Value is { Length: > 0 } sid)
                await sessions.EndBySidAsync(sid, cancellationToken);
            return Results.SignOut(
                new AuthenticationProperties { RedirectUri = "/" },
                [CookieAuthenticationDefaults.AuthenticationScheme, BffAuthentication.OidcScheme]);
        }).RequireAuthorization(sessionRequired);

        // OIDC Back-Channel Logout 1.0: Keycloak posts a signed logout_token directly to the
        // host. It carries no cookie, so it is exempt from CsrfMiddleware; the RS256 signature
        // and short-lived jti replay cache are the authentication.
        app.MapPost("/bff/backchannel-logout", async (HttpRequest request,
            BackchannelLogoutValidator validator, IBffSessionStore sessions, CancellationToken cancellationToken) =>
        {
            if (!request.HasFormContentType)
                return InvalidLogoutToken();
            var form = await request.ReadFormAsync(cancellationToken);
            var logoutToken = form["logout_token"].FirstOrDefault();
            if (string.IsNullOrWhiteSpace(logoutToken))
                return InvalidLogoutToken();

            var validated = await validator.ValidateAsync(logoutToken, cancellationToken);
            if (validated is not { } token)
                return InvalidLogoutToken();

            if (!string.IsNullOrWhiteSpace(token.Sid))
                await sessions.EndBySidAsync(token.Sid, cancellationToken);
            else
                await sessions.EndBySubjectAsync(token.Sub!, cancellationToken);

            return Results.Ok(new { });
        }).AllowAnonymous().RequireRateLimiting("bff-backchannel");

        return app;
    }

    private static IResult InvalidLogoutToken() =>
        Results.Json(new { error = "invalid_logout_token" }, statusCode: StatusCodes.Status400BadRequest);

    // ADR-0023: logins and logouts are the first audited events (issue #58). Fail-closed:
    // an audit outage fails the request rather than letting an unaudited session through.
    internal static async Task RecordAuditAsync(
        HttpContext context, System.Security.Claims.ClaimsPrincipal principal, string eventType,
        IReadOnlyDictionary<string, string?>? details = null)
    {
        var audit = context.RequestServices.GetRequiredService<IAudit>();
        var merged = new Dictionary<string, string?>
        {
            ["username"] = principal.FindFirst("preferred_username")?.Value,
            ["application"] = ApplicationHost.SlugOf(context),
        };
        if (details is not null)
        {
            foreach (var (key, value) in details)
                merged[key] = value;
        }
        await audit.Record(new AuditEvent(
            eventType,
            principal.FindFirst("sub")?.Value ?? "unknown",
            merged));
    }

    private sealed record PreferencesRequest(string? Language);

    private static bool TryUserId(HttpContext context, out Guid userId) =>
        Guid.TryParse(context.User.FindFirst("sub")?.Value, out userId);

    internal static bool IsLocalReturnUrl(string? returnUrl) =>
        returnUrl is ['/', ..]
        && !returnUrl.StartsWith("//", StringComparison.Ordinal)
        && !returnUrl.Contains('\\')
        && !returnUrl.Any(char.IsControl);
}
