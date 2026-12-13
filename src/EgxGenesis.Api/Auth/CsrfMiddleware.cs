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
    public async Task InvokeAsync(HttpContext context, IAntiforgery antiforgery)
    {
        var request = context.Request;
        if (!Protects(request))
        {
            await next(context);
            return;
        }

        if (!OriginMatches(request))
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await context.Response.WriteAsJsonAsync(new { error = "origin_mismatch" });
            return;
        }

        if (!await antiforgery.IsRequestValidAsync(context))
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await context.Response.WriteAsJsonAsync(new { error = "csrf_required" });
            return;
        }

        await next(context);
    }

    // Cookie-authenticated API surface: everything the SPA writes through. The OIDC handler's
    // own callback paths are excluded on purpose (they carry correlation protection of their own).
    private static bool Protects(HttpRequest request) =>
        !(HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method)
          || HttpMethods.IsOptions(request.Method) || HttpMethods.IsTrace(request.Method))
        && request.Path != "/api/csp-report"
        && (request.Path.StartsWithSegments("/api") || request.Path.StartsWithSegments("/bff/logout")
            || request.Path.StartsWithSegments("/bff/preferences"));

    private static bool OriginMatches(HttpRequest request)
    {
        if (!request.Headers.Origin.Any())
            return true; // non-browser callers; the antiforgery token still gates them
        return Uri.TryCreate(request.Headers.Origin.ToString(), UriKind.Absolute, out var origin)
            && Uri.TryCreate($"{request.Scheme}://{request.Host}", UriKind.Absolute, out var expected)
            && origin.UserInfo.Length == 0 && origin.PathAndQuery == "/" && origin.Fragment.Length == 0
            && origin.Scheme == expected.Scheme
            && origin.IdnHost.Equals(expected.IdnHost, StringComparison.OrdinalIgnoreCase)
            && origin.Port == expected.Port;
    }
}
