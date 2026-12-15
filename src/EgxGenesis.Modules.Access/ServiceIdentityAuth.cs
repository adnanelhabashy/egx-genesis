using System.Security.Claims;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;

namespace EgxGenesis.Modules.Access;

/// <summary>Service Identity bearer authentication (ADR-0032, #89): a Keycloak
/// client-credentials token whose <c>azp</c> names a registered Service Identity, whose
/// audience is the platform Runtime audience, and whose <c>sub</c> is that client's service
/// account user. A user access token for the BFF or Studio never satisfies these checks.</summary>
public static class ServiceIdentityAuthenticationExtensions
{
    public static IServiceCollection AddServiceIdentityAuthentication(
        this IServiceCollection services, IConfiguration configuration)
    {
        services.AddAuthentication()
            .AddJwtBearer(ServiceIdentityAuthentication.Scheme);
        // Resolve the final configuration (including test host overrides) when the handler
        // options are built, not when the host registers services.
        services.AddOptions<JwtBearerOptions>(ServiceIdentityAuthentication.Scheme)
            .Configure<IConfiguration>((options, config) => Configure(options,
                config["Auth:Authority"] ?? "",
                config["Platform:RuntimeAudience"] ?? "egx-api",
                config.GetValue("Auth:RequireHttpsMetadata", true)));
        services.AddAuthorization(options => options.AddPolicy(ServiceIdentityAuthentication.Policy,
            policy => policy.AddAuthenticationSchemes(ServiceIdentityAuthentication.Scheme)
                .RequireAuthenticatedUser().Build()));
        return services;
    }

    public static IServiceCollection AddServiceIdentityAuthentication(
        this IServiceCollection services, string authority, string audience, bool requireHttps)
    {
        services.AddAuthentication()
            .AddJwtBearer(ServiceIdentityAuthentication.Scheme);
        services.AddOptions<JwtBearerOptions>(ServiceIdentityAuthentication.Scheme)
            .Configure(options => Configure(options, authority, audience, requireHttps));
        services.AddAuthorization(options => options.AddPolicy(ServiceIdentityAuthentication.Policy,
            policy => policy.AddAuthenticationSchemes(ServiceIdentityAuthentication.Scheme)
                .RequireAuthenticatedUser().Build()));
        return services;
    }

    private static void Configure(JwtBearerOptions options, string authority, string audience,
        bool requireHttps)
    {
        if (!string.IsNullOrWhiteSpace(authority))
            options.Authority = authority;
        options.RequireHttpsMetadata = requireHttps;
        options.MapInboundClaims = false;
        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidateAudience = true,
            ValidAudience = audience,
            ValidateLifetime = true,
            ValidateIssuerSigningKey = true,
            NameClaimType = "preferred_username",
        };
        options.Events = new JwtBearerEvents
        {
            OnTokenValidated = async context =>
            {
                var principal = context.Principal;
                var azp = principal?.FindFirst("azp")?.Value;
                var clientId = principal?.FindFirst("client_id")?.Value;
                var username = principal?.FindFirst("preferred_username")?.Value;
                var sub = principal?.FindFirst("sub")?.Value;
                // A client-credentials token's sub is that client's service-account user
                // (preferred_username service-account-<azp>); a person's token carries the
                // person's sub and does not name a service-account user.
                if (string.IsNullOrEmpty(azp)
                    || (clientId is not null && !string.Equals(clientId, azp, StringComparison.Ordinal))
                    || !string.Equals(username, $"service-account-{azp}", StringComparison.Ordinal)
                    || string.IsNullOrEmpty(sub))
                {
                    context.Fail("The token is not a Service Identity token.");
                    return;
                }
                var identities = context.HttpContext.RequestServices.GetService<IServiceIdentities>();
                var identity = identities is null
                    ? null
                    : await identities.FindByClientIdAsync(azp, context.HttpContext.RequestAborted);
                if (identity is null)
                {
                    context.Fail("No Service Identity owns this client.");
                    return;
                }
                if (principal!.Identity is ClaimsIdentity claims)
                {
                    claims.AddClaim(new Claim(ServiceIdentityAuthentication.IdClaim, identity.Id.ToString()));
                    claims.AddClaim(new Claim(ServiceIdentityAuthentication.InternalClaim,
                        identity.Internal ? "true" : "false"));
                    claims.AddClaim(new Claim(ServiceIdentityAuthentication.PartnerClaim,
                        identity.PartnerId?.ToString() ?? ""));
                }
            },
        };
    }

    /// <summary>The refusal for an ordinary Service Identity on a platform-internal route (#89).</summary>
    public static IResult? RefuseNonInternal(HttpContext context) =>
        ServiceIdentityAuthentication.IsInternal(context.User)
            ? null
            : Results.Json(new { error = "internal_route_forbidden" },
                statusCode: StatusCodes.Status403Forbidden);
}
