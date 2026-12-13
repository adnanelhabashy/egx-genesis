using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using EgxGenesis.Modules.Access;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace EgxGenesis.Api.Tests.Bff;

[Collection("Postgres")]
public sealed class SessionEndingTests(BffLoginFixture fixture) : IClassFixture<BffLoginFixture>
{
    private const string TestKid = "session-ending-test-key";

    [Fact]
    public async Task Disabled_user_loses_every_subdomain_session()
    {
        await fixture.Realm.EnableUserAsync(KeycloakRealm.Username);
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        using var host = fixture.CreateHost().WithWebHostBuilder(b =>
            b.ConfigureServices(s => s.AddSingleton<TimeProvider>(clock)));
        using var browser = fixture.CreateBrowser(host);
        await LoginAsync(browser, BffLoginFixture.HrOrigin, KeycloakRealm.Username, KeycloakRealm.UserPassword);
        await LoginAsync(browser, BffLoginFixture.ProcurementOrigin, KeycloakRealm.Username, KeycloakRealm.UserPassword);
        await fixture.Realm.DisableUserAsync(KeycloakRealm.Username);
        try
        {
            clock.Advance(TimeSpan.FromMinutes(5));
            foreach (var origin in new[] { BffLoginFixture.HrOrigin, BffLoginFixture.ProcurementOrigin })
                using (var response = await browser.GetAsync(new Uri(origin, "/bff/user")))
                    Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        }
        finally
        {
            await fixture.Realm.EnableUserAsync(KeycloakRealm.Username);
        }
    }

    [Theory]
    [InlineData("forged_signature")]
    [InlineData("wrong_audience")]
    [InlineData("unsigned")]
    public async Task Forged_token_rejected(string mode)
    {
        using var rsa = RSA.Create(2048);
        using var host = CreateSignedTokenHost(rsa, new FakeTimeProvider(DateTimeOffset.UtcNow));
        using var browser = fixture.CreateBrowser(host);
        await LoginAsync(browser, BffLoginFixture.HrOrigin, KeycloakRealm.Username, KeycloakRealm.UserPassword);

        var signingKey = mode == "forged_signature" ? new RsaSecurityKey(RSA.Create(2048)) : TestSigningKey(rsa);
        var token = CreateLogoutToken(signingKey, mode == "wrong_audience" ? "other-client" : KeycloakRealm.ClientId,
            DateTimeOffset.UtcNow, new Dictionary<string, object>
            {
                ["jti"] = Guid.NewGuid().ToString("N"),
                ["sid"] = Guid.NewGuid().ToString("N"),
                ["sub"] = await SubOfAsync(KeycloakRealm.Username),
                ["events"] = LogoutEvents(),
            }, unsigned: mode == "unsigned");

        using var response = await PostLogoutTokenAsync(browser, token);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("invalid_logout_token", JsonDocument.Parse(await response.Content.ReadAsStringAsync())
            .RootElement.GetProperty("error").GetString());

        // The rejected token ended nothing.
        using var user = await browser.GetAsync(new Uri(BffLoginFixture.HrOrigin, "/bff/user"));
        Assert.Equal(HttpStatusCode.OK, user.StatusCode);
    }

    [Fact]
    public async Task Id_token_as_logout_token_rejected()
    {
        using var rsa = RSA.Create(2048);
        using var host = CreateSignedTokenHost(rsa, new FakeTimeProvider(DateTimeOffset.UtcNow));
        using var browser = fixture.CreateBrowser(host);
        await LoginAsync(browser, BffLoginFixture.HrOrigin, KeycloakRealm.Username, KeycloakRealm.UserPassword);

        // A real Keycloak ID token has a valid signature, issuer and audience (bff), but no
        // back-channel logout events claim, so it must never be accepted as a logout token.
        await using var connection = new Npgsql.NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await connection.OpenAsync();
        await using var query = new Npgsql.NpgsqlCommand(
            "SELECT ticket FROM access.bff_sessions ORDER BY last_seen_at DESC LIMIT 1", connection);
        var protectedTicket = (byte[])(await query.ExecuteScalarAsync())!;
        var format = new TicketDataFormat(host.Services.GetRequiredService<IDataProtectionProvider>()
            .CreateProtector("EgxGenesis.Bff.AuthTickets"));
        var ticket = format.Unprotect(Encoding.UTF8.GetString(protectedTicket))!;
        var idToken = ticket.Properties.GetTokenValue("id_token")!;

        using var response = await PostLogoutTokenAsync(browser, idToken);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Stale_iat_rejected()
    {
        using var rsa = RSA.Create(2048);
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        using var host = CreateSignedTokenHost(rsa, clock);
        using var browser = fixture.CreateBrowser(host);
        await LoginAsync(browser, BffLoginFixture.HrOrigin, KeycloakRealm.Username, KeycloakRealm.UserPassword);

        var token = CreateLogoutToken(TestSigningKey(rsa), KeycloakRealm.ClientId, clock.GetUtcNow(),
            new Dictionary<string, object>
            {
                ["jti"] = Guid.NewGuid().ToString("N"),
                ["sid"] = Guid.NewGuid().ToString("N"),
                ["sub"] = await SubOfAsync(KeycloakRealm.Username),
                ["events"] = LogoutEvents(),
            });
        clock.Advance(TimeSpan.FromMinutes(3));

        using var response = await PostLogoutTokenAsync(browser, token);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Missing_events_claim_rejected()
    {
        using var rsa = RSA.Create(2048);
        using var host = CreateSignedTokenHost(rsa, new FakeTimeProvider(DateTimeOffset.UtcNow));
        using var browser = fixture.CreateBrowser(host);
        await LoginAsync(browser, BffLoginFixture.HrOrigin, KeycloakRealm.Username, KeycloakRealm.UserPassword);

        var token = CreateLogoutToken(TestSigningKey(rsa), KeycloakRealm.ClientId, DateTimeOffset.UtcNow,
            new Dictionary<string, object>
            {
                ["jti"] = Guid.NewGuid().ToString("N"),
                ["sid"] = Guid.NewGuid().ToString("N"),
                ["sub"] = await SubOfAsync(KeycloakRealm.Username),
            });

        using var response = await PostLogoutTokenAsync(browser, token);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Replayed_jti_rejected()
    {
        using var rsa = RSA.Create(2048);
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        using var host = CreateSignedTokenHost(rsa, clock);
        var sub = await SubOfAsync(KeycloakRealm.Username);
        var sessions = host.Services.GetRequiredService<IBffSessionStore>();
        var firstSid = Guid.NewGuid().ToString("N");
        var firstKey = Guid.NewGuid().ToString("N");
        var secondKey = Guid.NewGuid().ToString("N");
        var thirdKey = Guid.NewGuid().ToString("N");
        await sessions.StoreAsync(firstKey, [1], clock.GetUtcNow().AddHours(1), sub, firstSid);
        await sessions.StoreAsync(secondKey, [2], clock.GetUtcNow().AddHours(1), sub, firstSid);

        var token = CreateLogoutToken(TestSigningKey(rsa), KeycloakRealm.ClientId, clock.GetUtcNow(),
            new Dictionary<string, object>
            {
                ["jti"] = Guid.NewGuid().ToString("N"),
                ["sid"] = firstSid,
                ["sub"] = sub,
                ["events"] = LogoutEvents(),
            });

        using var browser = fixture.CreateBrowser(host);
        using var first = await PostLogoutTokenAsync(browser, token);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        await sessions.StoreAsync(thirdKey, [3], clock.GetUtcNow().AddHours(1), sub, firstSid);

        using var replay = await PostLogoutTokenAsync(browser, token);
        Assert.Equal(HttpStatusCode.BadRequest, replay.StatusCode);
        Assert.NotNull(await sessions.GetAsync(thirdKey, clock.GetUtcNow()));
    }

    [Fact]
    public async Task Sid_scoped()
    {
        using var rsa = RSA.Create(2048);
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        using var host = CreateSignedTokenHost(rsa, clock);
        var sub = await SubOfAsync(KeycloakRealm.Username);
        var sessions = host.Services.GetRequiredService<IBffSessionStore>();
        var browserSid = Guid.NewGuid().ToString("N");
        var otherDeviceSid = Guid.NewGuid().ToString("N");
        var firstKey = Guid.NewGuid().ToString("N");
        var secondKey = Guid.NewGuid().ToString("N");
        await sessions.StoreAsync(firstKey, [1], clock.GetUtcNow().AddHours(1), sub, browserSid);
        await sessions.StoreAsync(secondKey, [2], clock.GetUtcNow().AddHours(1), sub, otherDeviceSid);

        using var browser = fixture.CreateBrowser(host);
        var sidToken = CreateLogoutToken(TestSigningKey(rsa), KeycloakRealm.ClientId, clock.GetUtcNow(),
            new Dictionary<string, object>
            {
                ["jti"] = Guid.NewGuid().ToString("N"),
                ["sid"] = browserSid,
                ["sub"] = sub,
                ["events"] = LogoutEvents(),
            });
        using var sidResponse = await PostLogoutTokenAsync(browser, sidToken);
        Assert.Equal(HttpStatusCode.OK, sidResponse.StatusCode);
        Assert.Null(await sessions.GetAsync(firstKey, clock.GetUtcNow()));
        Assert.NotNull(await sessions.GetAsync(secondKey, clock.GetUtcNow()));

        var subToken = CreateLogoutToken(TestSigningKey(rsa), KeycloakRealm.ClientId, clock.GetUtcNow(),
            new Dictionary<string, object>
            {
                ["jti"] = Guid.NewGuid().ToString("N"),
                ["sub"] = sub,
                ["events"] = LogoutEvents(),
            });
        using var subResponse = await PostLogoutTokenAsync(browser, subToken);
        Assert.Equal(HttpStatusCode.OK, subResponse.StatusCode);
        Assert.Null(await sessions.GetAsync(secondKey, clock.GetUtcNow()));
    }

    private Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> CreateSignedTokenHost(
        RSA rsa, FakeTimeProvider clock) =>
        fixture.CreateHost().WithWebHostBuilder(b => b.ConfigureServices(s =>
        {
            s.AddSingleton<TimeProvider>(clock);
            s.ConfigureHttpClientDefaults(c => c.ConfigurePrimaryHttpMessageHandler(
                () => new JwksStubHandler(rsa)));
        }));

    private static RsaSecurityKey TestSigningKey(RSA rsa) => new(rsa) { KeyId = TestKid };

    private static Dictionary<string, object> LogoutEvents() =>
        new() { ["http://schemas.openid.net/event/backchannel-logout"] = new Dictionary<string, object>() };

    private string CreateLogoutToken(RsaSecurityKey? key, string audience,
        DateTimeOffset issuedAt, Dictionary<string, object> claims, bool unsigned = false)
    {
        if (unsigned)
        {
            var header = Base64UrlEncoder.Encode("""{"alg":"none","typ":"JWT"}""");
            claims["iss"] = fixture.Realm.Authority;
            claims["aud"] = audience;
            claims["iat"] = issuedAt.ToUnixTimeSeconds();
            claims["exp"] = issuedAt.AddMinutes(2).ToUnixTimeSeconds();
            return $"{header}.{Base64UrlEncoder.Encode(JsonSerializer.Serialize(claims))}.";
        }

        return new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = fixture.Realm.Authority,
            Audience = audience,
            IssuedAt = issuedAt.UtcDateTime,
            Expires = issuedAt.AddMinutes(2).UtcDateTime,
            SigningCredentials = new SigningCredentials(key!, SecurityAlgorithms.RsaSha256),
            Claims = claims,
        });
    }

    private static async Task<HttpResponseMessage> PostLogoutTokenAsync(HttpClient browser, string token) =>
        await browser.PostAsync(new Uri(BffLoginFixture.HrOrigin, "/bff/backchannel-logout"),
            new FormUrlEncodedContent(new Dictionary<string, string> { ["logout_token"] = token }));

    private async Task<string> SubOfAsync(string username) =>
        (await fixture.Realm.GetUserIdAsync(username)).ToString();

    private sealed class JwksStubHandler(RSA rsa) : DelegatingHandler(new HttpClientHandler())
    {
        private readonly string jwks = CreateJwks(rsa);

        private static string CreateJwks(RSA rsa)
        {
            var parameters = rsa.ExportParameters(false);
            return JsonSerializer.Serialize(new
            {
                keys = new[]
                {
                    new
                    {
                        kty = "RSA",
                        use = "sig",
                        alg = "RS256",
                        kid = TestKid,
                        n = Base64UrlEncoder.Encode(parameters.Modulus!),
                        e = Base64UrlEncoder.Encode(parameters.Exponent!),
                    },
                },
            });
        }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri?.AbsolutePath.EndsWith("/protocol/openid-connect/certs", StringComparison.Ordinal) == true)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(jwks, Encoding.UTF8, "application/json"),
                });
            return base.SendAsync(request, cancellationToken);
        }
    }

    private static async Task LoginAsync(HttpClient browser, Uri origin, string username, string password)
    {
        var attempt = await KeycloakBrowser.TryLoginAsync(
            browser, new Uri(origin, "/bff/login"), username, password);
        Assert.True(attempt.LoggedIn, $"Login as {username} did not complete.");
    }
}
