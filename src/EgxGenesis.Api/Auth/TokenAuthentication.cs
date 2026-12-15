using System.Security.Claims;
using System.Text.Encodings.Web;
using EgxGenesis.Modules.Access;
using EgxGenesis.Modules.Applications;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;

namespace EgxGenesis.Api.Auth;

/// <summary>
/// Authenticates Personal API Tokens (ADR-0031, issue #244) from <c>Authorization: Bearer</c>.
/// A token is valid only on its own Application's host, updates <c>last_used_at</c> in the
/// store, and never satisfies the MFA requirement for managing tokens.
/// </summary>
public static class TokenAuthentication
{
    public const string Scheme = EndpointRouting.PersonalTokenScheme;

    public static IServiceCollection AddPersonalTokenAuthentication(this IServiceCollection services)
    {
        services.AddAuthentication()
            .AddScheme<AuthenticationSchemeOptions, PersonalTokenHandler>(Scheme, _ => { });
        return services;
    }

    private sealed class PersonalTokenHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var header = Request.Headers.Authorization.ToString();
            if (!header.StartsWith("Bearer ", StringComparison.Ordinal))
                return AuthenticateResult.NoResult();
            var token = header["Bearer ".Length..].Trim();
            if (token.Length == 0)
                return AuthenticateResult.Fail("Missing bearer token.");

            var principal = await Context.RequestServices.GetRequiredService<IPersonalTokens>()
                .AuthenticateAsync(token, Context.RequestAborted);
            var application = ApplicationHost.ApplicationOf(Context);
            if (principal is null || application is null || application.Id != principal.ApplicationId)
                return AuthenticateResult.Fail("Invalid or expired Personal API Token.");

            var claims = new List<Claim>
            {
                new("sub", principal.UserId.ToString()),
                new("token_id", principal.TokenId.ToString()),
                new("application_roles_hash", principal.ApplicationRolesHash),
            };
            claims.AddRange(principal.Scopes.Select(scope => new Claim("scope", scope)));
            var identity = new ClaimsIdentity(claims, Scheme.Name);
            return AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name));
        }

        protected override Task HandleChallengeAsync(AuthenticationProperties properties)
        {
            Response.Headers.WWWAuthenticate = "Bearer";
            return base.HandleChallengeAsync(properties);
        }

        protected override Task HandleForbiddenAsync(AuthenticationProperties properties)
        {
            Response.Headers.WWWAuthenticate = "Bearer";
            return base.HandleForbiddenAsync(properties);
        }
    }
}
