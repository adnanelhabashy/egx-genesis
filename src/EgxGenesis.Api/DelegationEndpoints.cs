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
            var named = await Task.WhenAll(items.Select(async item => new
            {
                item.Id, item.DelegateId, item.RoleName, item.FromDate, item.ToDate, item.RevokedAt,
                DelegateName = (await ResolveAsync(context, item.DelegateId)).DisplayName,
            }));
            return Results.Ok(new { items = named });
        }).RequireAuthorization(sessionRequired);

        // The in-app pickers: roles the caller can delegate and the colleagues holding each.
        app.MapGet("/api/delegations/choices", async (HttpContext context, IDelegations delegations) =>
        {
            if (ActorAuthorization.ActorId(context) is not { } actorId)
                return Results.Forbid();
            if (ApplicationHost.ApplicationOf(context) is not { } application)
                return Results.NotFound(new { error = "not_an_application_host" });
            var choices = await delegations.ListChoicesAsync(application.Id, actorId, context.RequestAborted);
            var roles = await Task.WhenAll(choices.Select(async choice => new
            {
                role = choice.RoleName,
                users = (await Task.WhenAll(choice.Colleagues.Take(200).Select(id => ResolveAsync(context, id))))
                    .OrderBy(user => user.DisplayName, StringComparer.Ordinal).ToArray(),
            }));
            return Results.Ok(new { roles });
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

    // Names are display sugar: an unconfigured or unreachable directory falls back to the id.
    private static async Task<DelegateUser> ResolveAsync(HttpContext context, Guid userId)
    {
        DirectoryUser? user = null;
        try
        {
            var directory = context.RequestServices.GetService<IDirectory>();
            if (directory is not null)
                user = await directory.FindUserByIdAsync(userId, context.RequestAborted);
        }
        catch (Exception) when (!context.RequestAborted.IsCancellationRequested) { }
        return new DelegateUser(userId, user?.Name ?? user?.Username ?? userId.ToString(),
            user?.Username ?? "", user?.Department);
    }
}

public sealed record DelegateUser(Guid Id, string DisplayName, string Username, string? Department);

public sealed record CreateDelegationRequest(Guid ApplicationId, Guid DelegateId, string RoleName,
    DateOnly FromDate, DateOnly ToDate);
