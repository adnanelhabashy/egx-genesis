using EgxGenesis.Forms;
using EgxGenesis.Plugins;

namespace EgxGenesis.Api.Tests;

public class FormPaletteTests
{
    [Fact]
    public void Supported_types_match_palette()
    {
        var directory = WebRoot();
        var builder = File.ReadAllText(Path.Combine(directory, "web", "src", "forms", "builder.ts"));
        var palette = ReadArray(builder, "export const SUPPORTED_TYPES = [");

        Assert.Equal(FormioSchema.SupportedTypes.OrderBy(type => type, StringComparer.Ordinal), palette);
    }

    [Fact]
    public void Plugin_component_types_match_server_known_types()
    {
        var directory = WebRoot();
        var source = File.ReadAllText(Path.Combine(directory, "web", "src", "forms", "pluginComponents.ts"));
        var browser = ReadArray(source, "export const PLUGIN_COMPONENT_TYPES: readonly string[] = [");

        var registry = new PluginRegistry();
        registry.RegisterBuiltIn(FormComponentAdapter.StarsPlugin);
        var server = new FormComponentAdapter(new FakeRegistry(registry)).KnownComponents()
            .OrderBy(type => type, StringComparer.Ordinal).ToArray();

        Assert.Equal(server, browser);
        Assert.Equal(["stars"], browser);
    }

    private static string WebRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "web", "package.json")))
            directory = directory.Parent;
        Assert.NotNull(directory);
        return directory!.FullName;
    }

    private static string[] ReadArray(string source, string marker)
    {
        var start = source.IndexOf(marker, StringComparison.Ordinal);
        Assert.True(start >= 0, $"{marker} was not found");
        var end = source.IndexOf(']', start + marker.Length);
        Assert.True(end > start, "array literal is not closed");
        return source[(start + marker.Length)..end]
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(item => item.Trim('\'', '"', ' '))
            .OrderBy(type => type, StringComparer.Ordinal)
            .ToArray();
    }

    private sealed class FakeRegistry(PluginRegistry registry) : IPluginRegistry
    {
        public IReadOnlySet<string> Known(PluginKind kind) => registry.Manifests
            .Where(manifest => manifest.Contributes(kind))
            .Select(manifest => manifest.Id)
            .ToHashSet(StringComparer.Ordinal);

        public Task<IReadOnlySet<string>> EnabledAsync(Guid applicationId, PluginKind kind,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlySet<string>>(new HashSet<string>(StringComparer.Ordinal));
    }
}
