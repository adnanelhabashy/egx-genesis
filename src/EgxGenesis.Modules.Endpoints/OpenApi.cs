using System.Globalization;
using System.Text.RegularExpressions;
using EgxGenesis.Forms;
using Microsoft.OpenApi;

namespace EgxGenesis.Modules.Endpoints;

public static partial class OpenApiDocument
{
    public static string Build(Guid applicationId, int releaseNo, string slug, int major,
        IReadOnlyList<RouteEntry> routes)
    {
        var document = new Microsoft.OpenApi.OpenApiDocument
        {
            Info = new OpenApiInfo
            {
                Title = $"{slug} v{major}",
                Version = releaseNo.ToString(CultureInfo.InvariantCulture),
            },
        };
        foreach (var group in routes.GroupBy(route => route.PathTemplate, StringComparer.Ordinal))
        {
            var pathItem = new OpenApiPathItem();
            foreach (var route in group)
            {
                pathItem.AddOperation(route.Method, new OpenApiOperation
                {
                    OperationId = route.EndpointKey,
                    Responses = new OpenApiResponses
                    {
                        [route.Mode == EndpointMode.Workflow ? "202" : "200"] = new OpenApiResponse
                        {
                            Description = route.Mode == EndpointMode.Workflow ? "The reserved start." : "The record.",
                        },
                    },
                });
            }
            document.Paths.Add(ConstraintRegex().Replace(group.Key, "{$1}"), pathItem);
        }
        using var writer = new StringWriter();
        document.SerializeAsV31(new OpenApiJsonWriter(writer));
        return writer.ToString();
    }

    [GeneratedRegex(@"\{([^{}:?]+)(?::[^{}]+)?\??\}")]
    private static partial Regex ConstraintRegex();
}
