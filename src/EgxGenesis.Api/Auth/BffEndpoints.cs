using EgxGenesis.Api;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;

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
        app.MapGet("/bff/user", (HttpContext context) =>
        {
            if (context.User.Identity?.IsAuthenticated != true)
                return Results.Json(new { error = "unauthorized" }, statusCode: StatusCodes.Status401Unauthorized);

            return Results.Ok(new
            {
                name = context.User.FindFirst("name")?.Value,
                username = context.User.FindFirst("preferred_username")?.Value,
                department = context.User.FindFirst("department")?.Value,
                manager = DirectoryNames.ManagerCommonName(context.User.FindFirst("manager")?.Value),
                applicationSlug = ApplicationHost.SlugOf(context),
            });
        });

        app.MapGet("/bff/login", (string? returnUrl) =>
        {
            // Only same-site return URLs: an open redirect through the login is a classic hole.
            if (!IsLocalReturnUrl(returnUrl))
                returnUrl = "/";

            return Results.Challenge(new AuthenticationProperties { RedirectUri = returnUrl },
                [BffAuthentication.OidcScheme]);
        });

        // The SPA's CSRF token: a JS-readable cookie plus the value it echoes in the header.
        app.MapGet("/bff/csrf", (HttpContext context) =>
        {
            var tokens = context.RequestServices.GetRequiredService<IAntiforgery>()
                .GetAndStoreTokens(context);
            return Results.Ok(new { token = tokens.RequestToken });
        });

        // Logout is a write, so antiforgery gates it like every other cookie-authenticated API
        // call (CsrfMiddleware); it ends the server-side session and Keycloak's SSO session.
        app.MapPost("/bff/logout", () => Results.SignOut(
            new AuthenticationProperties { RedirectUri = "/" },
            [CookieAuthenticationDefaults.AuthenticationScheme, BffAuthentication.OidcScheme]));
        return app;
    }

    internal static bool IsLocalReturnUrl(string? returnUrl) =>
        returnUrl.StartsWith("/", StringComparison.Ordinal)
        && !returnUrl.StartsWith("//", StringComparison.Ordinal)
        && !returnUrl.Contains('\\') // some browsers read "/\evil.example" as "//evil.example"
        && returnUrl.Length > 1;
}
