using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using EgxGenesis.Api.Auth;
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

    [Fact]
    public async Task Backchannel_logout_rate_limited()
    {
        using var rsa = RSA.Create(2048);
        using var host = CreateSignedTokenHost(rsa, new FakeTimeProvider(DateTimeOffset.UtcNow));
        using var browser = fixture.CreateBrowser(host);

        for (var i = 0; i < 10; i++)
            using (var response = await PostLogoutTokenAsync(browser, "not-a-jwt"))
                Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var limited = await PostLogoutTokenAsync(browser, "not-a-jwt");
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
    }

    [Fact]
    public async Task Logout_ends_all()
    {
        using var host = fixture.CreateHost();
        using var browser = fixture.CreateBrowser(host);
        await LoginAsync(browser, BffLoginFixture.HrOrigin, KeycloakRealm.Username, KeycloakRealm.UserPassword);
        await LoginAsync(browser, BffLoginFixture.ProcurementOrigin, KeycloakRealm.Username, KeycloakRealm.UserPassword);

        using var logout = await SendWithCsrfAsync(browser, HttpMethod.Post,
            new Uri(BffLoginFixture.HrOrigin, "/bff/logout"));
        Assert.True(logout.StatusCode is HttpStatusCode.OK or HttpStatusCode.Redirect);

        foreach (var origin in new[] { BffLoginFixture.HrOrigin, BffLoginFixture.ProcurementOrigin })
            using (var response = await browser.GetAsync(new Uri(origin, "/bff/user")))
                Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Suspended_signed_out()
    {
        var status = new FakeSessionStatus();
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        using var host = fixture.CreateHost().WithWebHostBuilder(b =>
            b.ConfigureServices(s =>
            {
                s.AddSingleton<TimeProvider>(clock);
                s.AddSingleton<IBffSessionStatus>(status);
            }));
        using var browser = fixture.CreateBrowser(host);
        await LoginAsync(browser, BffLoginFixture.HrOrigin, KeycloakRealm.Username, KeycloakRealm.UserPassword);

        clock.Advance(TimeSpan.FromMinutes(5));
        status.Active = false;
        using var response = await browser.GetAsync(new Uri(BffLoginFixture.HrOrigin, "/bff/user"));
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.True(status.Calls > 0);
    }

    [Fact]
    public async Task Platform_revoke_revalidates()
    {
        var status = new FakeSessionStatus();
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        using var host = fixture.CreateHost().WithWebHostBuilder(b =>
            b.ConfigureServices(s =>
            {
                s.AddSingleton<TimeProvider>(clock);
                s.AddSingleton<IBffSessionStatus>(status);
            }));
        var apps = host.Services.GetRequiredService<EgxGenesis.Modules.Applications.IApplications>();
        var slug = "t" + Guid.NewGuid().ToString("N")[..12];
        var app = (await apps.CreateAsync(slug, "Revoke Target"))!;
        var access = host.Services.GetRequiredService<IAccess>();
        await access.DefineRoleAsync(app.Id, "examiner");
        var userSub = await SubOfAsync(KeycloakRealm.Username);
        await access.GrantRoleToUserAsync(app.Id, "examiner", Guid.Parse(userSub));

        using var admin = fixture.CreateBrowser(host);
        var platform = new Uri($"https://{BffLoginFixture.PlatformDomain}");
        await LoginAsync(admin, platform, "sara.adel", "sara-dev-only");
        using var target = fixture.CreateBrowser(host);
        await LoginAsync(target, BffLoginFixture.HrOrigin, KeycloakRealm.Username, KeycloakRealm.UserPassword);

        clock.Advance(TimeSpan.FromMinutes(1));
        using var checkedOnce = await target.GetAsync(new Uri(BffLoginFixture.HrOrigin, "/bff/user"));
        Assert.Equal(HttpStatusCode.OK, checkedOnce.StatusCode);
        var callsAfterFirstCheck = status.Calls;

        using var revoked = await SendWithCsrfAsync(admin, HttpMethod.Delete,
            new Uri(platform, $"/api/admin/applications/{slug}/roles/examiner/grants/user/{userSub}"));
        Assert.Equal(HttpStatusCode.NoContent, revoked.StatusCode);

        status.Active = false;
        using var afterRevoke = await target.GetAsync(new Uri(BffLoginFixture.HrOrigin, "/bff/user"));
        Assert.Equal(HttpStatusCode.Unauthorized, afterRevoke.StatusCode);
        Assert.True(status.Calls > callsAfterFirstCheck, "Revocation must force an immediate re-check inside the 5-minute window.");
    }

    [Fact]
    public async Task Expired_rows_removed()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var expiredKey = Guid.NewGuid().ToString("N");
        var liveKey = Guid.NewGuid().ToString("N");
        await using (var conn = new Npgsql.NpgsqlConnection(PostgresTestSettings.AdminConnectionString))
        {
            await conn.OpenAsync();
            await using var insert = new Npgsql.NpgsqlCommand(
                """
                INSERT INTO access.bff_sessions (key, ticket, expires_at, sub)
                VALUES ($1, '\x01', $2, 'cleanup-test'), ($3, '\x01', $4, 'cleanup-test')
                """, conn);
            insert.Parameters.AddWithValue(expiredKey);
            insert.Parameters.AddWithValue(clock.GetUtcNow().AddMinutes(-1).UtcDateTime);
            insert.Parameters.AddWithValue(liveKey);
            insert.Parameters.AddWithValue(clock.GetUtcNow().AddDays(1).UtcDateTime);
            await insert.ExecuteNonQueryAsync();
        }

        await using (var worker = EgxGenesis.Worker.WorkerHost.Build(
            [
                $"--Access:ConnectionString={ModuleSchemaFixture.ConnectionStringFor("access")}",
                "--Workflows:ConnectionString=",
            ],
            services => services.AddSingleton<TimeProvider>(clock)))
        {
            await worker.StartAsync();

            await using var conn = new Npgsql.NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
            await conn.OpenAsync();
            for (var attempt = 0; ; attempt++)
            {
                await using var count = new Npgsql.NpgsqlCommand(
                    "SELECT count(*) FROM access.bff_sessions WHERE key = $1", conn);
                count.Parameters.AddWithValue(expiredKey);
                if (await count.ExecuteScalarAsync() is 0L)
                    break;
                Assert.True(attempt < 100, "The cleanup service did not prune the expired row.");
                // StartAsync can return before ExecuteAsync creates its timer, so keep ticking the clock.
                clock.Advance(TimeSpan.FromMinutes(1));
                await Task.Delay(TimeSpan.FromMilliseconds(20));
            }

            await using var live = new Npgsql.NpgsqlCommand(
                "SELECT count(*) FROM access.bff_sessions WHERE key = $1", conn);
            live.Parameters.AddWithValue(liveKey);
            Assert.Equal(1L, await live.ExecuteScalarAsync());
            await worker.StopAsync();
        }

        await using (var conn = new Npgsql.NpgsqlConnection(PostgresTestSettings.AdminConnectionString))
        {
            await conn.OpenAsync();
            await using var delete = new Npgsql.NpgsqlCommand(
                "DELETE FROM access.bff_sessions WHERE key = $1", conn);
            delete.Parameters.AddWithValue(liveKey);
            await delete.ExecuteNonQueryAsync();
        }
    }

    [Fact]
    public async Task Active_user_survives_real_access_token_expiry()
    {
        var shortRealm = new KeycloakRealm();
        await shortRealm.InitializeAsync(accessTokenLifespanSeconds: 5);
        try
        {
            var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
            using var host = fixture.CreateHost(realm: shortRealm).WithWebHostBuilder(b =>
                b.ConfigureServices(s => s.AddSingleton<TimeProvider>(clock)));
            var userSub = (await shortRealm.GetUserIdAsync(KeycloakRealm.Username)).ToString();
            await host.Services.GetRequiredService<IBffSessionStore>().EndBySubjectAsync(userSub);
            using var browser = fixture.CreateBrowser(host);
            await LoginAsync(browser, BffLoginFixture.HrOrigin, KeycloakRealm.Username, KeycloakRealm.UserPassword);

            var originalAccessToken = await ReadStoredAccessTokenAsync(host, userSub);
            var payload = JsonDocument.Parse(Microsoft.IdentityModel.Tokens.Base64UrlEncoder.Decode(
                originalAccessToken.Split('.')[1])).RootElement;
            var realExpiry = DateTimeOffset.FromUnixTimeSeconds(payload.GetProperty("exp").GetInt64());
            var issuedAt = DateTimeOffset.FromUnixTimeSeconds(payload.GetProperty("iat").GetInt64());
            Assert.True(realExpiry - issuedAt <= TimeSpan.FromSeconds(5),
                $"Expected a 5s access token, got {realExpiry - issuedAt}.");
            var wait = realExpiry - DateTimeOffset.UtcNow + TimeSpan.FromSeconds(2);
            if (wait > TimeSpan.Zero)
                await Task.Delay(wait);

            clock.Advance(TimeSpan.FromMinutes(5));
            using var response = await browser.GetAsync(new Uri(BffLoginFixture.HrOrigin, "/bff/user"));
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.NotEqual(originalAccessToken, await ReadStoredAccessTokenAsync(host, userSub));
        }
        finally
        {
            await shortRealm.DeleteAsync();
        }
    }

    private static async Task<string> ReadStoredAccessTokenAsync(
        Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> host, string sub)
    {
        await using var connection = new Npgsql.NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await connection.OpenAsync();
        await using var query = new Npgsql.NpgsqlCommand(
            "SELECT ticket FROM access.bff_sessions WHERE sub = $1 ORDER BY last_seen_at DESC LIMIT 1", connection);
        query.Parameters.AddWithValue(sub);
        var protectedTicket = (byte[])(await query.ExecuteScalarAsync())!;
        var format = new TicketDataFormat(host.Services.GetRequiredService<IDataProtectionProvider>()
            .CreateProtector("EgxGenesis.Bff.AuthTickets"));
        var ticket = format.Unprotect(Encoding.UTF8.GetString(protectedTicket))!;
        return ticket.Properties.GetTokenValue("access_token")!;
    }

    [Fact]
    public async Task Idle_timeout_expires()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        using var host = fixture.CreateHost().WithWebHostBuilder(b =>
            b.ConfigureServices(s => s.AddSingleton<TimeProvider>(clock)));

        using var external = fixture.CreateBrowser(host);
        await LoginAsync(external, BffLoginFixture.HrOrigin, KeycloakRealm.Username, KeycloakRealm.UserPassword);
        clock.Advance(TimeSpan.FromMinutes(31));
        using var expiredExternal = await external.GetAsync(new Uri(BffLoginFixture.HrOrigin, "/bff/user"));
        Assert.Equal(HttpStatusCode.Unauthorized, expiredExternal.StatusCode);

        using var internalBrowser = fixture.CreateBrowser(host);
        var platform = new Uri($"https://{BffLoginFixture.PlatformDomain}");
        await LoginAsync(internalBrowser, platform, KeycloakRealm.Username, KeycloakRealm.UserPassword);
        clock.Advance(TimeSpan.FromMinutes(31));
        using var activeInternal = await internalBrowser.GetAsync(new Uri(platform, "/bff/user"));
        Assert.Equal(HttpStatusCode.OK, activeInternal.StatusCode);
        clock.Advance(TimeSpan.FromHours(8));
        using var expiredInternal = await internalBrowser.GetAsync(new Uri(platform, "/bff/user"));
        Assert.Equal(HttpStatusCode.Unauthorized, expiredInternal.StatusCode);
    }

    private sealed class FakeSessionStatus : IBffSessionStatus
    {
        public bool Active { get; set; } = true;
        public int Calls { get; private set; }

        public Task<RefreshedTokens?> RefreshAsync(string sub, string refreshToken,
            CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.FromResult(Active
                ? new RefreshedTokens("access", "refresh", null, DateTimeOffset.UtcNow.AddMinutes(5))
                : null);
        }
    }

    private static async Task<HttpResponseMessage> SendWithCsrfAsync(HttpClient browser, HttpMethod method, Uri url)
    {
        using var csrf = await browser.GetAsync(new Uri(url, "/bff/csrf"));
        csrf.EnsureSuccessStatusCode();
        var token = JsonDocument.Parse(await csrf.Content.ReadAsStringAsync())
            .RootElement.GetProperty("token").GetString()!;
        using var request = new HttpRequestMessage(method, url);
        request.Headers.TryAddWithoutValidation("X-CSRF-Token", token);
        return await browser.SendAsync(request);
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
