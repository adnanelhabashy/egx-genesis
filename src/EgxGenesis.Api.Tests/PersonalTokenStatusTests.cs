using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using EgxGenesis.Api.Auth;
using EgxGenesis.Api.Tests.Bff;
using EgxGenesis.Modules.Access;
using EgxGenesis.Modules.Applications;
using EgxGenesis.Persistence;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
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
        var userId = await Realm.CreateMfaUserAsync(name, password);
        var login = await KeycloakBrowser.EnrolThenLoginWithOtpAsync(
            () => CreateBrowser(), browser, new Uri(BffLoginFixture.HrOrigin, "/bff/login"), name, password);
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

    [Fact]
    public async Task Listener_polls_keycloak_admin_events()
    {
        await PersonalTokenStatusFixture.ResetCacheAsync();

        using var browser = fixture.CreateBrowser();
        var (token, userId, _) = await fixture.CreatePersonalTokenAsync(browser);

        try
        {
            // Warm the cache so the user has a fresh enabled row.
            using (var before = await SendBearerAsync(fixture.Factory, token))
                Assert.Equal(HttpStatusCode.Forbidden, before.StatusCode);

            var cache = fixture.Factory.Services.GetRequiredService<IUserStatusCache>();
            var poller = fixture.Factory.Services.GetRequiredService<KeycloakStatusPoller>();
            Assert.NotNull(await cache.GetAsync(userId));

            // Capture real UTC wall time before the Keycloak admin change (Keycloak stamps events with real time).
            var since = DateTimeOffset.UtcNow.AddSeconds(-5);
            await fixture.Realm.SetUserEnabledAsync(userId, false);

            var evicted = await poller.PollOnceAsync(since);
            Assert.True(evicted >= 1, $"Expected at least one evicted user id from admin events, got {evicted}.");
            Assert.Null(await cache.GetAsync(userId));

            // Without advancing the clock at all, the very next bearer call refreshes from Keycloak and returns 401.
            using var afterPoll = await SendBearerAsync(fixture.Factory, token);
            Assert.Equal(HttpStatusCode.Unauthorized, afterPoll.StatusCode);
        }
        finally
        {
            await fixture.Realm.SetUserEnabledAsync(userId, true);
            await PersonalTokenStatusFixture.ResetCacheAsync();
        }
    }

    [Fact]
    public async Task Listener_down_still_bounded()
    {
        await PersonalTokenStatusFixture.ResetCacheAsync();

        using var browser = fixture.CreateBrowser();
        var (token, userId, _) = await fixture.CreatePersonalTokenAsync(browser);

        try
        {
            using (var initial = await SendBearerAsync(fixture.Factory, token))
                Assert.Equal(HttpStatusCode.Forbidden, initial.StatusCode);

            // Disable user in Keycloak with no listener running.
            await fixture.Realm.SetUserEnabledAsync(userId, false);

            // 1 second before the 5-minute bound: still served from cache (no per-request Keycloak call).
            fixture.Clock.Advance(TimeSpan.FromSeconds(299));
            using (var justBefore = await SendBearerAsync(fixture.Factory, token))
                Assert.Equal(HttpStatusCode.Forbidden, justBefore.StatusCode);

            // At the 5-minute bound: cache entry expires, Keycloak is checked, token is rejected.
            fixture.Clock.Advance(TimeSpan.FromSeconds(1));
            using var atBound = await SendBearerAsync(fixture.Factory, token);
            Assert.Equal(HttpStatusCode.Unauthorized, atBound.StatusCode);
        }
        finally
        {
            await fixture.Realm.SetUserEnabledAsync(userId, true);
            await PersonalTokenStatusFixture.ResetCacheAsync();
        }
    }

    [Fact]
    public async Task Listener_runs_the_poller()
    {
        var targetUser = Guid.NewGuid();

        // 1. Config gating: when Keycloak:AdminBaseUrl / AdminClientSecret are unset, listener logs and never polls.
        var disabledClock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var disabledAdmin = new RecordingKeycloakAdmin([targetUser]);
        var disabledCache = new RecordingStatusCache();
        await using (var worker = EgxGenesis.Worker.WorkerHost.Build(
            [
                "--Workflows:ConnectionString=",
                "--Access:ConnectionString=",
                "--Keycloak:AdminBaseUrl=",
                "--Keycloak:AdminClientSecret=",
            ],
            services =>
            {
                services.AddSingleton<TimeProvider>(disabledClock);
                services.AddSingleton<IKeycloakAdmin>(disabledAdmin);
                services.AddSingleton<IUserStatusCache>(disabledCache);
            }))
        {
            await worker.StartAsync();
            disabledClock.Advance(TimeSpan.FromMinutes(2));
            await Task.Delay(TimeSpan.FromMilliseconds(50));
            Assert.Equal(0, disabledAdmin.PollCalls);
            Assert.Empty(disabledCache.EvictedUsers);
            await worker.StopAsync();
        }

        // 2. Configured: advances on UserStatus:PollSeconds (15s) using TimeProvider and evicts changed users.
        var activeClock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var activeAdmin = new RecordingKeycloakAdmin([targetUser]);
        var activeCache = new RecordingStatusCache();
        await using (var worker = EgxGenesis.Worker.WorkerHost.Build(
            [
                "--Workflows:ConnectionString=",
                "--Access:ConnectionString=",
                "--Keycloak:AdminBaseUrl=http://127.0.0.1:8080",
                "--Keycloak:AdminRealm=egx-genesis",
                "--Keycloak:AdminClientId=egx-user-status",
                "--Keycloak:AdminClientSecret=test-only-secret",
                "--UserStatus:PollSeconds=15",
            ],
            services =>
            {
                services.AddSingleton<TimeProvider>(activeClock);
                services.AddSingleton<IKeycloakAdmin>(activeAdmin);
                services.AddSingleton<IUserStatusCache>(activeCache);
            }))
        {
            await worker.StartAsync();

            for (var attempt = 0; ; attempt++)
            {
                if (activeAdmin.PollCalls >= 2 && activeCache.EvictedUsers.Contains(targetUser))
                    break;
                Assert.True(attempt < 100,
                    $"KeycloakStatusListener did not complete 2 polls (polls={activeAdmin.PollCalls}, evicted={activeCache.EvictedUsers.Count}).");
                activeClock.Advance(TimeSpan.FromSeconds(15));
                await Task.Delay(TimeSpan.FromMilliseconds(20));
            }

            Assert.True(activeAdmin.SinceArguments.Count >= 2);
            Assert.True(activeAdmin.SinceArguments[1] > activeAdmin.SinceArguments[0],
                "Expected the second poll to advance the since cursor.");
            await worker.StopAsync();
        }
    }

    [Fact]
    public async Task Platform_revoke_evicts()
    {
        await PersonalTokenStatusFixture.ResetCacheAsync();

        var apps = fixture.Factory.Services.GetRequiredService<IApplications>();
        var access = fixture.Factory.Services.GetRequiredService<IAccess>();
        var cache = fixture.Factory.Services.GetRequiredService<IUserStatusCache>();

        var slug = "r" + Guid.NewGuid().ToString("N")[..12];
        var app = (await apps.CreateAsync(slug, "Revoke Evict Target"))!;
        await access.DefineRoleAsync(app.Id, "examiner");

        using var targetBrowser = fixture.CreateBrowser();
        var (token, userId, _) = await fixture.CreatePersonalTokenAsync(targetBrowser);
        await access.GrantRoleToUserAsync(app.Id, "examiner", userId);
        await access.GrantRoleToGroupAsync(app.Id, "examiner", "egx-admins");

        using var adminBrowser = fixture.CreateBrowser();
        var adminLogin = await KeycloakBrowser.TryLoginAsync(
            adminBrowser, new Uri(BffLoginFixture.PlatformOrigin, "/bff/login"), "sara.adel", "sara-dev-only");
        Assert.True(adminLogin.LoggedIn, "Admin login did not complete.");

        try
        {
            // 1. Warm the status cache for the user.
            using (var warm = await SendBearerAsync(fixture.Factory, token))
                Assert.Equal(HttpStatusCode.Forbidden, warm.StatusCode);
            var cachedBefore = await cache.GetAsync(userId);
            Assert.NotNull(cachedBefore);

            // 2. Rolled-back user role revoke must NOT evict the cache entry (transactional atomicity).
            await using (var rolledBackTx = await access.BeginAsync(app.Id))
            {
                Assert.True(await access.RevokeRoleFromUserAsync(rolledBackTx, app.Id, "examiner", userId));
                await rolledBackTx.Transaction.RollbackAsync();
            }
            Assert.NotNull(await cache.GetAsync(userId));

            // 3. Committed user role revoke via Admin API evicts the user's cache entry.
            var csrf = await BffLoginFixture.CsrfTokenAsync(adminBrowser, BffLoginFixture.PlatformOrigin);
            using (var revokeUserReq = new HttpRequestMessage(HttpMethod.Delete,
                new Uri(BffLoginFixture.PlatformOrigin, $"/api/admin/applications/{slug}/roles/examiner/grants/user/{userId}")))
            {
                revokeUserReq.Headers.Add("X-CSRF-Token", csrf);
                using var revokeUserRes = await adminBrowser.SendAsync(revokeUserReq);
                Assert.Equal(HttpStatusCode.NoContent, revokeUserRes.StatusCode);
            }
            Assert.Null(await cache.GetAsync(userId));

            // 4. Re-warm cache, then revoke a group grant: every cached row is marked stale (-infinity).
            fixture.Clock.Advance(TimeSpan.FromSeconds(10));
            using (var rewarmed = await SendBearerAsync(fixture.Factory, token))
                Assert.Equal(HttpStatusCode.Forbidden, rewarmed.StatusCode);
            var cachedAfterRewarm = await cache.GetAsync(userId);
            Assert.NotNull(cachedAfterRewarm);
            Assert.NotEqual(DateTimeOffset.MinValue, cachedAfterRewarm.CheckedAt);

            using (var revokeGroupReq = new HttpRequestMessage(HttpMethod.Delete,
                new Uri(BffLoginFixture.PlatformOrigin, $"/api/admin/applications/{slug}/roles/examiner/grants/group/egx-admins")))
            {
                revokeGroupReq.Headers.Add("X-CSRF-Token", csrf);
                using var revokeGroupRes = await adminBrowser.SendAsync(revokeGroupReq);
                Assert.Equal(HttpStatusCode.NoContent, revokeGroupRes.StatusCode);
            }

            var staleAfterGroupRevoke = await cache.GetAsync(userId);
            Assert.NotNull(staleAfterGroupRevoke);
            Assert.Equal(DateTimeOffset.MinValue, staleAfterGroupRevoke.CheckedAt);

            // Next token call refreshes the stale entry from Keycloak.
            fixture.Clock.Advance(TimeSpan.FromSeconds(5));
            using (var refreshedCall = await SendBearerAsync(fixture.Factory, token))
                Assert.Equal(HttpStatusCode.Forbidden, refreshedCall.StatusCode);
            var refreshed = await cache.GetAsync(userId);
            Assert.NotNull(refreshed);
            Assert.True(refreshed.CheckedAt > cachedAfterRewarm.CheckedAt);
        }
        finally
        {
            await PersonalTokenStatusFixture.ResetCacheAsync();
        }
    }

    [Fact]
    public async Task Keycloak_outage_does_not_fail_open()
    {
        await PersonalTokenStatusFixture.ResetCacheAsync();

        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var stubAdmin = new ToggleableKeycloakAdmin();
        await using var host = fixture.Bff.CreateHost().WithWebHostBuilder(b =>
            b.ConfigureServices(s =>
            {
                s.AddSingleton<TimeProvider>(clock);
                s.AddSingleton<IKeycloakAdmin>(stubAdmin);
            }));

        using var browser = fixture.CreateBrowser(host);
        var (token, userId, _) = await fixture.CreatePersonalTokenAsync(browser);
        var expectedHash = ApplicationRolesHash.Compute([], []);
        stubAdmin.Status = new KeycloakUserStatus(true, expectedHash);

        var cache = host.Services.GetRequiredService<IUserStatusCache>();
        try
        {
            // 1. Keycloak up: first call succeeds and caches enabled status at T0.
            using (var initial = await SendBearerAsync(host, token))
                Assert.Equal(HttpStatusCode.Forbidden, initial.StatusCode);
            var cachedAtT0 = await cache.GetAsync(userId);
            Assert.NotNull(cachedAtT0);
            Assert.True(cachedAtT0.Enabled);

            // 2. Keycloak goes down: inside the 5-minute bound the cached entry still serves.
            stubAdmin.Available = false;
            clock.Advance(TimeSpan.FromMinutes(4));
            using (var duringOutageInBound = await SendBearerAsync(host, token))
                Assert.Equal(HttpStatusCode.Forbidden, duringOutageInBound.StatusCode);

            // 3. Past the 5-minute bound while Keycloak is still down: fails closed (401) and writes no row.
            clock.Advance(TimeSpan.FromMinutes(1));
            using (var pastBoundOutage = await SendBearerAsync(host, token))
                Assert.Equal(HttpStatusCode.Unauthorized, pastBoundOutage.StatusCode);

            var rowAfterOutage = await cache.GetAsync(userId);
            Assert.NotNull(rowAfterOutage);
            Assert.Equal(cachedAtT0.CheckedAt, rowAfterOutage.CheckedAt);

            // 4. Cold cache during outage: returns 401 and writes no row.
            await cache.EvictAsync(userId);
            using (var coldOutage = await SendBearerAsync(host, token))
                Assert.Equal(HttpStatusCode.Unauthorized, coldOutage.StatusCode);
            Assert.Null(await cache.GetAsync(userId));
        }
        finally
        {
            await PersonalTokenStatusFixture.ResetCacheAsync();
        }
    }

    [Fact]
    public async Task Roles_hash_mismatch_is_401()
    {
        await PersonalTokenStatusFixture.ResetCacheAsync();

        using var browser = fixture.CreateBrowser();
        var (token, userId, _) = await fixture.CreatePersonalTokenAsync(browser);

        try
        {
            // Token authenticates before Keycloak group change.
            using (var before = await SendBearerAsync(fixture.Factory, token))
                Assert.Equal(HttpStatusCode.Forbidden, before.StatusCode);

            // Mutate the user's Keycloak group membership, then advance past the 5-minute bound.
            await fixture.Realm.AddUserToGroupAsync(userId, "egx-admins");
            fixture.Clock.Advance(TimeSpan.FromMinutes(5));

            // Refreshed applicationRolesHash differs from the token's stored hash -> 401.
            using var afterGroupChange = await SendBearerAsync(fixture.Factory, token);
            Assert.Equal(HttpStatusCode.Unauthorized, afterGroupChange.StatusCode);
            Assert.Contains("Bearer", afterGroupChange.Headers.WwwAuthenticate.ToString());
        }
        finally
        {
            await PersonalTokenStatusFixture.ResetCacheAsync();
        }
    }

    [Fact]
    public async Task Token_claims_include_scopes_and_roles_hash()
    {
        await PersonalTokenStatusFixture.ResetCacheAsync();

        using var browser = fixture.CreateBrowser();
        var (token, userId, _) = await fixture.CreatePersonalTokenAsync(browser, scopes: ["records:read", "tasks:complete"]);
        var expectedHash = ApplicationRolesHash.Compute([], []);

        var apps = fixture.Factory.Services.GetRequiredService<IApplications>();
        var hr = (await apps.FindBySlugAsync("hr"))!;

        await using var scope = fixture.Factory.Services.CreateAsyncScope();
        var httpContext = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
        httpContext.Request.Headers.Authorization = $"Bearer {token}";
        httpContext.Items[ApplicationHost.ApplicationItemKey] = hr;

        var auth = scope.ServiceProvider.GetRequiredService<IAuthenticationService>();
        var result = await auth.AuthenticateAsync(httpContext, TokenAuthentication.Scheme);

        Assert.True(result.Succeeded, result.Failure?.Message);
        Assert.Equal(userId.ToString(), result.Principal!.FindFirst("sub")?.Value);
        Assert.Equal(expectedHash, result.Principal.FindFirst("application_roles_hash")?.Value);
        Assert.False(string.IsNullOrWhiteSpace(result.Principal.FindFirst("token_id")?.Value));
        Assert.Equal(
            new[] { "records:read", "tasks:complete" },
            result.Principal.FindAll("scope").Select(c => c.Value).OrderBy(v => v, StringComparer.Ordinal).ToArray());
    }

    [Fact]
    public async Task UserStatusCache_is_migrator_owned_and_access_only()
    {
        var db = new SharedTablesFixture();
        var meta = await db.AdminQueryAsync(
            """
            SELECT pg_get_userbyid(c.relowner), c.relrowsecurity
            FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
            WHERE n.nspname = 'access' AND c.relname = 'user_status_cache'
            """,
            r => (Owner: r.GetString(0), Rls: r.GetBoolean(1)));
        var row = Assert.Single(meta);
        Assert.Equal("egx_migrator", row.Owner);
        Assert.False(row.Rls);

        await using var foreignConn = new NpgsqlConnection(ModuleSchemaFixture.ConnectionStringFor("records"));
        await foreignConn.OpenAsync();
        await using var cmd = new NpgsqlCommand("SELECT count(*) FROM access.user_status_cache", foreignConn);
        var ex = await Assert.ThrowsAsync<PostgresException>(() => cmd.ExecuteScalarAsync());
        Assert.Equal("42501", ex.SqlState);
    }

    [Fact]
    public void ApplicationRolesHash_normalizes_groups_and_roles_identically()
    {
        var claims = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim("groups", "egx-admins"),
            new Claim("groups", "/finance"),
            new Claim("realm_access", JsonSerializer.Serialize(new { roles = new[] { "analyst", "default-roles-egx-genesis", "offline_access" } })),
            new Claim("role", "approver"),
        ]));

        var fromClaims = ApplicationRolesHash.FromPrincipal(claims);
        var fromAdminApi = ApplicationRolesHash.Compute(
            ["/finance", "/egx-admins"],
            ["approver", "analyst", "default-roles-egx-bff-test-1234", "uma_authorization"]);

        Assert.Equal(fromClaims, fromAdminApi);
        Assert.NotEqual(fromClaims, ApplicationRolesHash.Compute(["/finance"], ["approver", "analyst"]));
    }

    private sealed class ToggleableKeycloakAdmin : IKeycloakAdmin
    {
        public bool Available { get; set; } = true;
        public KeycloakUserStatus? Status { get; set; }

        public Task<KeycloakUserStatus?> GetUserStatusAsync(Guid userId, CancellationToken cancellationToken = default)
        {
            if (!Available)
                throw new HttpRequestException("Keycloak unreachable (simulated outage).");
            return Task.FromResult(Status);
        }

        public Task<IReadOnlyList<Guid>> GetChangedUserIdsAsync(DateTimeOffset since,
            CancellationToken cancellationToken = default)
        {
            if (!Available)
                throw new HttpRequestException("Keycloak unreachable (simulated outage).");
            return Task.FromResult<IReadOnlyList<Guid>>([]);
        }
    }

    private sealed class RecordingKeycloakAdmin(IReadOnlyList<Guid> changedUsers) : IKeycloakAdmin
    {
        private int pollCalls;
        public int PollCalls => Volatile.Read(ref pollCalls);
        public ConcurrentQueue<DateTimeOffset> SinceQueue { get; } = new();
        public IReadOnlyList<DateTimeOffset> SinceArguments => SinceQueue.ToArray();

        public Task<KeycloakUserStatus?> GetUserStatusAsync(Guid userId, CancellationToken cancellationToken = default) =>
            Task.FromResult<KeycloakUserStatus?>(new KeycloakUserStatus(true, ""));

        public Task<IReadOnlyList<Guid>> GetChangedUserIdsAsync(DateTimeOffset since,
            CancellationToken cancellationToken = default)
        {
            SinceQueue.Enqueue(since);
            Interlocked.Increment(ref pollCalls);
            return Task.FromResult(changedUsers);
        }
    }

    private sealed class RecordingStatusCache : IUserStatusCache
    {
        public ConcurrentBag<Guid> EvictedUsers { get; } = [];

        public Task<UserStatus?> GetAsync(Guid userId, CancellationToken cancellationToken = default) =>
            Task.FromResult<UserStatus?>(null);

        public Task<UserStatus> GetOrRefreshAsync(Guid userId, CancellationToken cancellationToken = default) =>
            Task.FromResult(new UserStatus(true, "", DateTimeOffset.UtcNow));

        public Task SetAsync(Guid userId, bool enabled, string applicationRolesHash, DateTimeOffset checkedAt,
            CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task EvictAsync(Guid userId, CancellationToken cancellationToken = default)
        {
            EvictedUsers.Add(userId);
            return Task.CompletedTask;
        }

        public Task EvictAsync(ApplicationTransaction tx, Guid userId, CancellationToken cancellationToken = default)
        {
            EvictedUsers.Add(userId);
            return Task.CompletedTask;
        }

        public Task EvictAllAsync(ApplicationTransaction tx, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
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
