using EgxGenesis.Modules.Integrations;

namespace EgxGenesis.Api.Tests;

/// <summary>#246 step 5: a stopped OpenBao is an outage, not a 500. The route maps
/// <see cref="SecretStoreUnavailableException"/> to 503 secret_store_unavailable, so every way
/// the store can fail to answer has to surface as it (no container needed).</summary>
public class OpenBaoSecretStoreTests
{
    [Fact]
    public async Task Unreachable_store_fails_closed()
    {
        // Port 1 refuses immediately: HttpClient throws HttpRequestException, not a response.
        var store = new OpenBaoSecretStore(new Uri("http://127.0.0.1:1"), "t", TimeProvider.System, 0);

        await Assert.ThrowsAsync<SecretStoreUnavailableException>(() =>
            store.ResolveAsync($"bao://secret/data/applications/{Guid.NewGuid()}/k"));
    }
}
