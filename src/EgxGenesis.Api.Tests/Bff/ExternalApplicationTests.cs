using System.Net;
using System.Net.Http.Json;
using System.Globalization;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using EgxGenesis.Api.Auth;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace EgxGenesis.Api.Tests.Bff;

/// <summary>
/// Issue #76 (ADR-0027): an Application is marked External and its flag is audited; the internet
/// gateway may reach only an External Application's Runtime; and in Production a sensitive
/// action needs a login no older than five minutes.
/// In the Postgres collection because the registry and the audit trail are shared tables.
/// </summary>
[Collection("Postgres")]
public sealed class ExternalApplicationTests(BffLoginFixture fixture) : IClassFixture<BffLoginFixture>
{
    private static readonly Uri PlatformOrigin = new($"https://{BffLoginFixture.PlatformDomain}");
    private const string AdminUsername = "sara.adel";
    private const string AdminPassword = "sara-dev-only";

    [Fact]
    public async Task External_toggle_audited()
    {
        using var browser = fixture.CreateBrowser();
        await LoginAsync(browser, PlatformOrigin, AdminUsername, AdminPassword);
        var slug = NewSlug();
        using var created = await SendAsync(browser, HttpMethod.Post,
            new Uri(PlatformOrigin, "/api/admin/applications"), new { slug, name = "External Pilot" });
        Assert.True(created.StatusCode == HttpStatusCode.Created,
            $"create: {(int)created.StatusCode} {await created.Content.ReadAsStringAsync()}");
        var applicationId = await ScalarAsync<Guid>("SELECT id FROM applications.applications WHERE slug = $1", slug);

        var marker = await ScalarAsync<long>("SELECT coalesce(max(seq), 0) FROM audit.audit_records");
        using var enabled = await SendAsync(browser, HttpMethod.Put,
            new Uri(PlatformOrigin, $"/api/admin/applications/{slug}/external"), new { external = true });
        Assert.Equal(HttpStatusCode.NoContent, enabled.StatusCode);
        Assert.True(await ScalarAsync<bool>("SELECT external FROM applications.applications WHERE id = $1", applicationId));

        var events = await AuditEventsAsync(marker, "application.external_changed");
        var changed = Assert.Single(events);
        Assert.Equal(AdminUsername, changed.Username);
        Assert.Equal(applicationId.ToString(), changed.Application);
        Assert.Equal(slug, changed.ApplicationSlug);
        Assert.Equal("True", changed.External);

        using var disabled = await SendAsync(browser, HttpMethod.Put,
            new Uri(PlatformOrigin, $"/api/admin/applications/{slug}/external"), new { external = false });
        Assert.Equal(HttpStatusCode.NoContent, disabled.StatusCode);
        Assert.False(await ScalarAsync<bool>("SELECT external FROM applications.applications WHERE id = $1", applicationId));

        using var unknown = await SendAsync(browser, HttpMethod.Put,
            new Uri(PlatformOrigin, $"/api/admin/applications/{NewSlug()}/external"), new { external = true });
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);

        // A non-Admin cannot change the flag; an anonymous caller gets 401 before validation.
        using (var member = fixture.CreateBrowser())
        {
            // #358: the platform Admin API lives on the platform domain.
            await LoginAsync(member, PlatformOrigin, KeycloakRealm.Username,
                KeycloakRealm.UserPassword);
            using var denied = await SendAsync(member, HttpMethod.Put,
                new Uri(PlatformOrigin, $"/api/admin/applications/{slug}/external"),
                new { external = true });
            Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        }
        using (var anonymous = fixture.CreateBrowser())
        {
            using var denied = await anonymous.PutAsJsonAsync(
                new Uri(PlatformOrigin, $"/api/admin/applications/{slug}/external"), new { external = true });
            Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);
        }
    }

    [Fact]
    public async Task Host_gating()
    {
        var internalApp = NewSlug();
        var externalApp = NewSlug();
        await ExecuteAsync("INSERT INTO applications.applications (slug, name) VALUES ($1, 'Internal'), ($2, 'External')",
            internalApp, externalApp);
        await ExecuteAsync("UPDATE applications.applications SET external = true WHERE slug = $1", externalApp);

        using var gateway = GatewayHost(remote: "127.0.0.1", sources: "127.0.0.1/32");
        using var browser = fixture.CreateBrowser(gateway);

        // The platform domain carries nothing on the internet path: Task Inbox, Studio and the
        // Admin API are unreachable, whatever the caller's token says.
        using var platform = await SendAsync(browser, HttpMethod.Get, new Uri(PlatformOrigin, "/bff/user"),
            body: null, edge: true);
        Assert.Equal(HttpStatusCode.NotFound, platform.StatusCode);
        Assert.Equal("external_application_only", await ErrorAsync(platform));

        // A non-External Application refuses gateway traffic; the External one answers normally.
        using var internalHost = await SendAsync(browser, HttpMethod.Get,
            new Uri($"https://{internalApp}.{BffLoginFixture.PlatformDomain}/bff/user"), body: null, edge: true);
        Assert.Equal(HttpStatusCode.NotFound, internalHost.StatusCode);
        using var externalHost = await SendAsync(browser, HttpMethod.Get,
            new Uri($"https://{externalApp}.{BffLoginFixture.PlatformDomain}/bff/user"), body: null, edge: true);
        Assert.Equal(HttpStatusCode.Unauthorized, externalHost.StatusCode);

        // Without the gateway's marker — or from a peer outside Edge:GatewaySources — nothing changes.
        using var unmarked = await SendAsync(browser, HttpMethod.Get, new Uri(PlatformOrigin, "/bff/user"),
            body: null, edge: false);
        Assert.Equal(HttpStatusCode.Unauthorized, unmarked.StatusCode);
        using var untrustedHost = GatewayHost(remote: "203.0.113.7", sources: "127.0.0.1/32");
        using var outsider = fixture.CreateBrowser(untrustedHost);
        using var untrusted = await SendAsync(outsider, HttpMethod.Get, new Uri(PlatformOrigin, "/bff/user"),
            body: null, edge: true);
        Assert.Equal(HttpStatusCode.Unauthorized, untrusted.StatusCode);

        // Probes and the host-to-host surface stay exempt.
        using var healthz = await SendAsync(browser, HttpMethod.Get, new Uri(PlatformOrigin, "/healthz"),
            body: null, edge: true);
        Assert.Equal(HttpStatusCode.OK, healthz.StatusCode);
        using var internalRefresh = await SendAsync(browser, HttpMethod.Post,
            new Uri(PlatformOrigin, "/internal/releases/refresh"), body: null, edge: true);
        Assert.NotEqual(HttpStatusCode.NotFound, internalRefresh.StatusCode);
    }

    [Fact]
    public async Task Host_gating_uses_the_tcp_peer_not_the_forwarded_client()
    {
        // The gateway is also a trusted proxy, as it must be for the https scheme and the OIDC
        // redirect URIs: UseForwardedHeaders rewrites RemoteIpAddress to the internet client
        // before the host middleware runs. Judging that rewritten address failed open (#76).
        var internalApp = NewSlug();
        var externalApp = NewSlug();
        await ExecuteAsync("INSERT INTO applications.applications (slug, name) VALUES ($1, 'Internal'), ($2, 'External')",
            internalApp, externalApp);
        await ExecuteAsync("UPDATE applications.applications SET external = true WHERE slug = $1", externalApp);

        using var gateway = GatewayHost(
            remote: "127.0.0.1", sources: "127.0.0.1/32", knownProxies: "127.0.0.1");
        using var browser = fixture.CreateBrowser(gateway);
        var forwarded = new Dictionary<string, string>
        {
            ["X-Forwarded-For"] = "203.0.113.7",
            ["X-Forwarded-Proto"] = "https",
        };

        using (var platform = await SendAsync(browser, HttpMethod.Get, new Uri(PlatformOrigin, "/bff/user"),
                   body: null, edge: true, headers: forwarded))
        {
            Assert.Equal(HttpStatusCode.NotFound, platform.StatusCode);
            Assert.Equal("external_application_only", await ErrorAsync(platform));
        }
        using (var internalHost = await SendAsync(browser, HttpMethod.Get,
                   new Uri($"https://{internalApp}.{BffLoginFixture.PlatformDomain}/bff/user"),
                   body: null, edge: true, headers: forwarded))
        {
            Assert.Equal(HttpStatusCode.NotFound, internalHost.StatusCode);
            Assert.Equal("external_application_only", await ErrorAsync(internalHost));
        }
        using (var externalHost = await SendAsync(browser, HttpMethod.Get,
                   new Uri($"https://{externalApp}.{BffLoginFixture.PlatformDomain}/bff/user"),
                   body: null, edge: true, headers: forwarded))
            Assert.Equal(HttpStatusCode.Unauthorized, externalHost.StatusCode);
    }

    [Fact]
    public async Task Step_up_required_for_production_publish()
    {
        // Without waiting five minutes, the reachable stale state is a session whose principal
        // carries no auth_time at all - the rule the issue states ("a missing claim is stale").
        var dropAuthTime = new DropAuthTime();
        await using var host = fixture.Factory.WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Production");
            builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    // Outside Development the host refuses a plain-HTTP OIDC authority; the handler
                    // is pointed at the throwaway HTTP realm once that check has passed (#219).
                    ["Auth:Authority"] = fixture.Realm.Authority.Replace("http://", "https://"),
                    ["Auth:RequireHttpsMetadata"] = "true",
                    ["Platform:InternalToken"] = "step-up-test-token",
                }));
            builder.ConfigureServices(services => services.AddSingleton<IClaimsTransformation>(dropAuthTime));
            builder.ConfigureTestServices(services =>
            {
                services.PostConfigure<Microsoft.AspNetCore.Authentication.OpenIdConnect.OpenIdConnectOptions>(
                    BffAuthentication.OidcScheme, options =>
                    {
                        options.Authority = fixture.Realm.Authority;
                        options.RequireHttpsMetadata = false;
                        options.ConfigurationManager =
                            new Microsoft.IdentityModel.Protocols.ConfigurationManager<
                                Microsoft.IdentityModel.Protocols.OpenIdConnect.OpenIdConnectConfiguration>(
                                $"{fixture.Realm.Authority}/.well-known/openid-configuration",
                                new Microsoft.IdentityModel.Protocols.OpenIdConnect.OpenIdConnectConfigurationRetriever(),
                                new Microsoft.IdentityModel.Protocols.HttpDocumentRetriever(new HttpClient())
                                {
                                    RequireHttps = false,
                                });
                    });
            });
        });
        using var browser = fixture.CreateBrowser(host);
        await LoginAsync(browser, PlatformOrigin, AdminUsername, AdminPassword);

        // Inserted directly: creating through the API would call the Keycloak Admin API, which
        // this host's TLS-only authority configuration does not reach.
        var slug = NewSlug();
        await ExecuteAsync("INSERT INTO applications.applications (slug, name) VALUES ($1, 'Step Up')", slug);

        // A login seconds old passes the gate: Publish reaches its ordinary "no Draft" answer.
        using (var publish = await SendAsync(browser, HttpMethod.Post,
                   new Uri(PlatformOrigin, $"/api/design/applications/{slug}/publish"), body: null))
            Assert.Equal(HttpStatusCode.Conflict, publish.StatusCode);

        dropAuthTime.Active = true;

        using (var stalePublish = await SendAsync(browser, HttpMethod.Post,
                   new Uri(PlatformOrigin, $"/api/design/applications/{slug}/publish"), body: null))
        {
            Assert.Equal(HttpStatusCode.Forbidden, stalePublish.StatusCode);
            Assert.Equal("step_up_required", await ErrorAsync(stalePublish));
        }
        using (var staleRollback = await SendAsync(browser, HttpMethod.Post,
                   new Uri(PlatformOrigin, $"/api/design/applications/{slug}/rollback"),
                   new { releaseNo = 1, reason = "stale session" }))
        {
            Assert.Equal(HttpStatusCode.Forbidden, staleRollback.StatusCode);
            Assert.Equal("step_up_required", await ErrorAsync(staleRollback));
        }

        // The same gate covers granting a role to oneself.
        var adminId = await fixture.Realm.GetUserIdAsync(AdminUsername);
        using (var selfGrant = await SendAsync(browser, HttpMethod.Put,
                   new Uri(PlatformOrigin, $"/api/admin/applications/{slug}/memberships/{adminId}"),
                   new { creator = true, reviewer = true }))
        {
            Assert.Equal(HttpStatusCode.Forbidden, selfGrant.StatusCode);
            Assert.Equal("step_up_required", await ErrorAsync(selfGrant));
        }

        // The five-minute window itself, without a server: an old auth_time is stale, a new one
        // is fresh, and no usable claim is stale.
        var now = DateTimeOffset.UtcNow;
        Assert.True(StepUp.IsFresh(Principal(now.AddMinutes(-1)), now, StepUp.MaxAge));
        Assert.False(StepUp.IsFresh(Principal(now - StepUp.MaxAge - TimeSpan.FromSeconds(1)), now, StepUp.MaxAge));
        Assert.False(StepUp.IsFresh(new ClaimsPrincipal(), now, StepUp.MaxAge));
    }

    private static string NewSlug() => "x" + Guid.NewGuid().ToString("N")[..12];

    private static async Task LoginAsync(HttpClient browser, Uri origin, string username, string password)
    {
        var attempt = await KeycloakBrowser.TryLoginAsync(
            browser, new Uri(origin, "/bff/login"), username, password);
        attempt.Callback?.Dispose();
        Assert.True(attempt.LoggedIn, $"Login as {username} did not complete.");
    }

    private static async Task<HttpResponseMessage> SendAsync(HttpClient browser, HttpMethod method, Uri url,
        object? body, bool? edge = null, IReadOnlyDictionary<string, string>? headers = null)
    {
        using var csrf = await browser.GetAsync(new Uri(url, "/bff/csrf"));
        using var request = new HttpRequestMessage(method, url);
        if (body is not null)
            request.Content = JsonContent.Create(body);
        if (csrf.IsSuccessStatusCode)
        {
            var token = JsonDocument.Parse(await csrf.Content.ReadAsStringAsync())
                .RootElement.GetProperty("token").GetString()!;
            request.Headers.TryAddWithoutValidation("X-CSRF-Token", token);
        }
        if (edge is not null)
            request.Headers.Add("X-Egx-Edge", edge.Value ? "gateway" : "forged");
        foreach (var (name, value) in headers ?? new Dictionary<string, string>())
            request.Headers.TryAddWithoutValidation(name, value);
        return await browser.SendAsync(request);
    }

    private static async Task<string?> ErrorAsync(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<Dictionary<string, string>>())?["error"];

    private WebApplicationFactory<Program> GatewayHost(string remote, string sources, string? knownProxies = null) =>
        fixture.CreateHost(new Dictionary<string, string?>
        {
            ["Edge:GatewaySources"] = sources,
            ["Edge:KnownProxies"] = knownProxies,
        })
            .WithWebHostBuilder(builder => builder.ConfigureServices(services =>
                services.AddTransient<IStartupFilter>(_ => new RemoteAddressStartupFilter(IPAddress.Parse(remote)))));

    private static async Task<T> ScalarAsync<T>(string sql, params object[] args)
    {
        await using var connection = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await connection.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, connection);
        foreach (var argument in args) cmd.Parameters.AddWithValue(argument);
        return (T)(await cmd.ExecuteScalarAsync())!;
    }

    private static async Task ExecuteAsync(string sql, params object[] args)
    {
        await using var connection = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await connection.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, connection);
        foreach (var argument in args) cmd.Parameters.AddWithValue(argument);
        await cmd.ExecuteNonQueryAsync();
    }

    private static ClaimsPrincipal Principal(DateTimeOffset authTime) => new(new ClaimsIdentity(
        [new Claim("auth_time", authTime.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture))],
        "cookie"));

    // Drops the auth_time claim the way a session older than the last interactive login loses it.
    private sealed class DropAuthTime : IClaimsTransformation
    {
        public bool Active { get; set; }

        public Task<ClaimsPrincipal> TransformAsync(ClaimsPrincipal principal) =>
            Task.FromResult(Active
                ? new ClaimsPrincipal(principal.Identities.Select(identity => new ClaimsIdentity(
                    identity.Claims.Where(claim => claim.Type != "auth_time"), identity.AuthenticationType)))
                : principal);
    }

    // TestServer has no socket: this stands in for the peer address the gateway's CIDRs match.
    private sealed class RemoteAddressStartupFilter(IPAddress remote) : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use(async (context, nextMiddleware) =>
            {
                context.Connection.RemoteIpAddress = remote;
                await nextMiddleware();
            });
            next(app);
        };
    }

    private sealed record AuditRow(string EventType, string Actor, string? Username, string? Application,
        string? ApplicationSlug, string? External);

    private static async Task<List<AuditRow>> AuditEventsAsync(long marker, string eventType)
    {
        await using var connection = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await connection.OpenAsync();
        await using var cmd = new NpgsqlCommand(
            """
            SELECT event_type, actor, details->>'username', details->>'application',
                   details->>'application_slug', details->>'external'
            FROM audit.audit_records WHERE seq > $1 AND event_type = $2 ORDER BY seq
            """, connection);
        cmd.Parameters.AddWithValue(marker);
        cmd.Parameters.AddWithValue(eventType);
        var rows = new List<AuditRow>();
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            rows.Add(new AuditRow(reader.GetString(0), reader.GetString(1),
                reader.IsDBNull(2) ? null : reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3),
                reader.IsDBNull(4) ? null : reader.GetString(4),
                reader.IsDBNull(5) ? null : reader.GetString(5)));
        return rows;
    }
}
