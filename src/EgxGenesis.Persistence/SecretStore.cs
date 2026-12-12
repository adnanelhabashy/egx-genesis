using Microsoft.Extensions.Configuration;

namespace EgxGenesis.Persistence;

/// <summary>
/// Secrets by reference only (ADR-0039): callers name a reference, never a value. Issue #166;
/// shared with #78, which replaces the configuration-backed store with the real provider.
/// </summary>
public interface ISecretStore
{
    Task<string> ResolveAsync(string reference, CancellationToken cancellationToken = default);
}

/// <summary>Reads <c>Secrets:&lt;reference&gt;</c> from configuration. A missing reference is a
/// configuration error, named in the exception, not an empty secret.</summary>
public sealed class ConfigurationSecretStore(IConfiguration configuration) : ISecretStore
{
    public Task<string> ResolveAsync(string reference, CancellationToken cancellationToken = default) =>
        Task.FromResult(configuration[$"Secrets:{reference}"]
            ?? throw new InvalidOperationException($"The secret reference '{reference}' is not configured."));
}
