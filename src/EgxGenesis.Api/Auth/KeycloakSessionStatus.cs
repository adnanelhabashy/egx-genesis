using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace EgxGenesis.Api.Auth;

public sealed record RefreshedTokens(
    string AccessToken, string RefreshToken, string? IdToken, DateTimeOffset ExpiresAtUtc);

public interface IBffSessionStatus
{
    Task<RefreshedTokens?> RefreshAsync(string sub, string refreshToken,
        CancellationToken cancellationToken = default);
}

internal sealed class KeycloakSessionStatus(
    IHttpClientFactory httpClientFactory, IConfiguration configuration,
    ILogger<KeycloakSessionStatus> logger, TimeProvider time) : IBffSessionStatus
{
    public async Task<RefreshedTokens?> RefreshAsync(string sub, string refreshToken,
        CancellationToken cancellationToken = default)
    {
        var authority = configuration["Auth:Authority"]?.TrimEnd('/')
            ?? throw new InvalidOperationException("Auth:Authority is required.");
        var clientId = configuration["Auth:ClientId"]
            ?? throw new InvalidOperationException("Auth:ClientId is required.");
        var clientSecret = configuration["Auth:ClientSecret"]
            ?? throw new InvalidOperationException("Auth:ClientSecret is required.");

        using var request = new HttpRequestMessage(HttpMethod.Post,
            $"{authority}/protocol/openid-connect/token")
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "refresh_token",
                ["refresh_token"] = refreshToken,
            }),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"{clientId}:{clientSecret}")));

        using var response = await httpClientFactory.CreateClient().SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            logger.LogInformation("Keycloak token refresh returned {StatusCode} for subject {Subject}; ending session.",
                (int)response.StatusCode, sub);
            return null;
        }

        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
        var root = document.RootElement;
        var accessToken = root.GetProperty("access_token").GetString();
        var newRefreshToken = root.GetProperty("refresh_token").GetString();
        if (string.IsNullOrWhiteSpace(accessToken) || string.IsNullOrWhiteSpace(newRefreshToken))
            return null;
        var expiresIn = root.TryGetProperty("expires_in", out var expiry) ? expiry.GetInt32() : 300;
        return new RefreshedTokens(accessToken, newRefreshToken,
            root.TryGetProperty("id_token", out var idToken) ? idToken.GetString() : null,
            time.GetUtcNow().AddSeconds(expiresIn));
    }
}
