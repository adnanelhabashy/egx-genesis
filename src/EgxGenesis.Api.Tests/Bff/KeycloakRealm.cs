using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace EgxGenesis.Api.Tests.Bff;

/// <summary>A person as the Admin API returns them, for invite/enable assertions (#242).</summary>
public sealed record KeycloakUser(Guid Id, string Username, string Email, bool Enabled,
    IReadOnlyList<string> RequiredActions, IReadOnlyDictionary<string, string[]> Attributes);

/// <summary>
/// Imports the development realm definition under a unique test name and removes it on teardown.
/// </summary>
public sealed class KeycloakRealm
{
    // Throwaway local-development values from compose.yml.
    public const string BaseUrl = "http://127.0.0.1:8080";
    private const string AdminUsername = "admin";
    private const string AdminPassword = "admin-dev-only";

    public string RealmName { get; } = $"egx-bff-test-{Guid.NewGuid():N}";
    public const string ClientId = "bff";
    public const string ExternalClientId = "bff-external";
    public const string DirectoryClientId = "egx-directory";
    /// <summary>The dedicated redirect-URI client (#218): realm-management view-clients and
    /// manage-clients only, declared in the dev realm the fixture imports.</summary>
    public const string AdminClientId = "egx-keycloak-admin";
    public const string AdminClientSecret = "egx-keycloak-admin-dev-only";
    /// <summary>The dedicated Partner-user client (#242): realm-management view-users and
    /// manage-users only.</summary>
    public const string ManageUsersClientId = "egx-manage-users";
    public const string ManageUsersClientSecret = "egx-manage-users-dev-only";
    /// <summary>The dedicated user-status client (#245): realm-management view-users, view-realm and
    /// view-events only.</summary>
    public const string UserStatusClientId = "egx-user-status";
    public const string UserStatusClientSecret = "egx-user-status-dev-only";
    /// <summary>#89: the reserved platform-internal Service Identity client in the dev realm.</summary>
    public const string PlatformInternalClientId = "platform-internal";
    public const string PlatformInternalClientSecret = "platform-internal-dev-only";

    /// <summary>The secret <see cref="EnsureDirectoryClientAsync"/> gave the disposable
    /// realm's directory client, for a <c>ConfigurationSecretStore</c> in tests.</summary>
    public string? DirectoryClientSecret { get; private set; }
    public const string ClientSecret = "bff-dev-only-secret";
    public const string Username = "amira.hassan";
    public const string UserPassword = "amira-dev-only";
    private bool created;

    private static readonly HttpClient SharedHttp = new() { Timeout = TimeSpan.FromSeconds(30) };

    public string Authority => $"{BaseUrl}/realms/{RealmName}";

    public async Task InitializeAsync(int? accessTokenLifespanSeconds = null, bool unmanagedAttributes = true,
        Action<JsonObject>? mutate = null)
    {
        var realm = JsonNode.Parse(await File.ReadAllTextAsync("egx-genesis-realm.json"))!.AsObject();
        if (accessTokenLifespanSeconds is { } seconds)
            realm["accessTokenLifespan"] = seconds;
        mutate?.Invoke(realm);
        await ImportRealmObjectAsync(realm, unmanagedAttributes);
    }

    /// <summary>Renders a realm template by replacing <c>__KEY__</c> placeholders from <paramref name="values"/>;
    /// throws if any value contains a newline or any placeholder remains unreplaced (#222).</summary>
    public static async Task<string> RenderAsync(string templatePath, IReadOnlyDictionary<string, string> values)
    {
        var rendered = await File.ReadAllTextAsync(templatePath);
        foreach (var (key, value) in values)
        {
            if (value.Contains('\n') || value.Contains('\r'))
                throw new ArgumentException($"Template value for {key} cannot contain newlines.", nameof(values));
            var escaped = value.Replace("\\", "\\\\").Replace("\"", "\\\"");
            rendered = rendered.Replace($"__{key}__", escaped, StringComparison.Ordinal);
        }
        var unresolved = System.Text.RegularExpressions.Regex.Match(rendered, "__[A-Z0-9_]+__");
        if (unresolved.Success)
            throw new InvalidOperationException($"Unrendered realm template placeholder: {unresolved.Value}");
        return rendered;
    }

    /// <summary>Imports a pre-rendered realm definition under a fresh unique realm name (#222).</summary>
    public static async Task<KeycloakRealm> ImportAsync(string renderedRealmJson, bool unmanagedAttributes = true)
    {
        var realm = JsonNode.Parse(renderedRealmJson)?.AsObject()
            ?? throw new InvalidOperationException("Rendered realm JSON must be an object.");
        var imported = new KeycloakRealm();
        try
        {
            await imported.ImportRealmObjectAsync(realm, unmanagedAttributes);
            return imported;
        }
        catch
        {
            await imported.DeleteAsync();
            throw;
        }
    }

    private async Task ImportRealmObjectAsync(JsonObject realm, bool unmanagedAttributes)
    {
        var adminToken = await AdminTokenAsync(SharedHttp);
        realm["realm"] = RealmName;
        realm["eventsEnabled"] = true;
        realm["adminEventsEnabled"] = true;
        // Dev user ids make the local Membership seed deterministic; Keycloak ids are global,
        // so every disposable test realm must generate its own instead.
        var seededAttributes = new Dictionary<string, Dictionary<string, string[]>>(StringComparer.Ordinal);
        if (realm["users"] is JsonArray users)
        {
            foreach (var user in users.OfType<JsonObject>())
            {
                if (user["username"]?.GetValue<string>() is { } username
                    && user["attributes"] is JsonObject attributes)
                {
                    var values = attributes
                        .Where(entry => entry.Value is JsonArray)
                        .ToDictionary(entry => entry.Key,
                            entry => entry.Value!.AsArray().Select(value => value!.GetValue<string>()).ToArray(),
                            StringComparer.Ordinal);
                    if (values.Count > 0)
                        seededAttributes[username] = values;
                }
                user.Remove("id");
            }
        }

        // Flow IDs are globally unique across realms in Keycloak's database; remap any template
        // flow IDs and client binding overrides to fresh UUIDs per disposable test realm (#222).
        var flowIdMap = new Dictionary<string, string>(StringComparer.Ordinal);
        if (realm["authenticationFlows"] is JsonArray flows)
        {
            foreach (var flow in flows.OfType<JsonObject>())
            {
                if (flow["id"]?.GetValue<string>() is { Length: > 0 } oldId)
                {
                    var freshId = Guid.NewGuid().ToString("D");
                    flowIdMap[oldId] = freshId;
                    flow["id"] = freshId;
                }
            }
        }
        if (flowIdMap.Count > 0 && realm["clients"] is JsonArray clients)
        {
            foreach (var client in clients.OfType<JsonObject>())
            {
                if (client["authenticationFlowBindingOverrides"] is JsonObject overrides)
                {
                    foreach (var key in overrides.Select(kv => kv.Key).ToArray())
                    {
                        if (overrides[key]?.GetValue<string>() is { } bound && flowIdMap.TryGetValue(bound, out var freshId))
                            overrides[key] = freshId;
                    }
                }
            }
        }

        await SendAsync(SharedHttp, HttpMethod.Post, $"{BaseUrl}/admin/realms", adminToken,
            content: new StringContent(realm.ToJsonString(), Encoding.UTF8, "application/json"));
        created = true;

        // The realm needs a moment before it answers discovery; poll, don't sleep a fixed time.
        for (var attempt = 0; ; attempt++)
        {
            using var probe = await SharedHttp.GetAsync($"{Authority}/.well-known/openid-configuration");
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
        // Suites that prove the shipped profile itself opt out with unmanagedAttributes: false.
        if (!unmanagedAttributes)
            return;

        // Refresh the 60-second admin-cli token in case realm import + discovery took close to a minute.
        adminToken = await AdminTokenAsync(SharedHttp);
        using var profile = await SharedHttp.SendAsync(new HttpRequestMessage(
            HttpMethod.Get, $"{BaseUrl}/admin/realms/{RealmName}/users/profile")
        {
            Headers = { Authorization = new("Bearer", adminToken) },
        });
        profile.EnsureSuccessStatusCode();
        var profileConfig = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(
            await profile.Content.ReadAsStringAsync()) ?? [];
        profileConfig["unmanagedAttributePolicy"] = JsonSerializer.SerializeToElement("ADMIN_EDIT");
        await SendAsync(SharedHttp, HttpMethod.Put, $"{BaseUrl}/admin/realms/{RealmName}/users/profile", adminToken,
            content: JsonContent.Create(profileConfig));

        // The shipped profile declares only the default fields and partner_id, so an import
        // drops the dev realm's seeded directory attributes; put them back as the LDAP sync would.
        foreach (var (username, attributes) in seededAttributes)
        {
            using var search = await SharedHttp.SendAsync(new HttpRequestMessage(
                HttpMethod.Get,
                $"{BaseUrl}/admin/realms/{RealmName}/users?username={Uri.EscapeDataString(username)}&exact=true")
            {
                Headers = { Authorization = new("Bearer", adminToken) },
            });
            search.EnsureSuccessStatusCode();
            using var found = JsonDocument.Parse(await search.Content.ReadAsStringAsync());
            var userId = found.RootElement.EnumerateArray().Single().GetProperty("id").GetString()!;

            using var full = await SharedHttp.SendAsync(new HttpRequestMessage(
                HttpMethod.Get, $"{BaseUrl}/admin/realms/{RealmName}/users/{userId}")
            {
                Headers = { Authorization = new("Bearer", adminToken) },
            });
            full.EnsureSuccessStatusCode();
            var user = JsonNode.Parse(await full.Content.ReadAsStringAsync())!.AsObject();
            var merged = user["attributes"]?.AsObject() ?? new JsonObject();
            foreach (var (name, values) in attributes)
                merged[name] = new JsonArray([.. values.Select(value => JsonValue.Create(value))]);
            user["attributes"] = merged;
            await SendAsync(SharedHttp, HttpMethod.Put, $"{BaseUrl}/admin/realms/{RealmName}/users/{userId}",
                adminToken, content: new StringContent(user.ToJsonString(), Encoding.UTF8, "application/json"));
        }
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
    public async Task AllowOriginAsync(Uri origin, string clientName = ClientId)
    {
        using var http = new HttpClient();
        var adminToken = await AdminTokenAsync(http);

        using var search = await http.SendAsync(new HttpRequestMessage(
            HttpMethod.Get, $"{BaseUrl}/admin/realms/{RealmName}/clients?clientId={clientName}")
        {
            Headers = { Authorization = new("Bearer", adminToken) },
        });
        search.EnsureSuccessStatusCode();
        var clientId = JsonDocument.Parse(await search.Content.ReadAsStringAsync())
            .RootElement.EnumerateArray().First().GetProperty("id").GetString()
            ?? throw new InvalidOperationException($"Client {clientName} has no id.");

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

    /// <summary>The realm representation (#76): browser flow, brute-force settings and roles.</summary>
    public async Task<JsonElement> RealmAsync()
    {
        using var http = new HttpClient();
        var adminToken = await AdminTokenAsync(http);
        using var response = await http.SendAsync(new HttpRequestMessage(
            HttpMethod.Get, $"{BaseUrl}/admin/realms/{RealmName}")
        {
            Headers = { Authorization = new("Bearer", adminToken) },
        });
        response.EnsureSuccessStatusCode();
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return document.RootElement.Clone();
    }

    /// <summary>One authentication flow's executions, flattened (#76).</summary>
    public async Task<IReadOnlyList<FlowExecution>> FlowExecutionsAsync(string alias)
    {
        using var http = new HttpClient();
        var adminToken = await AdminTokenAsync(http);
        using var response = await http.SendAsync(new HttpRequestMessage(
            HttpMethod.Get,
            $"{BaseUrl}/admin/realms/{RealmName}/authentication/flows/{Uri.EscapeDataString(alias)}/executions")
        {
            Headers = { Authorization = new("Bearer", adminToken) },
        });
        response.EnsureSuccessStatusCode();
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return document.RootElement.EnumerateArray().Select(execution => new FlowExecution(
            execution.GetProperty("displayName").GetString() ?? "",
            execution.GetProperty("requirement").GetString() ?? "",
            execution.TryGetProperty("providerId", out var provider) ? provider.GetString() : null,
            execution.TryGetProperty("authenticationConfig", out var config) ? config.GetString() : null,
            execution.GetProperty("level").GetInt32())).ToList();
    }

    /// <summary>An execution's configuration, keyed by its name (for example attribute_name).</summary>
    public async Task<IReadOnlyDictionary<string, string>> ExecutionConfigAsync(string configurationId)
    {
        using var http = new HttpClient();
        var adminToken = await AdminTokenAsync(http);
        using var response = await http.SendAsync(new HttpRequestMessage(
            HttpMethod.Get, $"{BaseUrl}/admin/realms/{RealmName}/authentication/config/{configurationId}")
        {
            Headers = { Authorization = new("Bearer", adminToken) },
        });
        response.EnsureSuccessStatusCode();
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return document.RootElement.GetProperty("config").EnumerateObject()
            .ToDictionary(property => property.Name, property => property.Value.GetString() ?? "");
    }

    public readonly record struct FlowExecution(string DisplayName, string Requirement,
        string? ProviderId, string? ConfigurationId, int Level);

    /// <summary>The BFF client's redirect URIs, read through the Keycloak master admin (#218).</summary>
    public async Task<IReadOnlyList<string>> RedirectUrisAsync(string clientId = ClientId)
    {
        using var http = new HttpClient();
        var adminToken = await AdminTokenAsync(http);
        var client = await FindClientAsync(http, adminToken, clientId);
        return client["redirectUris"]?.AsArray().Select(uri => uri!.GetValue<string>()).ToArray() ?? [];
    }

    /// <summary>The BFF client's post-logout redirect URIs (the sign-out callbacks).</summary>
    public async Task<IReadOnlyList<string>> PostLogoutUrisAsync()
    {
        using var http = new HttpClient();
        var adminToken = await AdminTokenAsync(http);
        var client = await FindClientAsync(http, adminToken, ClientId);
        return (client["attributes"]?["post.logout.redirect.uris"]?.GetValue<string>() ?? "")
            .Split("##", StringSplitOptions.RemoveEmptyEntries);
    }

    /// <summary>Removes the URIs a test added, so the shared BFF client does not grow every run.</summary>
    public Task RemoveRedirectUrisAsync(params string[] uris) => RemoveClientRedirectUrisAsync(ClientId, uris);

    public async Task RemoveClientRedirectUrisAsync(string clientId, params string[] uris)
    {
        using var http = new HttpClient();
        var adminToken = await AdminTokenAsync(http);
        var client = await FindClientAsync(http, adminToken, clientId);
        var remaining = client["redirectUris"]?.AsArray()
            .Select(uri => uri!.GetValue<string>())
            .Where(uri => !uris.Contains(uri))
            .Select(uri => JsonValue.Create(uri)).ToArray() ?? [];
        client["redirectUris"] = new JsonArray(remaining);
        if (clientId == ClientId && client["attributes"] is JsonObject attributes)
        {
            var logout = (attributes["post.logout.redirect.uris"]?.GetValue<string>() ?? "")
                .Split("##", StringSplitOptions.RemoveEmptyEntries)
                .Where(uri => !uris.Select(added => added.Replace("/signin-oidc", "/signout-callback-oidc"))
                    .Contains(uri));
            attributes["post.logout.redirect.uris"] = string.Join("##", logout);
        }
        await SendAsync(http, HttpMethod.Put,
            $"{BaseUrl}/admin/realms/{RealmName}/clients/{client["id"]!.GetValue<string>()}", adminToken,
            content: new StringContent(client.ToJsonString(), Encoding.UTF8, "application/json"));
    }

    /// <summary>Creates a test-only direct-grant client for Keycloak's Account API (#480).</summary>
    public async Task<(string ClientId, string ClientSecret)> CreatePasswordGrantClientAsync()
    {
        using var http = new HttpClient();
        var adminToken = await AdminTokenAsync(http);
        var clientId = $"account-test-{Guid.NewGuid():N}"[..24];
        var secret = Guid.NewGuid().ToString("N");
        await SendAsync(http, HttpMethod.Post, $"{BaseUrl}/admin/realms/{RealmName}/clients", adminToken,
            content: JsonContent.Create(new
            {
                clientId,
                secret,
                publicClient = false,
                standardFlowEnabled = false,
                directAccessGrantsEnabled = true,
                protocol = "openid-connect",
                defaultClientScopes = new[] { "web-origins", "acr", "profile", "roles", "email", "basic" },
            }));
        return (clientId, secret);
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

    /// <summary>The generated client secret a Service Identity's Keycloak client holds (#89).</summary>
    public async Task<string> ClientSecretAsync(string clientId)
    {
        using var http = new HttpClient();
        var adminToken = await AdminTokenAsync(http);
        var client = await FindClientAsync(http, adminToken, clientId);
        using var response = await http.SendAsync(new HttpRequestMessage(
            HttpMethod.Get, $"{BaseUrl}/admin/realms/{RealmName}/clients/{client["id"]}/client-secret")
        {
            Headers = { Authorization = new("Bearer", adminToken) },
        });
        response.EnsureSuccessStatusCode();
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return document.RootElement.GetProperty("value").GetString()
            ?? throw new InvalidOperationException($"Client {clientId} has no secret.");
    }

    /// <summary>Mints a client-credentials token for a Service Identity's Keycloak client (#89).</summary>
    public async Task<string> ClientCredentialsTokenAsync(string clientId, string clientSecret)
    {
        using var http = new HttpClient();
        using var response = await http.PostAsync($"{Authority}/protocol/openid-connect/token",
            new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "client_credentials",
                ["client_id"] = clientId,
                ["client_secret"] = clientSecret,
            }));
        using var document = JsonDocument.Parse(await response.EnsureSuccessStatusCode().Content.ReadAsStringAsync());
        return document.RootElement.GetProperty("access_token").GetString()!;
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

    /// <summary>Creates a user in the disposable realm; the realm's removal deletes it too.
    /// <paramref name="name"/> is split into first and last name for the directory display name.</summary>
    public async Task<Guid> CreateUserAsync(string username, string name) =>
        await CreateUserAsync(username, name, password: null, attributes: null);

    /// <summary>Creates a user with optional password and directory attributes in the disposable realm (#222).</summary>
    public async Task<Guid> CreateUserAsync(string username, string name, string? password,
        IReadOnlyDictionary<string, string>? attributes = null, IReadOnlyList<string>? requiredActions = null)
    {
        var adminToken = await AdminTokenAsync(SharedHttp);
        var space = name.IndexOf(' ');
        var payload = new JsonObject
        {
            ["username"] = username,
            ["enabled"] = true,
            ["email"] = $"{username}@egx.test",
            ["emailVerified"] = true,
            ["firstName"] = space < 0 ? name : name[..space],
            ["lastName"] = space < 0 ? "" : name[(space + 1)..],
        };
        if (!string.IsNullOrEmpty(password))
            payload["credentials"] = new JsonArray(new JsonObject
            {
                ["type"] = "password",
                ["value"] = password,
                ["temporary"] = false,
            });
        if (attributes is { Count: > 0 })
        {
            var attrs = new JsonObject();
            foreach (var (key, value) in attributes)
                attrs[key] = new JsonArray(JsonValue.Create(value));
            payload["attributes"] = attrs;
        }
        if (requiredActions is { Count: > 0 })
            payload["requiredActions"] = new JsonArray([.. requiredActions.Select(a => JsonValue.Create(a))]);
        using var response = await SharedHttp.SendAsync(new HttpRequestMessage(
            HttpMethod.Post, $"{BaseUrl}/admin/realms/{RealmName}/users")
        {
            Headers = { Authorization = new("Bearer", adminToken) },
            Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json"),
        });
        response.EnsureSuccessStatusCode();
        var location = response.Headers.Location
            ?? throw new HttpRequestException($"Keycloak created {username} without a Location header.");
        return Guid.Parse(location.Segments[^1]);
    }

    /// <summary>Creates a realm group when absent (#222).</summary>
    public async Task EnsureGroupAsync(string name)
    {
        var adminToken = await AdminTokenAsync(SharedHttp);
        using var search = await SharedHttp.SendAsync(new HttpRequestMessage(
            HttpMethod.Get, $"{BaseUrl}/admin/realms/{RealmName}/groups?search={Uri.EscapeDataString(name)}&exact=true")
        {
            Headers = { Authorization = new("Bearer", adminToken) },
        });
        search.EnsureSuccessStatusCode();
        using var found = JsonDocument.Parse(await search.Content.ReadAsStringAsync());
        if (found.RootElement.EnumerateArray().Any(g => g.GetProperty("name").GetString() == name))
            return;
        await SendAsync(SharedHttp, HttpMethod.Post, $"{BaseUrl}/admin/realms/{RealmName}/groups", adminToken,
            content: JsonContent.Create(new { name }));
    }

    /// <summary>
    /// Creates the directory service account in the disposable realm (#166): confidential
    /// client <c>egx-directory</c> with service accounts enabled and only the
    /// <c>realm-management</c> <c>view-users</c> role. Returns the client secret so a test
    /// can hand it to the config-backed secret store.
    /// </summary>
    public async Task<string> EnsureDirectoryClientAsync()
    {
        using var http = new HttpClient();
        var adminToken = await AdminTokenAsync(http);
        var secret = Guid.NewGuid().ToString("N");
        var client = new JsonObject
        {
            ["clientId"] = DirectoryClientId,
            ["secret"] = secret,
            ["publicClient"] = false,
            ["serviceAccountsEnabled"] = true,
            ["standardFlowEnabled"] = false,
            ["implicitFlowEnabled"] = false,
            ["directAccessGrantsEnabled"] = false,
            ["protocol"] = "openid-connect",
        };
        // The dev realm import may already define the client; converge it to this realm's secret.
        using var existing = await http.SendAsync(new HttpRequestMessage(
            HttpMethod.Get, $"{BaseUrl}/admin/realms/{RealmName}/clients?clientId={DirectoryClientId}")
        {
            Headers = { Authorization = new("Bearer", adminToken) },
        });
        existing.EnsureSuccessStatusCode();
        var alreadyImported = JsonNode.Parse(await existing.Content.ReadAsStringAsync())!.AsArray().Count > 0;
        if (!alreadyImported)
            await SendAsync(http, HttpMethod.Post, $"{BaseUrl}/admin/realms/{RealmName}/clients", adminToken,
                content: new StringContent(client.ToJsonString(), Encoding.UTF8, "application/json"));

        var created = await FindClientAsync(http, adminToken, DirectoryClientId);
        if (alreadyImported)
        {
            client["id"] = created["id"]!.GetValue<string>();
            await SendAsync(http, HttpMethod.Put,
                $"{BaseUrl}/admin/realms/{RealmName}/clients/{created["id"]}", adminToken,
                content: new StringContent(client.ToJsonString(), Encoding.UTF8, "application/json"));
        }
        var realmManagement = await FindClientAsync(http, adminToken, "realm-management");
        var serviceAccount = await ServiceAccountIdAsync(http, adminToken, created["id"]!.GetValue<string>());
        var viewUsers = await ClientRoleAsync(http, adminToken,
            realmManagement["id"]!.GetValue<string>(), "view-users");
        await SendAsync(http, HttpMethod.Post,
            $"{BaseUrl}/admin/realms/{RealmName}/users/{serviceAccount}/role-mappings/clients/{realmManagement["id"]!.GetValue<string>()}",
            adminToken, content: JsonContent.Create(new[] { viewUsers }));

        // Keycloak 26.8.2 accepts an Admin API token only from a client with the built-in
        // kc-admin-api client scope (the audience check); the upgrade gives it to admin-cli
        // and the console only.
        var scope = await ClientScopeIdAsync(http, adminToken, "kc-admin-api");
        await SendAsync(http, HttpMethod.Put,
            $"{BaseUrl}/admin/realms/{RealmName}/clients/{created["id"]}/default-client-scopes/{scope}",
            adminToken);

        // Least privilege: the service account keeps only the role assigned above, not the
        // realm's end-user default roles.
        var realmRoles = await RealmRoleMappingsAsync(http, adminToken, serviceAccount);
        if (realmRoles.Length > 0)
            await SendAsync(http, HttpMethod.Delete,
                $"{BaseUrl}/admin/realms/{RealmName}/users/{serviceAccount}/role-mappings/realm",
                adminToken, content: JsonContent.Create(realmRoles));

        DirectoryClientSecret = secret;
        return secret;
    }

    /// <summary>Every realm and client role granted to the directory client's service account.</summary>
    public async Task<IReadOnlyList<string>> ServiceAccountRoleNamesAsync()
    {
        using var http = new HttpClient();
        var adminToken = await AdminTokenAsync(http);
        var client = await FindClientAsync(http, adminToken, DirectoryClientId);
        var serviceAccount = await ServiceAccountIdAsync(http, adminToken, client["id"]!.GetValue<string>());
        using var response = await http.SendAsync(new HttpRequestMessage(
            HttpMethod.Get, $"{BaseUrl}/admin/realms/{RealmName}/users/{serviceAccount}/role-mappings")
        {
            Headers = { Authorization = new("Bearer", adminToken) },
        });
        response.EnsureSuccessStatusCode();
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var names = new List<string>();
        if (document.RootElement.TryGetProperty("realmMappings", out var realmMappings))
            names.AddRange(realmMappings.EnumerateArray().Select(role => role.GetProperty("name").GetString()!));
        if (document.RootElement.TryGetProperty("clientMappings", out var clientMappings))
            foreach (var mapping in clientMappings.EnumerateObject())
                names.AddRange(mapping.Value.GetProperty("mappings").EnumerateArray()
                    .Select(role => role.GetProperty("name").GetString()!));
        return names;
    }

    private async Task<string> ServiceAccountIdAsync(HttpClient http, string adminToken, string clientId)
    {
        using var response = await http.SendAsync(new HttpRequestMessage(
            HttpMethod.Get, $"{BaseUrl}/admin/realms/{RealmName}/clients/{clientId}/service-account-user")
        {
            Headers = { Authorization = new("Bearer", adminToken) },
        });
        response.EnsureSuccessStatusCode();
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return document.RootElement.GetProperty("id").GetString()
            ?? throw new InvalidOperationException("The service account has no id.");
    }

    private async Task<JsonObject> ClientRoleAsync(HttpClient http, string adminToken, string clientId, string role)
    {
        using var response = await http.SendAsync(new HttpRequestMessage(
            HttpMethod.Get, $"{BaseUrl}/admin/realms/{RealmName}/clients/{clientId}/roles/{role}")
        {
            Headers = { Authorization = new("Bearer", adminToken) },
        });
        response.EnsureSuccessStatusCode();
        return JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsObject();
    }

    private async Task<string> ClientScopeIdAsync(HttpClient http, string adminToken, string name)
    {
        using var response = await http.SendAsync(new HttpRequestMessage(
            HttpMethod.Get, $"{BaseUrl}/admin/realms/{RealmName}/client-scopes")
        {
            Headers = { Authorization = new("Bearer", adminToken) },
        });
        response.EnsureSuccessStatusCode();
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return document.RootElement.EnumerateArray()
            .Single(scope => scope.GetProperty("name").GetString() == name)
            .GetProperty("id").GetString()
            ?? throw new InvalidOperationException($"The client scope {name} has no id.");
    }

    private async Task<JsonObject[]> RealmRoleMappingsAsync(HttpClient http, string adminToken, string userId)
    {
        using var response = await http.SendAsync(new HttpRequestMessage(
            HttpMethod.Get, $"{BaseUrl}/admin/realms/{RealmName}/users/{userId}/role-mappings/realm")
        {
            Headers = { Authorization = new("Bearer", adminToken) },
        });
        response.EnsureSuccessStatusCode();
        return JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsArray()
            .Select(role => role!.AsObject()).ToArray();
    }

    /// <summary>A person by email, with the required actions an invite sets (#242).</summary>
    public async Task<KeycloakUser?> FindUserAsync(string email)
    {
        using var http = new HttpClient();
        var adminToken = await AdminTokenAsync(http);
        using var search = await http.SendAsync(new HttpRequestMessage(
            HttpMethod.Get,
            $"{BaseUrl}/admin/realms/{RealmName}/users?email={Uri.EscapeDataString(email)}&exact=true")
        {
            Headers = { Authorization = new("Bearer", adminToken) },
        });
        search.EnsureSuccessStatusCode();
        using var found = JsonDocument.Parse(await search.Content.ReadAsStringAsync());
        if (!found.RootElement.EnumerateArray().Any())
            return null;
        var id = found.RootElement.EnumerateArray().First().GetProperty("id").GetGuid();

        using var full = await http.SendAsync(new HttpRequestMessage(
            HttpMethod.Get, $"{BaseUrl}/admin/realms/{RealmName}/users/{id}")
        {
            Headers = { Authorization = new("Bearer", adminToken) },
        });
        full.EnsureSuccessStatusCode();
        using var document = JsonDocument.Parse(await full.Content.ReadAsStringAsync());
        var user = document.RootElement;
        var attributes = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (user.TryGetProperty("attributes", out var values) && values.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in values.EnumerateObject())
                attributes[property.Name] = property.Value.EnumerateArray()
                    .Select(value => value.GetString() ?? "").ToArray();
        }
        return new KeycloakUser(id,
            user.TryGetProperty("username", out var username) ? username.GetString() ?? "" : "",
            user.TryGetProperty("email", out var address) ? address.GetString() ?? "" : "",
            !user.TryGetProperty("enabled", out var enabled) || enabled.GetBoolean(),
            user.TryGetProperty("requiredActions", out var actions)
                ? actions.EnumerateArray().Select(action => action.GetString() ?? "").ToArray()
                : [],
            attributes);
    }

    /// <summary>Sets a user's required actions through the Admin API (#480).</summary>
    public async Task SetRequiredActionsAsync(Guid userId, params string[] actions)
    {
        using var http = new HttpClient();
        var adminToken = await AdminTokenAsync(http);
        using var full = await http.SendAsync(new HttpRequestMessage(
            HttpMethod.Get, $"{BaseUrl}/admin/realms/{RealmName}/users/{userId}")
        {
            Headers = { Authorization = new("Bearer", adminToken) },
        });
        full.EnsureSuccessStatusCode();
        var user = JsonNode.Parse(await full.Content.ReadAsStringAsync())!.AsObject();
        user["requiredActions"] = new JsonArray([.. actions.Select(action => JsonValue.Create(action))]);
        await SendAsync(http, HttpMethod.Put, $"{BaseUrl}/admin/realms/{RealmName}/users/{userId}", adminToken,
            content: new StringContent(user.ToJsonString(), Encoding.UTF8, "application/json"));
    }

    /// <summary>Adds the admin-only <c>partner_id</c> user-profile declaration to a realm that
    /// was imported without it (#480), as an operator would by hand.</summary>
    public async Task DeclarePartnerIdAsync()
    {
        using var http = new HttpClient();
        var adminToken = await AdminTokenAsync(http);
        using var response = await http.SendAsync(new HttpRequestMessage(
            HttpMethod.Get, $"{BaseUrl}/admin/realms/{RealmName}/users/profile")
        {
            Headers = { Authorization = new("Bearer", adminToken) },
        });
        response.EnsureSuccessStatusCode();
        var profile = JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsObject();
        var attributes = profile["attributes"]!.AsArray();
        if (!attributes.Any(attribute => attribute?["name"]?.GetValue<string>() == "partner_id"))
        {
            attributes.Add(new JsonObject
            {
                ["name"] = "partner_id",
                ["displayName"] = "partner_id",
                ["multivalued"] = true,
                ["permissions"] = new JsonObject
                {
                    ["view"] = new JsonArray("admin"),
                    ["edit"] = new JsonArray("admin"),
                },
            });
            await SendAsync(http, HttpMethod.Put, $"{BaseUrl}/admin/realms/{RealmName}/users/profile",
                adminToken, content: new StringContent(profile.ToJsonString(), Encoding.UTF8,
                    "application/json"));
        }
    }

    /// <summary>Stands in for the invite email: sets the password and leaves only the TOTP
    /// enrolment required action, with the profile fields Keycloak requires at login (#480).</summary>
    public async Task ActivateInvitedUserAsync(Guid userId, string password,
        string firstName = "Partner", string lastName = "User")
    {
        using var http = new HttpClient();
        var adminToken = await AdminTokenAsync(http);
        using var full = await http.SendAsync(new HttpRequestMessage(
            HttpMethod.Get, $"{BaseUrl}/admin/realms/{RealmName}/users/{userId}")
        {
            Headers = { Authorization = new("Bearer", adminToken) },
        });
        full.EnsureSuccessStatusCode();
        var user = JsonNode.Parse(await full.Content.ReadAsStringAsync())!.AsObject();
        user["firstName"] = firstName;
        user["lastName"] = lastName;
        user["emailVerified"] = true;
        user["enabled"] = true;
        user["requiredActions"] = new JsonArray("CONFIGURE_TOTP");
        await SendAsync(http, HttpMethod.Put, $"{BaseUrl}/admin/realms/{RealmName}/users/{userId}",
            adminToken, content: new StringContent(user.ToJsonString(), Encoding.UTF8, "application/json"));
        await SendAsync(http, HttpMethod.Put, $"{BaseUrl}/admin/realms/{RealmName}/users/{userId}/reset-password",
            adminToken, content: JsonContent.Create(new { type = "password", value = password, temporary = false }));
    }

    /// <summary>Creates a Keycloak person with the invite's required actions, for seeding
    /// Partner users in tests that do not exercise the API's own invite (#242).</summary>
    public async Task<Guid> InviteUserAsync(string email)
    {
        using var http = new HttpClient();
        var adminToken = await AdminTokenAsync(http);
        using var response = await http.SendAsync(new HttpRequestMessage(
            HttpMethod.Post, $"{BaseUrl}/admin/realms/{RealmName}/users")
        {
            Headers = { Authorization = new("Bearer", adminToken) },
            Content = JsonContent.Create(new
            {
                username = email,
                email,
                enabled = true,
                requiredActions = new[] { "UPDATE_PASSWORD", "CONFIGURE_TOTP" },
            }),
        });
        response.EnsureSuccessStatusCode();
        return Guid.Parse((response.Headers.Location
            ?? throw new HttpRequestException($"Keycloak created {email} without a Location header."))
            .Segments[^1]);
    }

    /// <summary>Creates a user who must enrol a TOTP authenticator at the next login (#244).
    /// The realm's browser flow runs the OTP form only for users with a <c>partner_id</c>
    /// attribute (ADR-0027) and the shipped realm puts <c>amr</c> = <c>otp</c> in the ID token
    /// (#476). Keycloak 26 has no Admin API to write a TOTP secret directly, so
    /// the enrolment page issues it and <see cref="KeycloakBrowser.TryLoginWithTotpAsync"/> answers it.</summary>
    public async Task<Guid> CreateMfaUserAsync(string username, string password)
    {
        using var http = new HttpClient();
        var adminToken = await AdminTokenAsync(http);
        using var response = await http.SendAsync(new HttpRequestMessage(
            HttpMethod.Post, $"{BaseUrl}/admin/realms/{RealmName}/users")
        {
            Headers = { Authorization = new("Bearer", adminToken) },
            Content = JsonContent.Create(new
            {
                username,
                enabled = true,
                email = $"{username}@egx.test",
                firstName = username,
                lastName = "Mfa",
                attributes = new Dictionary<string, string[]>
                {
                    ["partner_id"] = ["partner-mfa"],
                },
                credentials = new[] { new { type = "password", value = password, temporary = false } },
                requiredActions = new[] { "CONFIGURE_TOTP" },
            }),
        });
        response.EnsureSuccessStatusCode();
        return Guid.Parse((response.Headers.Location
            ?? throw new HttpRequestException($"Keycloak created {username} without a Location header."))
            .Segments[^1]);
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

    public Task SetEnabledAsync(string username, bool enabled) => SetUserEnabledAsync(username, enabled);

    public Task DisableUserAsync(string username) => SetEnabledAsync(username, false);

    public Task EnableUserAsync(string username) => SetEnabledAsync(username, true);

    /// <summary>Grants one realm role to a group (#76: the directory sync maps /egx-admins to it).</summary>
    public async Task GrantGroupRealmRoleAsync(string group, string role)
    {
        using var http = new HttpClient();
        var adminToken = await AdminTokenAsync(http);
        var groupId = await GroupIdAsync(http, adminToken, group);
        using var role_ = await http.SendAsync(new HttpRequestMessage(
            HttpMethod.Get, $"{BaseUrl}/admin/realms/{RealmName}/roles/{Uri.EscapeDataString(role)}")
        {
            Headers = { Authorization = new("Bearer", adminToken) },
        });
        role_.EnsureSuccessStatusCode();
        // The endpoint takes an array of roles, never the single representation the GET returns.
        await SendAsync(http, HttpMethod.Post,
            $"{BaseUrl}/admin/realms/{RealmName}/groups/{groupId}/role-mappings/realm", adminToken,
            content: new StringContent($"[{await role_.Content.ReadAsStringAsync()}]", Encoding.UTF8,
                "application/json"));
    }

    /// <summary>The realm roles a group carries (#76: the condition matches the role, the
    /// directory sync fills the group).</summary>
    public async Task<IReadOnlyList<string>> GroupRealmRolesAsync(string group)
    {
        using var http = new HttpClient();
        var adminToken = await AdminTokenAsync(http);
        using var response = await http.SendAsync(new HttpRequestMessage(
            HttpMethod.Get, $"{BaseUrl}/admin/realms/{RealmName}/groups/{await GroupIdAsync(http, adminToken, group)}/role-mappings/realm")
        {
            Headers = { Authorization = new("Bearer", adminToken) },
        });
        response.EnsureSuccessStatusCode();
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return document.RootElement.EnumerateArray()
            .Select(entry => entry.GetProperty("name").GetString() ?? "").ToList();
    }

    /// <summary>The groups a user belongs to, by name (#76).</summary>
    public async Task<IReadOnlyList<string>> UserGroupNamesAsync(string username)
    {
        using var http = new HttpClient();
        var adminToken = await AdminTokenAsync(http);
        var userId = await GetUserIdAsync(username);
        using var response = await http.SendAsync(new HttpRequestMessage(
            HttpMethod.Get, $"{BaseUrl}/admin/realms/{RealmName}/users/{userId}/groups")
        {
            Headers = { Authorization = new("Bearer", adminToken) },
        });
        response.EnsureSuccessStatusCode();
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return document.RootElement.EnumerateArray()
            .Select(entry => entry.GetProperty("name").GetString() ?? "").ToList();
    }

    /// <summary>Adds a user to a realm group by name (#245: tests role/group hash change).</summary>
    public async Task AddUserToGroupAsync(Guid userId, string group)
    {
        using var http = new HttpClient();
        var adminToken = await AdminTokenAsync(http);
        var groupId = await GroupIdAsync(http, adminToken, group);
        await SendAsync(http, HttpMethod.Put,
            $"{BaseUrl}/admin/realms/{RealmName}/users/{userId}/groups/{groupId}", adminToken);
    }

    private async Task<string> GroupIdAsync(HttpClient http, string adminToken, string group)
    {
        using var response = await http.SendAsync(new HttpRequestMessage(
            HttpMethod.Get,
            $"{BaseUrl}/admin/realms/{RealmName}/groups?search={Uri.EscapeDataString(group)}&exact=true")
        {
            Headers = { Authorization = new("Bearer", adminToken) },
        });
        response.EnsureSuccessStatusCode();
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return document.RootElement.EnumerateArray()
            .Single(entry => entry.GetProperty("name").GetString() == group)
            .GetProperty("id").GetString()
            ?? throw new InvalidOperationException($"Group {group} has no id.");
    }

    /// <summary>Five failed password logins against a client with direct grants (#76).</summary>
    public async Task FailLoginsAsync(string username, int attempts)
    {
        using var http = new HttpClient();
        for (var attempt = 0; attempt < attempts; attempt++)
        {
            using var response = await http.PostAsync($"{Authority}/protocol/openid-connect/token",
                new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["grant_type"] = "password",
                    ["client_id"] = "elsa-studio",
                    ["client_secret"] = "elsa-studio-dev-only",
                    ["username"] = username,
                    ["password"] = $"wrong-{attempt}",
                }));
            Assert.NotEqual(HttpStatusCode.OK, response.StatusCode);
        }
    }

    /// <summary>The status of a password login, without following any HTML (#76, lockout).</summary>
    public async Task<HttpStatusCode> PasswordLoginStatusAsync(string username, string password)
    {
        using var http = new HttpClient();
        using var response = await http.PostAsync($"{Authority}/protocol/openid-connect/token",
            new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "password",
                ["client_id"] = "elsa-studio",
                ["client_secret"] = "elsa-studio-dev-only",
                ["username"] = username,
                ["password"] = password,
            }));
        return response.StatusCode;
    }

    /// <summary>Keycloak's brute-force counter and lock state for one account (#76).</summary>
    public async Task<JsonElement> BruteForceStatusAsync(string username)
    {
        using var http = new HttpClient();
        var adminToken = await AdminTokenAsync(http);
        var userId = await GetUserIdAsync(username);
        using var response = await http.SendAsync(new HttpRequestMessage(
            HttpMethod.Get, $"{BaseUrl}/admin/realms/{RealmName}/attack-detection/brute-force/users/{userId}")
        {
            Headers = { Authorization = new("Bearer", adminToken) },
        });
        response.EnsureSuccessStatusCode();
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return document.RootElement.Clone();
    }

    public async Task<bool> UserEnabledAsync(string username)
    {
        using var http = new HttpClient();
        var adminToken = await AdminTokenAsync(http);
        var userId = await GetUserIdAsync(username);
        using var response = await http.SendAsync(new HttpRequestMessage(
            HttpMethod.Get, $"{BaseUrl}/admin/realms/{RealmName}/users/{userId}")
        {
            Headers = { Authorization = new("Bearer", adminToken) },
        });
        response.EnsureSuccessStatusCode();
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return !document.RootElement.TryGetProperty("enabled", out var enabled) || enabled.GetBoolean();
    }

    /// <summary>Ends the person's Keycloak sessions, as a removal must (#242, #192).</summary>
    public async Task EndSessionsAsync(string username)
    {
        using var http = new HttpClient();
        var adminToken = await AdminTokenAsync(http);
        var userId = await GetUserIdAsync(username);
        await SendAsync(http, HttpMethod.Post, $"{BaseUrl}/admin/realms/{RealmName}/users/{userId}/logout",
            adminToken, allowNotFound: true);
    }

    public async Task SetUserEnabledAsync(Guid userId, bool enabled)
    {
        using var http = new HttpClient();
        var adminToken = await AdminTokenAsync(http);

        using var full = await http.SendAsync(new HttpRequestMessage(
            HttpMethod.Get, $"{BaseUrl}/admin/realms/{RealmName}/users/{userId}")
        {
            Headers = { Authorization = new("Bearer", adminToken) },
        });
        full.EnsureSuccessStatusCode();
        var user = JsonNode.Parse(await full.Content.ReadAsStringAsync())!.AsObject();
        user["enabled"] = enabled;
        await SendAsync(http, HttpMethod.Put, $"{BaseUrl}/admin/realms/{RealmName}/users/{userId}", adminToken,
            content: new StringContent(user.ToJsonString(), Encoding.UTF8, "application/json"));
    }

    /// <summary>Keycloak Admin API UPDATE events for one user, to prove a reconcile wrote nothing (#480).</summary>
    public async Task<int> UserUpdateEventsAsync(Guid userId)
    {
        using var http = new HttpClient();
        var adminToken = await AdminTokenAsync(http);
        var path = Uri.EscapeDataString($"users/{userId}");
        using var response = await http.SendAsync(new HttpRequestMessage(
            HttpMethod.Get,
            $"{BaseUrl}/admin/realms/{RealmName}/admin-events?operationTypes=UPDATE&resourcePath={path}")
        {
            Headers = { Authorization = new("Bearer", adminToken) },
        });
        response.EnsureSuccessStatusCode();
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return document.RootElement.GetArrayLength();
    }

    private async Task SetUserEnabledAsync(string username, bool enabled) =>
        await SetUserEnabledAsync(await GetUserIdAsync(username), enabled);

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

    internal static async Task<string> AdminTokenAsync(HttpClient http)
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
