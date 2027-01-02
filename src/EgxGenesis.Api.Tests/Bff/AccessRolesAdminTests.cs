using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using EgxGenesis.Modules.Access;
using EgxGenesis.Modules.Applications;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace EgxGenesis.Api.Tests.Bff;

/// <summary>
/// Issue #174 (ADR-0015, ADR-0023, ADR-0047): an Admin grants and revokes Application Roles
/// to users and groups and admits users and groups; every write is audited in the same
/// transaction. An Admin without a role sees no Business Record until they grant themselves
/// one, and revoking removes access on the next request. In the Postgres collection because
/// grants, memberships and audit rows are shared tables.
/// </summary>
[Collection("Postgres")]
public sealed class AccessRolesAdminTests(BffLoginFixture fixture) : IClassFixture<BffLoginFixture>
{
    private static readonly Uri PlatformOrigin = new($"https://{BffLoginFixture.PlatformDomain}");
    private const string AdminUsername = "sara.adel";
    private const string AdminPassword = "sara-dev-only";

    [Fact]
    public async Task Grant_revoke_audited()
    {
        using var admin = fixture.CreateBrowser();
        await LoginAsync(admin, PlatformOrigin, AdminUsername, AdminPassword);
        var (slug, applicationId) = await CreateWithRoleAsync(admin);
        var adminSub = await SubOfAsync(AdminUsername);

        // Log in the target user so their subject id exists in the audit trail.
        using var target = fixture.CreateBrowser();
        await LoginAsync(target, PlatformOrigin, KeycloakRealm.Username, KeycloakRealm.UserPassword);
        var userId = await SubOfAsync(KeycloakRealm.Username);
        var marker = await AuditSeqMarkerAsync();

        using var userGrant = await SendAsync(admin, HttpMethod.Put,
            new Uri(PlatformOrigin, $"/api/admin/applications/{slug}/roles/examiner/grants/user/{userId}"));
        Assert.Equal(HttpStatusCode.NoContent, userGrant.StatusCode);
        Assert.Equal(1L, await RoleGrantCountAsync(applicationId, "user", userId.ToString()));

        using var groupGrant = await SendAsync(admin, HttpMethod.Put,
            new Uri(PlatformOrigin,
                $"/api/admin/applications/{slug}/roles/examiner/grants/group/egx-examiners"));
        Assert.Equal(HttpStatusCode.NoContent, groupGrant.StatusCode);
        Assert.Equal(1L, await RoleGrantCountAsync(applicationId, "group", "egx-examiners"));

        // The Admin grants the role to themselves: audited with selfGranted true.
        using var selfGrant = await SendAsync(admin, HttpMethod.Put,
            new Uri(PlatformOrigin, $"/api/admin/applications/{slug}/roles/examiner/grants/user/{adminSub}"));
        Assert.Equal(HttpStatusCode.NoContent, selfGrant.StatusCode);

        var grants = await AuditEventsAfterAsync(marker, "role.granted");
        Assert.Equal(3, grants.Count);
        Assert.All(grants, grant =>
        {
            Assert.Equal(applicationId.ToString(), grant.Application);
            Assert.Equal(slug, grant.ApplicationSlug);
            Assert.Equal("examiner", grant.Role);
            Assert.Equal(adminSub.ToString(), grant.Actor);
        });
        var userEvent = Assert.Single(grants, grant => grant.User == userId.ToString());
        Assert.Equal("False", userEvent.SelfGranted);
        var groupEvent = Assert.Single(grants, grant => grant.Group == "egx-examiners");
        Assert.Equal("False", groupEvent.SelfGranted);
        var selfEvent = Assert.Single(grants, grant => grant.User == adminSub.ToString());
        Assert.Equal("True", selfEvent.SelfGranted);

        // An undefined role is 404 and writes nothing; any other grantee type is 400.
        using var unknownRole = await SendAsync(admin, HttpMethod.Put,
            new Uri(PlatformOrigin, $"/api/admin/applications/{slug}/roles/missing/grants/user/{userId}"));
        Assert.Equal(HttpStatusCode.NotFound, unknownRole.StatusCode);
        Assert.Equal("unknown_role", JsonDocument.Parse(await unknownRole.Content.ReadAsStringAsync())
            .RootElement.GetProperty("error").GetString());
        using var invalidType = await SendAsync(admin, HttpMethod.Put,
            new Uri(PlatformOrigin, $"/api/admin/applications/{slug}/roles/examiner/grants/team/{userId}"));
        Assert.Equal(HttpStatusCode.BadRequest, invalidType.StatusCode);
        Assert.Equal(1L, await RoleGrantCountAsync(applicationId, "user", userId.ToString()));

        // The role list reports the published permissions.
        using var roles = await admin.GetAsync(
            new Uri(PlatformOrigin, $"/api/admin/applications/{slug}/roles"));
        Assert.Equal(HttpStatusCode.OK, roles.StatusCode);
        var role = Assert.Single(JsonDocument.Parse(await roles.Content.ReadAsStringAsync())
            .RootElement.GetProperty("roles").EnumerateArray());
        Assert.Equal("examiner", role.GetProperty("name").GetString());
        Assert.Equal(2, role.GetProperty("permissions").GetArrayLength());

        // #319: and who holds each role, marking the Admin's own grant. This host has no directory,
        // so a user shows without a name but is never left out.
        var holders = role.GetProperty("grants").EnumerateArray().ToList();
        Assert.Equal(3, holders.Count);
        var groupHolder = Assert.Single(holders, h => h.GetProperty("granteeType").GetString() == "group");
        Assert.Equal("egx-examiners", groupHolder.GetProperty("grantee").GetString());
        Assert.False(groupHolder.GetProperty("self").GetBoolean());
        var userHolder = Assert.Single(holders, h => h.GetProperty("grantee").GetString() == userId.ToString());
        Assert.Equal("user", userHolder.GetProperty("granteeType").GetString());
        Assert.Equal(JsonValueKind.Null, userHolder.GetProperty("username").ValueKind);
        Assert.False(userHolder.GetProperty("self").GetBoolean());
        var selfHolder = Assert.Single(holders, h => h.GetProperty("grantee").GetString() == adminSub.ToString());
        Assert.True(selfHolder.GetProperty("self").GetBoolean());

        // With a directory, the same user is named; a Workflow's own grant shows its name (#249).
        var access = fixture.Factory.Services.GetRequiredService<IAccess>();
        // A Version without a Draft, as an imported Release leaves it.
        Assert.Equal(1, await AdminScalarAsync<int>(
            """
            INSERT INTO applications.definition_versions
                (application_id, kind, key, version, draft_revision, content, published_by)
            VALUES ($1, 'Workflow', 'intake', 1, 0, '{"name":"Intake review"}'::jsonb, $2) RETURNING version
            """, applicationId, adminSub));
        await access.GrantRoleToUserAsync(applicationId, "examiner", WorkflowActor.For("intake"));
        await fixture.Realm.EnsureDirectoryClientAsync();
        using var directoryHost = fixture.CreateHost(new Dictionary<string, string?>
        {
            ["Directory:KeycloakAdminUrl"] = KeycloakRealm.BaseUrl,
            ["Directory:Realm"] = fixture.Realm.RealmName,
            ["Secrets:directory-client-secret"] = fixture.Realm.DirectoryClientSecret,
        });
        using var directoryAdmin = fixture.CreateBrowser(directoryHost);
        await LoginAsync(directoryAdmin, PlatformOrigin, AdminUsername, AdminPassword);
        using var namedRoles = await directoryAdmin.GetAsync(
            new Uri(PlatformOrigin, $"/api/admin/applications/{slug}/roles"));
        var namedRole = Assert.Single(JsonDocument.Parse(await namedRoles.Content.ReadAsStringAsync())
            .RootElement.GetProperty("roles").EnumerateArray());
        var named = Assert.Single(namedRole.GetProperty("grants").EnumerateArray(),
            h => h.GetProperty("grantee").GetString() == userId.ToString());
        Assert.Equal(KeycloakRealm.Username, named.GetProperty("username").GetString());
        Assert.False(string.IsNullOrEmpty(named.GetProperty("displayName").GetString()));
        Assert.Equal(JsonValueKind.Null, named.GetProperty("workflow").ValueKind);
        var workflowHolder = Assert.Single(namedRole.GetProperty("grants").EnumerateArray(),
            h => h.GetProperty("grantee").GetString() == WorkflowActor.For("intake").ToString());
        Assert.Equal("intake", workflowHolder.GetProperty("workflow").GetString());
        Assert.Equal("Intake review", workflowHolder.GetProperty("displayName").GetString());

        // #568: the Workflow's Membership is named the same way.
        await access.GrantMembershipAsync(applicationId, WorkflowActor.For("intake"), false, false);
        using var members = await admin.GetAsync(
            new Uri(PlatformOrigin, $"/api/admin/applications/{slug}/memberships"));
        var workflowMember = Assert.Single(JsonDocument.Parse(await members.Content.ReadAsStringAsync())
            .RootElement.GetProperty("memberships").EnumerateArray());
        Assert.Equal("intake", workflowMember.GetProperty("workflow").GetString());
        Assert.Equal("Intake review", workflowMember.GetProperty("displayName").GetString());
        await AdminScalarAsync<Guid>(
            "DELETE FROM access.application_memberships WHERE application_id = $1 RETURNING user_id", applicationId);

        // Another Application's role of the same name shows none of them (ADR-0012).
        var (otherSlug, _) = await CreateWithRoleAsync(admin);
        using var otherRoles = await admin.GetAsync(
            new Uri(PlatformOrigin, $"/api/admin/applications/{otherSlug}/roles"));
        var otherRole = Assert.Single(JsonDocument.Parse(await otherRoles.Content.ReadAsStringAsync())
            .RootElement.GetProperty("roles").EnumerateArray());
        Assert.Equal(0, otherRole.GetProperty("grants").GetArrayLength());
        using var unknownApplication = await admin.GetAsync(
            new Uri(PlatformOrigin, "/api/admin/applications/no-such-app/roles"));
        Assert.Equal(HttpStatusCode.NotFound, unknownApplication.StatusCode);
        Assert.Equal("unknown_application", JsonDocument.Parse(
            await unknownApplication.Content.ReadAsStringAsync()).RootElement.GetProperty("error").GetString());

        // Membership writes are audited too, and listed.
        using var groupMembership = await SendAsync(admin, HttpMethod.Put,
            new Uri(PlatformOrigin, $"/api/admin/applications/{slug}/memberships/groups/egx-examiners"),
            new { creator = false, reviewer = true });
        Assert.Equal(HttpStatusCode.NoContent, groupMembership.StatusCode);
        using var userMembership = await SendAsync(admin, HttpMethod.Put,
            new Uri(PlatformOrigin, $"/api/admin/applications/{slug}/memberships/{userId}"),
            new { creator = true, reviewer = false });
        Assert.Equal(HttpStatusCode.NoContent, userMembership.StatusCode);
        using var memberships = await admin.GetAsync(
            new Uri(PlatformOrigin, $"/api/admin/applications/{slug}/memberships"));
        Assert.Equal(HttpStatusCode.OK, memberships.StatusCode);
        var membershipBody = JsonDocument.Parse(await memberships.Content.ReadAsStringAsync()).RootElement;
        var listedUser = Assert.Single(membershipBody.GetProperty("memberships").EnumerateArray());
        Assert.Equal(userId, listedUser.GetProperty("userId").GetGuid());
        Assert.True(listedUser.GetProperty("creator").GetBoolean());
        var listedGroup = Assert.Single(membershipBody.GetProperty("groups").EnumerateArray());
        Assert.Equal("egx-examiners", listedGroup.GetProperty("group").GetString());
        Assert.True(listedGroup.GetProperty("reviewer").GetBoolean());

        var membershipEvents = await AuditEventsAfterAsync(marker, "membership.granted");
        Assert.Equal(2, membershipEvents.Count);
        Assert.Contains(membershipEvents, e => e.User == userId.ToString());
        Assert.Contains(membershipEvents, e => e.Group == "egx-examiners");

        // Revocation removes the rows and is audited.
        using var revokeUser = await SendAsync(admin, HttpMethod.Delete,
            new Uri(PlatformOrigin, $"/api/admin/applications/{slug}/roles/examiner/grants/user/{userId}"));
        Assert.Equal(HttpStatusCode.NoContent, revokeUser.StatusCode);
        using var revokeGroup = await SendAsync(admin, HttpMethod.Delete,
            new Uri(PlatformOrigin,
                $"/api/admin/applications/{slug}/roles/examiner/grants/group/egx-examiners"));
        Assert.Equal(HttpStatusCode.NoContent, revokeGroup.StatusCode);
        Assert.Equal(0L, await RoleGrantCountAsync(applicationId, "user", userId.ToString()));
        Assert.Equal(0L, await RoleGrantCountAsync(applicationId, "group", "egx-examiners"));

        var revokes = await AuditEventsAfterAsync(marker, "role.revoked");
        Assert.Equal(2, revokes.Count);
        Assert.Contains(revokes, e => e.User == userId.ToString() && e.Role == "examiner");
        Assert.Contains(revokes, e => e.Group == "egx-examiners" && e.Role == "examiner");
        Assert.All(revokes, e => Assert.Equal(slug, e.ApplicationSlug));

        using var revokeMembership = await SendAsync(admin, HttpMethod.Delete,
            new Uri(PlatformOrigin, $"/api/admin/applications/{slug}/memberships/{userId}"));
        Assert.Equal(HttpStatusCode.NoContent, revokeMembership.StatusCode);
        Assert.Equal(1L, (await AuditEventsAfterAsync(marker, "membership.revoked")).Count);
    }

    [Fact]
    public async Task Admin_marks_role_cross_partner_audited()
    {
        using var admin = fixture.CreateBrowser();
        await LoginAsync(admin, PlatformOrigin, AdminUsername, AdminPassword);
        var (slug, applicationId) = await CreateWithRoleAsync(admin);
        var adminSub = await SubOfAsync(AdminUsername);
        var marker = await AuditSeqMarkerAsync();
        var endpoint = new Uri(PlatformOrigin,
            $"/api/admin/applications/{slug}/roles/examiner/cross-partner");

        using (var marked = await SendAsync(admin, HttpMethod.Put, endpoint, new { crossPartner = true }))
            Assert.Equal(HttpStatusCode.NoContent, marked.StatusCode);
        Assert.Equal(1L, await AdminScalarAsync<long>(
            """
            SELECT count(*) FROM access.application_roles
            WHERE application_id = $1 AND role_name = 'examiner' AND cross_partner
            """, applicationId));
        using (var roles = await admin.GetAsync(
                   new Uri(PlatformOrigin, $"/api/admin/applications/{slug}/roles")))
        {
            Assert.Equal(HttpStatusCode.OK, roles.StatusCode);
            var role = Assert.Single(JsonDocument.Parse(await roles.Content.ReadAsStringAsync())
                .RootElement.GetProperty("roles").EnumerateArray());
            Assert.True(role.GetProperty("crossPartner").GetBoolean());
        }

        using (var unmarked = await SendAsync(admin, HttpMethod.Put, endpoint, new { crossPartner = false }))
            Assert.Equal(HttpStatusCode.NoContent, unmarked.StatusCode);
        Assert.Equal(0L, await AdminScalarAsync<long>(
            """
            SELECT count(*) FROM access.application_roles
            WHERE application_id = $1 AND role_name = 'examiner' AND cross_partner
            """, applicationId));

        var events = await AuditEventsAfterAsync(marker, "role.cross_partner_changed");
        Assert.Equal(2, events.Count);
        Assert.All(events, row =>
        {
            Assert.Equal(adminSub.ToString(), row.Actor);
            Assert.Equal(applicationId.ToString(), row.Application);
            Assert.Equal(slug, row.ApplicationSlug);
            Assert.Equal("examiner", row.Role);
        });
        Assert.Equal(new[] { "True", "False" }, await AdminScalarListAsync(
            """
            SELECT details->>'crossPartner' FROM audit.audit_records
            WHERE seq > $1 AND event_type = 'role.cross_partner_changed' ORDER BY seq
            """, marker));

        using var unknownRole = await SendAsync(admin, HttpMethod.Put,
            new Uri(PlatformOrigin, $"/api/admin/applications/{slug}/roles/missing/cross-partner"),
            new { crossPartner = true });
        Assert.Equal(HttpStatusCode.NotFound, unknownRole.StatusCode);
        Assert.Equal("unknown_role", JsonDocument.Parse(await unknownRole.Content.ReadAsStringAsync())
            .RootElement.GetProperty("error").GetString());
        using var unknownApplication = await SendAsync(admin, HttpMethod.Put,
            new Uri(PlatformOrigin, "/api/admin/applications/no-such-app/roles/examiner/cross-partner"),
            new { crossPartner = true });
        Assert.Equal(HttpStatusCode.NotFound, unknownApplication.StatusCode);
        Assert.Equal("unknown_application", JsonDocument.Parse(await unknownApplication.Content.ReadAsStringAsync())
            .RootElement.GetProperty("error").GetString());
    }

    [Fact]
    public async Task Non_admin_403()
    {
        using var browser = fixture.CreateBrowser();
        await LoginAsync(browser, PlatformOrigin, KeycloakRealm.Username, KeycloakRealm.UserPassword);
        var target = System.Guid.NewGuid();

        foreach (var (method, path, body) in new (HttpMethod, string, object?)[]
        {
            (HttpMethod.Put, $"/api/admin/applications/hr/roles/examiner/grants/user/{target}", null),
            (HttpMethod.Delete, $"/api/admin/applications/hr/roles/examiner/grants/user/{target}", null),
            (HttpMethod.Put, "/api/admin/applications/hr/roles/examiner/cross-partner",
                new { crossPartner = true }),
            (HttpMethod.Put, "/api/admin/applications/hr/memberships/groups/egx-examiners",
                new { creator = true, reviewer = false }),
            (HttpMethod.Delete, "/api/admin/applications/hr/memberships/groups/egx-examiners", null),
            // #215: the Admin area's reads and revocations stay Admin-only too.
            (HttpMethod.Delete, $"/api/admin/applications/hr/memberships/{target}", null),
        })
        {
            using var denied = await SendAsync(browser, method, new Uri(PlatformOrigin, path), body);
            Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        }

        using var applications = await browser.GetAsync(new Uri(PlatformOrigin, "/api/admin/applications"));
        Assert.Equal(HttpStatusCode.Forbidden, applications.StatusCode);
        using var directory = await browser.GetAsync(
            new Uri(PlatformOrigin, "/api/admin/directory?q=ad&take=10"));
        Assert.Equal(HttpStatusCode.Forbidden, directory.StatusCode);
        using var roles = await browser.GetAsync(new Uri(PlatformOrigin, "/api/admin/applications/hr/roles"));
        Assert.Equal(HttpStatusCode.Forbidden, roles.StatusCode);
        using var memberships = await browser.GetAsync(
            new Uri(PlatformOrigin, "/api/admin/applications/hr/memberships"));
        Assert.Equal(HttpStatusCode.Forbidden, memberships.StatusCode);
    }

    [Fact]
    public async Task Revoke_takes_effect()
    {
        using var admin = fixture.CreateBrowser();
        await LoginAsync(admin, PlatformOrigin, AdminUsername, AdminPassword);
        var (slug, applicationId) = await CreateWithRoleAsync(admin);

        using var target = fixture.CreateBrowser();
        await LoginAsync(target, PlatformOrigin, KeycloakRealm.Username, KeycloakRealm.UserPassword);
        var userId = await SubOfAsync(KeycloakRealm.Username);
        using var membership = await SendAsync(admin, HttpMethod.Put,
            new Uri(PlatformOrigin, $"/api/admin/applications/{slug}/memberships/{userId}"),
            new { creator = false, reviewer = false });
        Assert.Equal(HttpStatusCode.NoContent, membership.StatusCode);

        var access = fixture.Factory.Services.GetRequiredService<IAccess>();
        Assert.False(await access.CanAsync(applicationId, userId, [], "read", "Disclosure"));

        using var granted = await SendAsync(admin, HttpMethod.Put,
            new Uri(PlatformOrigin, $"/api/admin/applications/{slug}/roles/examiner/grants/user/{userId}"));
        Assert.Equal(HttpStatusCode.NoContent, granted.StatusCode);
        Assert.True(await access.CanAsync(applicationId, userId, [], "read", "Disclosure"));

        using var revoked = await SendAsync(admin, HttpMethod.Delete,
            new Uri(PlatformOrigin, $"/api/admin/applications/{slug}/roles/examiner/grants/user/{userId}"));
        Assert.Equal(HttpStatusCode.NoContent, revoked.StatusCode);
        Assert.False(await access.CanAsync(applicationId, userId, [], "read", "Disclosure"));
    }

    // An Application with a published Data Model and the "examiner" RolePermissions Definition.
    private async Task<(string Slug, Guid Id)> CreateWithRoleAsync(HttpClient admin)
    {
        var slug = "t" + Guid.NewGuid().ToString("N")[..12];
        using var created = await SendAsync(admin, HttpMethod.Post,
            new Uri(PlatformOrigin, "/api/admin/applications"), new { slug, name = "Roles Target" });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var applicationId = await AdminScalarAsync<Guid>(
            "SELECT id FROM applications.applications WHERE slug = $1", slug);
        var adminSub = await SubOfAsync(AdminUsername);
        var apps = fixture.Factory.Services.GetRequiredService<IApplications>();
        await apps.SaveDraftAsync(applicationId, adminSub, DefinitionKind.DataModel, "Disclosure",
            """
            {"fields":[{"name":"amount","type":"number"},{"name":"examinerNotes","type":"string"}]}
            """, 0);
        await apps.SaveDraftAsync(applicationId, adminSub, DefinitionKind.RolePermissions, "examiner",
            """
            {"permissions":[{"action":"read","entity":"Disclosure"},
                            {"action":"read","entity":"Disclosure","field":"examinerNotes"}]}
            """, 0);
        using var published = await SendAsync(admin, HttpMethod.Post,
            new Uri(PlatformOrigin, $"/api/design/applications/{slug}/publish"));
        Assert.Equal(HttpStatusCode.OK, published.StatusCode);
        return (slug, applicationId);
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

    private static async Task<long> RoleGrantCountAsync(Guid applicationId, string granteeType,
        string grantee) =>
        await AdminScalarAsync<long>(
            """
            SELECT count(*) FROM access.role_grants
            WHERE application_id = $1 AND role_name = 'examiner' AND grantee_type = $2 AND grantee = $3
            """,
            applicationId, granteeType, grantee);

    private static async Task<Guid> SubOfAsync(string username) =>
        Guid.Parse(await AdminScalarAsync<string>(
            """
            SELECT actor FROM audit.audit_records
            WHERE event_type = 'login' AND details->>'username' = $1
            ORDER BY seq DESC LIMIT 1
            """,
            username));

    private static async Task<long> AuditSeqMarkerAsync() =>
        await AdminScalarAsync<long>("SELECT coalesce(max(seq), 0) FROM audit.audit_records");

    private sealed record AuditRow(string EventType, string Actor, string? Username, string? Application,
        string? ApplicationSlug, string? Role, string? User, string? Group, string? SelfGranted);

    private static async Task<List<AuditRow>> AuditEventsAfterAsync(long marker, string eventType)
    {
        await using var conn = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(
            """
            SELECT event_type, actor, details->>'username', details->>'application',
                   details->>'application_slug', details->>'role', details->>'user',
                   details->>'group', details->>'selfGranted'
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
                reader.IsDBNull(7) ? null : reader.GetString(7),
                reader.IsDBNull(8) ? null : reader.GetString(8)));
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

    private static async Task<List<string>> AdminScalarListAsync(string sql, params object[] args)
    {
        await using var conn = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        foreach (var arg in args) cmd.Parameters.AddWithValue(arg);
        var values = new List<string>();
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            values.Add(reader.GetString(0));
        return values;
    }
}
