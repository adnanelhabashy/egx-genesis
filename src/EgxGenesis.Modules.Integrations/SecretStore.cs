using System.Collections.Concurrent;
using System.Net.Http.Json;
using System.Text.Json;

namespace EgxGenesis.Modules.Integrations;

/// <summary>Resolves and rotates a credential by reference (#246, ADR-0046): the value lives in
/// OpenBao, and only the reference is ever stored, audited, logged or returned.</summary>
public interface ISecretStore
{
    Task<string> ResolveAsync(string reference, CancellationToken cancellationToken = default);
    Task<string> WriteAsync(Guid applicationId, string key, string secret, CancellationToken cancellationToken = default);
}

/// <summary>The store answered nothing: an outage fails the caller closed, never with a
/// configuration fallback or an empty credential.</summary>
public sealed class SecretStoreUnavailableException(string reference)
    : Exception($"The secret store is unavailable for reference {reference}.");

/// <summary>OpenBao KV v2 at <c>bao://secret/data/applications/{applicationId}/{key}</c>
/// (#246, #230). A successful resolution is cached for <paramref name="cacheSeconds"/>, so an
/// outage is survived only inside that window; a write drops the entry on this host.</summary>
public sealed class OpenBaoSecretStore : ISecretStore
{
    private const string Prefix = "bao://";
    private readonly HttpClient http = new() { Timeout = TimeSpan.FromSeconds(5) };
    private readonly string token;
    private readonly TimeProvider time;
    private readonly int cacheSeconds;
    private readonly ConcurrentDictionary<string, (string Value, DateTimeOffset Expires)> cache = new();

    public OpenBaoSecretStore(Uri address, string tokenValue, TimeProvider timeProvider, int cacheSeconds = 30)
    {
        http.BaseAddress = address;
        token = tokenValue;
        time = timeProvider;
        this.cacheSeconds = cacheSeconds;
    }

    /// <summary>The deterministic reference a Data Source's secret is written to (#246, #230).</summary>
    public static string ReferenceFor(Guid applicationId, string key) =>
        $"{Prefix}secret/data/applications/{applicationId}/{key}";

    public async Task<string> ResolveAsync(string reference, CancellationToken cancellationToken = default)
    {
        if (cacheSeconds > 0 && cache.TryGetValue(reference, out var cached)
            && cached.Expires > time.GetUtcNow())
            return cached.Value;

        using var response = await SendAsync(HttpMethod.Get, reference, payload: null, cancellationToken);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
        var secret = document.RootElement.GetProperty("data").GetProperty("data")
            .GetProperty("value").GetString()
            ?? throw new SecretStoreUnavailableException(reference);
        if (cacheSeconds > 0)
            cache[reference] = (secret, time.GetUtcNow().AddSeconds(cacheSeconds));
        return secret;
    }

    public async Task<string> WriteAsync(Guid applicationId, string key, string secret,
        CancellationToken cancellationToken = default)
    {
        var reference = ReferenceFor(applicationId, key);
        using var response = await SendAsync(HttpMethod.Post, reference,
            new { data = new { value = secret } }, cancellationToken);
        // The next Test run on this host resolves the new value without a restart.
        cache.TryRemove(reference, out _);
        return reference;
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string reference, object? payload,
        CancellationToken cancellationToken)
    {
        // bao://secret/data/<path> maps to the KV v2 API /v1/secret/data/<path>.
        var path = reference.StartsWith(Prefix, StringComparison.Ordinal) ? reference[Prefix.Length..] : "";
        if (!path.StartsWith("secret/data/", StringComparison.Ordinal) || path.Length == "secret/data/".Length)
            throw new SecretStoreUnavailableException(reference);

        using var request = new HttpRequestMessage(method, "/v1/" + path);
        request.Headers.TryAddWithoutValidation("X-Vault-Token", token);
        if (payload is not null) request.Content = JsonContent.Create(payload);
        var response = await http.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            response.Dispose();
            throw new SecretStoreUnavailableException(reference);
        }
        return response;
    }
}
