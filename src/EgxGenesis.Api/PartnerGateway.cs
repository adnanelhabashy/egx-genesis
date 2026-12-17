using System.Threading.RateLimiting;
using EgxGenesis.Modules.Access;
using EgxGenesis.Modules.Applications;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace EgxGenesis.Api;

/// <summary>
/// ADR-0019 / ADR-0042 (issue #96): the Partner Endpoint gateway runs in a separate network
/// segment and marks its calls with <see cref="HeaderName"/>. The load balancer keeps that
/// header only from configured partner gateway sources; the API applies the Partner rules only
/// when it is present, so internal /api/runtime callers keep #86's behaviour.
/// </summary>
public static class PartnerGateway
{
    public const string HeaderName = "X-Egx-Partner-Gateway";
    public const string PartnerIdItemKey = "EgxGenesis.PartnerGateway.PartnerId";
    internal const string LogCategory = "EgxGenesis.Api.PartnerRateLimiting";

    internal static int WindowSeconds(IConfiguration configuration) =>
        Math.Max(1, configuration.GetValue("PartnerGateway:WindowSeconds", 60));

    /// <summary>ADR-0042: each node allows the Partner's quota divided by the node count.</summary>
    public static IServiceCollection AddPartnerGateway(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddRateLimiter(options =>
        {
            options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(context =>
            {
                if (!context.Request.Path.StartsWithSegments("/api/runtime"))
                    return RateLimitPartition.GetNoLimiter("");
                if (!context.Items.TryGetValue(PartnerIdItemKey, out var value) || value is not Guid partnerId)
                    return RateLimitPartition.GetNoLimiter("");
                return RateLimitPartition.GetFixedWindowLimiter(partnerId.ToString(), _ =>
                {
                    // Read when the Partner's limiter is created: test hosts and late
                    // configuration sources override the values after the service collection is built.
                    var quotaPerWindow = configuration.GetValue("PartnerGateway:QuotaPerWindow", 100000);
                    var nodes = Math.Max(1, configuration.GetValue("PartnerGateway:Nodes", 1));
                    var permitLimit = Math.Max(1, quotaPerWindow / nodes);
                    return new FixedWindowRateLimiterOptions
                    {
                        PermitLimit = permitLimit,
                        Window = TimeSpan.FromSeconds(WindowSeconds(configuration)),
                    };
                });
            });
        });
        return services;
    }

    public static IApplicationBuilder UsePartnerGateway(this IApplicationBuilder app) =>
        app.UseMiddleware<PartnerCallerMiddleware>();
}

public sealed class PartnerCallerMiddleware(RequestDelegate next)
{
    public async Task InvokeAsync(HttpContext context)
    {
        if (!context.Request.Path.StartsWithSegments("/api/runtime"))
        {
            await next(context);
            return;
        }

        // UseAuthentication runs the default cookie scheme (BffAuthentication); the Runtime
        // dispatcher is bearer-only, so authenticate the Runtime Bearer scheme here as well.
        var authentication = await context.AuthenticateAsync(EndpointRouting.RuntimeBearerScheme);
        if (authentication.Succeeded && authentication.Principal is not null)
            context.User = authentication.Principal;

        if (context.User.Identity?.IsAuthenticated != true)
        {
            await next(context);
            return;
        }

        var marked = context.Request.Headers.ContainsKey(PartnerGateway.HeaderName);
        if (ServiceIdentityAuthentication.IdentityOf(context.User) is { } service)
        {
            if (service.PartnerId is { } servicePartnerId)
                context.Items[PartnerGateway.PartnerIdItemKey] = servicePartnerId;
            else if (marked)
            {
                await RefuseAsync(context, "service_identity_forbidden");
                return;
            }
            await next(context);
            return;
        }

        if (DesignTimeAuthorization.ActorId(context.User) is not { } actorId)
        {
            if (marked)
            {
                await RefuseAsync(context, "partner_required");
                return;
            }
            await next(context);
            return;
        }

        var applicationId = await ResolveApplicationIdAsync(context);
        var partnerScope = context.RequestServices.GetRequiredService<IPartnerScope>();
        var groups = context.User.FindAll("groups").Select(claim => claim.Value).ToArray();
        var partner = await partnerScope.ResolveAsync(applicationId, actorId, groups, context.RequestAborted);
        if (partner.PartnerId is { } partnerId)
            context.Items[PartnerGateway.PartnerIdItemKey] = partnerId;
        else if (marked)
        {
            await RefuseAsync(context, "partner_required");
            return;
        }

        await next(context);
    }

    // On the platform domain ApplicationHost.ApplicationOf is null, so resolve {appSlug} from
    // the route the same way ApplicationHostMiddleware resolves the host's subdomain.
    private static async Task<Guid> ResolveApplicationIdAsync(HttpContext context)
    {
        if (ApplicationHost.ApplicationOf(context) is { } application)
            return application.Id;
        if (context.Request.RouteValues.TryGetValue("appSlug", out var value) && value is string slug)
        {
            var applications = context.RequestServices.GetRequiredService<IApplications>();
            if (await applications.FindBySlugAsync(slug, context.RequestAborted) is { } resolved)
                return resolved.Id;
        }
        // No Application route: partner_users is keyed by user only, so an empty id still
        // answers whether the caller is a Partner User.
        return Guid.Empty;
    }

    private static async Task RefuseAsync(HttpContext context, string error)
    {
        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        await context.Response.WriteAsJsonAsync(new { error });
    }
}
