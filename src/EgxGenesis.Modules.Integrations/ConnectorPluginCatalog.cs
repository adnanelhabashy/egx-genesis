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
// The enablement registry comes from the Applications module and is resolved on first use, so a
// host that only uses built-in kinds composes without it.
public sealed class ConnectorPluginCatalog(PluginRegistry plugins, Func<IPluginRegistry> registry) : IConnectorPlugins
{
    internal static LoadedPlugin? Find(PluginRegistry plugins, string key) =>
        plugins.Plugins.FirstOrDefault(candidate =>
            candidate.Manifest.Kind == PluginKind.Connector
            && string.Equals(candidate.Manifest.Key, key, StringComparison.Ordinal));

    public async Task<IReadOnlyList<ConnectorKind>> ListAsync(Guid applicationId, Guid actorId,
        CancellationToken cancellationToken = default)
    {
        _ = actorId;
        var enabled = await registry().EnabledAsync(applicationId, PluginKind.Connector, cancellationToken);
        return plugins.Plugins
            .Where(plugin => plugin.Manifest.Kind == PluginKind.Connector
                && enabled.Contains(plugin.Manifest.Id)
                && !DataSourceKinds.IsBuiltIn(plugin.Manifest.Key!))
            .Select(plugin => new ConnectorKind(plugin.Manifest.Key!, plugin.Manifest.Key!))
            .ToArray();
    }

    public async Task<ConnectorKindCheck> CheckAsync(Guid applicationId, Guid actorId, string key,
        CancellationToken cancellationToken = default)
    {
        _ = actorId;
        var plugin = Find(plugins, key);
        if (plugin is null)
            return new ConnectorKindCheck(ConnectorKindState.Unknown, null);
        var enabled = await registry().EnabledAsync(applicationId, PluginKind.Connector, cancellationToken);
        var kind = new ConnectorKind(plugin.Manifest.Key!, plugin.Manifest.Key!);
        return new ConnectorKindCheck(
            enabled.Contains(plugin.Manifest.Id) ? ConnectorKindState.Enabled : ConnectorKindState.Disabled, kind);
    }
}

public static class ConnectorPluginChecks
{
    /// <summary>The one check of an Operation's kind against its Data Source's kind (#468), made at
    /// Publish and before every run: null when they fit and a plugin source's plugin is enabled for
    /// the Application.</summary>
    public static async Task<DataOperationError?> CheckOperationAsync(this IConnectorPlugins plugins,
        DataSource source, DataOperation operation, CancellationToken cancellationToken = default)
    {
        var builtInSource = DataSourceKinds.IsBuiltIn(source.Kind);
        if (builtInSource == (operation.Kind == DataOperationKind.Plugin))
            return new DataOperationError("source_kind_mismatch", "kind",
                $"""a {DataOperationKinds.Name(operation.Kind)} Operation cannot run on Data Source "{source.Key}" of kind "{source.Kind}".""");
        if (builtInSource)
            return null;
        var check = await plugins.CheckAsync(source.ApplicationId, Guid.Empty, source.Kind, cancellationToken);
        return check.State == ConnectorKindState.Enabled
            ? null
            : new DataOperationError("connector_kind_disabled", "dataSource",
                $"""the connector "{source.Kind}" of Data Source "{source.Key}" is not enabled for this Application.""");
    }
}
