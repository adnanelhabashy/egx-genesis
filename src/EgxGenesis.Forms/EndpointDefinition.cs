using System.Globalization;
using System.Text.Json;

namespace EgxGenesis.Forms;

public enum EndpointMode { Workflow, Records, Start, Step }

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
            "start" => EndpointMode.Start,
            "step" => EndpointMode.Step,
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
        string[] required = mode switch
        {
            EndpointMode.Workflow => ["workflow"],
            EndpointMode.Records => ["entity", "operation"],
            EndpointMode.Start => ["workflowKey", "entryPointKey"],
            EndpointMode.Step => ["workflowKey", "activityId", "action", "formKey", "formVersion"],
            _ => throw new EndpointDefinitionException($"Unknown Endpoint mode \"{mode}\"."),
        };
        if (target.Keys.FirstOrDefault(name => !required.Contains(name, StringComparer.Ordinal)) is { } unknown)
            throw new EndpointDefinitionException($"Unknown target key \"{unknown}\" for mode \"{mode.ToString().ToLowerInvariant()}\".");
        if (required.FirstOrDefault(name => !target.ContainsKey(name)) is { } missing)
            throw new EndpointDefinitionException($"target.{missing} is required for a {mode} Endpoint.");
        if (mode == EndpointMode.Step
            && (!int.TryParse(target["formVersion"], NumberStyles.None, CultureInfo.InvariantCulture, out var version)
                || version <= 0))
        {
            throw new EndpointDefinitionException("target.formVersion must be a positive integer.");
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
