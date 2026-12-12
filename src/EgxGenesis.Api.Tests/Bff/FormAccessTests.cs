using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using EgxGenesis.Modules.Access;
using Microsoft.Extensions.DependencyInjection;

namespace EgxGenesis.Api.Tests.Bff;

/// <summary>
/// Issue #174: the Runtime Form needs the RolePermissions Definition's "view" permission on
/// the reserved Resource "Form"; a Member without it is denied (ADR-0047, deny by default).
/// In the Postgres collection because memberships are a shared table.
/// </summary>
[Collection("Postgres")]
public sealed class FormAccessTests(BffLoginFixture fixture) : IClassFixture<BffLoginFixture>
{
    private static readonly Uri PlatformOrigin = new($"https://{BffLoginFixture.PlatformDomain}");
    private const string AdminUsername = "sara.adel";
    private const string AdminPassword = "sara-dev-only";

    [Fact]
    public async Task Member_without_form_view_is_403()
    {
        using var admin = fixture.CreateBrowser();
        await LoginAsync(admin, PlatformOrigin, AdminUsername, AdminPassword);
        var slug = "t" + Guid.NewGuid().ToString("N")[..12];
        using var created = await SendAsync(admin, HttpMethod.Post,
            new Uri(PlatformOrigin, "/api/admin/applications"), new { slug, name = "Form Access" });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var applicationId = await AdminScalarAsync<Guid>(
            "SELECT id FROM applications.applications WHERE slug = $1", slug);

        var origin = new Uri($"https://{slug}.egx.test");
        await fixture.Realm.AllowOriginAsync(origin);
        using var member = fixture.CreateBrowser();
        await LoginAsync(member, origin, KeycloakRealm.Username, KeycloakRealm.UserPassword);
        var memberSub = await SubOfAsync(KeycloakRealm.Username);
        using var granted = await SendAsync(admin, HttpMethod.Put,
            new Uri(PlatformOrigin, $"/api/admin/applications/{slug}/memberships/{memberSub}"),
            new { creator = false, reviewer = false });
        Assert.Equal(HttpStatusCode.NoContent, granted.StatusCode);

        // Membership alone is no longer runtime access.
        using var denied = await member.GetAsync(new Uri(origin, "/api/runtime/forms/main"));
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);

        // Granting the view permission opens the route; there is no Release yet.
        var access = fixture.Factory.Services.GetRequiredService<IAccess>();
        await access.DefineRoleAsync(applicationId, "viewer");
        await access.GrantPermissionAsync(applicationId, "viewer", "view", "Form");
        await access.GrantRoleToUserAsync(applicationId, "viewer", memberSub);

        using var allowed = await member.GetAsync(new Uri(origin, "/api/runtime/forms/main"));
        Assert.Equal(HttpStatusCode.NotFound, allowed.StatusCode);
        Assert.Equal("form_not_found", JsonDocument.Parse(await allowed.Content.ReadAsStringAsync())
            .RootElement.GetProperty("error").GetString());
    }

    private static async Task LoginAsync(HttpClient browser, Uri origin, string username, string password)
    {
        var attempt = await KeycloakBrowser.TryLoginAsync(
            browser, new Uri(origin, "/bff/login"), username, password);
        Assert.True(attempt.LoggedIn, $"Login as {username} did not complete.");
    }

    private static async Task<HttpResponseMessage> SendAsync(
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

    private static async Task<Guid> SubOfAsync(string username) =>
        Guid.Parse(await AdminScalarAsync<string>(
            """
            SELECT actor FROM audit.audit_records
            WHERE event_type = 'login' AND details->>'username' = $1
            ORDER BY seq DESC LIMIT 1
            """,
            username));

    private static async Task<T> AdminScalarAsync<T>(string sql, params object[] args)
    {
        await using var conn = new Npgsql.NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await conn.OpenAsync();
        await using var cmd = new Npgsql.NpgsqlCommand(sql, conn);
        foreach (var arg in args) cmd.Parameters.AddWithValue(arg);
        return (T)(await cmd.ExecuteScalarAsync())!;
    }
}
