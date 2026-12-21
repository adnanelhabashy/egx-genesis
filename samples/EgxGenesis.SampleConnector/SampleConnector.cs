using EgxGenesis.Modules.Integrations;

namespace EgxGenesis.SampleConnector;

public sealed class SampleConnector(ISecretStore secrets) : IDataSourceConnector
{
    public async Task<OperationResult> ExecuteAsync(Guid applicationId, DataOperation operation,
        IReadOnlyDictionary<string, object?> input, CancellationToken ct)
    {
        if (!input.TryGetValue("credentialRef", out var raw) || raw is not string reference)
            return OperationResult.Refused("missing_credential_ref");
        var credential = await secrets.ResolveAsync(reference, ct);
        return string.IsNullOrEmpty(credential) ? OperationResult.Refused("credential_not_found") : OperationResult.Ok([]);
    }
}
