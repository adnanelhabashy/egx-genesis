using EgxGenesis.Modules.Access;
using EgxGenesis.Modules.Applications;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;

namespace EgxGenesis.Api;

/// <summary>
/// The Runtime's Form surface (ADR-0003, issue #69): the active Release's Form.io schema,
/// scoped to the Application the request arrived on (ADR-0020). Forms are rendered from
/// metadata; submissions go through Records with the Form binding (AC3, after #63).
/// </summary>
public static class FormEndpoints
{
    public static IEndpointRouteBuilder MapFormEndpoints(this IEndpointRouteBuilder app)
    {
        var sessionRequired = new AuthorizationPolicyBuilder(CookieAuthenticationDefaults.AuthenticationScheme)
            .RequireAuthenticatedUser().Build();

        app.MapGet("/api/forms/active", async (HttpContext context,
            IApplications applications, IAccess access) =>
        {
            if (ApplicationHost.SlugOf(context) is not { } slug)
                return Results.BadRequest(new { error = "no_application" });
            if (ActorAuthorization.ActorId(context) is not { } actorId)
                return Results.Forbid();
            var application = await applications.FindBySlugAsync(slug, context.RequestAborted);
            if (application is null)
                return Results.NotFound(new { error = "unknown_application" });

            // shortcut: Membership stands in for runtime access until Application Roles reach
            // the Runtime (#76/#77); tighten to the role's Form permission then.
            if (!await ActorAuthorization.MayAsync(context, access, application.Id, actorId, _ => true))
                return Results.Forbid();

            var content = await applications.GetActiveReleaseContentAsync(application.Id, context.RequestAborted);
            return content is null
                ? Results.NotFound(new { error = "no_form", message = "The Application has no active Release." })
                : Results.Ok(new { content });
        }).RequireAuthorization(sessionRequired);

        return app;
    }
}
