using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using EgxGenesis.Api.Auth;
using EgxGenesis.Api.Tests.Bff;
using EgxGenesis.Modules.Access;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace EgxGenesis.Api.Tests;

[Collection("Postgres")]
public sealed class PersonalTokenTests(BffLoginFixture fixture) : IClassFixture<BffLoginFixture>
{
    private static readonly Uri TokensUri = new(BffLoginFixture.HrOrigin, "/api/account/tokens");

    [Fact]
    public async Task Create_without_mfa_is_403()
    {
        await BffLoginFixture.ResetPersonalTokensAsync();
        using var browser = fixture.CreateBrowser();
        var login = await KeycloakBrowser.TryLoginAsync(browser, new Uri(BffLoginFixture.HrOrigin, "/bff/login"),
            KeycloakRealm.Username, KeycloakRealm.UserPassword);
        Assert.True(login.LoggedIn && login.UsedCredentials);
        var csrf = await BffLoginFixture.CsrfTokenAsync(browser);
        using var request = new HttpRequestMessage(HttpMethod.Post,
            new Uri(BffLoginFixture.HrOrigin, "/api/account/tokens")) { Content = JsonContent.Create(
                new { name = "ci", lifetimeDays = 90, scopes = new[] { "records:read" } }) };
        request.Headers.Add("X-CSRF-Token", csrf);
        using var response = await browser.SendAsync(request);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Contains("mfa_required", await response.Content.ReadAsStringAsync());
        Assert.Empty(await new SharedTablesFixture().AdminQueryAsync<Guid>(
            "SELECT id FROM access.personal_tokens", row => row.GetGuid(0)));
    }

    // #476: enrolling an authenticator proves only the password, so that first session is not MFA.
    [Fact]
    public async Task Enrolment_login_alone_is_not_mfa()
    {
        await BffLoginFixture.ResetPersonalTokensAsync();
        const string password = "mfa-dev-only-password";
        await fixture.Realm.CreateMfaUserAsync("token.enrolling", password);
        using var browser = fixture.CreateBrowser();
        var login = await KeycloakBrowser.TryLoginWithTotpAsync(
            browser, new Uri(BffLoginFixture.HrOrigin, "/bff/login"), "token.enrolling", password, "");
        login.Callback?.Dispose();
        Assert.True(login.LoggedIn && login.TotpKey is not null);

        var csrf = await BffLoginFixture.CsrfTokenAsync(browser);
        using var refused = await SendAsync(browser, HttpMethod.Post, "/api/account/tokens", csrf,
            new { name = "ci", lifetimeDays = 90, scopes = new[] { "records:read" } });
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        Assert.Contains("mfa_required", await refused.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Create_refuses_scopes_outside_the_list()
    {
        await BffLoginFixture.ResetPersonalTokensAsync();
        using var browser = await LoginWithMfaAsync("token.scopes");
        var csrf = await BffLoginFixture.CsrfTokenAsync(browser);
        var db = new SharedTablesFixture();

        foreach (var scopes in new[]
                 {
                     new[] { "admin:all" },
                     new[] { "records:read", "admin:all" },
                     new[] { "Records:Read" },
                     new[] { "RECORDS:WRITE" },
                 })
        {
            using var bad = await SendAsync(browser, HttpMethod.Post, "/api/account/tokens", csrf,
                new { name = "ci", lifetimeDays = 90, scopes });
            Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
            Assert.Contains("invalid_token_request", await bad.Content.ReadAsStringAsync());
            Assert.Equal(0L, await db.AdminQuerySingleAsync<long>(
                "SELECT count(*) FROM access.personal_tokens"));
        }

        // Known scopes are still trimmed and de-duplicated.
        using var created = await SendAsync(browser, HttpMethod.Post, "/api/account/tokens", csrf,
            new { name = "trimmed", lifetimeDays = 90, scopes = new[] { " records:read ", "records:read", "records:write" } });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var body = await created.Content.ReadFromJsonAsync<CreatedBody>();
        Assert.Equal(new[] { "records:read", "records:write" }, body!.Scopes);
    }

    [Fact]
    public async Task Create_list_revoke()
    {
        await BffLoginFixture.ResetPersonalTokensAsync();
        using var anonymous = fixture.Factory.CreateClient();
        using var anonymousRequest = new HttpRequestMessage(HttpMethod.Get, TokensUri) { Headers = { Host = "hr.egx.test" } };
        using var anonymousResponse = await anonymous.SendAsync(anonymousRequest);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymousResponse.StatusCode);

        using var browser = await LoginWithMfaAsync("token.owner");
        var csrf = await BffLoginFixture.CsrfTokenAsync(browser);

        foreach (var invalid in new object[]
        {
            new { name = "", lifetimeDays = 90, scopes = new[] { "records:read" } },
            new { name = new string('x', 101), lifetimeDays = 90, scopes = new[] { "records:read" } },
            new { name = "ci", lifetimeDays = 90, scopes = Array.Empty<string>() },
            new { name = "ci", lifetimeDays = 0, scopes = new[] { "records:read" } },
            new { name = "ci", lifetimeDays = 366, scopes = new[] { "records:read" } },
        })
        {
            using var bad = await SendAsync(browser, HttpMethod.Post, "/api/account/tokens", csrf, invalid);
            Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
            Assert.Contains("invalid_token_request", await bad.Content.ReadAsStringAsync());
        }

        using var missingCsrf = new HttpRequestMessage(HttpMethod.Post, TokensUri)
        {
            Content = JsonContent.Create(new { name = "ci", lifetimeDays = 90, scopes = new[] { "records:read" } }),
        };
        using var csrfRefused = await browser.SendAsync(missingCsrf);
        Assert.Equal(HttpStatusCode.BadRequest, csrfRefused.StatusCode);

        using var created = await SendAsync(browser, HttpMethod.Post, "/api/account/tokens", csrf,
            new { name = "build-script", lifetimeDays = 90, scopes = new[] { "records:read", "records:write" } });
        Assert.True(created.StatusCode == HttpStatusCode.Created,
            $"create failed: {(int)created.StatusCode} {await created.Content.ReadAsStringAsync()}");
        var body = await created.Content.ReadFromJsonAsync<CreatedBody>();
        Assert.NotNull(body);
        Assert.Equal("build-script", body.Name);
        Assert.Equal(43, body.Token.Length);
        Assert.Equal(new[] { "records:read", "records:write" }, body.Scopes);
        Assert.True(body.ExpiresAt > DateTimeOffset.UtcNow.AddDays(89)
            && body.ExpiresAt < DateTimeOffset.UtcNow.AddDays(91));

        using var listed = await browser.GetAsync(TokensUri);
        Assert.Equal(HttpStatusCode.OK, listed.StatusCode);
        var summaries = await listed.Content.ReadFromJsonAsync<SummaryBody[]>();
        var summary = Assert.Single(summaries!);
        Assert.Equal(body.Id, summary.Id);
        Assert.Null(summary.LastUsedAt);
        Assert.Null(summary.RevokedAt);

        using var revoked = await SendAsync(browser, HttpMethod.Delete, $"/api/account/tokens/{body.Id}", csrf);
        Assert.Equal(HttpStatusCode.NoContent, revoked.StatusCode);

        using var afterRevoke = await browser.GetAsync(TokensUri);
        var afterSummaries = await afterRevoke.Content.ReadFromJsonAsync<SummaryBody[]>();
        Assert.NotNull(Assert.Single(afterSummaries!).RevokedAt);

        using var unknown = await SendAsync(browser, HttpMethod.Delete, $"/api/account/tokens/{Guid.NewGuid()}", csrf);
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        Assert.Contains("token_not_found", await unknown.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task List_shows_last_used()
    {
        await BffLoginFixture.ResetPersonalTokensAsync();
        using var browser = await LoginWithMfaAsync("token.lastused");
        var csrf = await BffLoginFixture.CsrfTokenAsync(browser);
        var token = await CreateTokenAsync(browser, csrf, "reader", ["records:read"]);

        using (var before = await browser.GetAsync(TokensUri))
        {
            var item = Assert.Single((await before.Content.ReadFromJsonAsync<SummaryBody[]>())!);
            Assert.Null(item.LastUsedAt);
        }

        // Bearer authentication on the runtime dispatcher updates last_used_at even when the
        // Application has no active Release yet (404).
        using var call = new HttpRequestMessage(HttpMethod.Get, new Uri(BffLoginFixture.HrOrigin, "/api/runtime/hr/v1/openapi.json"));
        call.Headers.Add("Authorization", $"Bearer {token}");
        using var response = await browser.SendAsync(call);
        Assert.NotEqual(HttpStatusCode.Unauthorized, response.StatusCode);

        using var after = await browser.GetAsync(TokensUri);
        Assert.NotNull(Assert.Single((await after.Content.ReadFromJsonAsync<SummaryBody[]>())!).LastUsedAt);
    }

    [Fact]
    public async Task Token_cannot_create_token()
    {
        await BffLoginFixture.ResetPersonalTokensAsync();
        using var browser = await LoginWithMfaAsync("token.nested");
        var csrf = await BffLoginFixture.CsrfTokenAsync(browser);
        var token = await CreateTokenAsync(browser, csrf, "first", ["records:read"]);

        // No cookie session and no CSRF token: a bearer call reaches the handler and is refused 403.
        using var client = fixture.Factory.CreateClient();
        using var create = new HttpRequestMessage(HttpMethod.Post, TokensUri)
        {
            Content = JsonContent.Create(new { name = "nested", lifetimeDays = 30, scopes = new[] { "records:read" } }),
            Headers = { Host = "hr.egx.test", Authorization = new("Bearer", token) },
        };
        using var created = await client.SendAsync(create);
        Assert.Equal(HttpStatusCode.Forbidden, created.StatusCode);
        Assert.Contains("token_cannot_manage_tokens", await created.Content.ReadAsStringAsync());

        using var list = new HttpRequestMessage(HttpMethod.Get, TokensUri)
        {
            Headers = { Host = "hr.egx.test", Authorization = new("Bearer", token) },
        };
        using var listed = await client.SendAsync(list);
        Assert.Equal(HttpStatusCode.Forbidden, listed.StatusCode);
        Assert.Contains("token_cannot_manage_tokens", await listed.Content.ReadAsStringAsync());

        var tokenId = await new SharedTablesFixture().AdminQuerySingleAsync<Guid>(
            "SELECT id FROM access.personal_tokens LIMIT 1");
        using var revoke = new HttpRequestMessage(HttpMethod.Delete, new Uri(TokensUri, $"/api/account/tokens/{tokenId}"))
        {
            Headers = { Host = "hr.egx.test", Authorization = new("Bearer", token) },
        };
        using var revoked = await client.SendAsync(revoke);
        Assert.Equal(HttpStatusCode.Forbidden, revoked.StatusCode);
        Assert.Contains("token_cannot_manage_tokens", await revoked.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Eleventh_live_token_refused()
    {
        await BffLoginFixture.ResetPersonalTokensAsync();
        using var browser = await LoginWithMfaAsync("token.limit");
        var csrf = await BffLoginFixture.CsrfTokenAsync(browser);
        for (var i = 0; i < 10; i++)
            await CreateTokenAsync(browser, csrf, $"token-{i}", ["records:read"]);

        using var eleventh = await SendAsync(browser, HttpMethod.Post, "/api/account/tokens", csrf,
            new { name = "one-too-many", lifetimeDays = 90, scopes = new[] { "records:read" } });
        Assert.Equal(HttpStatusCode.Conflict, eleventh.StatusCode);
        Assert.Contains("token_limit_reached", await eleventh.Content.ReadAsStringAsync());

        // A revoked token frees its slot.
        var firstId = await new SharedTablesFixture().AdminQuerySingleAsync<Guid>(
            "SELECT id FROM access.personal_tokens ORDER BY created_at, id LIMIT 1");
        using var revoked = await SendAsync(browser, HttpMethod.Delete, $"/api/account/tokens/{firstId}", csrf);
        Assert.Equal(HttpStatusCode.NoContent, revoked.StatusCode);
        await CreateTokenAsync(browser, csrf, "replacement", ["records:read"]);
    }

    [Fact]
    public async Task Token_audit_has_no_secret()
    {
        await BffLoginFixture.ResetPersonalTokensAsync();
        using var browser = await LoginWithMfaAsync("token.audit");
        var csrf = await BffLoginFixture.CsrfTokenAsync(browser);
        var marker = await AuditMarkerAsync();

        var token = await CreateTokenAsync(browser, csrf, "audited", ["records:read", "records:write"]);
        var tokenId = await new SharedTablesFixture().AdminQuerySingleAsync<Guid>(
            "SELECT id FROM access.personal_tokens LIMIT 1");
        using var revoked = await SendAsync(browser, HttpMethod.Delete, $"/api/account/tokens/{tokenId}", csrf);
        Assert.Equal(HttpStatusCode.NoContent, revoked.StatusCode);
        // Idempotent re-revoke does not append a second audit row.
        using var again = await SendAsync(browser, HttpMethod.Delete, $"/api/account/tokens/{tokenId}", csrf);
        Assert.Equal(HttpStatusCode.NoContent, again.StatusCode);

        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token))).ToLowerInvariant();
        var events = await new SharedTablesFixture().AdminQueryAsync<(string EventType, string Actor, string Details)>(
            $"SELECT event_type, actor, details::text FROM audit.audit_records WHERE seq > {marker} ORDER BY seq",
            row => (row.GetString(0), row.GetString(1), row.GetString(2)));
        var tokenEvents = events.Where(e => e.EventType is "token.created" or "token.revoked").ToList();
        Assert.Equal(new[] { "token.created", "token.revoked" }, tokenEvents.Select(e => e.EventType));
        Assert.All(tokenEvents, e =>
        {
            Assert.NotEqual("unknown", e.Actor);
            Assert.DoesNotContain(token, e.Details);
            Assert.DoesNotContain(hash, e.Details);
            Assert.DoesNotContain(token, e.Actor);
            using var details = JsonDocument.Parse(e.Details);
            Assert.Equal("audited", details.RootElement.GetProperty("name").GetString());
            Assert.Equal("records:read,records:write", details.RootElement.GetProperty("scopes").GetString());
            Assert.Equal(tokenId.ToString(), details.RootElement.GetProperty("tokenId").GetString());
            Assert.False(string.IsNullOrWhiteSpace(details.RootElement.GetProperty("application").GetString()));
        });

        // A failed audit append rolls the token insert back: hold the audit hash-chain lock so
        // IAudit.RecordAsync times out (lock_timeout = 2s), then verify no row survived.
        await using var blocker = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await blocker.OpenAsync();
        await using var blockerTx = await blocker.BeginTransactionAsync();
        await using (var lockCmd = new NpgsqlCommand("SELECT pg_advisory_xact_lock(580001)", blocker, blockerTx))
            await lockCmd.ExecuteNonQueryAsync();

        using var failed = await SendAsync(browser, HttpMethod.Post, "/api/account/tokens", csrf,
            new { name = "unaudited", lifetimeDays = 30, scopes = new[] { "records:read" } });
        Assert.Equal(HttpStatusCode.InternalServerError, failed.StatusCode);
        Assert.Contains("audit_unavailable", await failed.Content.ReadAsStringAsync());
        await blockerTx.RollbackAsync();

        Assert.Equal(0L, await new SharedTablesFixture().AdminQuerySingleAsync<long>(
            "SELECT count(*) FROM access.personal_tokens WHERE name = 'unaudited'"));
    }

    [Fact]
    public async Task Shown_once()
    {
        await BffLoginFixture.ResetPersonalTokensAsync();
        using var browser = await LoginWithMfaAsync("token.once");
        var csrf = await BffLoginFixture.CsrfTokenAsync(browser);
        var token = await CreateTokenAsync(browser, csrf, "one-time", ["records:read"]);

        using var list = await browser.GetAsync(TokensUri);
        var json = await list.Content.ReadAsStringAsync();
        Assert.DoesNotContain(token, json);
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token))).ToLowerInvariant();
        Assert.DoesNotContain(hash, json);

        var storedHash = await new SharedTablesFixture().AdminQuerySingleAsync<byte[]>(
            "SELECT token_hash FROM access.personal_tokens LIMIT 1");
        Assert.Equal(hash, Convert.ToHexString(storedHash).ToLowerInvariant());
    }

    public static TheoryData<string> TokenStates() => new() { "valid", "revoked", "expired" };

    [Theory]
    [MemberData(nameof(TokenStates))]
    public async Task Valid_revoked_expired(string state)
    {
        await BffLoginFixture.ResetPersonalTokensAsync();
        using var browser = await LoginWithMfaAsync($"token.{state}");
        var csrf = await BffLoginFixture.CsrfTokenAsync(browser);
        var token = await CreateTokenAsync(browser, csrf, state, ["records:read"]);

        if (state == "revoked")
        {
            var id = await new SharedTablesFixture().AdminQuerySingleAsync<Guid>("SELECT id FROM access.personal_tokens LIMIT 1");
            using var revoke = await SendAsync(browser, HttpMethod.Delete, $"/api/account/tokens/{id}", csrf);
            Assert.Equal(HttpStatusCode.NoContent, revoke.StatusCode);
        }
        else if (state == "expired")
        {
            await new SharedTablesFixture().AdminExecuteAsync(
                "UPDATE access.personal_tokens SET expires_at = now() - interval '1 minute'");
        }

        using var client = fixture.Factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, TokensUri)
        {
            Headers = { Host = "hr.egx.test", Authorization = new("Bearer", token) },
        };
        using var response = await client.SendAsync(request);
        if (state == "valid")
        {
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
            Assert.Contains("token_cannot_manage_tokens", await response.Content.ReadAsStringAsync());
        }
        else
        {
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
            Assert.Contains("Bearer", response.Headers.WwwAuthenticate.ToString());
        }
    }

    [Fact]
    public async Task No_password_grant()
    {
        var endpoints = fixture.Factory.Services.GetRequiredService<IEnumerable<EndpointDataSource>>()
            .SelectMany(source => source.Endpoints).OfType<RouteEndpoint>();
        Assert.DoesNotContain(endpoints, endpoint =>
        {
            var route = endpoint.RoutePattern.RawText ?? "";
            return route.Contains("password", StringComparison.OrdinalIgnoreCase)
                || route.Contains("token", StringComparison.OrdinalIgnoreCase)
                && (route.Contains("login", StringComparison.OrdinalIgnoreCase)
                    || route.Contains("grant", StringComparison.OrdinalIgnoreCase)
                    || route.Contains("password", StringComparison.OrdinalIgnoreCase));
        });

        // The BFF client in the dev realm has the OAuth password grant disabled.
        var realm = await fixture.Realm.RealmAsync();
        Assert.Equal("browser-partner-mfa", realm.GetProperty("browserFlow").GetString());
        using var http = new HttpClient();
        using var response = await http.PostAsync($"{fixture.Realm.Authority}/protocol/openid-connect/token",
            new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "password",
                ["client_id"] = KeycloakRealm.ClientId,
                ["client_secret"] = KeycloakRealm.ClientSecret,
                ["username"] = KeycloakRealm.Username,
                ["password"] = KeycloakRealm.UserPassword,
            }));
        Assert.True(response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized);
        Assert.DoesNotContain("access_token", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Personal_tokens_are_isolated_by_application()
    {
        await BffLoginFixture.ResetPersonalTokensAsync();
        var db = new SharedTablesFixture();
        var appA = await db.AdminQuerySingleAsync<Guid>("SELECT id FROM applications.applications WHERE slug = 'hr'");
        var appB = await db.AdminQuerySingleAsync<Guid>("SELECT id FROM applications.applications WHERE slug = 'procurement'");
        var userId = Guid.NewGuid();
        var tokens = fixture.Factory.Services.GetRequiredService<IPersonalTokens>();

        var first = await tokens.CreateAsync(appA, userId, "hr-token", ["records:read"], TimeSpan.FromDays(30), "roles-hash");
        await tokens.CreateAsync(appB, userId, "procurement-token", ["records:read"], TimeSpan.FromDays(30), "roles-hash");

        var listedA = await tokens.ListAsync(appA, userId, canAdminister: false);
        Assert.Equal("hr-token", Assert.Single(listedA).Name);
        var listedB = await tokens.ListAsync(appB, userId, canAdminister: false);
        Assert.Equal("procurement-token", Assert.Single(listedB).Name);

        // Another user in the same Application cannot see or revoke the owner's token.
        var stranger = Guid.NewGuid();
        Assert.Empty(await tokens.ListAsync(appA, stranger, canAdminister: false));
        Assert.False(await tokens.RevokeAsync(appA, stranger, canAdminister: false, first.Id));
        Assert.NotNull(await tokens.AuthenticateAsync(first.Token));

        // A platform Admin (granted manage on PersonalToken) can list and revoke across owners,
        // while the database role still sees only the current Application.
        await using var adminConn = new NpgsqlConnection(ModuleSchemaFixture.ConnectionStringFor("access"));
        await adminConn.OpenAsync();
        await using var adminTx = await adminConn.BeginTransactionAsync();
        await using (var scope = new NpgsqlCommand(
            "SELECT set_config('app.application_id', $1, true), set_config('app.user_id', $2, true), set_config('app.partner_mode', 'internal', true)",
            adminConn, adminTx))
        {
            scope.Parameters.AddWithValue(appB.ToString());
            scope.Parameters.AddWithValue(stranger.ToString());
            await scope.ExecuteNonQueryAsync();
        }
        await using (var strangerRead = new NpgsqlCommand("SELECT count(*) FROM access.personal_tokens", adminConn, adminTx))
            Assert.Equal(0L, await strangerRead.ExecuteScalarAsync());
        await using (var adminFlag = new NpgsqlCommand("SELECT set_config('app.token_admin', 'on', true)", adminConn, adminTx))
            await adminFlag.ExecuteNonQueryAsync();
        await using (var adminRead = new NpgsqlCommand("SELECT count(*) FROM access.personal_tokens", adminConn, adminTx))
            Assert.Equal(1L, await adminRead.ExecuteScalarAsync());
        await adminTx.RollbackAsync();

        Assert.True(await tokens.RevokeAsync(appA, stranger, canAdminister: true, first.Id));
    }

    private async Task<HttpClient> LoginWithMfaAsync(string username)
    {
        var password = "mfa-dev-only-password";
        await fixture.Realm.CreateMfaUserAsync(username, password);
        var browser = fixture.CreateBrowser();
        var login = await KeycloakBrowser.EnrolThenLoginWithOtpAsync(
            () => fixture.CreateBrowser(), browser, new Uri(BffLoginFixture.HrOrigin, "/bff/login"), username, password);
        var callbackBody = login.Callback is null ? "<null>" : await login.Callback.Content.ReadAsStringAsync();
        Assert.True(login.LoggedIn && login.UsedCredentials,
            $"MFA login failed for {username}: {login.Callback?.StatusCode} {callbackBody}");
        return browser;
    }

    private async Task<string> CreateTokenAsync(HttpClient browser, string csrf, string name, string[] scopes)
    {
        using var created = await SendAsync(browser, HttpMethod.Post, "/api/account/tokens", csrf,
            new { name, lifetimeDays = 90, scopes });
        Assert.True(created.StatusCode == HttpStatusCode.Created,
            $"create failed: {(int)created.StatusCode} {await created.Content.ReadAsStringAsync()}");
        return (await created.Content.ReadFromJsonAsync<CreatedBody>())!.Token;
    }

    private static async Task<HttpResponseMessage> SendAsync(HttpClient browser, HttpMethod method,
        string path, string csrf, object? payload = null)
    {
        using var request = new HttpRequestMessage(method, new Uri(BffLoginFixture.HrOrigin, path));
        if (payload is not null)
            request.Content = JsonContent.Create(payload);
        request.Headers.Add("X-CSRF-Token", csrf);
        return await browser.SendAsync(request);
    }

    private static async Task<long> AuditMarkerAsync()
    {
        await using var conn = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand("SELECT coalesce(max(seq), 0) FROM audit.audit_records", conn);
        return (long)(await cmd.ExecuteScalarAsync())!;
    }

    private sealed record CreatedBody(Guid Id, string Name, string Token, string[] Scopes, DateTimeOffset ExpiresAt);
    private sealed record SummaryBody(Guid Id, string Name, string[] Scopes, DateTimeOffset? LastUsedAt,
        DateTimeOffset ExpiresAt, DateTimeOffset CreatedAt, DateTimeOffset? RevokedAt);
}
