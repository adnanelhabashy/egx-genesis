using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace EgxGenesis.Modules.Access;

/// <summary>
/// Keeps an Application's OIDC callback registered on the BFF's Keycloak client (#218):
/// creating an Application adds <c>https://{slug}.{domain}/signin-oidc</c>, renaming replaces
/// it and archiving removes it. Exact URIs only, never a wildcard (ADR-0020).
/// </summary>
public interface IKeycloakRedirects
{
    Task EnsureAsync(string slug, CancellationToken cancellationToken = default);
    Task ReplaceAsync(string oldSlug, string newSlug, CancellationToken cancellationToken = default);
    Task RemoveAsync(string slug, CancellationToken cancellationToken = default);
}

/// <summary>A Keycloak Admin API call failed; callers fail the write closed (502, #218).</summary>
public sealed class KeycloakAdminException(string message, Exception? innerException = null)
    : Exception(message, innerException);

/// <summary>
/// Keycloak Admin REST client for redirect URIs. It authenticates with the dedicated
/// least-privileged client <c>Auth:AdminClientId</c>, whose only realm-management roles are
/// <c>view-clients</c> and <c>manage-clients</c>; the BFF client gains no realm role (#218).
/// Every write is a read-modify-write of the full client representation, so other redirects
/// on the BFF client survive.
/// </summary>
public sealed class KeycloakRedirects : IKeycloakRedirects, IDisposable
{
    private readonly HttpClient http = new() { Timeout = TimeSpan.FromSeconds(10) };
    private readonly string authority;
    private readonly string adminBase;
    private readonly string clientId;
    private readonly string adminClientId;
    private readonly string adminClientSecret;
    private readonly string domain;

    public KeycloakRedirects(IConfiguration configuration)
    {
        authority = Required(configuration, "Auth:Authority").TrimEnd('/');
        // Auth:Authority is the realm URL; the Admin API sits one level above /realms/{realm}.
        var realms = authority.LastIndexOf("/realms/", StringComparison.Ordinal);
        if (realms < 0)
            throw new InvalidOperationException("Auth:Authority must end with /realms/{realm} (ADR-0014).");
        adminBase = $"{authority[..realms]}/admin/realms/{authority[(realms + "/realms/".Length)..]}";
        clientId = Required(configuration, "Auth:ClientId");
        adminClientId = Required(configuration, "Auth:AdminClientId");
        adminClientSecret = Required(configuration, "Auth:AdminClientSecret");
        domain = PublicHost(configuration);
    }

    /// <summary>The Application hosts' shared domain, with Platform:PublicPort when the hosts
    /// listen on a non-default port (dev runs on 5235).</summary>
    public static string PublicHost(IConfiguration configuration)
    {
        var domain = Required(configuration, "Platform:Domain").TrimEnd('.');
        return int.TryParse(configuration["Platform:PublicPort"], out var port) ? $"{domain}:{port}" : domain;
    }

    /// <summary>The exact callback URI. A DNS label is case-insensitive, so the slug is lower case.</summary>
    public static string RedirectUri(string slug, string domain) =>
        $"https://{slug.ToLowerInvariant()}.{domain}/signin-oidc";

    public Task EnsureAsync(string slug, CancellationToken cancellationToken = default) =>
        MutateAsync(slug, (uris, uri) =>
        {
            if (!uris.Contains(uri))
                uris.Add(uri);
        }, cancellationToken);

    public Task ReplaceAsync(string oldSlug, string newSlug, CancellationToken cancellationToken = default) =>
        MutateAsync(oldSlug, (uris, oldUri) =>
        {
            var newUri = RedirectUri(newSlug, domain);
            uris.RemoveAll(candidate => candidate == oldUri);
            if (!uris.Contains(newUri))
                uris.Add(newUri);
        }, cancellationToken);

    public Task RemoveAsync(string slug, CancellationToken cancellationToken = default) =>
        MutateAsync(slug, (uris, uri) => uris.RemoveAll(candidate => candidate == uri), cancellationToken);

    private async Task MutateAsync(string slug, Action<List<string>, string> mutate,
        CancellationToken cancellationToken)
    {
        var token = await TokenAsync(cancellationToken);
        var client = await ReadClientAsync(token, cancellationToken);
        var uris = client["redirectUris"]?.AsArray()
            .Select(uri => uri!.GetValue<string>()).ToList() ?? [];
        var before = uris.ToList();
        mutate(uris, RedirectUri(slug, domain));
        // Idempotent: an unchanged list is not written back, so a concurrent reader is not disturbed.
        if (uris.SequenceEqual(before))
            return;

        client["redirectUris"] = new JsonArray([.. uris.Select(uri => JsonValue.Create(uri))]);
        using var content = new StringContent(client.ToJsonString(), Encoding.UTF8, "application/json");
        using var response = await SendAsync(HttpMethod.Put,
            $"{adminBase}/clients/{client["id"]!.GetValue<string>()}", token, content, cancellationToken);
    }

    private async Task<JsonObject> ReadClientAsync(string token, CancellationToken cancellationToken)
    {
        try
        {
            using var search = await SendAsync(HttpMethod.Get,
                $"{adminBase}/clients?clientId={Uri.EscapeDataString(clientId)}", token, null, cancellationToken);
            using var found = JsonDocument.Parse(await search.Content.ReadAsStringAsync(cancellationToken));
            var id = found.RootElement.EnumerateArray()
                .Select(client => client.GetProperty("id").GetString())
                .FirstOrDefault();
            if (string.IsNullOrEmpty(id))
                throw new KeycloakAdminException($"The realm has no client {clientId}.");

            using var response = await SendAsync(HttpMethod.Get, $"{adminBase}/clients/{id}", token, null,
                cancellationToken);
            return JsonNode.Parse(await response.Content.ReadAsStringAsync(cancellationToken))?.AsObject()
                ?? throw new KeycloakAdminException(
                    $"Keycloak returned no representation for client {clientId}.");
        }
        catch (JsonException exception)
        {
            throw new KeycloakAdminException($"Keycloak returned an unreadable client for {clientId}.",
                exception);
        }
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
            : throw new InvalidOperationException($"{key} is required (Keycloak redirect URIs, #218).");

    public void Dispose() => http.Dispose();
}

public static class KeycloakRedirectsRegistration
{
    public static IServiceCollection AddKeycloakRedirects(
        this IServiceCollection services, IConfiguration configuration)
        => services.AddSingleton<IKeycloakRedirects>(_ => new KeycloakRedirects(configuration));
}
