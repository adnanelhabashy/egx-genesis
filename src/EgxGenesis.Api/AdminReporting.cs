using EgxGenesis.Api.Auth;
using EgxGenesis.Modules.Applications;
using EgxGenesis.Modules.Records;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;

namespace EgxGenesis.Api;

/// <summary>Issue #117 (ADR-0051): resolves a Reporting View Definition key in the caller's
/// active Release to its generated database view, only for holders of the Definition's role.</summary>
public static class AdminReporting
{
    public static IEndpointRouteBuilder MapReportingEndpoints(this IEndpointRouteBuilder app)
    {
        var sessionRequired = new AuthorizationPolicyBuilder(CookieAuthenticationDefaults.AuthenticationScheme)
            .RequireAuthenticatedUser().Build();

        app.MapGet("/api/reporting/views/{key}", async (string key, HttpContext context,
            IApplications applications, IReportingViews reportingViews) =>
        {
            if (ApplicationHost.SlugOf(context) is not { } slug)
                return Results.NotFound(new { error = "not_an_application_host" });
            if (ActorAuthorization.ActorId(context) is not { } actorId)
                return Results.Forbid();
            var application = await applications.FindBySlugAsync(slug, context.RequestAborted);
            if (application is null)
                return Results.NotFound(new { error = "reporting_view_unknown" });

            var groups = context.User.FindAll("groups").Select(claim => claim.Value).ToArray();
            var result = await reportingViews.ResolveAsync(application.Id, actorId, groups, key,
                context.RequestAborted);
            return result.Outcome switch
            {
                ReportingViewOutcome.Ok => Results.Ok(new { view = result.ViewName, columns = result.Columns }),
                ReportingViewOutcome.Denied => Results.Json(new { error = "role_required" },
                    statusCode: StatusCodes.Status403Forbidden),
                _ => Results.NotFound(new { error = "reporting_view_unknown" }),
            };
        }).RequireAuthorization(sessionRequired);

        return app;
    }
}
