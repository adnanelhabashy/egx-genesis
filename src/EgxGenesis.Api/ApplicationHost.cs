using System.Text.RegularExpressions;

namespace EgxGenesis.Api;

/// <summary>
/// The host the request arrived on: the platform domain (Task Inbox, Studio, platform APIs) or an
/// Application's own subdomain <c>{slug}.&lt;platform domain&gt;</c> (ADR-0020). Unknown hosts are
/// rejected — Applications are only ever served on their own subdomain. Slug validation against
/// the Applications module lands on issue #59; the shape check here only keeps the namespace clean.
/// </summary>
public sealed partial class ApplicationHost
{
    public const string HttpContextItemKey = "EgxGenesis.ApplicationSlug";

    /// <summary>The Application slug, or null on the platform domain itself.</summary>
    public string? Slug { get; private init; }

    public static ApplicationHost? Resolve(HttpRequest request, string platformDomain)
    {
        var host = request.Host.Host;
        if (host.Equals(platformDomain, StringComparison.OrdinalIgnoreCase))
            return new ApplicationHost(); // the platform domain: Task Inbox, Studio (ADR-0020)
        var suffix = "." + platformDomain;
        if (!host.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            return null; // not a platform host at all
        var slug = host[..^suffix.Length];
        return SlugRegex().IsMatch(slug) ? new ApplicationHost { Slug = slug } : null;
    }

    public static string? SlugOf(HttpContext context) =>
        context.Items.TryGetValue(HttpContextItemKey, out var slug) ? slug as string : null;

    [GeneratedRegex("""^[a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?$""", RegexOptions.CultureInvariant)]
    private static partial Regex SlugRegex();
}

/// <summary>
/// Resolves <see cref="ApplicationHost"/> for every request and rejects unknown hosts with 400.
/// Health probes (/healthz) are exempt: orchestrators probe an address, not an Application.
/// </summary>
public sealed class ApplicationHostMiddleware(RequestDelegate next, string platformDomain)
{
    public async Task InvokeAsync(HttpContext context)
    {
        if (!context.Request.Path.StartsWithSegments("/healthz"))
        {
            var host = ApplicationHost.Resolve(context.Request, platformDomain);
            if (host is null)
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                await context.Response.WriteAsJsonAsync(new
                {
                    error = "unknown_host",
                    message = $"Requests are served on {platformDomain} and its Application subdomains (ADR-0020).",
                });
                return;
            }
            context.Items[ApplicationHost.HttpContextItemKey] = host.Slug;
        }

        await next(context);
    }
}

public static class ApplicationHostMiddlewareRegistration
{
    public static IApplicationBuilder UseApplicationHost(this IApplicationBuilder app, string platformDomain) =>
        app.UseMiddleware<ApplicationHostMiddleware>(platformDomain);
}
