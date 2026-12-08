using System.Text.RegularExpressions;

namespace EgxGenesis.Api;

/// <summary>
/// The host the request arrived on: the platform domain (Task Inbox, Studio, platform APIs) or an
/// Application's own subdomain <c>{slug}.&lt;platform domain&gt;</c> (ADR-0020). Unknown hosts are
/// rejected — Applications are only ever served on their own subdomain, and a well-formed slug
/// must name a registered Application (issue #59).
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
        return IsValidSlug(slug) ? new ApplicationHost { Slug = slug } : null;
    }

    public static bool IsValidSlug(string slug) =>
        SlugRegex().IsMatch(slug);

    public static string? SlugOf(HttpContext context) =>
        context.Items.TryGetValue(HttpContextItemKey, out var slug) ? slug as string : null;

    [GeneratedRegex("""^[a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?$""", RegexOptions.CultureInvariant)]
    private static partial Regex SlugRegex();
}

/// <summary>
/// Resolves <see cref="ApplicationHost"/> for every request and rejects unknown hosts with 400;
/// a well-formed slug that names no registered Application gets 404 (issue #59). Health probes
/// (/healthz) are exempt: orchestrators probe an address, not an Application.
/// </summary>
public sealed class ApplicationHostMiddleware(RequestDelegate next, string platformDomain)
{
    // shortcut: one registry query per subdomain request; add a short-TTL cache when runtime
    // traffic makes it measurable.
    public async Task InvokeAsync(HttpContext context, Modules.Applications.IApplications applications)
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
            if (host.Slug is not null
                && await applications.FindBySlugAsync(host.Slug, context.RequestAborted) is null)
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                await context.Response.WriteAsJsonAsync(new
                {
                    error = "unknown_application",
                    message = $"No Application is registered as {host.Slug}.{platformDomain}.",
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
