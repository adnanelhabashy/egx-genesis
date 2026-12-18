using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using EgxGenesis.Api.Tests.Bff;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Npgsql;

namespace EgxGenesis.Api.Tests;

public sealed class PersonalTokenStatusFixture : IAsyncLifetime
{
    public BffLoginFixture Bff { get; } = new();
    public FakeTimeProvider Clock { get; } = new(DateTimeOffset.UtcNow);
    public WebApplicationFactory<Program> Factory { get; private set; } = null!;
    public KeycloakRealm Realm => Bff.Realm;

    public async Task InitializeAsync()
    {
        await Bff.InitializeAsync();
        Factory = Bff.CreateHost().WithWebHostBuilder(b =>
            b.ConfigureServices(s => s.AddSingleton<TimeProvider>(Clock)));
    }

    public async Task DisposeAsync()
    {
        if (Factory is not null)
            await Factory.DisposeAsync();
        await Bff.DisposeAsync();
    }

    public HttpClient CreateBrowser(WebApplicationFactory<Program>? host = null) =>
        Bff.CreateBrowser(host ?? Factory);

    public async Task<(string Token, Guid UserId, string Username)> CreatePersonalTokenAsync(
        HttpClient browser, string? username = null, string[]? scopes = null)
    {
        var name = username ?? $"token.status.{Guid.NewGuid():N}"[..24];
        const string password = "mfa-dev-only-password";
        var userId = await Realm.CreateMfaUserAsync(name, password, "");
        var login = await KeycloakBrowser.TryLoginWithTotpAsync(
            browser, new Uri(BffLoginFixture.HrOrigin, "/bff/login"), name, password, "");
        Assert.True(login.LoggedIn && login.UsedCredentials, $"MFA login failed for {name}.");

        var csrf = await BffLoginFixture.CsrfTokenAsync(browser);
        using var request = new HttpRequestMessage(HttpMethod.Post,
            new Uri(BffLoginFixture.HrOrigin, "/api/account/tokens"))
        {
            Content = JsonContent.Create(new
            {
                name = "status-test",
                lifetimeDays = 90,
                scopes = scopes ?? ["records:read"],
            }),
        };
        request.Headers.Add("X-CSRF-Token", csrf);
        using var response = await browser.SendAsync(request);
        Assert.True(response.StatusCode == HttpStatusCode.Created,
            $"create token failed: {(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}");
        var body = await response.Content.ReadFromJsonAsync<CreatedBody>();
        Assert.NotNull(body);
        return (body.Token, userId, name);
    }

    public static async Task ResetCacheAsync()
    {
        await using var conn = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(
            """
            DO $$
            BEGIN
              IF to_regclass('access.user_status_cache') IS NOT NULL THEN
                TRUNCATE access.user_status_cache;
              END IF;
            END $$;
            """, conn);
        await cmd.ExecuteNonQueryAsync();
    }

    private sealed record CreatedBody(Guid Id, string Token);
}

[Collection("Postgres")]
public sealed class PersonalTokenStatusTests(PersonalTokenStatusFixture fixture)
    : IClassFixture<PersonalTokenStatusFixture>
{
    private static readonly Uri TokensUri = new(BffLoginFixture.HrOrigin, "/api/account/tokens");

    [Fact]
    public async Task Disabled_user_token_fails_within_bound()
    {
        await BffLoginFixture.ResetPersonalTokensAsync();
        await PersonalTokenStatusFixture.ResetCacheAsync();

        using var browser = fixture.CreateBrowser();
        var (token, userId, _) = await fixture.CreatePersonalTokenAsync(browser);

        try
        {
            // First call populates the cache and proves the token authenticates (403 = authenticated token
            // cannot manage tokens, not 401).
            using (var before = await SendBearerAsync(fixture.Factory, token))
                Assert.Equal(HttpStatusCode.Forbidden, before.StatusCode);

            await fixture.Realm.SetUserEnabledAsync(userId, false);

            // Inside the 5-minute bound, the cached enabled status still serves without calling Keycloak.
            fixture.Clock.Advance(TimeSpan.FromMinutes(4));
            using (var withinBound = await SendBearerAsync(fixture.Factory, token))
                Assert.Equal(HttpStatusCode.Forbidden, withinBound.StatusCode);

            // At the 5-minute bound, the cache entry expires, re-checks Keycloak and rejects the token.
            fixture.Clock.Advance(TimeSpan.FromMinutes(1));
            using var afterBound = await SendBearerAsync(fixture.Factory, token);
            Assert.Equal(HttpStatusCode.Unauthorized, afterBound.StatusCode);
            Assert.Contains("Bearer", afterBound.Headers.WwwAuthenticate.ToString());
        }
        finally
        {
            await fixture.Realm.SetUserEnabledAsync(userId, true);
            await PersonalTokenStatusFixture.ResetCacheAsync();
        }
    }

    private static async Task<HttpResponseMessage> SendBearerAsync(
        WebApplicationFactory<Program> factory, string token)
    {
        using var api = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, TokensUri)
        {
            Headers = { Host = "hr.egx.test", Authorization = new AuthenticationHeaderValue("Bearer", token) },
        };
        return await api.SendAsync(request);
    }
}
