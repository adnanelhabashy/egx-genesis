using System.Text.Json;
using EgxGenesis.Modules.Access;
using EgxGenesis.Modules.Applications;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;

namespace EgxGenesis.Api;

/// <summary>
/// The Runtime's Page surface (#205): the active Release's Page Definitions, scoped to the
/// Application host and filtered by the caller's Page read permission. A missing and an
/// unpermitted Page answer the same 404 body.
/// </summary>
public static class PageEndpoints
{
    public static IEndpointRouteBuilder MapPageEndpoints(this IEndpointRouteBuilder app)
    {
        var sessionRequired = new AuthorizationPolicyBuilder(CookieAuthenticationDefaults.AuthenticationScheme)
            .RequireAuthenticatedUser().Build();

        app.MapGet("/api/runtime/pages/{key}", async (string key, HttpContext context,
            IApplications applications, IAccess access) =>
        {
            var readable = await ReadablePageAsync(context, key, applications, access);
            if (readable.Failure is not null)
                return readable.Failure;

            using var document = JsonDocument.Parse(readable.Page!.Content);
            return Results.Ok(new { key = readable.Page.Key, schema = document.RootElement.Clone() });
        }).RequireAuthorization(sessionRequired);

        app.MapGet("/api/runtime/pages", async (HttpContext context, IApplications applications, IAccess access) =>
        {
            if (ApplicationHost.SlugOf(context) is not { } slug)
                return Results.BadRequest(new { error = "no_application" });
            if (ActorAuthorization.ActorId(context) is not { } actorId)
                return Results.Forbid();
            var application = await applications.FindBySlugAsync(slug, context.RequestAborted);
            if (application is null)
                return Results.NotFound(new { error = "unknown_application" });

            var groups = context.User.FindAll("groups").Select(claim => claim.Value).ToArray();
            var pages = await applications.GetActiveDefinitionsAsync(application.Id, DefinitionKind.Page,
                context.RequestAborted);
            var items = new List<PageLink>();
            foreach (var page in pages)
            {
                if (!await CanReadPageAsync(access, application.Id, actorId, groups, page.Key,
                        context.RequestAborted))
                    continue;
                using var document = JsonDocument.Parse(page.Content);
                var props = document.RootElement.TryGetProperty("root", out var root)
                    && root.TryGetProperty("props", out var rootProps)
                    && rootProps.ValueKind == JsonValueKind.Object
                    ? rootProps
                    : default;
                var title = props.ValueKind == JsonValueKind.Object
                    && props.TryGetProperty("title", out var titleValue)
                    && titleValue.ValueKind == JsonValueKind.String
                    ? titleValue.GetString() ?? ""
                    : "";
                var order = props.ValueKind == JsonValueKind.Object
                    && props.TryGetProperty("order", out var orderValue)
                    && orderValue.ValueKind == JsonValueKind.Number
                    && orderValue.TryGetInt32(out var orderNumber)
                    ? orderNumber
                    : 0;
                items.Add(new PageLink(page.Key, title, order));
            }
            return Results.Ok(new
            {
                items = items
                    .OrderBy(item => item.Order)
                    .ThenBy(item => item.Title, StringComparer.Ordinal)
                    .Select(item => new { key = item.Key, title = item.Title, order = item.Order }),
            });
        }).RequireAuthorization(sessionRequired);

        return app;
    }

    internal sealed record PageAccess(ApplicationInfo? Application, ActiveDefinition? Page, Guid ActorId,
        IReadOnlyCollection<string> Groups, IResult? Failure);

    internal static Task<bool> CanReadPageAsync(IAccess access, Guid applicationId, Guid actorId,
        IReadOnlyCollection<string> groups, string pageKey, CancellationToken cancellationToken) =>
        access.CanAsync(applicationId, actorId, groups, "read", $"Page.{pageKey}", cancellationToken);

    // One Application host, actor, Page read grant and active Definition check, shared with
    // the Dashboard component data route (#104).
    internal static async Task<PageAccess> ReadablePageAsync(HttpContext context, string key,
        IApplications applications, IAccess access)
    {
        if (ApplicationHost.SlugOf(context) is not { } slug)
            return new PageAccess(null, null, Guid.Empty, [], Results.BadRequest(new { error = "no_application" }));
        if (ActorAuthorization.ActorId(context) is not { } actorId)
            return new PageAccess(null, null, Guid.Empty, [], Results.Forbid());
        var application = await applications.FindBySlugAsync(slug, context.RequestAborted);
        if (application is null)
            return new PageAccess(null, null, actorId, [],
                Results.NotFound(new { error = "unknown_application" }));

        var groups = context.User.FindAll("groups").Select(claim => claim.Value).ToArray();
        if (!await CanReadPageAsync(access, application.Id, actorId, groups, key, context.RequestAborted))
            return new PageAccess(application, null, actorId, groups, PageNotFound());

        var page = await applications.GetActiveDefinitionAsync(application.Id, DefinitionKind.Page, key,
            context.RequestAborted);
        if (page is null)
            return new PageAccess(application, null, actorId, groups, PageNotFound());
        return new PageAccess(application, page, actorId, groups, null);
    }

    private static IResult PageNotFound() => Results.NotFound(new { error = "page_not_found" });

    private sealed record PageLink(string Key, string Title, int Order);
}
