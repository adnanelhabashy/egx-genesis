using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace EgxGenesis.Modules.Access;

/// <summary>
/// Keeps an Application's OIDC callback registered on the BFF's Keycloak client (#218), and on
/// the Elsa Studio client when <c>Auth:ElsaStudioClientId</c> is set (#363): creating an
/// Application adds <c>https://{slug}.{domain}/signin-oidc</c>, renaming replaces it and
/// archiving removes it. Exact URIs only, never a wildcard (ADR-0020).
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
    private const string LogoutAttribute = "post.logout.redirect.uris";
    // The Elsa Studio host answers on every Application subdomain too, behind its own Keycloak
    // client and port (#358, #363); without its callback registered the designer login fails.
    private readonly string? elsaClientId;
    private readonly string? elsaDomain;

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
        // #363: only dev and test run Elsa Studio; production leaves Auth:ElsaStudioClientId unset.
        elsaDomain = ElsaStudioHost(configuration);
        if (elsaDomain is not null)
            elsaClientId = configuration["Auth:ElsaStudioClientId"];
    }

    /// <summary>Elsa Studio's host suffix (<c>{domain}:{ElsaStudioPort}</c>), or null when the
    /// Elsa Studio client is not configured (production, ADR-0035).</summary>
    public static string? ElsaStudioHost(IConfiguration configuration) =>
        !string.IsNullOrWhiteSpace(configuration["Auth:ElsaStudioClientId"])
        && int.TryParse(configuration["Platform:ElsaStudioPort"], out var port)
            ? $"{Required(configuration, "Platform:Domain").TrimEnd('.')}:{port}"
            : null;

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
        MutateAsync((uris, uriFor) =>
        {
            var uri = uriFor(slug);
            if (!uris.Contains(uri))
                uris.Add(uri);
        }, cancellationToken);

    public Task ReplaceAsync(string oldSlug, string newSlug, CancellationToken cancellationToken = default) =>
        MutateAsync((uris, uriFor) =>
        {
            var oldUri = uriFor(oldSlug);
            var newUri = uriFor(newSlug);
            uris.RemoveAll(candidate => candidate == oldUri);
            if (!uris.Contains(newUri))
                uris.Add(newUri);
        }, cancellationToken);

    public Task RemoveAsync(string slug, CancellationToken cancellationToken = default) =>
        MutateAsync((uris, uriFor) =>
        {
            var uri = uriFor(slug);
            uris.RemoveAll(candidate => candidate == uri);
        }, cancellationToken);

    private async Task MutateAsync(Action<List<string>, Func<string, string>> mutate,
        CancellationToken cancellationToken)
    {
        var token = await TokenAsync(cancellationToken);
        var bffBefore = await MutateClientAsync(token, clientId, mutate, domain, cancellationToken);
        if (elsaClientId is null || elsaDomain is null)
            return;
        try
        {
            await MutateClientAsync(token, elsaClientId, mutate, elsaDomain, cancellationToken);
        }
        catch (KeycloakAdminException) when (bffBefore is not null)
        {
            // No half state: the two clients never disagree, so undo the BFF change before the 502.
            await PutClientAsync(token, bffBefore, CancellationToken.None);
            throw;
        }
    }

    /// <summary>Applies the change to one client; returns its representation before the write,
    /// or null when nothing changed.</summary>
    private async Task<JsonObject?> MutateClientAsync(string token, string targetClientId,
        Action<List<string>, Func<string, string>> mutate, string targetDomain,
        CancellationToken cancellationToken)
    {
        var client = await ReadClientAsync(token, targetClientId, cancellationToken);
        var original = client.DeepClone().AsObject();
        var uris = client["redirectUris"]?.AsArray()
            .Select(uri => uri!.GetValue<string>()).ToList() ?? [];
        var before = uris.ToList();
        mutate(uris, slug => RedirectUri(slug, targetDomain));

        // The BFF client also lists the sign-out callbacks (a '##'-separated attribute); without
        // the Application's own, Keycloak answers "Invalid redirect uri" when the user signs out.
        var logoutChanged = false;
        if (targetClientId == clientId)
        {
            var attributes = client["attributes"]?.AsObject() ?? [];
            var logout = (attributes[LogoutAttribute]?.GetValue<string>() ?? "")
                .Split("##", StringSplitOptions.RemoveEmptyEntries).ToList();
            var logoutBefore = logout.ToList();
            mutate(logout, slug => RedirectUri(slug, targetDomain)
                .Replace("/signin-oidc", "/signout-callback-oidc", StringComparison.Ordinal));
            if (!logout.SequenceEqual(logoutBefore))
            {
                attributes[LogoutAttribute] = string.Join("##", logout);
                client["attributes"] = attributes;
                logoutChanged = true;
            }
        }

        // Idempotent: an unchanged list is not written back, so a concurrent reader is not disturbed.
        if (uris.SequenceEqual(before) && !logoutChanged)
            return null;

        client["redirectUris"] = new JsonArray([.. uris.Select(uri => JsonValue.Create(uri))]);
        await PutClientAsync(token, client, cancellationToken);
        return original;
    }

    private async Task PutClientAsync(string token, JsonObject client, CancellationToken cancellationToken)
    {
        using var content = new StringContent(client.ToJsonString(), Encoding.UTF8, "application/json");
        using var response = await SendAsync(HttpMethod.Put,
            $"{adminBase}/clients/{client["id"]!.GetValue<string>()}", token, content, cancellationToken);
    }

    private async Task<JsonObject> ReadClientAsync(string token, string clientId, CancellationToken cancellationToken)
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
