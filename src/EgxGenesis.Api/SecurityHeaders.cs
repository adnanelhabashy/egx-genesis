namespace EgxGenesis.Api;

public sealed class SecurityHeaders(RequestDelegate next, IConfiguration configuration)
{
    // style-src 'unsafe-inline': the Form.io builder and Puck inject <style> tags (web/tests/csp.mjs);
    // scripts stay 'self' with no unsafe-inline and no unsafe-eval.
    public const string ContentSecurityPolicy =
        "default-src 'self'; script-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' data:; " +
        "font-src 'self'; connect-src 'self'; frame-ancestors 'none'; base-uri 'none'; form-action 'self'; " +
        "object-src 'none'; report-uri /api/csp-report";

    // #402: the API docs page has no inline script or style, so it keeps the strict style-src.
    public const string DocsContentSecurityPolicy =
        "default-src 'self'; script-src 'self'; style-src 'self'; img-src 'self' data:; " +
        "font-src 'self'; connect-src 'self'; frame-ancestors 'none'; base-uri 'none'; form-action 'self'; " +
        "object-src 'none'; report-uri /api/csp-report";

    // Sign out is a form POST that the BFF redirects to Keycloak's end-session endpoint, and
    // form-action is checked against every redirect target. Name the trusted OIDC authority.
    public static string ContentSecurityPolicyFor(string? authority, string? platformDomain = null)
    {
        var policy = Uri.TryCreate(authority, UriKind.Absolute, out var uri)
            && uri.Scheme is "http" or "https" && uri.UserInfo.Length == 0
                ? ContentSecurityPolicy.Replace("form-action 'self';",
                    $"form-action 'self' {uri.GetLeftPart(UriPartial.Authority)};")
                : ContentSecurityPolicy;
        // #401: the Studio embeds the Telerik designer from the Studio host on the same Application domain.
        if (!string.IsNullOrWhiteSpace(platformDomain)
            && platformDomain.All(character => char.IsLetterOrDigit(character) || character is '.' or '-'))
            policy = policy.Replace("frame-ancestors 'none';",
                $"frame-src 'self' https://*.{platformDomain}:* http://127.0.0.1:*; frame-ancestors 'none';");
        return policy;
    }

    private readonly string contentSecurityPolicy = ContentSecurityPolicyFor(
        configuration["Auth:Authority"], configuration["Platform:Domain"]);

    public Task InvokeAsync(HttpContext context)
    {
        var headers = context.Response.Headers;
        headers["Content-Security-Policy"] = contentSecurityPolicy;
        headers["X-Content-Type-Options"] = "nosniff";
        headers["Referrer-Policy"] = "no-referrer";
        headers["Cross-Origin-Opener-Policy"] = "same-origin";
        headers["Permissions-Policy"] = "camera=(), microphone=(), geolocation=(), payment=(), usb=()";
        if (context.Request.IsHttps)
            headers["Strict-Transport-Security"] = "max-age=31536000; includeSubDomains";
        // T9: the approval link URL is confidential; neither the shell nor its API is cached.
        if (context.Request.Path.StartsWithSegments("/sign")
            || context.Request.Path.StartsWithSegments("/api/sign"))
            headers["Cache-Control"] = "no-store";
        return next(context);
    }
}
