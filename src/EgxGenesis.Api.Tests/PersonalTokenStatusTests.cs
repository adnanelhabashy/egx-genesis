using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using EgxGenesis.Api.Tests.Bff;
using EgxGenesis.Modules.Access;
using EgxGenesis.Persistence;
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

    [Fact]
    public async Task Listener_polls_keycloak_admin_events()
    {
        await BffLoginFixture.ResetPersonalTokensAsync();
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
        await BffLoginFixture.ResetPersonalTokensAsync();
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
