using System.Reflection;
using EgxGenesis.Plugins;

namespace EgxGenesis.Modules.Integrations;

// The adapter factory for a Connector Code Plugin (#236): only a manifest whose Kind is
// Connector yields an IDataSourceConnector wrapper; the plugin receives ISecretStore and
// resolves Secret References itself, never a credential value.
public sealed class ConnectorPluginAdapter : IDataSourceConnector
{
    private readonly IDataSourceConnector connector;

    public ConnectorPluginAdapter(PluginManifest manifest, Assembly assembly, ISecretStore secrets)
    {
        if (manifest.Kind != PluginKind.Connector)
            throw new InvalidOperationException($"Plugin {manifest.Id} is not a Connector plugin.");
        var contribution = manifest.Contributions.FirstOrDefault(candidate =>
                string.Equals(candidate.Kind.Replace("-", ""), nameof(PluginKind.Connector), StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException($"Plugin {manifest.Id} has no connector contribution.");
        var type = assembly.GetType(contribution.Type, throwOnError: false)
            ?? throw new InvalidOperationException($"Plugin {manifest.Id} has no type {contribution.Type}.");
        if (!typeof(IDataSourceConnector).IsAssignableFrom(type))
            throw new InvalidOperationException($"Plugin {manifest.Id} type {contribution.Type} is not an IDataSourceConnector.");
        connector = (IDataSourceConnector)(Activator.CreateInstance(type, [secrets])
            ?? throw new InvalidOperationException($"Plugin {manifest.Id} type {contribution.Type} could not be created."));
    }

    public Task<OperationResult> ExecuteAsync(Guid applicationId, DataOperation operation,
        IReadOnlyDictionary<string, object?> input, CancellationToken ct) =>
        connector.ExecuteAsync(applicationId, operation, input, ct);
}
