using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace EgxGenesis.Plugins;

public enum PluginKind { Activity, Connector, RuleFunction, FormComponent }

public sealed record PluginContribution(string Kind, string Type);

public sealed record PluginManifest(string Id, string Version, string Licence,
    string MinimumPlatformVersion, IReadOnlyList<PluginContribution> Contributions)
{
    public PluginKind Kind { get; init; } = PluginKind.Activity;
    public string? Key { get; init; }          // Connector/FormComponent key (#164-a, #164-c)
    public string? Function { get; init; }     // RuleFunction op name (#164-b)
    public int? Arity { get; init; }           // RuleFunction arity (#164-b)

    public bool Contributes(PluginKind kind) =>
        Contributions.Count > 0
            ? Contributions.Any(contribution =>
                string.Equals(contribution.Kind.Replace("-", ""), kind.ToString(), StringComparison.OrdinalIgnoreCase))
            : Kind == kind;
}

// Single enablement contract consumed by #164-a, #164-b, #164-c and #165; backed by
// applications.enabled_plugins (step 3) and the startup PluginRegistry.
public interface IPluginRegistry
{
    IReadOnlySet<string> Known(PluginKind kind);
    Task<IReadOnlySet<string>> EnabledAsync(Guid applicationId, PluginKind kind,
        CancellationToken cancellationToken = default);
}

public interface IPlugin
{
    PluginManifest Manifest { get; }
    void Register(IPluginRegistration registration);
}

public interface IPluginRegistration
{
    void AddActivity(Type activityType);
}

public static class PluginManifestReader
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false) },
    };

    /// <summary>Reads the embedded plugin.json of the assembly; throws InvalidOperationException
    /// when it is missing or a required field is empty.</summary>
    public static PluginManifest Read(Assembly assembly)
    {
        var resource = assembly.GetManifestResourceNames().FirstOrDefault(name =>
            string.Equals(name, "plugin.json", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith(".plugin.json", StringComparison.OrdinalIgnoreCase));
        if (resource is null)
            throw new InvalidOperationException($"Assembly {assembly.GetName().Name} has no embedded plugin.json.");
        using var stream = assembly.GetManifestResourceStream(resource)
            ?? throw new InvalidOperationException($"Assembly {assembly.GetName().Name} has no embedded plugin.json.");
        using var reader = new StreamReader(stream);
        return Parse(reader.ReadToEnd());
    }

    internal static PluginManifest Parse(string json)
    {
        PluginManifest? manifest;
        try
        {
            manifest = JsonSerializer.Deserialize<PluginManifest>(json, Options);
        }
        catch (JsonException exception)
        {
            throw new InvalidOperationException($"plugin.json is invalid: {exception.Message}", exception);
        }
        if (manifest is null)
            throw new InvalidOperationException("plugin.json is empty.");
        Require(manifest.Id, "id");
        Require(manifest.Version, "version");
        Require(manifest.Licence, "licence");
        Require(manifest.MinimumPlatformVersion, "minimumPlatformVersion");
        if (manifest.Contributions is null || manifest.Contributions.Count == 0)
            throw new InvalidOperationException("plugin.json is missing required field contributions.");
        foreach (var contribution in manifest.Contributions)
        {
            Require(contribution.Kind, "contributions.kind");
            Require(contribution.Type, "contributions.type");
        }
        // #236/#238: a Connector or Form component manifest's kind key names the kind offered
        // per Application.
        if (manifest.Kind is PluginKind.Connector or PluginKind.FormComponent)
            Require(manifest.Key, "key");
        return manifest;
    }

    private static void Require(string? value, string field)
    {
        if (string.IsNullOrWhiteSpace(value))
            throw new InvalidOperationException($"plugin.json is missing required field {field}.");
    }
}
