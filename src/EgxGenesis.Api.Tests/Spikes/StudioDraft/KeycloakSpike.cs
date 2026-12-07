using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using EgxGenesis.StudioHost;

namespace EgxGenesis.Api.Tests.Spikes.StudioDraft;

/// <summary>
/// Provisions a throwaway Keycloak realm over the Admin REST API (ADR-0014): EGX
/// design-time roles (ADR-0015), users, the confidential Elsa Studio client, the
/// platform Release service identity, and a direct-grants client used only to mint
/// user tokens for API-level negative tests. The realm is deleted on dispose.
/// </summary>
internal sealed class KeycloakSpike(string realmName) : IAsyncDisposable
{
    // Throwaway local-development values from compose.yml.
    private const string BaseUrl = "http://localhost:8080";
    private const string AdminUsername = "admin";
    private const string AdminPassword = "admin-dev-only";
    public const string UserPassword = "p2-dev-only";

    public const string StudioClientId = "elsa-studio";
    public const string ReleaseServiceClientId = "egx-release-service";
    private const string TokenMinterClientId = "egx-token-minter";
    public const string ReleaseServiceRole = "release-service";
    private const string ApiAudience = "egx-elsa-api";

    private readonly HttpClient http = new();
    private string? adminToken;

    public string RealmUrl => $"{BaseUrl}/realms/{realmName}";
    private string AdminRealmUrl => $"{BaseUrl}/admin/realms/{realmName}";


    public async Task InitializeAsync()
    {
        await AuthenticateAdminAsync();
        await SendAsync(HttpMethod.Post, $"{BaseUrl}/admin/realms", $$"""
            { "realm": "{{realmName}}", "enabled": true }
            """);

        // Anchor for the audience mappers: Keycloak drops an audience whose client
        // does not exist in the realm. The API hosts accept only this audience.
        await CreateClientAsync(new
        {
            clientId = ApiAudience,
            enabled = true,
            publicClient = false,
            secret = "not-used-dev-only",
            standardFlowEnabled = false,
            directAccessGrantsEnabled = false,
            serviceAccountsEnabled = false,
        });

        var roles = KeycloakRealmRoles.DesignRoles.Append("operator").Append(ReleaseServiceRole).ToArray();
        var roleIds = new Dictionary<string, string>();
        foreach (var role in roles)
        {
            await SendAsync(HttpMethod.Post, $"{AdminRealmUrl}/roles", $$"""{ "name": "{{role}}" }""");
            var representation = await GetJsonAsync($"{AdminRealmUrl}/roles/{role}");
            roleIds[role] = representation.RootElement.GetProperty("id").GetString()!;
        }

        foreach (var (username, role) in new[]
                 {
                     ("creator1", "creator"), ("reviewer1", "reviewer"), ("admin1", "admin"), ("operator1", "operator"),
                 })

        {
            await SendAsync(HttpMethod.Post, $"{AdminRealmUrl}/users", $$"""
                {
                  "username": "{{username}}",
                  "enabled": true,
                  "email": "{{username}}@egx-spike.example",
                  "firstName": "{{username}}",
                  "lastName": "Spike",
                  "credentials": [ { "type": "password", "value": "{{UserPassword}}", "temporary": false } ]
                }
                """);
            var userId = await FindUserIdAsync(username);
            await AssignRealmRoleAsync(userId, role, roleIds[role]);
        }

        // The platform service identity that imports and publishes Releases in the
        // production-like host (ADR-0035). It holds the publish permission.
        await CreateClientAsync(new
        {
            clientId = ReleaseServiceClientId,
            enabled = true,
            secret = "release-service-dev-only",
            publicClient = false,
            serviceAccountsEnabled = true,
            standardFlowEnabled = false,
            directAccessGrantsEnabled = false,
            protocolMappers = new[] { AudienceMapper() },
        });
        var serviceUserId = await FindUserIdAsync($"service-account-{ReleaseServiceClientId}");
        await AssignRealmRoleAsync(serviceUserId, ReleaseServiceRole, roleIds[ReleaseServiceRole]);

        // Test-only public client for minting user tokens outside the browser flow.
        await CreateClientAsync(new
        {
            clientId = TokenMinterClientId,
            enabled = true,
            publicClient = true,
            standardFlowEnabled = false,
            directAccessGrantsEnabled = true,
            protocolMappers = new[] { AudienceMapper() },
        });
    }

    /// <summary>Registers the confidential Elsa Studio client for the running host's redirect URI.</summary>
    public async Task RegisterStudioClientAsync(string studioBaseUrl, string secret) =>
        await CreateClientAsync(new
        {
            clientId = StudioClientId,
            enabled = true,
            secret,
            publicClient = false,
            standardFlowEnabled = true,
            directAccessGrantsEnabled = false,
            redirectUris = new[] { $"{studioBaseUrl}/signin-oidc" },
            webOrigins = new[] { studioBaseUrl },
            protocolMappers = new[] { AudienceMapper(), RealmRolesMapper() },
        });

    private static object AudienceMapper() => new
    {
        name = "egx-elsa-api-audience",
        protocol = "openid-connect",
        protocolMapper = "oidc-audience-mapper",
        consentRequired = false,
        config = new Dictionary<string, string>
        {
            ["included.client.audience"] = ApiAudience,
            ["access.token.claim"] = "true",
            ["id.token.claim"] = "false",
        },
    };

    /// <summary>
    /// Realm roles as flat claims on ID and access tokens: the studio host's session
    /// principal comes from the ID token, where Keycloak puts no realm roles by default.
    /// </summary>
    private static object RealmRolesMapper() => new
    {
        name = "egx-realm-roles",
        protocol = "openid-connect",
        protocolMapper = "oidc-usermodel-realm-role-mapper",
        consentRequired = false,
        config = new Dictionary<string, string>
        {
            ["claim.name"] = "realm_access.roles",
            ["jsonType.label"] = "String",
            ["multivalued"] = "true",
            ["access.token.claim"] = "true",
            ["id.token.claim"] = "true",
            ["userinfo.token.claim"] = "true",
        },
    };

    public Task<string> ReleaseServiceTokenAsync() =>
        TokenAsync(new Dictionary<string, string>
        {
            ["grant_type"] = "client_credentials",
            ["client_id"] = ReleaseServiceClientId,
            ["client_secret"] = "release-service-dev-only",
        });

    public Task<string> UserTokenAsync(string username) =>
        TokenAsync(new Dictionary<string, string>
        {
            ["grant_type"] = "password",
            ["client_id"] = TokenMinterClientId,
            ["username"] = username,
            ["password"] = UserPassword,
            ["scope"] = "openid profile",
        });

    private async Task<string> TokenAsync(Dictionary<string, string> form, string? realm = null)
    {
        var endpoint = $"{BaseUrl}/realms/{realm ?? realmName}/protocol/openid-connect/token";
        using var response = await http.PostAsync(endpoint, new FormUrlEncodedContent(form));
        var body = await response.EnsureSuccessStatusCode().Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(body);
        return document.RootElement.GetProperty("access_token").GetString()!;
    }

    private async Task AuthenticateAdminAsync() =>
        adminToken = await TokenAsync(new Dictionary<string, string>
        {
            ["grant_type"] = "password",
            ["client_id"] = "admin-cli",
            ["username"] = AdminUsername,
            ["password"] = AdminPassword,
        }, realm: "master");

    private async Task<string> CreateClientAsync(object client)
    {
        using var response = await SendAdminAsync(new HttpRequestMessage(HttpMethod.Post, $"{AdminRealmUrl}/clients")
        {
            Content = JsonContent.Create(client),
        });
        var location = response.Headers.Location!.ToString();
        return location[(location.LastIndexOf('/') + 1)..];
    }

    private async Task<string> FindUserIdAsync(string username)
    {
        using var document = await GetJsonAsync($"{AdminRealmUrl}/users?username={username}&exact=true");
        return document.RootElement.EnumerateArray().Single().GetProperty("id").GetString()!;
    }

    private async Task AssignRealmRoleAsync(string userId, string role, string roleId)
    {
        await SendAdminAsync(new HttpRequestMessage(HttpMethod.Post, $"{AdminRealmUrl}/users/{userId}/role-mappings/realm")
        {
            Content = new StringContent($$"""[ { "id": "{{roleId}}", "name": "{{role}}" } ]""", Encoding.UTF8, "application/json"),
        });
    }

    private async Task SendAsync(HttpMethod method, string url, string json) =>
        await SendAdminAsync(new HttpRequestMessage(method, url)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        });

    private async Task<HttpResponseMessage> SendAdminAsync(HttpRequestMessage request)
    {
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", adminToken);
        var response = await http.SendAsync(request);
        return await EnsureSuccessAsync(response);
    }

    private async Task<JsonDocument> GetJsonAsync(string url)
    {
        using var response = await SendAdminAsync(new HttpRequestMessage(HttpMethod.Get, url));
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync());
    }

    private static async Task<HttpResponseMessage> EnsureSuccessAsync(HttpResponseMessage response)
    {
        if (response.IsSuccessStatusCode)
            return response;

        var body = await response.Content.ReadAsStringAsync();
        throw new HttpRequestException($"Keycloak {(int)response.StatusCode} {response.RequestMessage!.RequestUri}: {body}");
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (adminToken is not null)
            {
                await SendAdminAsync(new HttpRequestMessage(HttpMethod.Delete, AdminRealmUrl));
            }
        }
        finally
        {
            http.Dispose();
        }
    }
}
