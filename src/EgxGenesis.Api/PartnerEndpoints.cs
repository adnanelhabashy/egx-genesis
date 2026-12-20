using System.Globalization;
using System.Text.RegularExpressions;
using EgxGenesis.Modules.Access;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;

namespace EgxGenesis.Api;

/// <summary>
/// Partner administration (ADR-0041, #242): a Partner Administrator manages the users of their
/// own Partner and confirms its 90-day access review. Every route re-checks the caller's
/// <c>access.partner_administrators</c> row server-side (403 <c>not_partner_administrator</c>)
/// before the module runs; the module itself runs under that Partner's row-level scope.
/// </summary>
public static class PartnerEndpoints
{
    public sealed record InviteRequest(string Email);
    public sealed record RolesRequest(IReadOnlyList<string>? Grant, IReadOnlyList<string>? Revoke);

    // The same shape the Partner screens validate against (#243).
    private static readonly Regex EmailPattern = new(@"^[^@\s]+@[^@\s]+\.[^@\s]+$",
        RegexOptions.CultureInvariant);

    public static bool IsEmail(string value) => EmailPattern.IsMatch(value);

    public static IEndpointRouteBuilder MapPartnerEndpoints(this IEndpointRouteBuilder app)
    {
        var sessionRequired = new AuthorizationPolicyBuilder(CookieAuthenticationDefaults.AuthenticationScheme)
            .RequireAuthenticatedUser().Build();
        var partners = app.MapGroup("/api/partners/{partnerId:guid}")
            .RequireAuthorization(sessionRequired);

        partners.MapGet("/users", async (Guid partnerId, HttpContext context,
            IPartnerAdministration administration) =>
        {
            if (ActorAuthorization.ActorId(context) is not { } actorId) return Results.Forbid();
            if (!await administration.IsAdministratorAsync(partnerId, actorId, context.RequestAborted))
                return NotAdministrator();

            var list = await administration.ListUsersAsync(partnerId, actorId, context.RequestAborted);
            return Results.Ok(new
            {
                items = list.Select(user => new
                {
                    id = user.Id,
                    email = user.Email,
                    roles = user.Roles,
                    lastConfirmedAt = user.LastConfirmedAt,
                }),
            });
        });

        partners.MapPost("/users", async (Guid partnerId, InviteRequest body, HttpContext context,
            IPartnerAdministration administration) =>
        {
            if (ActorAuthorization.ActorId(context) is not { } actorId) return Results.Forbid();
            if (!await administration.IsAdministratorAsync(partnerId, actorId, context.RequestAborted))
                return NotAdministrator();

            var email = (body.Email ?? "").Trim();
            if (!IsEmail(email))
                return Results.BadRequest(new { error = "invalid_email" });

            try
            {
                var invited = await administration.InviteAsync(partnerId, actorId, email,
                    context.RequestAborted);
                if (invited is null)
                    return Results.Conflict(new { error = "email_exists" });
                return Results.Created($"/api/partners/{partnerId}/users/{invited.UserId}", new
                {
                    id = invited.UserId,
                    email = invited.Email,
                    roles = Array.Empty<string>(),
                    lastConfirmedAt = (DateTimeOffset?)null,
                });
            }
            catch (EmailExistsException)
            {
                return Results.Conflict(new { error = "email_exists" });
            }
            catch (KeycloakAdminException)
            {
                return KeycloakUnavailable();
            }
        });

        partners.MapPut("/users/{userId:guid}/roles", async (Guid partnerId, Guid userId,
            RolesRequest body, HttpContext context, IPartnerAdministration administration) =>
        {
            if (ActorAuthorization.ActorId(context) is not { } actorId) return Results.Forbid();
            if (!await administration.IsAdministratorAsync(partnerId, actorId, context.RequestAborted))
                return NotAdministrator();

            var grant = body.Grant ?? [];
            var revoke = body.Revoke ?? [];
            // A Partner Administrator never grants EGX or design-time roles (ADR-0041).
            if (grant.Concat(revoke).Any(IsDesignTimeRole))
                return Results.BadRequest(new { error = "design_time_role" });

            try
            {
                return await administration.GrantRolesAsync(partnerId, actorId, userId, grant, revoke,
                    context.RequestAborted)
                    ? Results.NoContent()
                    : Results.NotFound(new { error = "user_not_found" });
            }
            catch (NotPartnerRoleException)
            {
                return Results.BadRequest(new { error = "not_partner_role" });
            }
            catch (KeycloakAdminException)
            {
                return KeycloakUnavailable();
            }
        });

        partners.MapDelete("/users/{userId:guid}", async (Guid partnerId, Guid userId,
            HttpContext context, IPartnerAdministration administration, IBffSessionStore sessions) =>
        {
            if (ActorAuthorization.ActorId(context) is not { } actorId) return Results.Forbid();
            if (!await administration.IsAdministratorAsync(partnerId, actorId, context.RequestAborted))
                return NotAdministrator();
            // A foreign user does not exist here (404) before any platform-Admin refusal (403).
            if (!await administration.IsPartnerUserAsync(partnerId, userId, context.RequestAborted))
                return Results.NotFound(new { error = "user_not_found" });

            try
            {
                if (await administration.IsPlatformAdminAsync(userId, context.RequestAborted))
                    return Results.Json(new { error = "platform_admin" },
                        statusCode: StatusCodes.Status403Forbidden);
                if (!await administration.RemoveAsync(partnerId, actorId, userId,
                        context.RequestAborted))
                    return Results.NotFound(new { error = "user_not_found" });
            }
            catch (KeycloakAdminException)
            {
                return KeycloakUnavailable();
            }

            await sessions.MarkForRevalidationAsync(userId.ToString(), context.RequestAborted);
            return Results.NoContent();
        });

        partners.MapGet("/access-reviews/{periodStart}", async (string periodStart, Guid partnerId,
            HttpContext context, IPartnerAdministration administration) =>
        {
            if (ActorAuthorization.ActorId(context) is not { } actorId) return Results.Forbid();
            if (!await administration.IsAdministratorAsync(partnerId, actorId, context.RequestAborted))
                return NotAdministrator();
            if (!TryPeriod(periodStart, out var period))
                return Results.BadRequest(new { error = "invalid_period" });

            var review = await administration.GetReviewAsync(partnerId, period, context.RequestAborted);
            return review is null
                ? Results.NotFound(new { error = "review_not_found" })
                : Results.Ok(new
                {
                    periodStart = review.PeriodStart.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    dueAt = review.DueAt,
                    confirmedAt = review.ConfirmedAt,
                });
        });

        partners.MapPost("/access-reviews/{periodStart}/confirm", async (string periodStart, Guid partnerId,
            HttpContext context, IPartnerAdministration administration) =>
        {
            if (ActorAuthorization.ActorId(context) is not { } actorId) return Results.Forbid();
            if (!await administration.IsAdministratorAsync(partnerId, actorId, context.RequestAborted))
                return NotAdministrator();
            if (!TryPeriod(periodStart, out var period))
                return Results.BadRequest(new { error = "invalid_period" });

            try
            {
                return await administration.ConfirmReviewAsync(partnerId, actorId, period,
                    context.RequestAborted)
                    ? Results.NoContent()
                    : Results.NotFound(new { error = "review_not_found" });
            }
            catch (KeycloakAdminException)
            {
                return KeycloakUnavailable();
            }
        });

        return app;
    }

    internal static bool TryPeriod(string value, out DateOnly period) =>
        DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None,
            out period);

    private static bool IsDesignTimeRole(string role) =>
        role.Trim().ToLowerInvariant() is "creator" or "reviewer" or "admin";

    private static IResult NotAdministrator() =>
        Results.Json(new { error = "not_partner_administrator" },
            statusCode: StatusCodes.Status403Forbidden);

    private static IResult KeycloakUnavailable() =>
        Results.Json(new { error = "keycloak_unavailable" }, statusCode: StatusCodes.Status502BadGateway);
}
