using System.Globalization;
using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using EgxGenesis.Persistence;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace EgxGenesis.Modules.Access;

public sealed record UserStatus(bool Enabled, string ApplicationRolesHash, DateTimeOffset CheckedAt);

public sealed record KeycloakUserStatus(bool Enabled, string ApplicationRolesHash);

public interface IUserStatusCache
{
    Task<UserStatus?> GetAsync(Guid userId, CancellationToken cancellationToken = default);

    Task<UserStatus> GetOrRefreshAsync(Guid userId, CancellationToken cancellationToken = default);

    Task SetAsync(Guid userId, bool enabled, string applicationRolesHash,
        DateTimeOffset checkedAt, CancellationToken cancellationToken = default);

    Task EvictAsync(Guid userId, CancellationToken cancellationToken = default);

    Task EvictAsync(ApplicationTransaction tx, Guid userId, CancellationToken cancellationToken = default);

    Task EvictAllAsync(ApplicationTransaction tx, CancellationToken cancellationToken = default);
}

public interface IKeycloakAdmin
{
    Task<KeycloakUserStatus?> GetUserStatusAsync(Guid userId, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<Guid>> GetChangedUserIdsAsync(DateTimeOffset since, CancellationToken cancellationToken = default);
}

/// <summary>
/// Shared normalization for <c>application_roles_hash</c> (ADR-0031, #244, #245) used both at
/// Personal API Token creation (ID-token claims) and on user-status refresh (Keycloak Admin API).
/// </summary>
public static class ApplicationRolesHash
{
    public static string Compute(IEnumerable<string> groups, IEnumerable<string> realmRoles)
    {
        var entries = groups
            .Select(NormalizeGroup)
            .Concat(realmRoles.Select(NormalizeRole))
            .Where(name => name.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(name => name, StringComparer.Ordinal);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n", entries))))
            .ToLowerInvariant();
    }

    public static string FromPrincipal(ClaimsPrincipal principal) =>
        Compute(
            principal.FindAll("groups").Select(claim => claim.Value),
            RoleNames(principal));

    private static string NormalizeGroup(string group) => group.Trim().TrimStart('/');

    private static string NormalizeRole(string role)
    {
        var trimmed = role.Trim();
        // Built-in Keycloak realm roles are not emitted on the BFF ID token (fullScopeAllowed=false).
        if (trimmed.Length == 0
            || trimmed.StartsWith("default-roles-", StringComparison.Ordinal)
            || trimmed is "offline_access" or "uma_authorization")
            return "";
        return trimmed;
    }

    private static IEnumerable<string> RoleNames(ClaimsPrincipal principal)
    {
        foreach (var claim in principal.FindAll("realm_access"))
        {
            using var document = JsonDocument.Parse(claim.Value);
            if (document.RootElement.TryGetProperty("roles", out var roles)
                && roles.ValueKind == JsonValueKind.Array)
                foreach (var role in roles.EnumerateArray())
                    if (role.ValueKind == JsonValueKind.String && role.GetString() is { } name)
                        yield return name;
        }
        foreach (var claim in principal.FindAll("realm_access.roles").Concat(principal.FindAll("role")))
            yield return claim.Value;
    }
}

/// <summary>
/// Platform-side user-status cache (ADR-0031, #245): bounds Personal API Token validity to 5 minutes
/// after a Keycloak disable or role change, and fails closed when Keycloak is unreachable past the bound.
/// </summary>
internal sealed class UserStatusCache(
    Func<string> connectionString,
    IKeycloakAdmin keycloak,
    TimeProvider time,
    ILogger<UserStatusCache>? logger = null) : IUserStatusCache
{
    public static readonly TimeSpan Bound = TimeSpan.FromSeconds(300);

    private string? resolved;

    public async Task<UserStatus?> GetAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        await using var conn = new NpgsqlConnection(ConnectionString());
        await conn.OpenAsync(cancellationToken);
        await using var cmd = new NpgsqlCommand(
            """
            SELECT enabled, application_roles_hash, checked_at
            FROM access.user_status_cache
            WHERE user_id = $1
            """,
            conn);
        cmd.Parameters.AddWithValue(userId);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
            return null;
        var checkedAt = new DateTimeOffset(DateTime.SpecifyKind(reader.GetDateTime(2), DateTimeKind.Utc));
        return new UserStatus(reader.GetBoolean(0), reader.GetString(1), checkedAt);
    }

    public async Task<UserStatus> GetOrRefreshAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        var now = time.GetUtcNow();
        var cached = await GetAsync(userId, cancellationToken);
        if (cached is not null
            && cached.CheckedAt != DateTimeOffset.MinValue
            && cached.CheckedAt.Add(Bound) > now)
        {
            return cached;
        }

        KeycloakUserStatus? live;
        try
        {
            live = await keycloak.GetUserStatusAsync(userId, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger?.LogWarning(ex, "Keycloak user-status refresh failed for {UserId}; denying closed.", userId);
            return new UserStatus(false, "", now);
        }

        if (live is null)
            return new UserStatus(false, "", now);

        await SetAsync(userId, live.Enabled, live.ApplicationRolesHash, now, cancellationToken);
        return new UserStatus(live.Enabled, live.ApplicationRolesHash, now);
    }

    public async Task SetAsync(Guid userId, bool enabled, string applicationRolesHash,
        DateTimeOffset checkedAt, CancellationToken cancellationToken = default)
    {
        await using var conn = new NpgsqlConnection(ConnectionString());
        await conn.OpenAsync(cancellationToken);
        await using var cmd = new NpgsqlCommand(
            """
            INSERT INTO access.user_status_cache (user_id, enabled, application_roles_hash, checked_at)
            VALUES ($1, $2, $3, $4)
            ON CONFLICT (user_id) DO UPDATE
            SET enabled = EXCLUDED.enabled,
                application_roles_hash = EXCLUDED.application_roles_hash,
                checked_at = EXCLUDED.checked_at
            """,
            conn);
        cmd.Parameters.AddWithValue(userId);
        cmd.Parameters.AddWithValue(enabled);
        cmd.Parameters.AddWithValue(applicationRolesHash);
        cmd.Parameters.AddWithValue(checkedAt.UtcDateTime);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task EvictAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        await using var conn = new NpgsqlConnection(ConnectionString());
        await conn.OpenAsync(cancellationToken);
        await using var cmd = new NpgsqlCommand(
            "DELETE FROM access.user_status_cache WHERE user_id = $1",
            conn);
        cmd.Parameters.AddWithValue(userId);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task EvictAsync(ApplicationTransaction tx, Guid userId, CancellationToken cancellationToken = default)
    {
        tx.SetRole("egx_access");
        await using var cmd = new NpgsqlCommand(
            "DELETE FROM access.user_status_cache WHERE user_id = $1",
            tx.Connection, tx.Transaction);
        cmd.Parameters.AddWithValue(userId);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task EvictAllAsync(ApplicationTransaction tx, CancellationToken cancellationToken = default)
    {
        tx.SetRole("egx_access");
        await using var cmd = new NpgsqlCommand(
            "UPDATE access.user_status_cache SET checked_at = '-infinity'",
            tx.Connection, tx.Transaction);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    private string ConnectionString() => resolved ??= connectionString();
}

/// <summary>
/// Read-only Keycloak Admin REST client for user-status checks and admin-event polling (#245).
/// Authenticates by client credentials using <c>Keycloak:Admin*</c> settings; never logs secrets.
/// </summary>
internal sealed class KeycloakAdmin(IHttpClientFactory httpFactory, IConfiguration? configuration = null) : IKeycloakAdmin
{
    public const string HttpClientName = "KeycloakUserStatusAdmin";

    public async Task<KeycloakUserStatus?> GetUserStatusAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        var (baseUrl, realm, clientId, clientSecret) = ReadSettings();
        var http = httpFactory.CreateClient(HttpClientName);
        var token = await TokenAsync(http, baseUrl, realm, clientId, clientSecret, cancellationToken);
        var adminBase = $"{baseUrl}/admin/realms/{Uri.EscapeDataString(realm)}";

        using var userResponse = await SendAsync(http, HttpMethod.Get, $"{adminBase}/users/{userId}", token,
            allowNotFound: true, cancellationToken);
        if (userResponse.StatusCode == HttpStatusCode.NotFound)
            return null;

        using var userDoc = JsonDocument.Parse(await userResponse.Content.ReadAsStringAsync(cancellationToken));
        var enabled = userDoc.RootElement.TryGetProperty("enabled", out var enabledEl)
            && enabledEl.ValueKind == JsonValueKind.True;
        if (!enabled)
            return new KeycloakUserStatus(false, "");

        var groups = await ReadStringListAsync(http, $"{adminBase}/users/{userId}/groups", token,
            entry => entry.TryGetProperty("path", out var path) && path.ValueKind == JsonValueKind.String
                ? path.GetString()
                : entry.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String
                    ? name.GetString()
                    : null,
            cancellationToken);

        var roles = await ReadStringListAsync(http, $"{adminBase}/users/{userId}/role-mappings/realm", token,
            entry => entry.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String
                ? name.GetString()
                : null,
            cancellationToken);

        return new KeycloakUserStatus(true, ApplicationRolesHash.Compute(groups, roles));
    }

    public async Task<IReadOnlyList<Guid>> GetChangedUserIdsAsync(DateTimeOffset since,
        CancellationToken cancellationToken = default)
    {
        var (baseUrl, realm, clientId, clientSecret) = ReadSettings();
        var http = httpFactory.CreateClient(HttpClientName);
        var token = await TokenAsync(http, baseUrl, realm, clientId, clientSecret, cancellationToken);
        var sinceMs = since.ToUnixTimeMilliseconds();
        var url = $"{baseUrl}/admin/realms/{Uri.EscapeDataString(realm)}/admin-events"
            + $"?dateFrom={sinceMs.ToString(CultureInfo.InvariantCulture)}&max=100";

        using var response = await SendAsync(http, HttpMethod.Get, url, token,
            allowNotFound: false, cancellationToken);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));

        var userIds = new HashSet<Guid>();
        foreach (var item in document.RootElement.EnumerateArray())
        {
            if (item.TryGetProperty("time", out var timeEl)
                && timeEl.ValueKind == JsonValueKind.Number
                && timeEl.TryGetInt64(out var eventMs)
                && eventMs < sinceMs)
            {
                continue;
            }
            if (item.TryGetProperty("resourcePath", out var pathEl)
                && pathEl.ValueKind == JsonValueKind.String
                && TryParseUserId(pathEl.GetString(), out var userId))
            {
                userIds.Add(userId);
            }
        }
        return userIds.ToArray();
    }

    internal static bool TryParseUserId(string? resourcePath, out Guid userId)
    {
        userId = Guid.Empty;
        if (string.IsNullOrEmpty(resourcePath) || !resourcePath.StartsWith("users/", StringComparison.Ordinal))
            return false;
        var rest = resourcePath.AsSpan("users/".Length);
        var slash = rest.IndexOf('/');
        var segment = slash < 0 ? rest : rest[..slash];
        return Guid.TryParse(segment, out userId);
    }

    private async Task<List<string>> ReadStringListAsync(HttpClient http, string url, string token,
        Func<JsonElement, string?> selector, CancellationToken cancellationToken)
    {
        using var response = await SendAsync(http, HttpMethod.Get, url, token,
            allowNotFound: false, cancellationToken);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
        var values = new List<string>();
        foreach (var entry in doc.RootElement.EnumerateArray())
            if (selector(entry) is { Length: > 0 } value)
                values.Add(value);
        return values;
    }

    private static async Task<string> TokenAsync(HttpClient http, string baseUrl, string realm,
        string clientId, string clientSecret, CancellationToken cancellationToken)
    {
        using var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "client_credentials",
            ["client_id"] = clientId,
            ["client_secret"] = clientSecret,
        });
        using var response = await http.PostAsync(
            $"{baseUrl}/realms/{Uri.EscapeDataString(realm)}/protocol/openid-connect/token",
            form, cancellationToken);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"Keycloak admin token request failed: {(int)response.StatusCode}.");
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
        return doc.RootElement.GetProperty("access_token").GetString()
            ?? throw new HttpRequestException("Keycloak admin token response had no access_token.");
    }

    private static async Task<HttpResponseMessage> SendAsync(HttpClient http, HttpMethod method, string url,
        string token, bool allowNotFound, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, url);
        request.Headers.Authorization = new("Bearer", token);
        var response = await http.SendAsync(request, cancellationToken);
        if (response.IsSuccessStatusCode || (allowNotFound && response.StatusCode == HttpStatusCode.NotFound))
            return response;
        var status = (int)response.StatusCode;
        response.Dispose();
        throw new HttpRequestException($"Keycloak admin request {method} {url} failed: {status}.");
    }

    private (string BaseUrl, string Realm, string ClientId, string ClientSecret) ReadSettings()
    {
        var baseUrl = Required("Keycloak:AdminBaseUrl").TrimEnd('/');
        var realm = Required("Keycloak:AdminRealm");
        var clientId = Required("Keycloak:AdminClientId");
        var clientSecret = Required("Keycloak:AdminClientSecret");
        return (baseUrl, realm, clientId, clientSecret);
    }

    private string Required(string key) =>
        !string.IsNullOrWhiteSpace(configuration?[key])
            ? configuration![key]!
            : throw new InvalidOperationException($"{key} is required (User status cache, #245).");
}
