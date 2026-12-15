using System.Text.Json;

namespace EgxGenesis.Api;

/// <summary>Mints the platform-internal Service Identity token through Keycloak's
/// client-credentials grant (#89). The token is cached until shortly before expiry; a missing
/// client secret fails closed when a caller asks for a token.</summary>
public sealed class PlatformInternalTokens(IConfiguration configuration, IHttpClientFactory httpClientFactory)
    : IDisposable
{
    private readonly SemaphoreSlim gate = new(1, 1);
    private string? token;
    private DateTimeOffset expiresAt;

    public async Task<string> GetAsync(CancellationToken cancellationToken = default)
    {
        if (token is not null && DateTimeOffset.UtcNow < expiresAt)
            return token;
        await gate.WaitAsync(cancellationToken);
        try
        {
            if (token is not null && DateTimeOffset.UtcNow < expiresAt)
                return token;
            var authority = configuration["Auth:Authority"]
                ?? throw new InvalidOperationException("Auth:Authority is required to authenticate as platform-internal (#89).");
            var clientId = configuration["Platform:InternalClient:ClientId"] ?? "platform-internal";
            var secret = configuration["Platform:InternalClient:ClientSecret"];
            if (string.IsNullOrEmpty(secret))
                throw new InvalidOperationException(
                    "Platform:InternalClient:ClientSecret is required to authenticate as platform-internal (#89).");
            using var http = httpClientFactory.CreateClient(nameof(PlatformInternalTokens));
            using var response = await http.PostAsync(
                $"{authority.TrimEnd('/')}/protocol/openid-connect/token",
                new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["grant_type"] = "client_credentials",
                    ["client_id"] = clientId,
                    ["client_secret"] = secret,
                }), cancellationToken);
            if (!response.IsSuccessStatusCode)
                throw new InvalidOperationException(
                    $"The platform-internal token request failed: {(int)response.StatusCode}.");
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
            token = document.RootElement.GetProperty("access_token").GetString()
                ?? throw new InvalidOperationException("The platform-internal token response has no access_token.");
            var lifetime = document.RootElement.TryGetProperty("expires_in", out var seconds)
                && seconds.TryGetInt32(out var value) ? value : 60;
            expiresAt = DateTimeOffset.UtcNow.AddSeconds(Math.Max(1, lifetime - Math.Min(30, lifetime / 3)));
            return token;
        }
        finally
        {
            gate.Release();
        }
    }

    public void Dispose() => gate.Dispose();
}
