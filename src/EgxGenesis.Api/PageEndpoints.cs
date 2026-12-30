using System.Text.Json;
using System.Text.Json.Nodes;
using EgxGenesis.Modules.Access;
using EgxGenesis.Modules.Applications;
using EgxGenesis.Modules.Records;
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

            var schema = await ReadableSchemaAsync(readable, access, context.RequestAborted);
            context.Response.Headers.CacheControl = "private, no-store"; // #107: the schema is per caller
            return Results.Ok(new { key = readable.Page!.Key, schema });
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
                    ? titleValue
                    : default;
                var ar = TitleText(title, "ar");
                var en = TitleText(title, "en");
                var order = props.ValueKind == JsonValueKind.Object
                    && props.TryGetProperty("order", out var orderValue)
                    && orderValue.ValueKind == JsonValueKind.Number
                    && orderValue.TryGetInt32(out var orderNumber)
                    ? orderNumber
                    : 0;
                items.Add(new PageLink(page.Key, ar ?? en ?? page.Key, en ?? ar ?? page.Key, order));
            }
            return Results.Ok(new
            {
                items = items
                    .OrderBy(item => item.Order)
                    .ThenBy(item => item.En, StringComparer.Ordinal)
                    .Select(item => new { key = item.Key, title = new { ar = item.Ar, en = item.En }, order = item.Order }),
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

    // #107: a copy of the Page without the fields the caller cannot read, by the check Records
    // uses (ADR-0047). Columns, sorts and a chart's or KPI's fields are removed. An unreadable
    // filter is blanked, not removed: without it the Grid would show more rows, while a blank one
    // is refused by the Records routes (invalid_filter) and names nothing.
    private static async Task<JsonNode> ReadableSchemaAsync(PageAccess readable, IAccess access,
        CancellationToken cancellationToken)
    {
        var schema = JsonNode.Parse(readable.Page!.Content)!;
        if (schema["components"] is not JsonObject components)
            return schema;
        var known = new Dictionary<(string Entity, string Field), bool>();
        foreach (var (_, component) in components)
        {
            if (component?["props"] is not JsonObject props || Text(props["entity"]) is not { } entity)
                continue;
            foreach (var name in new[] { "columns", "sort", "filters" })
            {
                if (props[name] is not JsonArray entries)
                    continue;
                for (var index = entries.Count - 1; index >= 0; index--)
                {
                    if (entries[index] is not JsonObject entry || await CanReadAsync(entity, entry["field"]))
                        continue;
                    if (name == "filters")
                        entries[index] = new JsonObject { ["field"] = "", ["op"] = "", ["value"] = "" };
                    else
                        entries.RemoveAt(index);
                }
            }
            foreach (var name in new[] { "groupBy", "valueField" })
                if (!await CanReadAsync(entity, props[name]))
                    props.Remove(name);
        }
        return schema;

        async Task<bool> CanReadAsync(string entity, JsonNode? field)
        {
            if (Text(field) is not { Length: > 0 } name)
                return true; // names no field, so there is nothing to hide
            if (!known.TryGetValue((entity, name), out var allowed))
                known[(entity, name)] = allowed = await access.CanReadFieldAsync(readable.Application!.Id,
                    readable.ActorId, readable.Groups, entity, name, cancellationToken);
            return allowed;
        }

        static string? Text(JsonNode? node) =>
            node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
    }

    // #508: a title is { ar, en }; an older text title counts for both languages. Null when blank.
    private static string? TitleText(JsonElement title, string language)
    {
        var value = title.ValueKind == JsonValueKind.Object && title.TryGetProperty(language, out var own) ? own : title;
        return value.ValueKind == JsonValueKind.String && value.GetString() is { } text
            && !string.IsNullOrWhiteSpace(text) ? text : null;
    }

    private static IResult PageNotFound() => Results.NotFound(new { error = "page_not_found" });

    private sealed record PageLink(string Key, string Ar, string En, int Order);
}
