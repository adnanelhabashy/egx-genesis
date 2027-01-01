using System.Text.Json;
using System.Text.Json.Nodes;
using EgxGenesis.Modules.Access;
using EgxGenesis.Modules.Applications;
using EgxGenesis.Modules.Records;
using EgxGenesis.Pages;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Caching.Memory;

namespace EgxGenesis.Api;

/// <summary>
/// The Runtime's Dashboard component data surface (#104): a KPI card or chart asks for the
/// active Release's component props and Records aggregates the rows under the caller's field
/// permissions and Partner scope. Responses are cached per user for 30 seconds.
/// </summary>
public static class DashboardEndpoints
{
    private static readonly TimeSpan CacheLifetime = TimeSpan.FromSeconds(30);

    public static IEndpointRouteBuilder MapDashboardEndpoints(this IEndpointRouteBuilder app)
    {
        var sessionRequired = new AuthorizationPolicyBuilder(CookieAuthenticationDefaults.AuthenticationScheme)
            .RequireAuthenticatedUser().Build();

        app.MapGet("/api/runtime/pages/{key}/components/{id}/data", async (
            string key, string id, HttpContext context, IApplications applications, IAccess access,
            IRecords records, IMemoryCache cache) =>
        {
            var readable = await PageEndpoints.ReadablePageAsync(context, key, applications, access);
            if (readable.Failure is not null)
                return readable.Failure;

            PageDefinition page;
            try
            {
                page = PageSchema.Parse(readable.Page!.Content);
            }
            catch (InvalidPageSchemaException)
            {
                return ComponentNotFound();
            }
            if (!page.Components.TryGetValue(id, out var component)
                || component.Component is not ("kpi" or "chart"))
                return ComponentNotFound();

            var props = component.Props;
            var componentType = component.Component;
            var entity = ReadString(props, "entity");
            var aggregateFunction = ReadString(props, "aggregate");
            var valueField = ReadString(props, "valueField");
            var groupBy = componentType == "chart" ? ReadString(props, "groupBy") : null;
            if (entity is null || aggregateFunction is null
                || (componentType == "chart" && (valueField is null || groupBy is null)))
                return ComponentNotFound();
            var chartType = componentType == "chart" ? ReadString(props, "chartType") ?? "bar" : null;

            var (filters, filterError) = ParseFilters(props["filters"]);
            if (filterError is not null)
                return filterError;

            var application = readable.Application!;
            var cacheKey = $"dashboard:{application.Id}:{readable.ActorId}:{key}:{id}";
            var refresh = context.Request.Query["refresh"].ToString() == "1";
            if (!refresh && cache.TryGetValue(cacheKey, out object? cached) && cached is not null)
                return Results.Ok(cached);

            var result = await records.AggregateAsync(application.Id, readable.ActorId, readable.Groups, entity,
                new RecordAggregate(aggregateFunction, GroupBy: groupBy, ValueField: valueField, Filters: filters),
                context.RequestAborted);
            switch (result.Outcome)
            {
                case RecordOutcome.Ok:
                    var rows = result.Rows ?? [];
                    object payload = componentType == "kpi"
                        ? new
                        {
                            id,
                            type = "kpi",
                            label = props["label"]?.DeepClone() ?? "",
                            value = rows.Count > 0 ? rows[0].Value : null,
                        }
                        : new
                        {
                            id,
                            type = "chart",
                            chartType,
                            categories = rows.Select(row => row.Group ?? "").ToArray(),
                            series = new[]
                            {
                                new
                                {
                                    name = valueField!,
                                    values = rows.Select(row => row.Value).ToArray(),
                                },
                            },
                        };
                    cache.Set(cacheKey, payload, CacheLifetime);
                    return Results.Ok(payload);
                case RecordOutcome.UnknownEntity:
                    return Results.NotFound(new { error = "unknown_entity" });
                case RecordOutcome.Invalid:
                    return InvalidAggregate(result.Error ?? "invalid_aggregate", result.ErrorField);
                default:
                    return Results.Forbid();
            }
        }).RequireAuthorization(sessionRequired);

        return app;
    }

    private static IResult ComponentNotFound() => Results.NotFound(new { error = "component_not_found" });

    private static string? ReadString(JsonObject props, string name) =>
        props[name] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static (IReadOnlyList<RecordFilter>? Filters, IResult? Failure) ParseFilters(JsonNode? node)
    {
        if (node is null)
            return (null, null);
        if (node is not JsonArray array)
            return (null, InvalidAggregate("invalid_filter", null));
        var filters = new List<RecordFilter>();
        foreach (var item in array)
        {
            if (item is not JsonObject filter
                || ReadString(filter, "field") is not { } field
                || ReadString(filter, "op") is not { } op
                || filter["value"] is not JsonValue value)
                return (null, InvalidAggregate("invalid_filter", null));
            // A number or true/false goes on as its JSON text; Records reads it by the field's type.
            filters.Add(new RecordFilter(field, op, value.ToString()));
        }
        return (filters.Count == 0 ? null : filters, null);
    }

    // RFC 9457 with the `code` and optional `field` extensions the Runtime reads.
    private static IResult InvalidAggregate(string code, string? field)
    {
        var extensions = new Dictionary<string, object?> { ["code"] = code };
        if (field is not null)
            extensions["field"] = field;
        return Results.Problem(statusCode: StatusCodes.Status400BadRequest,
            title: "Invalid aggregate", extensions: extensions);
    }
}
