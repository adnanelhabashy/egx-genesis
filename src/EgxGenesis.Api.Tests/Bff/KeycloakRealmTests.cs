using System.Net;

namespace EgxGenesis.Api.Tests.Bff;

/// <summary>
/// Issue #195: a killed test run leaves its disposable <c>egx-bff-test-*</c> realm behind in the
/// dev Keycloak. Keycloak user ids are global, so such leftovers can break the next dev realm
/// import (duplicate key on <c>USER_ENTITY</c>). Every new realm sweeps the leftovers first.
/// In the Postgres collection so no other Keycloak fixture is running while the sweep deletes.
/// </summary>
[Collection("Postgres")]
public sealed class KeycloakRealmTests
{
    [Fact]
    public async Task A_new_realm_removes_what_an_interrupted_run_left_behind()
    {
        // Stand in for a killed test process: create the realm and never delete it.
        var abandoned = new KeycloakRealm();
        await abandoned.InitializeAsync();

        var fresh = new KeycloakRealm();
        try
        {
            await fresh.InitializeAsync();

            using var http = new HttpClient();
            using var probe = await http.GetAsync($"{abandoned.Authority}/.well-known/openid-configuration");
            Assert.Equal(HttpStatusCode.NotFound, probe.StatusCode);
        }
        finally
        {
            await fresh.DeleteAsync();
        }
    }
}
