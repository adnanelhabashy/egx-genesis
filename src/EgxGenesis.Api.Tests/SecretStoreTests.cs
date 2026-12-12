using EgxGenesis.Persistence;
using Microsoft.Extensions.Configuration;

namespace EgxGenesis.Api.Tests;

// #166: secrets are references, never values in code or configuration of the calling site.
public class SecretStoreTests
{
    [Fact]
    public async Task Secret_reference_resolves()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Secrets:directory-client-secret"] = "directory-secret",
            })
            .Build();
        var store = new ConfigurationSecretStore(configuration);

        Assert.Equal("directory-secret", await store.ResolveAsync("directory-client-secret"));

        // Fail closed and name the reference: a silent empty secret would be a 401 much later.
        var missing = await Assert.ThrowsAsync<InvalidOperationException>(() => store.ResolveAsync("not-configured"));
        Assert.Contains("not-configured", missing.Message);
    }
}
