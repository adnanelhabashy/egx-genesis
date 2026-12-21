using EgxGenesis.Plugins;

namespace EgxGenesis.Modules.Integrations;

public sealed record ConnectorKind(string Key, string DisplayName);

public enum ConnectorKindState { Enabled, Disabled, Unknown }

public sealed record ConnectorKindCheck(ConnectorKindState State, ConnectorKind? Kind);

public interface IConnectorPlugins
{
    Task<IReadOnlyList<ConnectorKind>> ListAsync(
        Guid applicationId, Guid actorId, CancellationToken cancellationToken = default);
    Task<ConnectorKindCheck> CheckAsync(
        Guid applicationId, Guid actorId, string key, CancellationToken cancellationToken = default);
}

// The enabled Connector kinds of one Application (#236, ADR-0056): manifests declare the
// key, applications.enabled_plugins decides who may select it.
public sealed class ConnectorPluginCatalog(PluginRegistry plugins, IPluginRegistry registry) : IConnectorPlugins
{
    public async Task<IReadOnlyList<ConnectorKind>> ListAsync(Guid applicationId, Guid actorId,
        CancellationToken cancellationToken = default)
    {
        _ = actorId;
        var enabled = await registry.EnabledAsync(applicationId, PluginKind.Connector, cancellationToken);
        return plugins.Plugins
            .Where(plugin => plugin.Manifest.Kind == PluginKind.Connector
                && enabled.Contains(plugin.Manifest.Id))
            .Select(plugin => new ConnectorKind(plugin.Manifest.Key!, plugin.Manifest.Key!))
            .ToArray();
    }

    public async Task<ConnectorKindCheck> CheckAsync(Guid applicationId, Guid actorId, string key,
        CancellationToken cancellationToken = default)
    {
        _ = actorId;
        var plugin = plugins.Plugins.FirstOrDefault(candidate =>
            candidate.Manifest.Kind == PluginKind.Connector
            && string.Equals(candidate.Manifest.Key, key, StringComparison.Ordinal));
        if (plugin is null)
            return new ConnectorKindCheck(ConnectorKindState.Unknown, null);
        var enabled = await registry.EnabledAsync(applicationId, PluginKind.Connector, cancellationToken);
        var kind = new ConnectorKind(plugin.Manifest.Key!, plugin.Manifest.Key!);
        return new ConnectorKindCheck(
            enabled.Contains(plugin.Manifest.Id) ? ConnectorKindState.Enabled : ConnectorKindState.Disabled, kind);
    }
}
