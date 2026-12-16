using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace EgxGenesis.Api.Tests.Bff;

/// <summary>
/// Issue #215 (ADR-0035): the Admin area ships inside the Runtime bundle. The screens read the
/// Application registry, a user/group directory search and #174's grants, and every route stays
/// behind the platform-wide Admin policy (ADR-0015). In the Postgres collection because
/// Applications, grants and audit rows are shared tables.
/// </summary>
[Collection("Postgres")]
public sealed class AdminScreensTests(BffLoginFixture fixture) : IClassFixture<BffLoginFixture>
{
    private static readonly Uri PlatformOrigin = new($"https://{BffLoginFixture.PlatformDomain}");
    private const string AdminUsername = "sara.adel";
    private const string AdminPassword = "sara-dev-only";

    [Fact]
    public async Task Picker_searches_directory()
    {
        // The directory service account needs the disposable realm's credentials (#166).
        await fixture.Realm.EnsureDirectoryClientAsync();
        using var host = fixture.CreateHost(new Dictionary<string, string?>
        {
            ["Directory:KeycloakAdminUrl"] = KeycloakRealm.BaseUrl,
            ["Directory:Realm"] = fixture.Realm.RealmName,
            ["Secrets:directory-client-secret"] = fixture.Realm.DirectoryClientSecret,
        });
        using var browser = fixture.CreateBrowser(host);
        await LoginAsync(browser, PlatformOrigin, AdminUsername, AdminPassword);

        using var search = await SendAdminAsync(browser, HttpMethod.Get,
            new Uri(PlatformOrigin, "/api/admin/directory?q=ad&take=10"));
        Assert.Equal(HttpStatusCode.OK, search.StatusCode);
        var items = JsonDocument.Parse(await search.Content.ReadAsStringAsync())
            .RootElement.GetProperty("items").EnumerateArray().ToArray();
        Assert.Contains(items, item => item.GetProperty("kind").GetString() == "user"
            && item.GetProperty("username").GetString() == AdminUsername);
        Assert.Contains(items, item => item.GetProperty("kind").GetString() == "group"
            && item.GetProperty("id").GetString() == "egx-admins");

        // A one-character query is refused before any directory call.
        using var tooShort = await SendAdminAsync(browser, HttpMethod.Get,
            new Uri(PlatformOrigin, "/api/admin/directory?q=a"));
        Assert.Equal(HttpStatusCode.BadRequest, tooShort.StatusCode);
        Assert.Equal("invalid_query", JsonDocument.Parse(await tooShort.Content.ReadAsStringAsync())
            .RootElement.GetProperty("error").GetString());
        using var badTake = await SendAdminAsync(browser, HttpMethod.Get,
            new Uri(PlatformOrigin, "/api/admin/directory?q=ad&take=51"));
        Assert.Equal(HttpStatusCode.BadRequest, badTake.StatusCode);
    }

    [Fact]
    public void Screens_call_tested_routes()
    {
        // AdminApp and OffboardScreen call exactly these routes (web/src/runtime/admin/**);
        // a renamed or missing route fails here before the browser does (issue #215).
        var routes = fixture.Factory.Services.GetRequiredService<IEnumerable<EndpointDataSource>>()
            .SelectMany(source => source.Endpoints).OfType<RouteEndpoint>()
            .SelectMany(endpoint => (endpoint.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods ?? [])
                .Select(method => (Method: method, Route: endpoint.RoutePattern.RawText)))
            .ToHashSet();
        foreach (var (method, route) in new (string, string)[]
        {
            ("GET", "/api/admin/applications"),
            ("POST", "/api/admin/applications"),
            ("GET", "/api/admin/applications/{slug}/memberships"),
            ("PUT", "/api/admin/applications/{slug}/memberships/{userId:guid}"),
            ("DELETE", "/api/admin/applications/{slug}/memberships/{userId:guid}"),
            ("PUT", "/api/admin/applications/{slug}/memberships/groups/{group}"),
            ("DELETE", "/api/admin/applications/{slug}/memberships/groups/{group}"),
            ("GET", "/api/admin/applications/{slug}/roles"),
            ("PUT", "/api/admin/applications/{slug}/roles/{roleName}/grants/{granteeType}/{grantee}"),
            ("DELETE", "/api/admin/applications/{slug}/roles/{roleName}/grants/{granteeType}/{grantee}"),
            ("GET", "/api/admin/directory"),
            // MapGroup("/api/admin/applications/{id}/plugins") + MapGet("") keeps the trailing slash.
            ("GET", "/api/admin/applications/{applicationId:guid}/plugins/"),
            ("PUT", "/api/admin/applications/{applicationId:guid}/plugins/{pluginId}"),
            // MapGroup("/api/admin/tasks") + MapGet("") keeps the group's trailing slash.
            ("GET", "/api/admin/tasks/"),
            ("POST", "/api/admin/tasks/{id:guid}/force-release"),
            ("POST", "/api/admin/tasks/reassign"),
        })
            Assert.Contains((method, route), routes);
    }

    [Fact]
    public async Task Membership_revoke_is_audited()
    {
        using var browser = fixture.CreateBrowser();
        await LoginAsync(browser, PlatformOrigin, AdminUsername, AdminPassword);

        var slug = "t" + Guid.NewGuid().ToString("N")[..12];
        using var created = await SendAdminAsync(browser, HttpMethod.Post,
            new Uri(PlatformOrigin, "/api/admin/applications"), new { slug, name = "Offboarding Target" });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var applicationId = await AdminScalarAsync<Guid>(
            "SELECT id FROM applications.applications WHERE slug = $1", slug);
        var user = Guid.NewGuid();
        using var granted = await SendAdminAsync(browser, HttpMethod.Put,
            new Uri(PlatformOrigin, $"/api/admin/applications/{slug}/memberships/{user}"),
            new { creator = true, reviewer = true });
        Assert.Equal(HttpStatusCode.NoContent, granted.StatusCode);

        var marker = await AuditSeqMarkerAsync();
        using var revoked = await SendAdminAsync(browser, HttpMethod.Delete,
            new Uri(PlatformOrigin, $"/api/admin/applications/{slug}/memberships/{user}"));
        Assert.Equal(HttpStatusCode.NoContent, revoked.StatusCode);

        var events = await AuditEventsAfterAsync(marker, "membership.revoked");
        var revokedEvent = Assert.Single(events);
        Assert.Equal(AdminUsername, revokedEvent.Username);
        Assert.Equal(applicationId.ToString(), revokedEvent.Application);
        Assert.Equal(slug, revokedEvent.ApplicationSlug);
        Assert.Equal(user.ToString(), revokedEvent.User);
        Assert.Equal(0L, await AdminScalarAsync<long>(
            "SELECT count(*) FROM access.application_memberships WHERE application_id = $1 AND user_id = $2",
            applicationId, user));

        using var unknown = await SendAdminAsync(browser, HttpMethod.Delete,
            new Uri(PlatformOrigin, $"/api/admin/applications/{NewSlug()}/memberships/{user}"));
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        Assert.Equal("unknown_application", JsonDocument.Parse(await unknown.Content.ReadAsStringAsync())
            .RootElement.GetProperty("error").GetString());
    }

    private static string NewSlug() => "t" + Guid.NewGuid().ToString("N")[..12];

    private sealed record AuditRow(
        string EventType, string Actor, string? Username, string? Application,
        string? ApplicationSlug, string? User);

    private static async Task<long> AuditSeqMarkerAsync() =>
        await AdminScalarAsync<long>("SELECT coalesce(max(seq), 0) FROM audit.audit_records");

    private static async Task<List<AuditRow>> AuditEventsAfterAsync(long marker, string eventType)
    {
        await using var conn = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(
            """
            SELECT event_type, actor, details->>'username', details->>'application',
                   details->>'application_slug', details->>'user'
            FROM audit.audit_records WHERE seq > $1 AND event_type = $2 ORDER BY seq
            """,
            conn);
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

    private static async Task<T> AdminScalarAsync<T>(string sql, params object[] args)
    {
        await using var conn = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        foreach (var arg in args) cmd.Parameters.AddWithValue(arg);
        return (T)(await cmd.ExecuteScalarAsync())!;
    }

    private static async Task LoginAsync(HttpClient browser, Uri origin, string username, string password)
    {
        var attempt = await KeycloakBrowser.TryLoginAsync(
            browser, new Uri(origin, "/bff/login"), username, password);
        Assert.True(attempt.LoggedIn, $"Login as {username} did not complete.");
    }

    // Reads are cookie-authenticated too; the CSRF pair is harmless and matches the screens.
    private static async Task<HttpResponseMessage> SendAdminAsync(
        HttpClient browser, HttpMethod method, Uri url, object? body = null)
    {
        using var csrf = await browser.GetAsync(new Uri(url, "/bff/csrf"));
        csrf.EnsureSuccessStatusCode();
        var token = JsonDocument.Parse(await csrf.Content.ReadAsStringAsync())
            .RootElement.GetProperty("token").GetString()!;

        using var request = new HttpRequestMessage(method, url);
        if (body is not null)
            request.Content = JsonContent.Create(body);
        request.Headers.TryAddWithoutValidation("X-CSRF-Token", token);
        return await browser.SendAsync(request);
    }
}
