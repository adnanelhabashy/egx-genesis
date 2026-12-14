using EgxGenesis.Modules.Integrations;

namespace EgxGenesis.Api.Tests;

/// <summary>The test double for OpenBao (#246): values live in memory, never in a row. Setting
/// <see cref="Available"/> to false models an outage.</summary>
public sealed class InMemorySecretStore : ISecretStore
{
    private readonly Dictionary<string, string> values = [];

    public bool Available { get; set; } = true;
    public int ResolveCalls { get; private set; }
    public List<(string Reference, string Secret)> Writes { get; } = [];

    public Task<string> WriteAsync(Guid applicationId, string key, string secret,
        CancellationToken cancellationToken = default)
    {
        var reference = OpenBaoSecretStore.ReferenceFor(applicationId, key);
        values[reference] = secret;
        Writes.Add((reference, secret));
        return Task.FromResult(reference);
    }

    public Task<string> ResolveAsync(string reference, CancellationToken cancellationToken = default)
    {
        ResolveCalls++;
        if (!Available || !values.TryGetValue(reference, out var value))
            throw new SecretStoreUnavailableException(reference);
        return Task.FromResult(value);
    }
}

/// <summary>A probe that answers what the test asks and records the secret it was given.</summary>
public sealed class StubProbe : IDataSourceProbe
{
    public ProbeOutcome Outcome { get; set; } = ProbeOutcome.WritesRefused;
    public List<string> Secrets { get; } = [];

    public Task<ProbeResult> TestAsync(DataSource source, string secret,
        CancellationToken cancellationToken = default)
    {
        Secrets.Add(secret);
        return Task.FromResult(new ProbeResult(Outcome));
    }
}
