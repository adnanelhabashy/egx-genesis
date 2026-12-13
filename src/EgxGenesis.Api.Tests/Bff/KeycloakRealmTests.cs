using System.Text.Json;

namespace EgxGenesis.Api.Tests.Bff;

/// <summary>
/// Issue #195: a disposable realm can outlive a killed test run. Its user IDs must leave the
/// development realm's fixed IDs available for the next import.
/// </summary>
[Collection("Postgres")]
public sealed class KeycloakRealmTests
{
    [Fact]
    public async Task Disposable_realms_can_coexist_without_using_dev_user_ids()
    {
        using var definition = JsonDocument.Parse(await File.ReadAllTextAsync("egx-genesis-realm.json"));
        // Only the directory users carry a fixed dev id; a service-account user (#218) has none,
        // because Keycloak creates it with the client.
        var users = definition.RootElement.GetProperty("users").EnumerateArray()
            .Where(user => user.TryGetProperty("id", out _))
            .ToDictionary(user => user.GetProperty("username").GetString()!, user => user.GetProperty("id").GetGuid());
        var devIds = users.Values.ToHashSet();

        var first = new KeycloakRealm();
        var second = new KeycloakRealm();
        try
        {
            await first.InitializeAsync();
            // The first realm stays present, just as it would after an interrupted run.
            await second.InitializeAsync();

            foreach (var username in users.Keys)
            {
                var firstId = await first.GetUserIdAsync(username);
                var secondId = await second.GetUserIdAsync(username);
                Assert.DoesNotContain(firstId, devIds);
                Assert.DoesNotContain(secondId, devIds);
                Assert.NotEqual(firstId, secondId);
            }
        }
        finally
        {
            await Task.WhenAll(first.DeleteAsync(), second.DeleteAsync());
        }
    }
}
