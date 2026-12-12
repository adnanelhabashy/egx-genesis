using EgxGenesis.Modules.Access;
using EgxGenesis.Modules.Applications;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;

namespace EgxGenesis.Api;

/// <summary>
/// The Runtime's Form surface (ADR-0003, issue #69): the active Release's Form.io schema by
/// stable key, scoped to the Application the request arrived on (ADR-0020, #211). Forms are
/// rendered from metadata; submissions go through Records with the Form binding (AC3, after #63).
/// </summary>
public static class FormEndpoints
{
    public static IEndpointRouteBuilder MapFormEndpoints(this IEndpointRouteBuilder app)
    {
        var sessionRequired = new AuthorizationPolicyBuilder(CookieAuthenticationDefaults.AuthenticationScheme)
            .RequireAuthenticatedUser().Build();

        app.MapGet("/api/runtime/forms/{key}", async (string key, HttpContext context,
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
            // the Runtime (#76/#77); tighten to the role's Form permission then (#174).
            if (!await ActorAuthorization.MayAsync(context, access, application.Id, actorId, _ => true))
                return Results.Forbid();

            var form = await applications.GetActiveDefinitionAsync(application.Id, DefinitionKind.Form, key,
                context.RequestAborted);
            return form is null
                ? Results.NotFound(new { error = "form_not_found" })
                : Results.Ok(new
                {
                    kind = form.Kind.ToString(),
                    key = form.Key,
                    version = form.Version,
                    content = form.Content,
                });
        }).RequireAuthorization(sessionRequired);

        return app;
    }
}
