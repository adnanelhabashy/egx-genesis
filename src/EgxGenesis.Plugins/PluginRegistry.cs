using System.Reflection;
using Elsa.Features.Services;
using Elsa.Workflows.Management.Features;

namespace EgxGenesis.Plugins;

public sealed record LoadedPlugin(PluginManifest Manifest, Assembly Assembly);

public sealed class PluginRegistry
{
    private readonly IReadOnlyList<LoadedPlugin> plugins;
    private readonly List<PluginManifest> builtIns = [];

    public PluginRegistry() : this([]) { }

    private PluginRegistry(IReadOnlyList<LoadedPlugin> plugins) => this.plugins = plugins;

    /// <summary>An absent directory gives an empty registry. Each plugin is a directory holding
    /// its assembly and plugin.json.</summary>
    public static PluginRegistry Discover(string directory)
    {
        if (!Directory.Exists(directory))
            return new PluginRegistry();
        var loaded = new List<LoadedPlugin>();
        foreach (var pluginDirectory in Directory.GetDirectories(directory).OrderBy(path => path, StringComparer.Ordinal))
        {
            var manifestPath = Path.Combine(pluginDirectory, "plugin.json");
            if (!File.Exists(manifestPath))
                continue;
            var assemblyPath = Directory.GetFiles(pluginDirectory, "*.dll")
                .OrderBy(path => path, StringComparer.Ordinal)
                .FirstOrDefault()
                ?? throw new InvalidOperationException($"Plugin directory {pluginDirectory} has no assembly.");
            var assembly = Assembly.LoadFrom(assemblyPath);
            var manifest = PluginManifestReader.Read(assembly);
            loaded.Add(new LoadedPlugin(manifest, assembly));
        }
        return new PluginRegistry(loaded);
    }

    public IReadOnlyList<LoadedPlugin> Plugins => plugins;

    /// <summary>A plugin compiled into the platform image: it has a manifest but no assembly (#237).</summary>
    public void RegisterBuiltIn(PluginManifest manifest) => builtIns.Add(manifest);

    /// <summary>Every installed manifest, discovered and built in. Callers that need an
    /// assembly (AddPluginActivities, TryGetPlugin, connector discovery) read Plugins.</summary>
    public IEnumerable<PluginManifest> Manifests =>
        plugins.Select(loaded => loaded.Manifest).Concat(builtIns);

    public bool TryGetPlugin(string activityTypeName, out LoadedPlugin plugin)
    {
        foreach (var candidate in plugins)
        {
            if (candidate.Manifest.Contributions.Any(contribution =>
                    string.Equals(contribution.Type, activityTypeName, StringComparison.Ordinal)))
            {
                plugin = candidate;
                return true;
            }
        }
        plugin = null!;
        return false;
    }
}

public static class PluginRegistration
{
    public static void AddPluginActivities(this IModule elsa, PluginRegistry registry)
    {
        foreach (var loaded in registry.Plugins)
        {
            // #236: the registry discovers every plugin kind; only Activity plugins register
            // Elsa Activities here (Connector, Rule function and Form component plugins do not).
            if (!loaded.Manifest.Contributes(PluginKind.Activity))
                continue;
            var pluginType = loaded.Assembly.GetTypes()
                .FirstOrDefault(type => !type.IsAbstract && typeof(IPlugin).IsAssignableFrom(type))
                ?? throw new InvalidOperationException(
                    $"Plugin {loaded.Manifest.Id} has no IPlugin implementation.");
            var plugin = (IPlugin)Activator.CreateInstance(pluginType)!;
            var registration = new ActivityRegistration();
            plugin.Register(registration);
            foreach (var activityType in registration.ActivityTypes)
                elsa.Configure<WorkflowManagementFeature>(management => management.AddActivity(activityType));
        }
    }

    private sealed class ActivityRegistration : IPluginRegistration
    {
        public List<Type> ActivityTypes { get; } = [];

        public void AddActivity(Type activityType) => ActivityTypes.Add(activityType);
    }
}
