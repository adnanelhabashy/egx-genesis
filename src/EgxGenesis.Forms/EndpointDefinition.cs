using System.Text.Json;

namespace EgxGenesis.Forms;

public enum EndpointMode { Workflow, Records }

public sealed record EndpointDefinition(
    string Key,
    HttpMethod Method,
    string PathTemplate,
    EndpointMode Mode,
    IReadOnlyDictionary<string, string> Target,
    bool Async,
    bool Idempotent = false)
{
    private static readonly HttpMethod[] AllowedMethods =
        [HttpMethod.Get, HttpMethod.Post, HttpMethod.Put, HttpMethod.Patch, HttpMethod.Delete, HttpMethod.Head];

    public static EndpointDefinition Parse(string key, JsonElement content)
    {
        if (content.ValueKind != JsonValueKind.Object)
            throw new EndpointDefinitionException("An Endpoint is a JSON object.");
        var method = AllowedMethods.FirstOrDefault(candidate =>
            string.Equals(candidate.Method, RequiredString(content, "method"), StringComparison.OrdinalIgnoreCase))
            ?? throw new EndpointDefinitionException($"Unknown HTTP method \"{RequiredString(content, "method")}\".");
        var path = RequiredString(content, "path");
        if (!path.StartsWith('/')) path = "/" + path;
        if (path.Count(c => c == '{') != path.Count(c => c == '}'))
            throw new EndpointDefinitionException($"Path template \"{path}\" has unbalanced braces.");
        var mode = RequiredString(content, "mode") switch
        {
            "workflow" => EndpointMode.Workflow,
            "records" => EndpointMode.Records,
            var other => throw new EndpointDefinitionException($"Unknown Endpoint mode \"{other}\"."),
        };
        var async = content.TryGetProperty("async", out var asyncElement) && asyncElement.ValueKind == JsonValueKind.True;
        if (async)
            throw new EndpointDefinitionException("Async Endpoints are not supported yet (#91).");
        var idempotent = content.TryGetProperty("idempotent", out var idempotentElement)
            && idempotentElement.ValueKind == JsonValueKind.True;
        if (!content.TryGetProperty("target", out var targetElement) || targetElement.ValueKind != JsonValueKind.Object)
            throw new EndpointDefinitionException("target must be a JSON object.");
        var target = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var property in targetElement.EnumerateObject())
        {
            if (property.Value.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(property.Value.GetString()))
                throw new EndpointDefinitionException($"target.{property.Name} must be a non-empty string.");
            target[property.Name] = property.Value.GetString()!;
        }
        string[] allowed = mode == EndpointMode.Workflow ? ["workflow"] : ["entity", "operation"];
        if (target.Keys.FirstOrDefault(name => !allowed.Contains(name, StringComparer.Ordinal)) is { } unknown)
            throw new EndpointDefinitionException($"Unknown target key \"{unknown}\" for mode \"{mode.ToString().ToLowerInvariant()}\".");
        if (mode == EndpointMode.Workflow)
        {
            if (!target.ContainsKey("workflow"))
                throw new EndpointDefinitionException("target.workflow is required for a Workflow Endpoint.");
        }
        else if (!target.ContainsKey("entity") || !target.ContainsKey("operation"))
        {
            throw new EndpointDefinitionException("target.entity and target.operation are required for a Records Endpoint.");
        }
        return new EndpointDefinition(key, method, path, mode, target, async, idempotent);
    }

    private static string RequiredString(JsonElement root, string property) =>
        root.TryGetProperty(property, out var value)
        && value.ValueKind == JsonValueKind.String
        && !string.IsNullOrWhiteSpace(value.GetString())
            ? value.GetString()!.Trim()
            : throw new EndpointDefinitionException($"\"{property}\" is required.");
}

public sealed class EndpointDefinitionException(string message) : Exception(message);
