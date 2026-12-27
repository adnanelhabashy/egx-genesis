namespace EgxGenesis.Plugins;

public sealed record FormComponentManifest(string Id, string Key);

/// <summary>The trusted Form component plugin kind (ADR-0056, #238): the manifest in code
/// and the Application's enabled component keys.</summary>
public sealed class FormComponentAdapter(IPluginRegistry plugins)
{
    private static readonly IReadOnlySet<string> Empty = new HashSet<string>(StringComparer.Ordinal);

    public static FormComponentManifest Stars { get; } = new("egx.stars", "stars");

    public static PluginManifest StarsPlugin { get; } = new(
        Stars.Id, "1.0.0", "MIT", "1.0.0", [])
    {
        Kind = PluginKind.FormComponent,
        Key = Stars.Key,
    };

    public static IReadOnlySet<string> BuiltInComponentTypes { get; } =
        new HashSet<string>(StringComparer.Ordinal) { Stars.Key };

    public IReadOnlySet<string> KnownComponents()
    {
        var known = plugins.Known(PluginKind.FormComponent);
        return known.Contains(Stars.Id) ? BuiltInComponentTypes : Empty;
    }

    public async Task<IReadOnlySet<string>> EnabledComponentsAsync(Guid applicationId,
        CancellationToken cancellationToken = default)
    {
        var enabled = await plugins.EnabledAsync(applicationId, PluginKind.FormComponent, cancellationToken);
        return enabled.Contains(Stars.Id) ? BuiltInComponentTypes : Empty;
    }
}
