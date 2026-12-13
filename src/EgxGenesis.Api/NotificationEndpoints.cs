using EgxGenesis.Modules.Audit;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;

namespace EgxGenesis.Api;

/// <summary>The in-app notifications API (#82) behind the Runtime's bell (#177): only the
/// signed-in user's own rows, with no Application scope. Another user's id and an unknown id
/// answer the same 404, so the response reveals nothing.</summary>
public static class NotificationEndpoints
{
    public static IEndpointRouteBuilder MapNotificationEndpoints(this IEndpointRouteBuilder app)
    {
        var sessionRequired = new AuthorizationPolicyBuilder(CookieAuthenticationDefaults.AuthenticationScheme)
            .RequireAuthenticatedUser().Build();

        app.MapGet("/api/notifications", async (HttpContext context, INotifications notifications) =>
        {
            if (ActorAuthorization.ActorId(context) is not { } userId)
                return Results.Forbid();
            var takeText = context.Request.Query["take"].ToString();
            var take = takeText.Length == 0
                ? 50
                : int.TryParse(takeText, out var requested) ? Math.Clamp(requested, 1, 100) : 50;
            var items = await notifications.ListAsync(userId, context.Request.Query["lang"].ToString(),
                take, context.RequestAborted);
            return Results.Ok(new { items });
        }).RequireAuthorization(sessionRequired);

        app.MapPost("/api/notifications/{id:guid}/read",
            async (Guid id, HttpContext context, INotifications notifications) =>
        {
            if (ActorAuthorization.ActorId(context) is not { } userId)
                return Results.Forbid();
            return await notifications.MarkReadAsync(userId, id, context.RequestAborted)
                ? Results.NoContent()
                : Results.NotFound(new { error = "notification_not_found" });
        }).RequireAuthorization(sessionRequired);

        return app;
    }
}
