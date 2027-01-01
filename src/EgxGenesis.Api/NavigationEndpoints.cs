using System.Text.Json;
using EgxGenesis.Modules.Access;
using EgxGenesis.Modules.Applications;
using EgxGenesis.Themes;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;

namespace EgxGenesis.Api;

/// <summary>
/// The Runtime's navigation (#105): the active Release's Theme tokens and the Menu items the
/// caller may open. Page items need Page.{target} read; EntryPoint items need Workflow.{workflowKey}
/// start. Hidden items are never sent, and the target endpoint still enforces its own check.
/// </summary>
public static class NavigationEndpoints
{
    public static IEndpointRouteBuilder MapNavigationEndpoints(this IEndpointRouteBuilder app)
    {
        var sessionRequired = new AuthorizationPolicyBuilder(CookieAuthenticationDefaults.AuthenticationScheme)
            .RequireAuthenticatedUser().Build();

        app.MapGet("/api/runtime/navigation", async (HttpContext context,
            IApplications applications, IAccess access) =>
        {
            if (ApplicationHost.SlugOf(context) is not { } slug)
                return Results.BadRequest(new { error = "no_application" });
            if (ActorAuthorization.ActorId(context) is not { } actorId)
                return Results.Forbid();
            var application = await applications.FindBySlugAsync(slug, context.RequestAborted);
            if (application is null)
                return Results.NotFound(new { error = "unknown_application" });

            var groups = context.User.FindAll("groups").Select(claim => claim.Value).ToArray();
            var theme = await LoadThemeAsync(application.Id, application.Name, applications, context.RequestAborted);
            var menu = await applications.GetActiveDefinitionAsync(application.Id, DefinitionKind.Menu, "menu",
                context.RequestAborted);
            var parsed = menu is null ? null : MenuDefinition.Parse(menu.Content);
            var items = new List<object>();
            IEnumerable<MenuItemDefinition> ordered = parsed is null
                ? []
                : parsed.Items.OrderBy(item => item.Order).ThenBy(item => item.Key, StringComparer.Ordinal);
            foreach (var item in ordered)
            {
                string? path = null;
                if (item.Kind == MenuDefinition.PageKind)
                {
                    if (await access.CanAsync(application.Id, actorId, groups, "read", $"Page.{item.Target}",
                            context.RequestAborted))
                        path = $"/runtime/pages/{item.Target}";
                }
                else if (item.Kind == MenuDefinition.EntryPointKind
                         && await CanStartAsync(application.Id, actorId, groups, item.Target, applications, access,
                             context.RequestAborted))
                {
                    path = $"/runtime/entry-points/{item.Target}";
                }
                if (path is not null)
                    items.Add(new { key = item.Key, label = new { ar = item.Label.Ar, en = item.Label.En }, path });
            }

            return Results.Ok(new
            {
                theme,
                menu = items,
                landingPage = parsed?.DefaultLandingPage,
            });
        }).RequireAuthorization(sessionRequired);

        return app;
    }

    private static async Task<bool> CanStartAsync(Guid applicationId, Guid actorId, string[] groups,
        string entryPointKey, IApplications applications, IAccess access, CancellationToken cancellationToken)
    {
        var entryPoint = await applications.GetActiveDefinitionAsync(applicationId,
            DefinitionKind.EntryPoint, entryPointKey, cancellationToken);
        return entryPoint is not null
            && await access.CanAsync(applicationId, actorId, groups, "start",
                $"Workflow.{EntryPointDefinition.Parse(entryPoint.Content).WorkflowKey}", cancellationToken);
    }

    private static async Task<ThemeDefinition> LoadThemeAsync(Guid applicationId, string applicationName,
        IApplications applications, CancellationToken cancellationToken)
    {
        var active = await applications.GetActiveDefinitionAsync(applicationId, DefinitionKind.Theme, "theme",
            cancellationToken);
        // #530: the default Theme's name and logo are placeholders. Without a Theme of its own, an
        // Application shows its own name and no logo.
        return active is null
            ? ThemeDefinition.Default with { NameArabic = applicationName, NameEnglish = applicationName, Logo = null! }
            : JsonSerializer.Deserialize<ThemeDefinition>(active.Content, ThemeDefinition.JsonOptions)
              ?? ThemeDefinition.Default;
    }
}
