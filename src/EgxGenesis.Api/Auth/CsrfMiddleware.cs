using Microsoft.AspNetCore.Antiforgery;

namespace EgxGenesis.Api.Auth;

/// <summary>
/// CSRF protection for cookie-authenticated APIs (ADR-0025 consequence, RFC 10017): unsafe
/// methods must carry the antiforgery token (cookie + <c>X-CSRF-Token</c> header pair) and, when
/// an Origin header is present, it must name this host. SameSite cookies alone are not enough
/// when Applications share an eTLD+1 (ADR-0020).
/// </summary>
public sealed class CsrfMiddleware(RequestDelegate next)
{
    private static readonly HashSet<string> UnsafeMethods =
        [HttpMethods.Post, HttpMethods.Put, HttpMethods.Patch, HttpMethods.Delete];

    public async Task InvokeAsync(HttpContext context, IAntiforgery antiforgery)
    {
        if (Protects(context.Request) && !await antiforgery.IsRequestValidAsync(context))
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await context.Response.WriteAsJsonAsync(new { error = "csrf_required" });
            return;
        }

        if (Protects(context.Request) && !OriginMatches(context.Request))
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await context.Response.WriteAsJsonAsync(new { error = "origin_mismatch" });
            return;
        }

        await next(context);
    }

    // Cookie-authenticated API surface: everything the SPA writes through. The OIDC handler's
    // own callback paths are excluded on purpose (they carry correlation protection of their own).
    private static bool Protects(HttpRequest request) =>
        UnsafeMethods.Contains(request.Method)
        && (request.Path.StartsWithSegments("/api") || request.Path.StartsWithSegments("/bff/logout"));

    private static bool OriginMatches(HttpRequest request)
    {
        if (!request.Headers.Origin.Any())
            return true; // non-browser callers; the antiforgery token still gates them
        return Uri.TryCreate(request.Headers.Origin.ToString(), UriKind.Absolute, out var origin)
            && origin.Host.Equals(request.Host.Host, StringComparison.OrdinalIgnoreCase);
    }
}
