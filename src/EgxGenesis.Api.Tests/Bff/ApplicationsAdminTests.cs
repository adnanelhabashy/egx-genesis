using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using EgxGenesis.Persistence;
using Npgsql;

namespace EgxGenesis.Api.Tests.Bff;

/// <summary>
/// Issue #59 (ADR-0015, ADR-0020): the Admin creates Applications that answer on their own
/// subdomain, grants Membership with the per-Application Creator/Reviewer design-time roles,
/// and every grant lands in the tamper-evident audit. Admin is the platform-wide role
/// (the egx-admins directory group, ADR-0015/ADR-0016); it confers no Membership and no
/// Business Record access by itself.
/// In the Postgres collection because grants and audit rows share tables with the other suites.
/// </summary>
[Collection("Postgres")]
public sealed class ApplicationsAdminTests(BffLoginFixture fixture) : IClassFixture<BffLoginFixture>
{
    private static readonly Uri PlatformOrigin = new($"https://{BffLoginFixture.PlatformDomain}");
    private const string AdminUsername = "sara.adel";
    private const string AdminPassword = "sara-dev-only";

    [Fact]
    public async Task Admin_creates_an_application_and_it_answers_on_its_subdomain()
    {
        using var browser = fixture.CreateBrowser();
        var slug = NewSlug();
        var appOrigin = new Uri($"https://{slug}.{BffLoginFixture.PlatformDomain}");

        // Before it is created, the subdomain is not served (ADR-0020: only registered Applications).
        using (var unknown = await browser.GetAsync(new Uri(appOrigin, "/bff/user")))
            Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);

        await LoginAsync(browser, PlatformOrigin, AdminUsername, AdminPassword);
        var marker = await AuditSeqMarkerAsync();

        using var created = await SendAdminAsync(browser, HttpMethod.Post, new Uri(PlatformOrigin, "/api/admin/applications"),
            new { slug, name = "Disclosure Requests" });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var body = JsonDocument.Parse(await created.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal(slug, body.GetProperty("slug").GetString());

        // It answers on its own subdomain now: the host resolves and the BFF asks for a login.
        using var answering = await browser.GetAsync(new Uri(appOrigin, "/bff/user"));
        Assert.Equal(HttpStatusCode.Unauthorized, answering.StatusCode);

        var events = await AuditEventsAfterAsync(marker, "application.created");
        var createdEvent = Assert.Single(events);
        Assert.Equal(AdminUsername, createdEvent.Username);
        Assert.Equal(slug, createdEvent.Application);
        Assert.False(string.IsNullOrWhiteSpace(createdEvent.Actor));
    }

    [Fact]
    public async Task Application_slugs_are_validated_and_unique()
    {
        using var browser = fixture.CreateBrowser();
        await LoginAsync(browser, PlatformOrigin, AdminUsername, AdminPassword);
        var endpoint = new Uri(PlatformOrigin, "/api/admin/applications");

        using var invalid = await SendAdminAsync(browser, HttpMethod.Post, endpoint,
            new { slug = "HR_Tenant", name = "Not a DNS label" });
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);

        // hr is registered by the dev seeds; a second claim on the slug is refused.
        using var duplicate = await SendAdminAsync(browser, HttpMethod.Post, endpoint,
            new { slug = "hr", name = "Shadow HR" });
        Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);
    }

    [Fact]
    public async Task Non_admin_and_anonymous_callers_cannot_create_or_grant()
    {
        var slug = NewSlug();
        var target = Guid.NewGuid();

        // Anonymous: 401 before anything is validated or written.
        using (var anonymous = fixture.CreateBrowser())
        {
            using var denied = await anonymous.PostAsJsonAsync(
                new Uri(PlatformOrigin, "/api/admin/applications"), new { slug, name = "Denied" });
            Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);
        }

        // Authenticated but without the platform-wide Admin role: 403, even with a valid CSRF token.
        using var browser = fixture.CreateBrowser();
        // #358: the platform Admin lives on the platform domain; an Application host answers 404.
        await LoginAsync(browser, PlatformOrigin, KeycloakRealm.Username, KeycloakRealm.UserPassword);
        using (var denied = await SendAdminAsync(browser, HttpMethod.Post,
            new Uri(PlatformOrigin, "/api/admin/applications"), new { slug, name = "Denied" }))
            Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        using (var denied = await SendAdminAsync(browser, HttpMethod.Put,
            new Uri(PlatformOrigin, $"/api/admin/applications/hr/memberships/{target}"),
            new { creator = true, reviewer = false }))
            Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);

        // Nothing was created or granted.
        Assert.Equal(0L, await AdminScalarAsync<long>(
            "SELECT count(*) FROM applications.applications WHERE slug = $1", slug));
        Assert.Equal(0L, await AdminScalarAsync<long>(
            "SELECT count(*) FROM access.application_memberships WHERE user_id = $1", target));
    }

    [Fact]
    public async Task Creator_and_reviewer_are_granted_per_application_and_audited()
    {
        using var browser = fixture.CreateBrowser();
        await LoginAsync(browser, PlatformOrigin, AdminUsername, AdminPassword);

        var slug = NewSlug();
        using var created = await SendAdminAsync(browser, HttpMethod.Post,
            new Uri(PlatformOrigin, "/api/admin/applications"), new { slug, name = "Grants Target" });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var applicationId = await AdminScalarAsync<Guid>(
            "SELECT id FROM applications.applications WHERE slug = $1", slug);

        var user = Guid.NewGuid();
        var marker = await AuditSeqMarkerAsync();
        var grantUrl = new Uri(PlatformOrigin, $"/api/admin/applications/{slug}/memberships/{user}");

        using var granted = await SendAdminAsync(browser, HttpMethod.Put, grantUrl,
            new { creator = true, reviewer = false });
        Assert.Equal(HttpStatusCode.NoContent, granted.StatusCode);
        Assert.Equal((true, false), await MembershipAsync(applicationId, user));

        // Re-granting updates the roles in place: still one membership row.
        using var regranted = await SendAdminAsync(browser, HttpMethod.Put, grantUrl,
            new { creator = false, reviewer = true });
        Assert.Equal(HttpStatusCode.NoContent, regranted.StatusCode);
        Assert.Equal((false, true), await MembershipAsync(applicationId, user));
        Assert.Equal(1L, await AdminScalarAsync<long>(
            "SELECT count(*) FROM access.application_memberships WHERE application_id = $1 AND user_id = $2",
            applicationId, user));

        var events = await AuditEventsAfterAsync(marker, "membership.granted");
        Assert.Equal(2, events.Count);
        Assert.All(events, e =>
        {
            Assert.Equal(AdminUsername, e.Username);
            // Issue #174: the audit names the Application by id, with its slug alongside.
            Assert.Equal(applicationId.ToString(), e.Application);
            Assert.Equal(slug, e.ApplicationSlug);
            Assert.Equal(user.ToString(), e.User);
        });
        Assert.Equal(("True", "False"), (events[0].Creator, events[0].Reviewer));
        Assert.Equal(("False", "True"), (events[1].Creator, events[1].Reviewer));
    }

    [Fact]
    public async Task Admin_has_no_membership_until_granted_and_the_self_grant_is_audited()
    {
        // ADR-0015: Admin power covers administration, not Business Records. Membership is the
        // prerequisite for any role or data path (GLOSSARY), and the RLS/task-inbox suites
        // (#56) prove a non-member reaches nothing. So the platform-level proof here is: a
        // fresh Admin holds no Membership anywhere, and granting one — even to themselves —
        // leaves an audited trail.
        using var browser = fixture.CreateBrowser();
        await LoginAsync(browser, PlatformOrigin, AdminUsername, AdminPassword);
        var adminSub = Guid.Parse((await AuditEventsAfterAsync(0, "login"))
            .Last(e => e.Username == AdminUsername).Actor);

        Assert.Equal(0L, await AdminScalarAsync<long>(
            "SELECT count(*) FROM access.application_memberships WHERE user_id = $1", adminSub));

        var slug = NewSlug();
        using var created = await SendAdminAsync(browser, HttpMethod.Post,
            new Uri(PlatformOrigin, "/api/admin/applications"), new { slug, name = "Self Grant" });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var applicationId = await AdminScalarAsync<Guid>(
            "SELECT id FROM applications.applications WHERE slug = $1", slug);

        var marker = await AuditSeqMarkerAsync();
        using var selfGrant = await SendAdminAsync(browser, HttpMethod.Put,
            new Uri(PlatformOrigin, $"/api/admin/applications/{slug}/memberships/{adminSub}"),
            new { creator = true, reviewer = true });
        Assert.Equal(HttpStatusCode.NoContent, selfGrant.StatusCode);

        var events = await AuditEventsAfterAsync(marker, "membership.granted");
        var selfGrantEvent = Assert.Single(events);
        Assert.Equal(adminSub.ToString(), selfGrantEvent.Actor);
        Assert.Equal(adminSub.ToString(), selfGrantEvent.User);
        Assert.Equal(applicationId.ToString(), selfGrantEvent.Application);
        Assert.Equal(slug, selfGrantEvent.ApplicationSlug);
    }

    [Fact]
    public async Task Granting_into_an_unknown_application_is_not_found()
    {
        using var browser = fixture.CreateBrowser();
        await LoginAsync(browser, PlatformOrigin, AdminUsername, AdminPassword);

        using var response = await SendAdminAsync(browser, HttpMethod.Put,
            new Uri(PlatformOrigin, $"/api/admin/applications/{NewSlug()}/memberships/{Guid.NewGuid()}"),
            new { creator = true, reviewer = false });
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task ApplicationRegistry_IsMigratorOwned_AndReachableOnlyByTheApplicationsModule()
    {
        // The registry sits outside RLS (slug resolution precedes any Application scope), so
        // its isolation is the grants: every module role except egx_applications is locked out.
        Assert.Equal("egx_migrator", await AdminScalarAsync<string>(
            "SELECT tableowner FROM pg_tables WHERE schemaname = 'applications' AND tablename = 'applications'"));

        var grantees = await AdminScalarAsync<long>(
            """
            SELECT count(*) FROM information_schema.table_privileges
            WHERE table_schema = 'applications' AND table_name = 'applications'
              AND grantee LIKE 'egx\_%' AND grantee NOT IN ('egx_applications', 'egx_migrator')
            """);
        Assert.Equal(0L, grantees);

        // Functional negative: another module role cannot read the registry at all.
        var ex = await Assert.ThrowsAsync<PostgresException>(() =>
            ApplicationScope.RunAsync(ModuleSchemaFixture.ConnectionStringFor("records"), null, null, PartnerScope.Internal,
                async conn =>
                {
                    await using var cmd = new NpgsqlCommand("SELECT count(*) FROM applications.applications", conn);
                    return (long)(await cmd.ExecuteScalarAsync())!;
                }));
        Assert.Equal("42501", ex.SqlState);
    }

    private static string NewSlug() => "t" + Guid.NewGuid().ToString("N")[..12];

    private static async Task LoginAsync(HttpClient browser, Uri origin, string username, string password)
    {
        var attempt = await KeycloakBrowser.TryLoginAsync(
            browser, new Uri(origin, "/bff/login"), username, password);
        Assert.True(attempt.LoggedIn, $"Login as {username} did not complete.");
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

    private static async Task<(bool Creator, bool Reviewer)> MembershipAsync(Guid applicationId, Guid userId)
    {
        return await ApplicationScope.RunAsync(ModuleSchemaFixture.ConnectionStringFor("access"),
            applicationId, null, PartnerScope.Internal, async conn =>
            {
                await using var cmd = new NpgsqlCommand(
                    "SELECT creator, reviewer FROM access.application_memberships WHERE application_id = $1 AND user_id = $2",
                    conn);
                cmd.Parameters.AddWithValue(applicationId);
                cmd.Parameters.AddWithValue(userId);
                await using var reader = await cmd.ExecuteReaderAsync();
                Assert.True(await reader.ReadAsync(), "No membership row for the granted user.");
                return (reader.GetBoolean(0), reader.GetBoolean(1));
            });
    }

    private static async Task<long> AuditSeqMarkerAsync() =>
        await AdminScalarAsync<long>("SELECT coalesce(max(seq), 0) FROM audit.audit_records");

    private static async Task<T> AdminScalarAsync<T>(string sql, params object[] args)
    {
        await using var conn = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        foreach (var arg in args) cmd.Parameters.AddWithValue(arg);
        return (T)(await cmd.ExecuteScalarAsync())!;
    }

    private sealed record AuditRow(
        string EventType, string Actor, string? Username, string? Application,
        string? ApplicationSlug, string? User, string? Creator, string? Reviewer);

    private static async Task<List<AuditRow>> AuditEventsAfterAsync(long marker, string eventType)
    {
        await using var conn = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(
            """
            SELECT event_type, actor, details->>'username', details->>'application',
                   details->>'application_slug', details->>'user', details->>'creator',
                   details->>'reviewer'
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
                reader.IsDBNull(5) ? null : reader.GetString(5),
                reader.IsDBNull(6) ? null : reader.GetString(6),
                reader.IsDBNull(7) ? null : reader.GetString(7)));
        return rows;
    }
}
