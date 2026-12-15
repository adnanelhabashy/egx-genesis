using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using EgxGenesis.Api.Auth;
using EgxGenesis.Modules.Access;
using EgxGenesis.Modules.Applications;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;

namespace EgxGenesis.Api.Account;

/// <summary>
/// Account endpoints for Personal API Tokens (#244). Reads and writes require a session (or
/// reach the handler with a bearer token to answer 403 <c>token_cannot_manage_tokens</c>);
/// creation and revocation additionally require an MFA login (<c>amr</c>/<c>acr</c>).
/// </summary>
public static class PersonalTokenEndpoints
{
    public static IEndpointRouteBuilder MapPersonalTokenEndpoints(this IEndpointRouteBuilder app)
    {
        var policy = new AuthorizationPolicyBuilder(
                CookieAuthenticationDefaults.AuthenticationScheme, TokenAuthentication.Scheme)
            .RequireAuthenticatedUser().Build();

        var group = app.MapGroup("/api/account/tokens").RequireAuthorization(policy);

        group.MapPost("/", async (CreateTokenRequest? body, HttpContext context, IPersonalTokens tokens,
            IAccess access, CancellationToken cancellationToken) =>
        {
            if (context.User.Identities.Any(identity => identity.AuthenticationType == TokenAuthentication.Scheme))
                return Forbidden("token_cannot_manage_tokens");
            if (!TryUserId(context, out var userId))
                return Unauthorized();
            if (!HasMfa(context.User))
                return Forbidden("mfa_required");
            if (ApplicationHost.ApplicationOf(context) is not { } application)
                return Unauthorized();
            if (body?.Name is not { } name || string.IsNullOrWhiteSpace(name) || name.Length > 100
                || body.Scopes is not { Length: > 0 } || body.Scopes.Any(string.IsNullOrWhiteSpace)
                || body.LifetimeDays is < 1 or > 365)
                return BadRequest("invalid_token_request");

            var lifetime = TimeSpan.FromDays(body.LifetimeDays ?? 90);
            var groups = context.User.FindAll("groups").Select(claim => claim.Value).ToArray();
            var canAdminister = await access.CanAsync(application.Id, userId, groups, "manage", "PersonalToken",
                cancellationToken);
            try
            {
                var created = await tokens.CreateAsync(application.Id, userId, name.Trim(),
                    body.Scopes.Select(scope => scope.Trim()).Distinct(StringComparer.Ordinal).ToArray(),
                    lifetime, ApplicationRolesHash(context.User), cancellationToken);
                return Results.Created($"/api/account/tokens/{created.Id}", new
                {
                    created.Id,
                    name = name.Trim(),
                    created.Token,
                    created.Scopes,
                    created.ExpiresAt,
                });
            }
            catch (PersonalTokenLimitException)
            {
                return Results.Json(new { error = "token_limit_reached" }, statusCode: StatusCodes.Status409Conflict);
            }
            catch (ArgumentOutOfRangeException)
            {
                return BadRequest("invalid_token_request");
            }
        });

        group.MapGet("/", async (HttpContext context, IPersonalTokens tokens, IAccess access,
            CancellationToken cancellationToken) =>
        {
            if (context.User.Identities.Any(identity => identity.AuthenticationType == TokenAuthentication.Scheme))
                return Forbidden("token_cannot_manage_tokens");
            if (!TryUserId(context, out var userId))
                return Unauthorized();
            if (ApplicationHost.ApplicationOf(context) is not { } application)
                return Unauthorized();

            var canAdminister = await CanAdministerAsync(context, access, application.Id, userId, cancellationToken);
            context.Response.Headers.CacheControl = "no-store";
            return Results.Ok(await tokens.ListAsync(application.Id, userId, canAdminister, cancellationToken));
        });

        group.MapDelete("/{id:guid}", async (Guid id, HttpContext context, IPersonalTokens tokens,
            IAccess access, CancellationToken cancellationToken) =>
        {
            if (context.User.Identities.Any(identity => identity.AuthenticationType == TokenAuthentication.Scheme))
                return Forbidden("token_cannot_manage_tokens");
            if (!TryUserId(context, out var userId))
                return Unauthorized();
            if (!HasMfa(context.User))
                return Forbidden("mfa_required");
            if (ApplicationHost.ApplicationOf(context) is not { } application)
                return Unauthorized();

            var canAdminister = await CanAdministerAsync(context, access, application.Id, userId, cancellationToken);
            return await tokens.RevokeAsync(application.Id, userId, canAdminister, id, cancellationToken)
                ? Results.NoContent()
                : NotFound("token_not_found");
        });

        return app;
    }

    private static async Task<bool> CanAdministerAsync(HttpContext context, IAccess access, Guid applicationId,
        Guid userId, CancellationToken cancellationToken) =>
        await access.CanAsync(applicationId, userId,
            context.User.FindAll("groups").Select(claim => claim.Value).ToArray(),
            "manage", "PersonalToken", cancellationToken);

    internal static bool HasMfa(ClaimsPrincipal principal) =>
        principal.FindAll("amr").Any(claim => claim.Value is "otp" or "mfa")
        || principal.FindFirst("acr")?.Value is "mfa" or "2";

    // #245 compares this on every call: SHA-256 over the sorted group paths and realm roles.
    internal static string ApplicationRolesHash(ClaimsPrincipal principal)
    {
        var names = principal.FindAll("groups").Select(claim => claim.Value)
            .Concat(RoleNames(principal))
            .OrderBy(name => name, StringComparer.Ordinal);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n", names))))
            .ToLowerInvariant();
    }

    private static IEnumerable<string> RoleNames(ClaimsPrincipal principal)
    {
        foreach (var claim in principal.FindAll("realm_access"))
        {
            using var document = JsonDocument.Parse(claim.Value);
            if (document.RootElement.TryGetProperty("roles", out var roles)
                && roles.ValueKind == JsonValueKind.Array)
                foreach (var role in roles.EnumerateArray())
                    if (role.ValueKind == JsonValueKind.String && role.GetString() is { } name)
                        yield return name;
        }
        foreach (var claim in principal.FindAll("realm_access.roles").Concat(principal.FindAll("role")))
            yield return claim.Value;
    }

    private static bool TryUserId(HttpContext context, out Guid userId) =>
        Guid.TryParse(context.User.FindFirst("sub")?.Value, out userId);

    private static IResult BadRequest(string error) =>
        Results.Json(new { error }, statusCode: StatusCodes.Status400BadRequest);

    private static IResult Unauthorized() =>
        Results.Json(new { error = "unauthorized" }, statusCode: StatusCodes.Status401Unauthorized);

    private static IResult Forbidden(string error) =>
        Results.Json(new { error }, statusCode: StatusCodes.Status403Forbidden);

    private static IResult NotFound(string error) =>
        Results.Json(new { error }, statusCode: StatusCodes.Status404NotFound);

    private sealed record CreateTokenRequest(string? Name, int? LifetimeDays, string[]? Scopes);
}
