using Microsoft.AspNetCore.Antiforgery;

namespace EgxGenesis.Api.Auth;

/// <summary>
/// CSRF protection for cookie-authenticated APIs (ADR-0025 consequence, RFC 10017): unsafe
/// methods must carry the antiforgery token (cookie + <c>X-CSRF-Token</c> header pair; the
/// sign-out form sends it in the standard form field because a navigation cannot set a header)
/// and, when an Origin header is present, it must name this host. SameSite cookies alone are
/// not enough when Applications share an eTLD+1 (ADR-0020).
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
        // T9: /api/sign uses its own ticket-scoped CSRF token and shares no BFF session.
        && !request.Path.StartsWithSegments("/api/sign")
        && !IsVersionedDispatcher(request.Path)
        // #244: a bearer call to the token endpoints is not cookie-authenticated; it reaches
        // the handler, which answers 403 token_cannot_manage_tokens. Other cookie routes stay protected.
        && !(request.Path.StartsWithSegments("/api/account/tokens")
             && request.Headers.Authorization.ToString().StartsWith("Bearer ", StringComparison.Ordinal))
        && (request.Path.StartsWithSegments("/api") || request.Path.StartsWithSegments("/bff/logout")
            || request.Path.StartsWithSegments("/bff/preferences"));

    // #86: /api/runtime/{appSlug}/v{digits}/... is bearer-only and never reads the session
    // cookie. Cookie runtime routes such as /api/runtime/entry-points/... stay protected.
    private static bool IsVersionedDispatcher(PathString path)
    {
        const string prefix = "/api/runtime/";
        var value = path.Value ?? "";
        if (!value.StartsWith(prefix, StringComparison.Ordinal))
            return false;
        var rest = value[prefix.Length..];
        var slash = rest.IndexOf('/');
        if (slash <= 0)
            return false;
        var version = rest[(slash + 1)..];
        var end = version.IndexOf('/');
        var segment = end < 0 ? version : version[..end];
        return segment.Length > 1 && segment[0] == 'v' && segment[1..].All(char.IsAsciiDigit);
    }

    private static bool OriginMatches(HttpRequest request)
    {
        if (!request.Headers.Origin.Any())
            return true; // non-browser callers; the antiforgery token still gates them
        // SecurityHeaders sends Referrer-Policy: no-referrer, and Chromium then serializes a
        // form POST's origin as "null". Sign out depends on it; the antiforgery token is still
        // required, and a cross-site page cannot read that token.
        if (request.Headers.Origin == "null" && request.HasFormContentType
            && request.Path.StartsWithSegments("/bff/logout"))
            return true;
        return Uri.TryCreate(request.Headers.Origin.ToString(), UriKind.Absolute, out var origin)
            && Uri.TryCreate($"{request.Scheme}://{request.Host}", UriKind.Absolute, out var expected)
            && origin.UserInfo.Length == 0 && origin.PathAndQuery == "/" && origin.Fragment.Length == 0
            && origin.Scheme == expected.Scheme
            && origin.IdnHost.Equals(expected.IdnHost, StringComparison.OrdinalIgnoreCase)
            && origin.Port == expected.Port;
    }
}
