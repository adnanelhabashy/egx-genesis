using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace EgxGenesis.Modules.Access;

/// <summary>Provisions a Service Identity's Keycloak confidential client (#89): service
/// accounts enabled, no browser or password flow, and an audience mapper for the platform
/// Runtime audience. A client that already exists is converged, never duplicated.</summary>
public interface IKeycloakServiceClients
{
    Task EnsureAsync(string clientId, CancellationToken cancellationToken = default);
}

internal sealed class KeycloakServiceClients : IKeycloakServiceClients, IDisposable
{
    private readonly HttpClient http = new() { Timeout = TimeSpan.FromSeconds(10) };
    private readonly string authority;
    private readonly string adminBase;
    private readonly string adminClientId;
    private readonly string adminClientSecret;

    public KeycloakServiceClients(IConfiguration configuration)
    {
        authority = Required(configuration, "Auth:Authority").TrimEnd('/');
        var realms = authority.LastIndexOf("/realms/", StringComparison.Ordinal);
        if (realms < 0)
            throw new InvalidOperationException("Auth:Authority must end with /realms/{realm} (ADR-0014).");
        adminBase = $"{authority[..realms]}/admin/realms/{authority[(realms + "/realms/".Length)..]}";
        adminClientId = Required(configuration, "Auth:AdminClientId");
        adminClientSecret = Required(configuration, "Auth:AdminClientSecret");
    }

    public async Task EnsureAsync(string clientId, CancellationToken cancellationToken = default)
    {
        var token = await TokenAsync(cancellationToken);
        JsonObject? existing = null;
        using (var search = await SendAsync(HttpMethod.Get,
            $"{adminBase}/clients?clientId={Uri.EscapeDataString(clientId)}", token, null, cancellationToken))
        using (var found = JsonDocument.Parse(await search.Content.ReadAsStringAsync(cancellationToken)))
        {
            var id = found.RootElement.EnumerateArray()
                .Select(client => client.GetProperty("id").GetString()).FirstOrDefault();
            if (!string.IsNullOrEmpty(id))
            {
                using var response = await SendAsync(HttpMethod.Get, $"{adminBase}/clients/{id}", token, null,
                    cancellationToken);
                existing = JsonNode.Parse(await response.Content.ReadAsStringAsync(cancellationToken))?.AsObject();
            }
        }

        var representation = existing ?? new JsonObject
        {
            ["clientId"] = clientId,
            ["secret"] = Guid.NewGuid().ToString("N"),
            ["protocol"] = "openid-connect",
        };
        representation["publicClient"] = false;
        representation["serviceAccountsEnabled"] = true;
        representation["standardFlowEnabled"] = false;
        representation["implicitFlowEnabled"] = false;
        representation["directAccessGrantsEnabled"] = false;
        representation["fullScopeAllowed"] = false;
        // The realm's egx-api scope carries the Runtime audience, and profile/email supply
        // the service account's preferred_username; assigning scopes needs only manage-clients.
        representation["defaultClientScopes"] = new JsonArray("egx-api", "profile", "email");

        using var content = new StringContent(representation.ToJsonString(), Encoding.UTF8, "application/json");
        await SendAsync(existing is null ? HttpMethod.Post : HttpMethod.Put,
            existing is null ? $"{adminBase}/clients" : $"{adminBase}/clients/{existing["id"]}", token,
            content, cancellationToken);
    }

    private async Task<string> TokenAsync(CancellationToken cancellationToken)
    {
        using var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "client_credentials",
            ["client_id"] = adminClientId,
            ["client_secret"] = adminClientSecret,
        });
        try
        {
            using var response = await http.PostAsync($"{authority}/protocol/openid-connect/token", form,
                cancellationToken);
            if (!response.IsSuccessStatusCode)
                throw new KeycloakAdminException(
                    $"The admin client could not authenticate: {(int)response.StatusCode}.");
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
            return document.RootElement.GetProperty("access_token").GetString()
                ?? throw new KeycloakAdminException("The admin token response has no access_token.");
        }
        catch (Exception exception) when (exception is HttpRequestException or JsonException
            || (exception is TaskCanceledException && !cancellationToken.IsCancellationRequested))
        {
            throw new KeycloakAdminException("The Keycloak admin token request failed.", exception);
        }
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string url, string token,
        HttpContent? content, CancellationToken cancellationToken)
    {
        try
        {
            using var request = new HttpRequestMessage(method, url) { Content = content };
            request.Headers.Authorization = new("Bearer", token);
            var response = await http.SendAsync(request, cancellationToken);
            if (response.IsSuccessStatusCode)
                return response;
            var status = response.StatusCode;
            response.Dispose();
            throw new KeycloakAdminException($"{method} {url}: {(int)status}.");
        }
        catch (Exception exception) when (exception is HttpRequestException
            || (exception is TaskCanceledException && !cancellationToken.IsCancellationRequested))
        {
            throw new KeycloakAdminException($"{method} {url} failed.", exception);
        }
    }

    private static string Required(IConfiguration configuration, string key) =>
        !string.IsNullOrWhiteSpace(configuration[key])
            ? configuration[key]!
            : throw new InvalidOperationException($"{key} is required (Service Identity provisioning, #89).");

    public void Dispose() => http.Dispose();
}

public static class KeycloakServiceClientsRegistration
{
    public static IServiceCollection AddKeycloakServiceClients(this IServiceCollection services) =>
        services.AddSingleton<IKeycloakServiceClients>(sp =>
            new KeycloakServiceClients(sp.GetRequiredService<IConfiguration>()));
}
