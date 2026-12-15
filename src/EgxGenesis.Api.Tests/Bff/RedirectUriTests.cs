using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using EgxGenesis.Modules.Access;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace EgxGenesis.Api.Tests.Bff;

/// <summary>
/// Issue #218: creating an Application registers <c>https://{slug}.{domain}/signin-oidc</c> on
/// the BFF's Keycloak client, a slug change replaces it, and a Keycloak outage fails the write
/// closed. The tests share one realm, so each removes the URIs it added in a finally.
/// </summary>
[Collection("Postgres")]
public sealed class RedirectUriTests(BffLoginFixture fixture) : IClassFixture<BffLoginFixture>
{
    private static readonly Uri PlatformOrigin = new($"https://{BffLoginFixture.PlatformDomain}");
    private const string AdminUsername = "sara.adel";
    private const string AdminPassword = "sara-dev-only";

    [Fact]
    public async Task Creating_an_application_registers_its_uri()
    {
        using var browser = fixture.CreateBrowser();
        await LoginAsync(browser);
        var slug = NewSlug();
        try
        {
            using var created = await SendAdminAsync(browser, HttpMethod.Post,
                new Uri(PlatformOrigin, "/api/admin/applications"), new { slug, name = "Redirect URI" });
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
            Assert.Contains(UriFor(slug), await fixture.Realm.RedirectUrisAsync(KeycloakRealm.ClientId));
            // Signing out of the new host needs its own post-logout callback.
            Assert.Contains(UriFor(slug).Replace("/signin-oidc", "/signout-callback-oidc"),
                await fixture.Realm.PostLogoutUrisAsync());
        }
        finally
        {
            await fixture.Realm.RemoveRedirectUrisAsync(UriFor(slug));
        }
    }

    [Fact]
    public async Task Creating_an_application_registers_its_elsa_studio_uri()
    {
        // #363: the Workflow designer logs in through the elsa-studio client on its own port.
        using var host = fixture.CreateHost(ElsaStudio());
        using var browser = fixture.CreateBrowser(host);
        await LoginAsync(browser);
        var slug = NewSlug();
        try
        {
            using var created = await SendAdminAsync(browser, HttpMethod.Post,
                new Uri(PlatformOrigin, "/api/admin/applications"), new { slug, name = "Elsa URI" });
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
            Assert.Contains(ElsaUriFor(slug), await fixture.Realm.RedirectUrisAsync(ElsaClientId));
            Assert.Contains(UriFor(slug), await fixture.Realm.RedirectUrisAsync(KeycloakRealm.ClientId));
        }
        finally
        {
            await CleanUpAsync(slug);
        }
    }

    [Fact]
    public async Task Slug_change_replaces_both_uris()
    {
        using var host = fixture.CreateHost(ElsaStudio());
        using var browser = fixture.CreateBrowser(host);
        await LoginAsync(browser);
        var slug = NewSlug();
        var renamed = NewSlug();
        try
        {
            using var created = await SendAdminAsync(browser, HttpMethod.Post,
                new Uri(PlatformOrigin, "/api/admin/applications"), new { slug, name = "Rename both" });
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
            var marker = await ScalarAsync<long>("SELECT coalesce(max(seq), 0) FROM audit.audit_records");

            using var patched = await SendAdminAsync(browser, HttpMethod.Patch,
                new Uri(PlatformOrigin, $"/api/admin/applications/{slug}"), new { slug = renamed });
            Assert.Equal(HttpStatusCode.OK, patched.StatusCode);

            var elsa = await fixture.Realm.RedirectUrisAsync(ElsaClientId);
            Assert.Contains(ElsaUriFor(renamed), elsa);
            Assert.DoesNotContain(ElsaUriFor(slug), elsa);
            var bff = await fixture.Realm.RedirectUrisAsync(KeycloakRealm.ClientId);
            Assert.Contains(UriFor(renamed), bff);
            Assert.DoesNotContain(UriFor(slug), bff);

            // The audit entry names both URIs.
            var registered = Assert.Single(await AuditAsync(marker, "application.redirect_uri_registered"));
            Assert.Equal(UriFor(renamed), registered.Uri);
            Assert.Equal(ElsaUriFor(renamed), registered.ElsaStudioUri);
        }
        finally
        {
            await CleanUpAsync(slug, renamed);
        }
    }

    [Fact]
    public async Task Archive_removes_both_uris()
    {
        // No archive route yet (#188); the archive path calls RemoveAsync, so drive it directly.
        using var host = fixture.CreateHost(ElsaStudio());
        var redirects = host.Services.GetRequiredService<IKeycloakRedirects>();
        var slug = NewSlug();
        try
        {
            await redirects.EnsureAsync(slug);
            Assert.Contains(ElsaUriFor(slug), await fixture.Realm.RedirectUrisAsync(ElsaClientId));

            await redirects.RemoveAsync(slug);
            Assert.DoesNotContain(ElsaUriFor(slug), await fixture.Realm.RedirectUrisAsync(ElsaClientId));
            Assert.DoesNotContain(UriFor(slug), await fixture.Realm.RedirectUrisAsync(KeycloakRealm.ClientId));
        }
        finally
        {
            await CleanUpAsync(slug);
        }
    }

    [Fact]
    public async Task No_elsa_studio_client_in_production()
    {
        // Auth:ElsaStudioClientId unset (production, ADR-0035): only the BFF client changes.
        using var host = fixture.CreateHost();
        var redirects = host.Services.GetRequiredService<IKeycloakRedirects>();
        var slug = NewSlug();
        try
        {
            await redirects.EnsureAsync(slug);
            Assert.Contains(UriFor(slug), await fixture.Realm.RedirectUrisAsync(KeycloakRealm.ClientId));
            Assert.DoesNotContain(ElsaUriFor(slug), await fixture.Realm.RedirectUrisAsync(ElsaClientId));
        }
        finally
        {
            await CleanUpAsync(slug);
        }
    }

    [Fact]
    public async Task Elsa_studio_client_failure_fails_closed_and_undoes_the_bff_change()
    {
        // The second client is missing, so its write fails after the BFF client changed.
        using var host = fixture.CreateHost(ElsaStudio("no-such-client"));
        using var browser = fixture.CreateBrowser(host);
        await LoginAsync(browser);
        var slug = NewSlug();
        try
        {
            using var created = await SendAdminAsync(browser, HttpMethod.Post,
                new Uri(PlatformOrigin, "/api/admin/applications"), new { slug, name = "Half state" });
            Assert.Equal(HttpStatusCode.BadGateway, created.StatusCode);
            Assert.Equal(0L, await ScalarAsync<long>(
                "SELECT count(*) FROM applications.applications WHERE slug = $1", slug));
            Assert.DoesNotContain(UriFor(slug), await fixture.Realm.RedirectUrisAsync(KeycloakRealm.ClientId));
            Assert.DoesNotContain(UriFor(slug).Replace("/signin-oidc", "/signout-callback-oidc"),
                await fixture.Realm.PostLogoutUrisAsync());
        }
        finally
        {
            await CleanUpAsync(slug);
        }
    }

    private const string ElsaClientId = "elsa-studio";

    private static Dictionary<string, string?> ElsaStudio(string clientId = ElsaClientId) => new()
    {
        ["Auth:ElsaStudioClientId"] = clientId,
        ["Platform:ElsaStudioPort"] = "5237",
    };

    private static string ElsaUriFor(string slug) =>
        $"https://{slug}.{BffLoginFixture.PlatformDomain}:5237/signin-oidc";

    private async Task CleanUpAsync(params string[] slugs)
    {
        await fixture.Realm.RemoveRedirectUrisAsync([.. slugs.Select(UriFor)]);
        await fixture.Realm.RemoveClientRedirectUrisAsync(ElsaClientId, [.. slugs.Select(ElsaUriFor)]);
    }

    [Fact]
    public async Task Slug_change_replaces_uri()
    {
        using var browser = fixture.CreateBrowser();
        await LoginAsync(browser);
        var slug = NewSlug();
        var renamed = NewSlug();
        try
        {
            using var created = await SendAdminAsync(browser, HttpMethod.Post,
                new Uri(PlatformOrigin, "/api/admin/applications"), new { slug, name = "Rename URI" });
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
            Assert.Contains(UriFor(slug), await fixture.Realm.RedirectUrisAsync(KeycloakRealm.ClientId));

            using var patched = await SendAdminAsync(browser, HttpMethod.Patch,
                new Uri(PlatformOrigin, $"/api/admin/applications/{slug}"), new { slug = renamed });
            Assert.Equal(HttpStatusCode.OK, patched.StatusCode);
            var body = JsonDocument.Parse(await patched.Content.ReadAsStringAsync()).RootElement;
            Assert.Equal(renamed, body.GetProperty("slug").GetString());

            var uris = await fixture.Realm.RedirectUrisAsync(KeycloakRealm.ClientId);
            Assert.Contains(UriFor(renamed), uris);
            Assert.DoesNotContain(UriFor(slug), uris);
        }
        finally
        {
            await fixture.Realm.RemoveRedirectUrisAsync(UriFor(slug), UriFor(renamed));
        }
    }

    [Fact]
    public async Task Create_fails_closed()
    {
        // The rest of the host is real; only the Keycloak write is unavailable (502, no row).
        using var host = fixture.CreateHost().WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
                services.AddSingleton<IKeycloakRedirects>(new UnavailableRedirects())));
        using var browser = fixture.CreateBrowser(host);
        await LoginAsync(browser);
        var slug = NewSlug();

        using var created = await SendAdminAsync(browser, HttpMethod.Post,
            new Uri(PlatformOrigin, "/api/admin/applications"), new { slug, name = "Fails Closed" });
        Assert.Equal(HttpStatusCode.BadGateway, created.StatusCode);
        var body = JsonDocument.Parse(await created.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("keycloak_unavailable", body.GetProperty("error").GetString());
        Assert.Equal(0L, await ScalarAsync<long>(
            "SELECT count(*) FROM applications.applications WHERE slug = $1", slug));
        Assert.DoesNotContain(UriFor(slug), await fixture.Realm.RedirectUrisAsync(KeycloakRealm.ClientId));
    }

    [Fact]
    public async Task Redirect_uri_changes_are_audited()
    {
        using var browser = fixture.CreateBrowser();
        await LoginAsync(browser);
        var slug = NewSlug();
        var renamed = NewSlug();
        try
        {
            using var created = await SendAdminAsync(browser, HttpMethod.Post,
                new Uri(PlatformOrigin, "/api/admin/applications"), new { slug, name = "Audited URI" });
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
            var applicationId = await ScalarAsync<Guid>(
                "SELECT id FROM applications.applications WHERE slug = $1", slug);
            var marker = await ScalarAsync<long>("SELECT coalesce(max(seq), 0) FROM audit.audit_records");

            using var patched = await SendAdminAsync(browser, HttpMethod.Patch,
                new Uri(PlatformOrigin, $"/api/admin/applications/{slug}"), new { slug = renamed });
            Assert.Equal(HttpStatusCode.OK, patched.StatusCode);

            var removed = Assert.Single(await AuditAsync(marker, "application.redirect_uri_removed"));
            Assert.Equal(applicationId.ToString(), removed.Application);
            Assert.Equal(slug, removed.ApplicationSlug);
            Assert.Equal(UriFor(slug), removed.Uri);

            var registered = Assert.Single(await AuditAsync(marker, "application.redirect_uri_registered"));
            Assert.Equal(applicationId.ToString(), registered.Application);
            Assert.Equal(renamed, registered.ApplicationSlug);
            Assert.Equal(UriFor(renamed), registered.Uri);
        }
        finally
        {
            await fixture.Realm.RemoveRedirectUrisAsync(UriFor(slug), UriFor(renamed));
        }
    }

    private static string NewSlug() => "t" + Guid.NewGuid().ToString("N")[..12];

    private static string UriFor(string slug) =>
        $"https://{slug}.{BffLoginFixture.PlatformDomain}/signin-oidc";

    private static async Task LoginAsync(HttpClient browser)
    {
        var attempt = await KeycloakBrowser.TryLoginAsync(
            browser, new Uri(PlatformOrigin, "/bff/login"), AdminUsername, AdminPassword);
        Assert.True(attempt.LoggedIn, $"Login as {AdminUsername} did not complete.");
    }

    // Admin writes carry the antiforgery pair like every cookie-authenticated API call.
    private static async Task<HttpResponseMessage> SendAdminAsync(
        HttpClient browser, HttpMethod method, Uri url, object body)
    {
        using var csrf = await browser.GetAsync(new Uri(url, "/bff/csrf"));
        csrf.EnsureSuccessStatusCode();
        var token = JsonDocument.Parse(await csrf.Content.ReadAsStringAsync())
            .RootElement.GetProperty("token").GetString()!;

        using var request = new HttpRequestMessage(method, url) { Content = JsonContent.Create(body) };
        request.Headers.TryAddWithoutValidation("X-CSRF-Token", token);
        return await browser.SendAsync(request);
    }

    private static async Task<T> ScalarAsync<T>(string sql, params object[] args)
    {
        await using var conn = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        foreach (var arg in args) cmd.Parameters.AddWithValue(arg);
        return (T)(await cmd.ExecuteScalarAsync())!;
    }

    private sealed record AuditRow(string? Application, string? ApplicationSlug, string? Uri, string? ElsaStudioUri);

    private static async Task<List<AuditRow>> AuditAsync(long marker, string eventType)
    {
        await using var conn = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(
            """
            SELECT details->>'application', details->>'application_slug', details->>'uri', details->>'elsa_studio_uri'
            FROM audit.audit_records WHERE seq > $1 AND event_type = $2 ORDER BY seq
            """,
            conn);
        cmd.Parameters.AddWithValue(marker);
        cmd.Parameters.AddWithValue(eventType);
        var rows = new List<AuditRow>();
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            rows.Add(new AuditRow(
                reader.IsDBNull(0) ? null : reader.GetString(0),
                reader.IsDBNull(1) ? null : reader.GetString(1),
                reader.IsDBNull(2) ? null : reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3)));
        return rows;
    }

    [Theory]
    [InlineData(null, "https://demo.dev.localhost/signin-oidc")]
    [InlineData("5235", "https://demo.dev.localhost:5235/signin-oidc")]
    public void Redirect_uri_carries_the_public_port_when_configured(string? port, string expected)
    {
        // Checkpoint 3 D3: dev hosts listen on 5235, so a URI without the port fails the login.
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Platform:Domain"] = "dev.localhost.",
                ["Platform:PublicPort"] = port,
            })
            .Build();

        Assert.Equal(expected, KeycloakRedirects.RedirectUri("Demo", KeycloakRedirects.PublicHost(configuration)));
    }

    private sealed class UnavailableRedirects : IKeycloakRedirects
    {
        public Task EnsureAsync(string slug, CancellationToken cancellationToken = default) =>
            throw new KeycloakAdminException("Keycloak is down (test).");

        public Task ReplaceAsync(string oldSlug, string newSlug, CancellationToken cancellationToken = default) =>
            throw new KeycloakAdminException("Keycloak is down (test).");

        public Task RemoveAsync(string slug, CancellationToken cancellationToken = default) =>
            throw new KeycloakAdminException("Keycloak is down (test).");
    }
}
