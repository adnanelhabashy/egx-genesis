using EgxGenesis.Api.Auth;
using EgxGenesis.Modules.Applications;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;

namespace EgxGenesis.Api;

/// <summary>Admin Outage Notices (#111, ADR-0033): an audited period of unavailability that
/// formally extends Due Times inside it for the scoped Application or all Applications.</summary>
public static class AdminOutages
{
    public sealed record CreateOutageNoticeRequest(Guid? ScopeApplicationId, DateTimeOffset StartsAt,
        DateTimeOffset EndsAt, string? Reason);

    public static IEndpointRouteBuilder MapAdminOutageEndpoints(this IEndpointRouteBuilder app)
    {
        var admin = app.MapGroup("/api/admin").RequireAuthorization(AdminEndpoints.PlatformAdminPolicy);

        admin.MapPost("/outage-notices", async (
            CreateOutageNoticeRequest body, HttpContext context, IOutageNotices notices) =>
        {
            if (ActorAuthorization.ActorId(context) is not { } actorId)
                return Results.Forbid();
            var reason = body.Reason?.Trim() ?? "";
            if (reason.Length == 0 || body.EndsAt <= body.StartsAt)
                return Results.BadRequest(new { error = "invalid_notice" });

            try
            {
                var created = await notices.CreateAsync(body.ScopeApplicationId,
                    body.StartsAt.UtcDateTime, body.EndsAt.UtcDateTime, reason, actorId, context.RequestAborted);
                return Results.Created($"/api/admin/outage-notices/{created.Id}", created);
            }
            catch (UnknownApplicationException)
            {
                return Results.NotFound(new { error = "unknown_application" });
            }
        });

        admin.MapPost("/outage-notices/{id:guid}/close", async (
            Guid id, HttpContext context, IOutageNotices notices) =>
        {
            if (ActorAuthorization.ActorId(context) is not { } actorId)
                return Results.Forbid();
            var result = await notices.CloseAsync(id, actorId, context.RequestAborted);
            return result.Status switch
            {
                NoticeCloseStatus.NotFound => Results.NotFound(new { error = "notice_not_found" }),
                NoticeCloseStatus.AlreadyClosed => Results.Conflict(new { error = "notice_already_closed" }),
                _ => Results.Ok(new { id, state = "Closed", result.ExtendedTaskCount }),
            };
        });

        var sessionRequired = new AuthorizationPolicyBuilder(CookieAuthenticationDefaults.AuthenticationScheme)
            .RequireAuthenticatedUser().Build();
        app.MapGet("/api/runtime/outage-notices", async (HttpContext context, IOutageNotices notices) =>
        {
            if (ActorAuthorization.ActorId(context) is not { } actorId)
                return Results.Forbid();
            var list = await notices.ListVisibleAsync(ApplicationHost.ApplicationOf(context)?.Id,
                context.RequestAborted);
            return Results.Ok(new
            {
                notices = list.Select(notice => new { notice.Id, notice.StartsAt, notice.EndsAt, notice.Reason }),
            });
        }).RequireAuthorization(sessionRequired);

        return app;
    }
}
