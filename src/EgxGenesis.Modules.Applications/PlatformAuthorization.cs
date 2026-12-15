using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Policy;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace EgxGenesis.Modules.Applications;

public static class PlatformAuthorization
{
    /// <summary>Deny-by-default fallback: an unannotated endpoint requires the cookie session.</summary>
    public static IServiceCollection AddPlatformAuthorization(this IServiceCollection services)
    {
        services.AddAuthorization(options =>
            options.FallbackPolicy = new AuthorizationPolicyBuilder(CookieAuthenticationDefaults.AuthenticationScheme)
                .RequireAuthenticatedUser().Build());
        // The fallback denies every MAPPED endpoint; a request that matched nothing keeps its
        // pre-#190 behaviour (404, or the CSRF middleware's answer on unsafe /api writes) —
        // ForwardedHeadersTests and deploy/two-host-smoke.sh assert on that.
        services.Replace(ServiceDescriptor.Singleton<IAuthorizationMiddlewareResultHandler, MappedEndpointFallbackHandler>());
        return services;
    }
}

/// <summary>Applies the fallback policy's challenge only when an endpoint matched. ASP.NET Core
/// otherwise also challenges requests no endpoint serves, which would change observable,
/// tested behaviour of the CSRF middleware for no security gain (nothing serves those paths).</summary>
internal sealed class MappedEndpointFallbackHandler : IAuthorizationMiddlewareResultHandler
{
    private readonly AuthorizationMiddlewareResultHandler defaultHandler = new();

    public async Task HandleAsync(RequestDelegate next, HttpContext context, AuthorizationPolicy policy,
        PolicyAuthorizationResult authorizeResult)
    {
        if (authorizeResult.Challenged && context.GetEndpoint() is null)
        {
            await next(context);
            return;
        }
        // #89: a Partner Member or other non-Admin calling /api/admin answers the named error.
        if (authorizeResult.Forbidden
            && context.GetEndpoint()?.Metadata.GetOrderedMetadata<IAuthorizeData>()
                .Any(data => data.Policy == "PlatformAdmin") == true)
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            await context.Response.WriteAsJsonAsync(new { error = "platform_admin_required" });
            return;
        }
        await defaultHandler.HandleAsync(next, context, policy, authorizeResult);
    }
}
