using EgxGenesis.Modules.Access;
using EgxGenesis.Modules.Applications;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;

namespace EgxGenesis.Api;

// Out-of-office delegation (ADR-0048, issue #84). The delegator is the cookie session's
// user, never a request field; the Application is the host's on reads and the body's on
// create, exactly like the Task Inbox routes.
public static class DelegationEndpoints
{
    public static IEndpointRouteBuilder MapDelegationEndpoints(this IEndpointRouteBuilder app)
    {
        var sessionRequired = new AuthorizationPolicyBuilder(CookieAuthenticationDefaults.AuthenticationScheme)
            .RequireAuthenticatedUser().Build();

        app.MapGet("/api/delegations", async (HttpContext context, IDelegations delegations) =>
        {
            if (ActorAuthorization.ActorId(context) is not { } actorId)
                return Results.Forbid();
            if (ApplicationHost.ApplicationOf(context) is not { } application)
                return Results.NotFound(new { error = "not_an_application_host" });
            var items = await delegations.ListAsync(application.Id, actorId, context.RequestAborted);
            return Results.Ok(new { items });
        }).RequireAuthorization(sessionRequired);

        app.MapPost("/api/delegations", async (CreateDelegationRequest request, HttpContext context,
            IDelegations delegations) =>
        {
            if (ActorAuthorization.ActorId(context) is not { } actorId)
                return Results.Forbid();
            var result = await delegations.CreateAsync(request.ApplicationId, actorId, request.DelegateId,
                request.RoleName, request.FromDate, request.ToDate, context.RequestAborted);
            return result.StatusCode switch
            {
                201 => Results.Created($"/api/delegations/{result.Id}", new { id = result.Id }),
                403 => Results.Json(new { error = result.Error }, statusCode: StatusCodes.Status403Forbidden),
                _ => Results.BadRequest(new { error = result.Error }),
            };
        }).RequireAuthorization(sessionRequired);

        app.MapPost("/api/delegations/{id:guid}/revoke", async (Guid id, HttpContext context,
            IDelegations delegations) =>
        {
            if (ActorAuthorization.ActorId(context) is not { } actorId)
                return Results.Forbid();
            if (ApplicationHost.ApplicationOf(context) is not { } application)
                return Results.NotFound(new { error = "not_an_application_host" });
            return await delegations.RevokeAsync(application.Id, actorId, id, context.RequestAborted)
                ? Results.NoContent()
                : Results.NotFound(new { error = "delegation_not_found" });
        }).RequireAuthorization(sessionRequired);

        return app;
    }
}

public sealed record CreateDelegationRequest(Guid ApplicationId, Guid DelegateId, string RoleName,
    DateOnly FromDate, DateOnly ToDate);
