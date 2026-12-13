using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace EgxGenesis.Api.Auth;

public interface IBffSessionStatus
{
    Task<bool> IsActiveAsync(string sub, string accessToken, CancellationToken cancellationToken = default);
}

internal sealed class KeycloakSessionStatus(
    IHttpClientFactory httpClientFactory, IConfiguration configuration) : IBffSessionStatus
{
    public async Task<bool> IsActiveAsync(string sub, string accessToken,
        CancellationToken cancellationToken = default)
    {
        var authority = configuration["Auth:Authority"]?.TrimEnd('/')
            ?? throw new InvalidOperationException("Auth:Authority is required.");
        var clientId = configuration["Auth:ClientId"]
            ?? throw new InvalidOperationException("Auth:ClientId is required.");
        var clientSecret = configuration["Auth:ClientSecret"]
            ?? throw new InvalidOperationException("Auth:ClientSecret is required.");

        using var request = new HttpRequestMessage(HttpMethod.Post,
            $"{authority}/protocol/openid-connect/token/introspect")
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["token"] = accessToken }),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"{clientId}:{clientSecret}")));

        using var response = await httpClientFactory.CreateClient().SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
            return false;
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
        return document.RootElement.TryGetProperty("active", out var active)
            && active.ValueKind == JsonValueKind.True;
    }
}
