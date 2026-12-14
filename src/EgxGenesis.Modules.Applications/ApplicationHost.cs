using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace EgxGenesis.Modules.Applications;

/// <summary>
/// The host the request arrived on: the platform domain (Task Inbox, Studio, platform APIs) or an
/// Application's own subdomain <c>{slug}.&lt;platform domain&gt;</c> (ADR-0020). Unknown hosts are
/// rejected — Applications are only ever served on their own subdomain, and a well-formed slug
/// must name a registered Application (issue #59).
/// </summary>
public sealed partial class ApplicationHost
{
    public const string HttpContextItemKey = "EgxGenesis.ApplicationSlug";
    public const string ApplicationItemKey = "EgxGenesis.Application";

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

    public static ApplicationInfo? ApplicationOf(HttpContext context) =>
        context.Items.TryGetValue(ApplicationItemKey, out var application) ? application as ApplicationInfo : null;

    [GeneratedRegex("""^[a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?$""", RegexOptions.CultureInvariant)]
    private static partial Regex SlugRegex();
}

/// <summary>
/// Resolves <see cref="ApplicationHost"/> for every request and rejects unknown hosts with 400;
/// a well-formed slug that names no registered Application gets 404 (issue #59). Health probes
/// (/healthz) and the host-to-host refresh surface (/internal, ADR-0045) are exempt: they
/// address a host, not an Application. A request the internet gateway forwarded (ADR-0027)
/// may reach only an External Application's Runtime: the platform domain and every other
/// Application answer 404, so nothing internal is reachable from outside.
/// </summary>
public sealed class ApplicationHostMiddleware(
    RequestDelegate next, string platformDomain, EdgeGatewayPolicy edge)
{
    // shortcut: one registry query per subdomain request; add a short-TTL cache when runtime
    // traffic makes it measurable.
    public async Task InvokeAsync(HttpContext context, IApplications applications)
    {
        // /internal is the host-to-host surface (ADR-0045): peers call it by private
        // address, not by an Application subdomain, and the internal token guards it.
        if (!context.Request.Path.StartsWithSegments("/healthz")
            && !context.Request.Path.StartsWithSegments("/internal"))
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
            ApplicationInfo? application = null;
            if (host.Slug is not null)
            {
                application = await applications.FindBySlugAsync(host.Slug, context.RequestAborted);
                if (application is null)
                {
                    context.Response.StatusCode = StatusCodes.Status404NotFound;
                    await context.Response.WriteAsJsonAsync(new
                    {
                        error = "unknown_application",
                        message = $"No Application is registered as {host.Slug}.{platformDomain}.",
                    });
                    return;
                }
            }
            if (edge.IsGateway(context) && application is not { External: true })
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                await context.Response.WriteAsJsonAsync(new
                {
                    error = "external_application_only",
                    message = "The internet gateway serves only External Applications' Runtime (ADR-0027).",
                });
                return;
            }
            context.Items[ApplicationHost.HttpContextItemKey] = host.Slug;
            context.Items[ApplicationHost.ApplicationItemKey] = application;
        }

        await next(context);
    }
}

public static class ApplicationHostMiddlewareRegistration
{
    public static IApplicationBuilder UseApplicationHost(this IApplicationBuilder app, string platformDomain) =>
        app.UseMiddleware<ApplicationHostMiddleware>(platformDomain,
            new EdgeGatewayPolicy(app.ApplicationServices.GetRequiredService<IConfiguration>()));
}
