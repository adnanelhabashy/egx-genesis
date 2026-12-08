using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace EgxGenesis.Api.Tests.Bff;

/// <summary>
/// Imports the development realm definition under a unique test name and removes it on teardown.
/// </summary>
public sealed class KeycloakRealm
{
    // Throwaway local-development values from compose.yml.
    private const string BaseUrl = "http://127.0.0.1:8080";
    private const string AdminUsername = "admin";
    private const string AdminPassword = "admin-dev-only";

    private string RealmName { get; } = $"egx-bff-test-{Guid.NewGuid():N}";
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
        var realm = JsonNode.Parse(await File.ReadAllTextAsync("egx-genesis-realm.json"))!.AsObject();
        realm["realm"] = RealmName;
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

    public async Task DeleteAsync()
    {
        if (!created)
            return;
        using var http = new HttpClient();
        var adminToken = await AdminTokenAsync(http);
        await SendAsync(http, HttpMethod.Delete, $"{BaseUrl}/admin/realms/{RealmName}", adminToken,
            allowNotFound: true);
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
