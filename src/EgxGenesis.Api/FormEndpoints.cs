using EgxGenesis.Forms;
using EgxGenesis.Modules.Access;
using EgxGenesis.Modules.Applications;
using EgxGenesis.Modules.Workflows;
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
            IApplications applications, IAccess access, IEntryPointStarts starts) =>
        {
            if (ApplicationHost.SlugOf(context) is not { } slug)
                return Results.BadRequest(new { error = "no_application" });
            if (ActorAuthorization.ActorId(context) is not { } actorId)
                return Results.Forbid();
            var application = await applications.FindBySlugAsync(slug, context.RequestAborted);
            if (application is null)
                return Results.NotFound(new { error = "unknown_application" });

            // Runtime access is the RolePermissions Definition's "view" permission on Form
            // (ADR-0047, issue #174); a Member without it is denied.
            var groups = context.User.FindAll("groups").Select(claim => claim.Value).ToArray();
            if (!await access.CanAsync(application.Id, actorId, groups, "view", "Form",
                    context.RequestAborted))
                return Results.Forbid();

            var form = await applications.GetActiveDefinitionAsync(application.Id, DefinitionKind.Form, key,
                context.RequestAborted);
            if (form is null)
                return Results.NotFound(new { error = "form_not_found" });
            // #159/#160: the renderer receives each Lookup's input mapping and search settings
            // from the active Release.
            var lookups = new Dictionary<string, object>(StringComparer.Ordinal);
            foreach (var lookup in await applications.GetActiveDefinitionsAsync(application.Id,
                         DefinitionKind.Lookup, context.RequestAborted))
            {
                try
                {
                    var inputs = DependentLookup.Parse(lookup.Content)
                        .Select(input => new { name = input.Name, from = input.From, source = input.Source, type = input.Type })
                        .ToArray();
                    var search = LookupDefinition.Parse(lookup.Content).Search;
                    object? searchInfo = search is null
                        ? null
                        : new { input = search.Input, minLength = search.MinLength, pageSize = search.PageSize };
                    lookups[lookup.Key] = new { inputs, search = searchInfo };
                }
                catch (InvalidOperationException)
                {
                    lookups[lookup.Key] = new { inputs = Array.Empty<object>(), search = (object?)null };
                }
            }
            // #542: a Page submits the Form through its Entry Point, and refuses when the caller may
            // start none. The start itself checks the permission again.
            var submission = await starts.FormSubmissionAsync(application.Id, actorId, groups, form.Key,
                context.RequestAborted);
            return Results.Ok(new
            {
                kind = form.Kind.ToString(),
                key = form.Key,
                version = form.Version,
                content = form.Content,
                lookups,
                submission = new
                {
                    entryPoints = submission.EntryPoints.Select(point => new { key = point.Key, recordEntity = point.RecordEntity }),
                    startDenied = submission.StartDenied,
                },
            });
        }).RequireAuthorization(sessionRequired);

        return app;
    }
}
