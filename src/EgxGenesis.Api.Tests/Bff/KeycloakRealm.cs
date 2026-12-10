using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace EgxGenesis.Api.Tests.Bff;

/// <summary>
/// Imports the development realm definition under a unique test name, clearing what a killed
/// test run left behind, and removes its own realm on teardown.
/// </summary>
public sealed class KeycloakRealm
{
    // Throwaway local-development values from compose.yml.
    private const string BaseUrl = "http://127.0.0.1:8080";
    private const string AdminUsername = "admin";
    private const string AdminPassword = "admin-dev-only";
    private const string RealmPrefix = "egx-bff-test-";

    private string RealmName { get; } = $"{RealmPrefix}{Guid.NewGuid():N}";
    public const string ClientId = "bff";
    public const string ClientSecret = "bff-dev-only-secret";
    public const string Username = "amira.hassan";
    public const string UserPassword = "amira-dev-only";
    private bool created;

    public string Authority => $"{BaseUrl}/realms/{RealmName}";

    public async Task InitializeAsync()
    {
        using var http = new HttpClient();

        var adminToken = await AdminTokenAsync(http);
        await DeleteStaleRealmsAsync(http, adminToken);
        var realm = JsonNode.Parse(await File.ReadAllTextAsync("egx-genesis-realm.json"))!.AsObject();
        realm["realm"] = RealmName;
        // Dev user ids make the local Membership seed deterministic; Keycloak ids are global,
        // so every disposable test realm must generate its own instead.
        foreach (var user in realm["users"]!.AsArray())
            user!.AsObject().Remove("id");
        await SendAsync(http, HttpMethod.Post, $"{BaseUrl}/admin/realms", adminToken,
            content: new StringContent(realm.ToJsonString(), Encoding.UTF8, "application/json"));
        created = true;

        // The realm needs a moment before it answers discovery; poll, don't sleep a fixed time.
        for (var attempt = 0; ; attempt++)
        {
            using var probe = await http.GetAsync($"{Authority}/.well-known/openid-configuration");
            if (probe.IsSuccessStatusCode)
                break;
            if (attempt >= 30)
                throw new HttpRequestException($"Realm {RealmName} did not become ready: {(int)probe.StatusCode}");
            await Task.Delay(TimeSpan.FromMilliseconds(200));
        }

        // Directory attributes (department, manager) are not part of Keycloak's declarative
        // user profile — in production the AD/LDAP federation writes them — so allow admins
        // (and this fixture, standing in for the sync) to set unmanaged attributes (ADR-0016).
        // The profile resource is replaced wholesale, so read it, set the policy, write it back.
        using var profile = await http.SendAsync(new HttpRequestMessage(
            HttpMethod.Get, $"{BaseUrl}/admin/realms/{RealmName}/users/profile")
        {
            Headers = { Authorization = new("Bearer", adminToken) },
        });
        profile.EnsureSuccessStatusCode();
        var profileConfig = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(
            await profile.Content.ReadAsStringAsync()) ?? [];
        profileConfig["unmanagedAttributePolicy"] = JsonSerializer.SerializeToElement("ADMIN_EDIT");
        await SendAsync(http, HttpMethod.Put, $"{BaseUrl}/admin/realms/{RealmName}/users/profile", adminToken,
            content: JsonContent.Create(profileConfig));
    }

    /// <summary>
    /// Updates a user's directory attributes, standing in for the AD sync (ADR-0016). The whole
    /// representation is written back: a partial PUT would clear the profile fields and make
    /// Keycloak demand a VERIFY_PROFILE required action at the next login.
    /// </summary>
    public async Task SetUserAttributesAsync(string username, IReadOnlyDictionary<string, string> attributes)
    {
        using var http = new HttpClient();
        var adminToken = await AdminTokenAsync(http);

        using var search = await http.SendAsync(new HttpRequestMessage(
            HttpMethod.Get,
            $"{BaseUrl}/admin/realms/{RealmName}/users?username={Uri.EscapeDataString(username)}&exact=true")
        {
            Headers = { Authorization = new("Bearer", adminToken) },
        });
        search.EnsureSuccessStatusCode();
        using var searchDocument = JsonDocument.Parse(await search.Content.ReadAsStringAsync());
        var userId = searchDocument.RootElement.EnumerateArray().First().GetProperty("id").GetString()
            ?? throw new InvalidOperationException($"User {username} has no id.");

        // The search endpoint omits attributes; the user's own resource carries them.
        using var full = await http.SendAsync(new HttpRequestMessage(
            HttpMethod.Get, $"{BaseUrl}/admin/realms/{RealmName}/users/{userId}")
        {
            Headers = { Authorization = new("Bearer", adminToken) },
        });
        full.EnsureSuccessStatusCode();
        using var document = JsonDocument.Parse(await full.Content.ReadAsStringAsync());
        var user = document.RootElement;

        // Merge into the existing attributes (values are string arrays in Keycloak; the GET
        // omits the field entirely when it has nothing to report).
        var updated = user.TryGetProperty("attributes", out var existing)
            ? JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(existing.GetRawText()) ?? []
            : [];
        foreach (var (name, value) in attributes)
            updated[name] = JsonSerializer.SerializeToElement(new[] { value });

        var payload = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(user.GetRawText()) ?? [];
        payload["attributes"] = JsonSerializer.SerializeToElement(updated);
        await SendAsync(http, HttpMethod.Put, $"{BaseUrl}/admin/realms/{RealmName}/users/{userId}", adminToken,
            content: JsonContent.Create(payload));
    }

    /// <summary>
    /// Registers an Application subdomain's OIDC callback on the test realm's BFF client. The
    /// dev realm lists only the seeded Applications (hr, procurement); a test that logs in on
    /// a freshly created Application adds its own, as per-Application clients will (#76).
    /// </summary>
    public async Task AllowOriginAsync(Uri origin)
    {
        using var http = new HttpClient();
        var adminToken = await AdminTokenAsync(http);

        using var search = await http.SendAsync(new HttpRequestMessage(
            HttpMethod.Get, $"{BaseUrl}/admin/realms/{RealmName}/clients?clientId={ClientId}")
        {
            Headers = { Authorization = new("Bearer", adminToken) },
        });
        search.EnsureSuccessStatusCode();
        var clientId = JsonDocument.Parse(await search.Content.ReadAsStringAsync())
            .RootElement.EnumerateArray().First().GetProperty("id").GetString()
            ?? throw new InvalidOperationException($"Client {ClientId} has no id.");

        using var found = await http.SendAsync(new HttpRequestMessage(
            HttpMethod.Get, $"{BaseUrl}/admin/realms/{RealmName}/clients/{clientId}")
        {
            Headers = { Authorization = new("Bearer", adminToken) },
        });
        found.EnsureSuccessStatusCode();
        var client = JsonNode.Parse(await found.Content.ReadAsStringAsync())!.AsObject();
        var redirects = client["redirectUris"]?.AsArray().Select(uri => uri!.GetValue<string>()).ToList() ?? [];
        redirects.Add(new Uri(origin, "/signin-oidc").ToString());
        client["redirectUris"] = new JsonArray([.. redirects.Select(uri => JsonValue.Create(uri))]);

        await SendAsync(http, HttpMethod.Put,
            $"{BaseUrl}/admin/realms/{RealmName}/clients/{clientId}", adminToken,
            content: new StringContent(client.ToJsonString(), Encoding.UTF8, "application/json"));
    }

    public async Task ConfigureStudioClientAsync(IReadOnlyCollection<Uri> origins)
    {
        using var http = new HttpClient();
        var adminToken = await AdminTokenAsync(http);
        var client = await FindClientAsync(http, adminToken, "elsa-studio");
        client["redirectUris"] = new JsonArray([.. origins.Select(origin =>
            JsonValue.Create(new Uri(origin, "/signin-oidc").ToString()))]);
        client["directAccessGrantsEnabled"] = true; // test-only token minting; the dev client keeps this off
        await SendAsync(http, HttpMethod.Put,
            $"{BaseUrl}/admin/realms/{RealmName}/clients/{client["id"]!.GetValue<string>()}", adminToken,
            content: new StringContent(client.ToJsonString(), Encoding.UTF8, "application/json"));
    }

    public async Task<string> UserTokenAsync(string username, string password, string clientId, string clientSecret)
    {
        using var http = new HttpClient();
        using var response = await http.PostAsync($"{Authority}/protocol/openid-connect/token",
            new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "password",
                ["client_id"] = clientId,
                ["client_secret"] = clientSecret,
                ["username"] = username,
                ["password"] = password,
                ["scope"] = "openid profile",
            }));
        using var document = JsonDocument.Parse(await response.EnsureSuccessStatusCode().Content.ReadAsStringAsync());
        return document.RootElement.GetProperty("access_token").GetString()!;
    }

    public async Task<Guid> GetUserIdAsync(string username)
    {
        using var http = new HttpClient();
        var adminToken = await AdminTokenAsync(http);
        using var search = await http.SendAsync(new HttpRequestMessage(
            HttpMethod.Get, $"{BaseUrl}/admin/realms/{RealmName}/users?username={Uri.EscapeDataString(username)}&exact=true")
        {
            Headers = { Authorization = new("Bearer", adminToken) },
        });
        search.EnsureSuccessStatusCode();
        using var document = JsonDocument.Parse(await search.Content.ReadAsStringAsync());
        return document.RootElement.EnumerateArray().Single().GetProperty("id").GetGuid();
    }

    private async Task<JsonObject> FindClientAsync(HttpClient http, string adminToken, string clientId)
    {
        using var search = await http.SendAsync(new HttpRequestMessage(
            HttpMethod.Get, $"{BaseUrl}/admin/realms/{RealmName}/clients?clientId={clientId}")
        {
            Headers = { Authorization = new("Bearer", adminToken) },
        });
        search.EnsureSuccessStatusCode();
        using var found = JsonDocument.Parse(await search.Content.ReadAsStringAsync());
        var id = found.RootElement.EnumerateArray().First().GetProperty("id").GetString()
            ?? throw new InvalidOperationException($"Client {clientId} has no id.");

        using var response = await http.SendAsync(new HttpRequestMessage(
            HttpMethod.Get, $"{BaseUrl}/admin/realms/{RealmName}/clients/{id}")
        {
            Headers = { Authorization = new("Bearer", adminToken) },
        });
        response.EnsureSuccessStatusCode();
        return JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsObject();
    }

    public async Task DeleteAsync()
    {
        if (!created)
            return;
        using var http = new HttpClient();
        var adminToken = await AdminTokenAsync(http);
        await SendAsync(http, HttpMethod.Delete, $"{BaseUrl}/admin/realms/{RealmName}", adminToken,
            allowNotFound: true);
    }

    /// <summary>
    /// Deletes every <c>egx-bff-test-*</c> realm already present. Teardown handles a run that
    /// finishes; a run killed mid-way leaves its realm, and Keycloak ids are global, so stale
    /// copies can make the dev realm import fail at Keycloak's next start (issue #195).
    /// </summary>
    private static async Task DeleteStaleRealmsAsync(HttpClient http, string adminToken)
    {
        using var response = await http.SendAsync(new HttpRequestMessage(
            HttpMethod.Get, $"{BaseUrl}/admin/realms")
        {
            Headers = { Authorization = new("Bearer", adminToken) },
        });
        response.EnsureSuccessStatusCode();
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        foreach (var realm in document.RootElement.EnumerateArray())
        {
            var name = realm.GetProperty("realm").GetString();
            if (name is null || !name.StartsWith(RealmPrefix, StringComparison.Ordinal))
                continue;
            await SendAsync(http, HttpMethod.Delete, $"{BaseUrl}/admin/realms/{Uri.EscapeDataString(name)}",
                adminToken, allowNotFound: true);
        }
    }

    private static async Task<string> AdminTokenAsync(HttpClient http)
    {
        using var response = await http.PostAsync($"{BaseUrl}/realms/master/protocol/openid-connect/token",
            new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "password",
                ["client_id"] = "admin-cli",
                ["username"] = AdminUsername,
                ["password"] = AdminPassword,
            }));
        var body = await response.EnsureSuccessStatusCode().Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(body);
        return document.RootElement.GetProperty("access_token").GetString()
            ?? throw new InvalidOperationException("Keycloak admin token missing.");
    }

    private static async Task SendAsync(HttpClient http, HttpMethod method, string url, string bearer,
        HttpContent? content = null, bool allowNotFound = false)
    {
        using var response = await http.SendAsync(new HttpRequestMessage(method, url)
        {
            Headers = { Authorization = new("Bearer", bearer) },
            Content = content,
        });
        if (response.IsSuccessStatusCode || (allowNotFound && response.StatusCode == HttpStatusCode.NotFound))
            return;
        var body = await response.Content.ReadAsStringAsync();
        throw new HttpRequestException($"{method} {url}: {(int)response.StatusCode} {body}");
    }
}
