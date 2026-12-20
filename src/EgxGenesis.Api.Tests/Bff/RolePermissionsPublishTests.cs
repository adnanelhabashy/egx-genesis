using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using EgxGenesis.Modules.Applications;
using Microsoft.Extensions.DependencyInjection;

namespace EgxGenesis.Api.Tests.Bff;

/// <summary>
/// Issue #174: RolePermissions are Definitions keyed by role name. Publish refuses one that
/// names an Entity or field the Release does not contain, and leaves the Draft unpublished.
/// In the Postgres collection because definitions and releases are shared tables.
/// </summary>
[Collection("Postgres")]
public sealed class RolePermissionsPublishTests(BffLoginFixture fixture) : IClassFixture<BffLoginFixture>
{
    private static readonly Uri PlatformOrigin = new($"https://{BffLoginFixture.PlatformDomain}");
    private const string AdminUsername = "sara.adel";
    private const string AdminPassword = "sara-dev-only";

    [Fact]
    public async Task Bad_permission_fails_publish()
    {
        using var admin = fixture.CreateBrowser();
        await LoginAsync(admin, PlatformOrigin, AdminUsername, AdminPassword);
        var slug = NewSlug();
        using var created = await SendAsync(admin, HttpMethod.Post,
            new Uri(PlatformOrigin, "/api/admin/applications"), new { slug, name = "Permissions Target" });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var applicationId = await AdminScalarAsync<Guid>(
            "SELECT id FROM applications.applications WHERE slug = $1", slug);
        var adminSub = await SubOfAsync(AdminUsername);
        var apps = fixture.Factory.Services.GetRequiredService<IApplications>();

        await apps.SaveDraftAsync(applicationId, adminSub, DefinitionKind.DataModel, "Disclosure",
            """{"fields":[{"name":"amount","type":"number"},{"name":"reason","type":"string"}]}""", 0);

        var bad = new[]
        {
            ("""{"permissions":[{"action":"read","entity":"Missing"}]}""", "entity:Missing"),
            ("""{"permissions":[{"action":"read","entity":"Disclosure","field":"examinerNotes"}]}""",
                "field:Disclosure.examinerNotes"),
        };
        for (var revision = 0; revision < bad.Length; revision++)
        {
            var (content, detail) = bad[revision];
            await apps.SaveDraftAsync(applicationId, adminSub, DefinitionKind.RolePermissions, "examiner",
                content, revision);

            using var response = await SendAsync(admin, HttpMethod.Post,
                new Uri(PlatformOrigin, $"/api/design/applications/{slug}/publish"));
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
            Assert.Equal("invalid_permission", body.GetProperty("error").GetString());
            Assert.Equal(detail, body.GetProperty("detail").GetString());

            // Nothing was released or materialised.
            Assert.Equal(0L, await AdminScalarAsync<long>(
                "SELECT count(*) FROM applications.definition_versions WHERE application_id = $1", applicationId));
            Assert.Null(await apps.GetActiveReleaseNoAsync(applicationId));
            Assert.Equal(0L, await AdminScalarAsync<long>(
                "SELECT count(*) FROM access.role_permissions WHERE application_id = $1", applicationId));
        }

        // A reserved runtime Resource needs no Data Model field; the corrected Draft publishes.
        // #178: a start permission names the Workflow key as its field, not a Data Model entity.
        // #244: manage on PersonalToken is likewise reserved.
        await apps.SaveDraftAsync(applicationId, adminSub, DefinitionKind.RolePermissions, "examiner",
            """{"permissions":[{"action":"view","entity":"Form"},{"action":"start","entity":"Workflow","field":"disclosure"},{"action":"manage","entity":"PersonalToken"}]}""",
            2);
        using var published = await SendAsync(admin, HttpMethod.Post,
            new Uri(PlatformOrigin, $"/api/design/applications/{slug}/publish"));
        Assert.Equal(HttpStatusCode.OK, published.StatusCode);
        Assert.Equal(1L, await AdminScalarAsync<long>(
            "SELECT count(*) FROM access.role_permissions WHERE application_id = $1 AND role_name = 'examiner' AND action = 'view' AND entity = 'Form'",
            applicationId));
        Assert.Equal(1L, await AdminScalarAsync<long>(
            "SELECT count(*) FROM access.role_permissions WHERE application_id = $1 AND role_name = 'examiner' AND action = 'start' AND entity = 'Workflow' AND field = 'disclosure'",
            applicationId));
        Assert.Equal(1L, await AdminScalarAsync<long>(
            "SELECT count(*) FROM access.role_permissions WHERE application_id = $1 AND role_name = 'examiner' AND action = 'manage' AND entity = 'PersonalToken'",
            applicationId));
    }

    [Fact]
    public async Task Partner_role_flag_is_materialised()
    {
        using var admin = fixture.CreateBrowser();
        await LoginAsync(admin, PlatformOrigin, AdminUsername, AdminPassword);
        var slug = NewSlug();
        using var created = await SendAsync(admin, HttpMethod.Post,
            new Uri(PlatformOrigin, "/api/admin/applications"), new { slug, name = "Partner Role Target" });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var applicationId = await AdminScalarAsync<Guid>(
            "SELECT id FROM applications.applications WHERE slug = $1", slug);
        var adminSub = await SubOfAsync(AdminUsername);
        var apps = fixture.Factory.Services.GetRequiredService<IApplications>();
        await apps.SaveDraftAsync(applicationId, adminSub, DefinitionKind.RolePermissions, "Preparer",
            """{"partnerRole":true,"permissions":[]}""", 0);
        await apps.SaveDraftAsync(applicationId, adminSub, DefinitionKind.RolePermissions, "Examiner",
            """{"permissions":[]}""", 0);

        using var published = await SendAsync(admin, HttpMethod.Post,
            new Uri(PlatformOrigin, $"/api/design/applications/{slug}/publish"));
        Assert.Equal(HttpStatusCode.OK, published.StatusCode);
        Assert.True(await AdminScalarAsync<bool>(
            "SELECT partner_role FROM access.application_roles WHERE application_id = $1 AND role_name = 'Preparer'",
            applicationId));
        Assert.False(await AdminScalarAsync<bool>(
            "SELECT partner_role FROM access.application_roles WHERE application_id = $1 AND role_name = 'Examiner'",
            applicationId));
    }

    private static string NewSlug() => "t" + Guid.NewGuid().ToString("N")[..12];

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
