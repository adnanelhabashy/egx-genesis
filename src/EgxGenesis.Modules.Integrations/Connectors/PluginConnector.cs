using EgxGenesis.Plugins;

namespace EgxGenesis.Modules.Integrations.Connectors;

/// <summary>The plugin kind (#468, ADR-0024, ADR-0056): runs the connector plugin the Data Source
/// names. The platform, not the plugin, owns the credential reference, the typed inputs and
/// outputs, the timeout and the row cap.</summary>
internal sealed class PluginConnector(IDataSources dataSources, IConnectorPlugins kinds, PluginRegistry plugins,
    ISecretStore secrets) : IDataSourceConnector
{
    /// <summary>Set by the platform from the Data Source; a Definition may not declare it.</summary>
    internal const string CredentialInput = "credentialRef";

    public async Task<OperationResult> ExecuteAsync(Guid applicationId, DataOperation operation,
        IReadOnlyDictionary<string, object?> input, CancellationToken ct)
    {
        var source = await dataSources.FindAsync(applicationId, operation.DataSource, ct);
        if (source is null)
            return OperationResult.Refused("unknown_data_source");
        // Checked on every attempt, so disabling the plugin also stops the retries of a running Operation.
        if (await kinds.CheckOperationAsync(source, operation, ct) is { } refused)
            return OperationResult.Refused(refused.Code);

        var values = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var declared in operation.Inputs)
        {
            if (!input.TryGetValue(declared.Name, out var raw))
                return OperationResult.Refused("missing_input");
            if (!DataOperationValues.TryConvert(declared.Type, raw, out var value))
                return OperationResult.Refused("invalid_input");
            values[declared.Name] = value;
        }
        values[CredentialInput] = source.SecretReference;

        var plugin = ConnectorPluginCatalog.Find(plugins, source.Kind)!;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(operation.TimeoutSeconds));
        OperationResult result;
        try
        {
            // A plugin may ignore its token or block its thread: the caller stops waiting anyway.
            result = await Task.Run(() => new ConnectorPluginAdapter(plugin.Manifest, plugin.Assembly,
                    new SourceSecretStore(secrets, source.SecretReference))
                .ExecuteAsync(applicationId, operation, values, limit.Token), limit.Token).WaitAsync(limit.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return OperationResult.Timeout();
        }
        catch (SecretStoreUnavailableException)
        {
            return OperationResult.Refused("secret_store_unavailable");
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // The exception's own text may hold the credential; only its type is reported.
            return OperationResult.SourceError($"The connector plugin failed: {exception.GetType().Name}.");
        }
        return result.Outcome == OperationOutcome.Ok ? Shape(result, operation) : result;
    }

    /// <summary>Like the SQL kinds: one row past the cap, so callers can report truncation, and only
    /// the declared outputs.</summary>
    private static OperationResult Shape(OperationResult result, DataOperation operation)
    {
        var rows = new List<IReadOnlyDictionary<string, object?>>();
        foreach (var row in result.Rows.Take(operation.MaxRows + 1))
        {
            if (operation.Outputs.Count == 0)
            {
                rows.Add(row);
                continue;
            }
            var mapped = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (var output in operation.Outputs)
            {
                if (!row.TryGetValue(output.Column, out var value))
                    return OperationResult.InvalidResult($"""result column "{output.Column}" is missing.""");
                mapped[output.Name] = value;
            }
            rows.Add(mapped);
        }
        return result with { Rows = rows };
    }

    /// <summary>What a plugin gets as its secret store: it resolves the one reference of the Data
    /// Source it runs for, and refuses every other reference and every write.</summary>
    private sealed class SourceSecretStore(ISecretStore inner, string ownReference) : ISecretStore
    {
        public Task<string> ResolveAsync(string reference, CancellationToken cancellationToken = default) =>
            string.Equals(reference, ownReference, StringComparison.Ordinal)
                ? inner.ResolveAsync(ownReference, cancellationToken)
                : throw new InvalidOperationException("A connector plugin resolves only its own Data Source's secret.");

        public Task<string> WriteAsync(Guid applicationId, string key, string secret,
            CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("A connector plugin cannot write a secret.");
    }
}
