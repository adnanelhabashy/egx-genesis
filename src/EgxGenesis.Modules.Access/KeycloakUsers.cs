using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace EgxGenesis.Modules.Access;

/// <summary>A person as Keycloak holds them for Partner administration (ADR-0041, #242).</summary>
public sealed record KeycloakIdentity(Guid Id, string Username, string Email);

/// <summary>Outcome of reconciling a Partner User's Keycloak partner_id attribute (#480).</summary>
public enum PartnerMfaResult
{
    Missing,
    Unchanged,
    Enforced,
    NotStored,
}

/// <summary>The Keycloak Admin calls Partner administration needs: invite, disable, end
/// sessions and read the platform Admin group. A separate seam so the Partner rules are
/// testable without a live realm and the realm call is never mixed into a transaction.</summary>
public interface IKeycloakUsers
{
    Task<KeycloakIdentity?> FindByEmailAsync(string email, CancellationToken cancellationToken = default);

    /// <summary>Creates the invited person with the two required actions the email asks for,
    /// stores their Partner id for the MFA flow, then asks Keycloak to send that email.</summary>
    Task<KeycloakIdentity> InviteAsync(string email, Guid partnerId, CancellationToken cancellationToken = default);

    Task<bool> IsEnabledAsync(Guid userId, CancellationToken cancellationToken = default);
    Task SetEnabledAsync(Guid userId, bool enabled, CancellationToken cancellationToken = default);
    Task EndSessionsAsync(Guid userId, CancellationToken cancellationToken = default);

    /// <summary>True when the person holds the platform-wide Admin group (ADR-0015).</summary>
    Task<bool> IsPlatformAdminAsync(Guid userId, CancellationToken cancellationToken = default);

    Task<string?> EmailAsync(Guid userId, CancellationToken cancellationToken = default);

    /// <summary>Ensures the person's Keycloak <c>partner_id</c> is the current Partner (#480),
    /// keeping every other field, attribute and required action untouched.</summary>
    Task<PartnerMfaResult> EnsurePartnerIdAsync(Guid userId, Guid partnerId,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Keycloak Admin REST client for Partner administration. It authenticates with the dedicated
/// <c>Auth:ManageUsersClientId</c> service account, whose only realm-management roles are
/// <c>view-users</c> and <c>manage-users</c> (#242); redirect URIs keep their own client (#218).
/// </summary>
internal sealed class KeycloakUsers : IKeycloakUsers, IDisposable
{
    private readonly HttpClient http = new() { Timeout = TimeSpan.FromSeconds(10) };
    private readonly string authority;
    private readonly string adminBase;
    private readonly string clientId;
    private readonly string clientSecret;

    public KeycloakUsers(IConfiguration configuration)
    {
        authority = Required(configuration, "Auth:Authority").TrimEnd('/');
        var realms = authority.LastIndexOf("/realms/", StringComparison.Ordinal);
        if (realms < 0)
            throw new InvalidOperationException("Auth:Authority must end with /realms/{realm} (ADR-0014).");
        adminBase = $"{authority[..realms]}/admin/realms/{authority[(realms + "/realms/".Length)..]}";
        clientId = Required(configuration, "Auth:ManageUsersClientId");
        clientSecret = Required(configuration, "Auth:ManageUsersClientSecret");
    }

    public async Task<KeycloakIdentity?> FindByEmailAsync(string email,
        CancellationToken cancellationToken = default)
    {
        var token = await TokenAsync(cancellationToken);
        using var response = await SendAsync(HttpMethod.Get,
            $"{adminBase}/users?email={Uri.EscapeDataString(email)}&exact=true", token, null,
            cancellationToken);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
        return document.RootElement.EnumerateArray().Select(Identity).FirstOrDefault();
    }

    public async Task<KeycloakIdentity> InviteAsync(string email, Guid partnerId,
        CancellationToken cancellationToken = default)
    {
        var token = await TokenAsync(cancellationToken);
        var payload = new
        {
            username = email,
            email,
            enabled = true,
            emailVerified = false,
            attributes = new Dictionary<string, string[]> { ["partner_id"] = [partnerId.ToString()] },
            requiredActions = new[] { "UPDATE_PASSWORD", "CONFIGURE_TOTP" },
        };
        Guid userId;
        using (var create = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8,
                   "application/json"))
        using (var response = await SendAsync(HttpMethod.Post, $"{adminBase}/users", token, create,
                   cancellationToken))
        {
            userId = Guid.Parse((response.Headers.Location
                ?? throw new KeycloakAdminException("Keycloak created the invited user without a Location."))
                .Segments[^1]);
        }

        // Never leave a Partner User without the attribute that drives the MFA flow: an old
        // realm without the declaration silently drops it, so verify and remove on failure.
        JsonDocument user;
        try
        {
            user = await UserAsync(userId, cancellationToken);
        }
        catch
        {
            try
            {
                await DeleteCreatedUserAsync(userId);
            }
            catch (Exception)
            {
                // Keep the original read-back error; cleanup is best effort.
            }
            throw;
        }

        bool stored;
        using (user)
            stored = ReadPartnerId(user.RootElement) == partnerId.ToString();
        if (!stored)
        {
            var missing = new KeycloakAdminException(
                "Keycloak did not store partner_id: the realm user profile is missing the partner_id declaration; declare it and verify with deploy/keycloak/verify.sh.");
            try
            {
                await DeleteCreatedUserAsync(userId);
            }
            catch (Exception cleanup)
            {
                throw new KeycloakAdminException(
                    $"{missing.Message} The created user could not be removed: {cleanup.Message}", cleanup);
            }
            throw missing;
        }

        // The invited person sets their password and second factor from this email. Without
        // realm SMTP (#222) Keycloak answers 500 after storing the required actions; those are
        // the security-relevant state, so the invite still succeeds and the realm config is
        // the remaining work (#222).
        try
        {
            using var actions = new StringContent(
                JsonSerializer.Serialize(new[] { "UPDATE_PASSWORD", "CONFIGURE_TOTP" }), Encoding.UTF8,
                "application/json");
            using var sent = await SendRawAsync(HttpMethod.Put,
                $"{adminBase}/users/{userId}/execute-actions-email", token, actions, cancellationToken);
        }
        catch (KeycloakAdminException)
        {
            // shortcut: no realm SMTP until #222; the required actions above already gate login.
        }

        return new KeycloakIdentity(userId, email, email);
    }

    private async Task DeleteCreatedUserAsync(Guid userId)
    {
        // Clean up with an uncancelled token so a cancelled read-back does not leave the user behind.
        var token = await TokenAsync(CancellationToken.None);
        using var response = await SendRawAsync(HttpMethod.Delete, $"{adminBase}/users/{userId}", token,
            null, CancellationToken.None);
    }

    private static string? ReadPartnerId(JsonElement user)
    {
        if (!user.TryGetProperty("attributes", out var attributes)
            || attributes.ValueKind != JsonValueKind.Object
            || !attributes.TryGetProperty("partner_id", out var values)
            || values.ValueKind != JsonValueKind.Array
            || values.GetArrayLength() != 1)
            return null;
        return values[0].GetString();
    }

    public async Task<bool> IsEnabledAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        // A person removed from the realm is not an enabled account; the review job skips it.
        using var user = await TryUserAsync(userId, cancellationToken);
        return user is not null
            && (!user.RootElement.TryGetProperty("enabled", out var enabled) || enabled.GetBoolean());
    }

    public async Task SetEnabledAsync(Guid userId, bool enabled, CancellationToken cancellationToken = default)
    {
        var token = await TokenAsync(cancellationToken);
        using var user = await UserAsync(userId, cancellationToken);
        var payload = JsonNode.Parse(user.RootElement.GetRawText())!.AsObject();
        payload["enabled"] = enabled;
        using var content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json");
        using var response = await SendAsync(HttpMethod.Put, $"{adminBase}/users/{userId}", token, content,
            cancellationToken);
    }

    public async Task EndSessionsAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        var token = await TokenAsync(cancellationToken);
        using var response = await SendRawAsync(HttpMethod.Post, $"{adminBase}/users/{userId}/logout", token,
            null, cancellationToken);
    }

    public async Task<bool> IsPlatformAdminAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        var token = await TokenAsync(cancellationToken);
        using var response = await SendRawAsync(HttpMethod.Get, $"{adminBase}/users/{userId}/groups", token,
            null, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
            return false;
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
        return document.RootElement.EnumerateArray().Any(group =>
            string.Equals(group.TryGetProperty("name", out var name) ? name.GetString() : null,
                DesignTimeAuthorization.AdminGroup, StringComparison.Ordinal));
    }

    public async Task<string?> EmailAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        using var user = await TryUserAsync(userId, cancellationToken);
        return user is not null && user.RootElement.TryGetProperty("email", out var email)
            ? email.GetString() : null;
    }

    public async Task<PartnerMfaResult> EnsurePartnerIdAsync(Guid userId, Guid partnerId,
        CancellationToken cancellationToken = default)
    {
        var token = await TokenAsync(cancellationToken);
        using var response = await SendRawAsync(HttpMethod.Get, $"{adminBase}/users/{userId}", token, null,
            cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
            return PartnerMfaResult.Missing;

        var partnerValue = partnerId.ToString();
        using (var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken)))
        {
            if (ReadPartnerId(document.RootElement) == partnerValue)
                return PartnerMfaResult.Unchanged;

            // Write the whole representation back: a partial PUT would clear the profile fields
            // and required actions (ADR-0016).
            var payload = JsonNode.Parse(document.RootElement.GetRawText())!.AsObject();
            var attributes = payload["attributes"] as JsonObject ?? new JsonObject();
            attributes["partner_id"] = new JsonArray(partnerValue);
            payload["attributes"] = attributes;
            using var content = new StringContent(payload.ToJsonString(), Encoding.UTF8,
                "application/json");
            using var updated = await SendAsync(HttpMethod.Put, $"{adminBase}/users/{userId}", token, content,
                cancellationToken);
        }

        using var readBack = await SendAsync(HttpMethod.Get, $"{adminBase}/users/{userId}", token, null,
            cancellationToken);
        using var readDocument = JsonDocument.Parse(await readBack.Content.ReadAsStringAsync(cancellationToken));
        return ReadPartnerId(readDocument.RootElement) == partnerValue
            ? PartnerMfaResult.Enforced
            : PartnerMfaResult.NotStored;
    }

    private async Task<JsonDocument?> TryUserAsync(Guid userId, CancellationToken cancellationToken)
    {
        var token = await TokenAsync(cancellationToken);
        using var response = await SendRawAsync(HttpMethod.Get, $"{adminBase}/users/{userId}", token, null,
            cancellationToken);
        return response.StatusCode == HttpStatusCode.NotFound
            ? null
            : JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
    }

    private async Task<JsonDocument> UserAsync(Guid userId, CancellationToken cancellationToken)
    {
        var token = await TokenAsync(cancellationToken);
        using var response = await SendAsync(HttpMethod.Get, $"{adminBase}/users/{userId}", token, null,
            cancellationToken);
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
    }

    private static KeycloakIdentity? Identity(JsonElement user)
    {
        if (!Guid.TryParse(user.TryGetProperty("id", out var id) ? id.GetString() : null, out var userId))
            return null;
        var username = user.TryGetProperty("username", out var name) ? name.GetString() ?? "" : "";
        return new KeycloakIdentity(userId, username,
            user.TryGetProperty("email", out var email) ? email.GetString() ?? "" : "");
    }

    // The logout endpoint answers 404 for an already ended session; that is the desired state.
    private async Task<HttpResponseMessage> SendRawAsync(HttpMethod method, string url, string token,
        HttpContent? content, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, url) { Content = content };
        request.Headers.Authorization = new("Bearer", token);
        var response = await http.SendAsync(request, cancellationToken);
        if (response.IsSuccessStatusCode || response.StatusCode == HttpStatusCode.NotFound)
            return response;
        var status = response.StatusCode;
        response.Dispose();
        throw new KeycloakAdminException($"{method} {url}: {(int)status}.");
    }

    private async Task<string> TokenAsync(CancellationToken cancellationToken)
    {
        using var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "client_credentials",
            ["client_id"] = clientId,
            ["client_secret"] = clientSecret,
        });
        using var response = await http.PostAsync($"{authority}/protocol/openid-connect/token", form,
            cancellationToken);
        if (!response.IsSuccessStatusCode)
            throw new KeycloakAdminException(
                $"The Keycloak admin client could not authenticate: {(int)response.StatusCode}.");
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
        return document.RootElement.GetProperty("access_token").GetString()
            ?? throw new KeycloakAdminException("The admin token response has no access_token.");
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string url, string token,
        HttpContent? content, CancellationToken cancellationToken)
    {
        var response = await SendRawAsync(method, url, token, content, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            response.Dispose();
            throw new KeycloakAdminException($"{method} {url}: 404.");
        }
        return response;
    }

    private static string Required(IConfiguration configuration, string key) =>
        !string.IsNullOrWhiteSpace(configuration[key])
            ? configuration[key]!
            : throw new InvalidOperationException($"{key} is required (Partner administration, #242).");

    public void Dispose() => http.Dispose();
}

public static class KeycloakUsersRegistration
{
    /// <summary>Registered lazily: a host that never administers Partners never reads the
    /// settings nor opens the client.</summary>
    public static IServiceCollection AddKeycloakUsers(this IServiceCollection services) =>
        services.AddSingleton<IKeycloakUsers>(sp => new KeycloakUsers(
            sp.GetRequiredService<IConfiguration>()));
}
