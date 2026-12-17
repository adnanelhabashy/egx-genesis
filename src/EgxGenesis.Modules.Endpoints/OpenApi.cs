using System.Globalization;
using System.Text.RegularExpressions;
using EgxGenesis.Forms;
using Microsoft.OpenApi;

namespace EgxGenesis.Modules.Endpoints;

public static partial class OpenApiDocument
{
    public static string OperationIdFor(RouteEntry route) => route.Mode switch
    {
        EndpointMode.Start when route.Target.TryGetValue("entryPointKey", out var entryPointKey)
            => $"{entryPointKey}.start",
        EndpointMode.Step when route.Target.TryGetValue("workflowKey", out var workflowKey)
                               && route.Target.TryGetValue("activityId", out var activityId)
                               && route.Target.TryGetValue("action", out var action)
            => $"{workflowKey}.{activityId}.{action.ToLowerInvariant()}",
        _ => route.EndpointKey,
    };

    public static string Build(Guid applicationId, int releaseNo, string applicationName, int major,
        IReadOnlyList<RouteEntry> routes)
    {
        var document = new Microsoft.OpenApi.OpenApiDocument
        {
            Info = new OpenApiInfo
            {
                Title = $"{applicationName} API v{major}",
                Version = releaseNo.ToString(CultureInfo.InvariantCulture),
            },
            Components = new OpenApiComponents
            {
                SecuritySchemes = new Dictionary<string, IOpenApiSecurityScheme>
                {
                    ["RuntimeBearer"] = new OpenApiSecurityScheme
                    {
                        Type = SecuritySchemeType.Http,
                        Scheme = "bearer",
                        BearerFormat = "Token",
                        Description = "Paste a Personal API Token. Create one under Account → API tokens (/account/tokens).\n\n" +
                            "الصق رمز واجهة برمجة التطبيقات الشخصي. أنشئ رمزًا من الحساب ← رموز API (/account/tokens).",
                    },
                },
            },
        };
        var bearerRequirement = new OpenApiSecurityRequirement
        {
            [new OpenApiSecuritySchemeReference("RuntimeBearer", document)] = [],
        };
        foreach (var group in routes.GroupBy(route => route.PathTemplate, StringComparer.Ordinal))
        {
            var pathItem = new OpenApiPathItem();
            foreach (var route in group)
            {
                var operation = new OpenApiOperation
                {
                    OperationId = OperationIdFor(route),
                    Parameters = BuildParameters(group.Key),
                    Security = [bearerRequirement],
                    RequestBody = BuildRequestBody(route),
                    Responses = BuildResponses(route),
                };
                pathItem.AddOperation(route.Method, operation);
            }
            document.Paths.Add(ConstraintRegex().Replace(group.Key, "{$1}"), pathItem);
        }
        using var writer = new StringWriter();
        document.SerializeAsV31(new OpenApiJsonWriter(writer));
        return writer.ToString();
    }

    private static List<IOpenApiParameter> BuildParameters(string pathTemplate) =>
        ConstraintRegex().Matches(pathTemplate).Select(match => (IOpenApiParameter)new OpenApiParameter
        {
            Name = match.Groups[1].Value,
            In = ParameterLocation.Path,
            Required = true,
            Schema = new OpenApiSchema { Type = JsonSchemaType.String },
        }).ToList();

    private static OpenApiRequestBody? BuildRequestBody(RouteEntry route) => route.Mode switch
    {
        EndpointMode.Start => JsonObjectBody(new Dictionary<string, IOpenApiSchema>
        {
            ["startId"] = new OpenApiSchema { Type = JsonSchemaType.String, Format = "uuid" },
            ["data"] = new OpenApiSchema { Type = JsonSchemaType.Object },
        }, ["startId"]),
        EndpointMode.Step => JsonObjectBody(new Dictionary<string, IOpenApiSchema>
        {
            ["revision"] = new OpenApiSchema { Type = JsonSchemaType.Integer, Format = "int32" },
            ["outcome"] = new OpenApiSchema { Type = JsonSchemaType.String },
            ["data"] = new OpenApiSchema { Type = JsonSchemaType.Object },
        }, ["revision", "outcome"]),
        _ => null,
    };

    private static OpenApiRequestBody JsonObjectBody(Dictionary<string, IOpenApiSchema> properties,
        IEnumerable<string> required) =>
        new()
        {
            Required = true,
            Content = new Dictionary<string, OpenApiMediaType>
            {
                ["application/json"] = new OpenApiMediaType
                {
                    Schema = new OpenApiSchema
                    {
                        Type = JsonSchemaType.Object,
                        Properties = properties,
                        Required = required.ToHashSet(StringComparer.Ordinal),
                    },
                },
            },
        };

    private static OpenApiResponses BuildResponses(RouteEntry route) => route.Mode switch
    {
        EndpointMode.Start => new OpenApiResponses
        {
            ["202"] = new OpenApiResponse { Description = "The reserved Workflow start." },
            ["400"] = new OpenApiResponse { Description = "Invalid request or missing Idempotency-Key." },
            ["403"] = new OpenApiResponse { Description = "Forbidden or service identities cannot act on tasks." },
            ["404"] = new OpenApiResponse { Description = "Entry point not found." },
            ["422"] = new OpenApiResponse { Description = "Validation error." },
        },
        EndpointMode.Step => new OpenApiResponses
        {
            ["200"] = new OpenApiResponse { Description = "The completed Human Task step." },
            ["400"] = new OpenApiResponse { Description = "Disallowed outcome or missing Idempotency-Key." },
            ["403"] = new OpenApiResponse { Description = "Forbidden or service identities cannot act on tasks." },
            ["404"] = new OpenApiResponse { Description = "Task not found." },
            ["409"] = new OpenApiResponse { Description = "Out of order or stale revision." },
            ["422"] = new OpenApiResponse { Description = "Validation error." },
        },
        _ => new OpenApiResponses
        {
            [route.Mode == EndpointMode.Workflow ? "202" : "200"] = new OpenApiResponse
            {
                Description = route.Mode == EndpointMode.Workflow ? "The reserved start." : "The record.",
            },
        },
    };

    [GeneratedRegex(@"\{([^{}:?]+)(?::[^{}]+)?\??\}")]
    private static partial Regex ConstraintRegex();
}
