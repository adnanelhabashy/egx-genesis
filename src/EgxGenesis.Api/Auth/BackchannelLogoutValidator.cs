using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace EgxGenesis.Api.Auth;

internal sealed class BackchannelLogoutValidator(
    IHttpClientFactory httpClientFactory, IConfiguration configuration,
    IMemoryCache cache, TimeProvider time)
{
    private const string BackchannelLogoutEvent = "http://schemas.openid.net/event/backchannel-logout";
    private static readonly SemaphoreSlim JwksLock = new(1, 1);
    private readonly JsonWebTokenHandler handler = new();

    public async Task<(string? Sid, string? Sub)?> ValidateAsync(string logoutToken,
        CancellationToken cancellationToken = default)
    {
        var authority = configuration["Auth:Authority"]?.TrimEnd('/')
            ?? throw new InvalidOperationException("Auth:Authority is required.");
        var clientId = configuration["Auth:ClientId"]
            ?? throw new InvalidOperationException("Auth:ClientId is required.");

        try
        {
            var parts = logoutToken.Split('.');
            if (parts.Length != 3)
                return null;

            using var header = JsonDocument.Parse(Base64UrlEncoder.Decode(parts[0]));
            if (!header.RootElement.TryGetProperty("alg", out var alg)
                || alg.GetString() != "RS256"
                || !header.RootElement.TryGetProperty("kid", out var kidElement))
                return null;
            var kid = kidElement.GetString();
            if (string.IsNullOrWhiteSpace(kid))
                return null;

            var keys = await GetSigningKeysAsync(authority, kid, cancellationToken);
            if (keys is null)
                return null;

            var result = await handler.ValidateTokenAsync(logoutToken, new TokenValidationParameters
            {
                ValidateIssuerSigningKey = true,
                IssuerSigningKeys = keys,
                ValidAlgorithms = ["RS256"],
                ValidateIssuer = true,
                ValidIssuer = authority,
                ValidateAudience = true,
                ValidAudience = clientId,
                ValidateLifetime = false,
            });
            if (!result.IsValid || result.SecurityToken is not JsonWebToken jwt)
                return null;

            var now = time.GetUtcNow();
            if (!jwt.TryGetPayloadValue<long>("exp", out var expSeconds))
                return null;
            var expiresAt = DateTimeOffset.FromUnixTimeSeconds(expSeconds);
            if (expiresAt <= now)
                return null;

            if (!jwt.TryGetPayloadValue<long>("iat", out var iatSeconds))
                return null;
            var issuedAt = DateTimeOffset.FromUnixTimeSeconds(iatSeconds);
            if (now - issuedAt > TimeSpan.FromMinutes(2)
                || issuedAt - now > TimeSpan.FromSeconds(30))
                return null;

            if (jwt.TryGetPayloadValue<string>("nonce", out _))
                return null;

            if (!jwt.TryGetPayloadValue<JsonElement>("events", out var events)
                || events.ValueKind != JsonValueKind.Object
                || !events.TryGetProperty(BackchannelLogoutEvent, out _))
                return null;

            var jti = jwt.Id;
            if (string.IsNullOrWhiteSpace(jti))
                return null;

            var sid = jwt.TryGetPayloadValue<string>("sid", out var sidValue) ? sidValue : null;
            var sub = jwt.TryGetPayloadValue<string>("sub", out var subValue) ? subValue : null;
            if (string.IsNullOrWhiteSpace(sid) && string.IsNullOrWhiteSpace(sub))
                return null;

            lock (cache)
            {
                var replayKey = $"bff-logout-jti:{jti}";
                if (cache.TryGetValue(replayKey, out _))
                    return null;
                cache.Set(replayKey, true, new MemoryCacheEntryOptions { AbsoluteExpiration = expiresAt });
            }

            return (sid, sub);
        }
        catch (Exception ex) when (ex is FormatException or JsonException or ArgumentException
            or SecurityTokenException or KeyNotFoundException)
        {
            return null;
        }
    }

    private async Task<IList<SecurityKey>?> GetSigningKeysAsync(
        string authority, string kid, CancellationToken cancellationToken)
    {
        var cacheKey = $"bff-jwks:{authority}";
        if (cache.TryGetValue(cacheKey, out IList<SecurityKey>? cached)
            && cached?.Any(k => k.KeyId == kid) == true)
            return cached;

        await JwksLock.WaitAsync(cancellationToken);
        try
        {
            if (cache.TryGetValue(cacheKey, out cached) && cached?.Any(k => k.KeyId == kid) == true)
                return cached;

            using var response = await httpClientFactory.CreateClient().GetAsync(
                $"{authority}/protocol/openid-connect/certs", cancellationToken);
            if (!response.IsSuccessStatusCode)
                return null;
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
            var keys = JsonWebKeySet.Create(document.RootElement.GetRawText()).GetSigningKeys();
            if (keys.Count > 0)
                cache.Set(cacheKey, keys,
                    new MemoryCacheEntryOptions { AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(5) });
            return keys.FirstOrDefault(k => k.KeyId == kid) is null ? null : keys;
        }
        finally
        {
            JwksLock.Release();
        }
    }
}
