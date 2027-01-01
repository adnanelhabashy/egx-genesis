using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using EgxGenesis.Modules.Access;
using EgxGenesis.Modules.Applications;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace EgxGenesis.Api.Tests.Bff;

/// <summary>
/// Issue #63 over HTTP (ADR-0009, ADR-0047): a Reviewer publishes an Entity as a Data Model
/// Version; on the Application's subdomain, Business Records are created and queried through
/// Records. Constraint violations are RFC 9457 validation problems, unwritable fields are
/// rejected, unreadable fields are stripped, and everything is denied by default.
/// Runs against the seeded hr Application: the realm registers redirect URIs only for the
/// fixed dev subdomains, so a fresh Application's subdomain cannot complete a login.
/// </summary>
[Collection("Postgres")]
public sealed class RecordsEndpointsTests(BffLoginFixture fixture) : IClassFixture<BffLoginFixture>
{
    private static readonly Uri PlatformOrigin = new($"https://{BffLoginFixture.PlatformDomain}");
    private const string AdminUsername = "sara.adel";
    private const string AdminPassword = "sara-dev-only";

    private const string DisclosureModel =
        """
        {
          "fields": [
            {"name": "amount", "type": "number", "required": true, "min": 0},
            {"name": "reason", "type": "string", "required": true, "maxLength": 10},
            {"name": "examinerNotes", "type": "string"}
          ]
        }
        """;

    // Admin publishes the Entity on hr; a clerk (create + write amount/reason) and a partner
    // (read amount only) are admitted with their Application Roles. Issue #174: runtime
    // permissions are published RolePermissions Definitions that Publish materialises - a row
    // written behind Publish's back would be cleared by the next Release.
    private async Task<(HttpClient Clerk, HttpClient Partner, string Entity)> SeedAsync()
    {
        using var admin = fixture.CreateBrowser();
        await LoginAsync(admin, PlatformOrigin, AdminUsername, AdminPassword);

        // Unique per test: the hr Application is shared, and nothing here may collide.
        var entity = "Disc" + Guid.NewGuid().ToString("N")[..8];
        var applications = fixture.Factory.Services.GetRequiredService<IApplications>();
        var access = fixture.Factory.Services.GetRequiredService<IAccess>();
        var hr = await AdminScalarAsync<Guid>("SELECT id FROM applications.applications WHERE slug = 'hr'");
        var adminSub = await SubOfAsync(AdminUsername);

        // #211: a Data Model reaches the Runtime only as Release Publish pins it. #174: the
        // runtime permissions travel as RolePermissions Definitions published with it.
        await applications.SaveDraftAsync(hr, adminSub, DefinitionKind.DataModel, entity, DisclosureModel, 0);
        await SaveRoleDraftAsync(applications, hr, adminSub, "clerk", $$"""
            {"permissions":[
              {"action":"create","entity":"{{entity}}"},
              {"action":"write","entity":"{{entity}}","field":"amount"},
              {"action":"write","entity":"{{entity}}","field":"reason"}
            ]}
            """);
        await SaveRoleDraftAsync(applications, hr, adminSub, "partner-user", $$"""
            {"permissions":[
              {"action":"read","entity":"{{entity}}"},
              {"action":"read","entity":"{{entity}}","field":"amount"}
            ]}
            """);
        using var published = await SendAsync(admin, HttpMethod.Post,
            new Uri(PlatformOrigin, "/api/design/applications/hr/publish"));
        Assert.Equal(HttpStatusCode.OK, published.StatusCode);

        var clerk = fixture.CreateBrowser();
        await LoginAsync(clerk, BffLoginFixture.HrOrigin, KeycloakRealm.Username, KeycloakRealm.UserPassword);
        var clerkSub = await SubOfAsync(KeycloakRealm.Username);
        await access.GrantMembershipAsync(hr, clerkSub, creator: false, reviewer: false);

        var partner = fixture.CreateBrowser();
        // Runtime permissions apply to everyone — the Admin sees Business Records only
        // through an Application Role (ADR-0015), so sara works as the second user here.
        await LoginAsync(partner, BffLoginFixture.HrOrigin, AdminUsername, AdminPassword);
        var partnerSub = await SubOfAsync(AdminUsername);
        await access.GrantMembershipAsync(hr, partnerSub, creator: false, reviewer: false);

        await access.GrantRoleToUserAsync(hr, "clerk", clerkSub);
        await access.GrantRoleToUserAsync(hr, "partner-user", partnerSub);

        // Deliberate negative fixture: an Entity that is never published, so the permission
        // gate is open and the 404 proves existence is checked after it. #174 cannot publish
        // a permission for an Entity absent from the Release, so this row is test-only.
        await access.GrantPermissionAsync(hr, "clerk", "create", "NoSuchEntity");

        return (clerk, partner, entity);
    }

    private static async Task SaveRoleDraftAsync(IApplications applications, Guid applicationId,
        Guid actor, string role, string content)
    {
        var draft = await applications.GetDraftAsync(applicationId,
            new DefinitionKey(DefinitionKind.RolePermissions, role));
        await applications.SaveDraftAsync(applicationId, actor, DefinitionKind.RolePermissions, role,
            content, draft?.Revision ?? 0);
    }

    [Fact]
    public async Task Published_entity_roundtrips_records_with_fields_stripped()
    {
        var (clerk, partner, entity) = await SeedAsync();
        using var _clerk = clerk;
        using var _partner = partner;

        using var created = await SendAsync(clerk, HttpMethod.Post,
            new Uri(BffLoginFixture.HrOrigin, $"/api/records/{entity}"),
            new { amount = 500, reason = "fees" });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var id = JsonDocument.Parse(await created.Content.ReadAsStringAsync())
            .RootElement.GetProperty("id").GetGuid();

        // The stored record names its Entity and the Data Model Version (ADR-0009).
        var stored = await AdminScalarAsync<string>(
            $"SELECT entity || ':' || data_model_version FROM records.business_records WHERE id = '{id}'");
        Assert.Equal($"{entity}:1", stored);

        // The partner reads the record with only the fields they may read (ADR-0047).
        using var queried = await partner.GetAsync(new Uri(BffLoginFixture.HrOrigin, $"/api/records/{entity}"));
        Assert.Equal(HttpStatusCode.OK, queried.StatusCode);
        var record = JsonDocument.Parse(await queried.Content.ReadAsStringAsync())
            .RootElement.EnumerateArray().Single();
        Assert.Equal(id, record.GetProperty("id").GetGuid());
        Assert.Equal(500m, record.GetProperty("data").GetProperty("amount").GetDecimal());
        Assert.False(record.GetProperty("data").TryGetProperty("reason", out _));
        Assert.False(record.GetProperty("data").TryGetProperty("examinerNotes", out _));
    }

    [Fact]
    public async Task Get_by_id_strips_unreadable_fields()
    {
        var (clerk, partner, entity) = await SeedAsync();
        using var _clerk = clerk; using var _partner = partner;
        using var created = await SendAsync(clerk, HttpMethod.Post,
            new Uri(BffLoginFixture.HrOrigin, $"/api/records/{entity}"), new { amount = 500, reason = "fees" });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        using var read = await partner.GetAsync(new Uri(BffLoginFixture.HrOrigin, created.Headers.Location!));
        Assert.Equal(HttpStatusCode.OK, read.StatusCode);
        var root = JsonDocument.Parse(await read.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal(1, root.GetProperty("revision").GetInt32());
        Assert.True(root.GetProperty("data").TryGetProperty("amount", out _));
        Assert.False(root.GetProperty("data").TryGetProperty("reason", out _));
    }

    [Fact]
    public async Task Constraint_violations_return_rfc9457_validation_problems()
    {
        var (clerk, partner, entity) = await SeedAsync();
        using var _clerk = clerk;
        using var _partner = partner;

        using var response = await SendAsync(clerk, HttpMethod.Post,
            new Uri(BffLoginFixture.HrOrigin, $"/api/records/{entity}"),
            new { amount = -5, reason = "far too long a reason" });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal(400, problem.GetProperty("status").GetInt32());
        var errors = problem.GetProperty("errors");
        Assert.True(errors.TryGetProperty("amount", out _));
        Assert.True(errors.TryGetProperty("reason", out _));
        Assert.Equal(0L, await AdminScalarAsync<long>(
            $"SELECT count(*) FROM records.business_records WHERE entity = '{entity}'"));
    }

    [Fact]
    public async Task Unwritable_fields_and_missing_permissions_are_rejected()
    {
        var (clerk, partner, entity) = await SeedAsync();
        using var _clerk = clerk;
        using var _partner = partner;

        // The clerk writes a field their role does not open: the whole record is rejected.
        using var unwritable = await SendAsync(clerk, HttpMethod.Post,
            new Uri(BffLoginFixture.HrOrigin, $"/api/records/{entity}"),
            new { amount = 5, reason = "ok", examinerNotes = "sneaky" });
        Assert.Equal(HttpStatusCode.Forbidden, unwritable.StatusCode);
        Assert.Contains("examinerNotes", await unwritable.Content.ReadAsStringAsync());

        // The partner holds no create permission at all.
        using var denied = await SendAsync(partner, HttpMethod.Post,
            new Uri(BffLoginFixture.HrOrigin, $"/api/records/{entity}"), new { amount = 5, reason = "ok" });
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);

        // The clerk holds no read permission.
        using var noRead = await clerk.GetAsync(new Uri(BffLoginFixture.HrOrigin, $"/api/records/{entity}"));
        Assert.Equal(HttpStatusCode.Forbidden, noRead.StatusCode);

        // Anonymous callers get 401 before anything is validated or written.
        using var anonymous = fixture.CreateBrowser();
        using var unauthenticated = await anonymous.PostAsJsonAsync(
            new Uri(BffLoginFixture.HrOrigin, $"/api/records/{entity}"), new { amount = 5 });
        Assert.Equal(HttpStatusCode.Unauthorized, unauthenticated.StatusCode);

        // An Entity with no published Data Model Version is unknown.
        using var unknown = await SendAsync(clerk, HttpMethod.Post,
            new Uri(BffLoginFixture.HrOrigin, "/api/records/NoSuchEntity"), new { amount = 5 });
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
    }

    [Fact]
    public async Task Create_with_partner_owner_id_is_400_and_stores_nothing()
    {
        var (clerk, _, entity) = await SeedAsync();
        using var _clerk = clerk;

        using var response = await SendAsync(clerk, HttpMethod.Post,
            new Uri(BffLoginFixture.HrOrigin, $"/api/records/{entity}"),
            new { amount = 5, reason = "ok", partner_owner_id = Guid.NewGuid() });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("partner_owner_not_settable", body.GetProperty("error").GetString());
        Assert.Equal(0L, await AdminScalarAsync<long>(
            $"SELECT count(*) FROM records.business_records WHERE entity = '{entity}'"));
    }

    [Fact]
    public async Task Publishing_an_entity_requires_a_reviewer_and_a_valid_model()
    {
        using var admin = fixture.CreateBrowser();
        await LoginAsync(admin, PlatformOrigin, AdminUsername, AdminPassword);

        // A Creator-only member cannot Publish a Data Model Version (ADR-0015).
        using var creator = fixture.CreateBrowser();
        // #358: the design API is on the platform domain, never the Application host.
        await LoginAsync(creator, PlatformOrigin, KeycloakRealm.Username, KeycloakRealm.UserPassword);
        var creatorSub = await SubOfAsync(KeycloakRealm.Username);
        var hr = await AdminScalarAsync<Guid>("SELECT id FROM applications.applications WHERE slug = 'hr'");
        var access = fixture.Factory.Services.GetRequiredService<IAccess>();
        await access.GrantMembershipAsync(hr, creatorSub, creator: true, reviewer: false);

        // An invalid Data Model is rejected when the Draft is saved, and nothing is stored.
        var entity = "Disc" + Guid.NewGuid().ToString("N")[..8];
        using var invalid = await SendAsync(creator, HttpMethod.Put,
            new Uri(PlatformOrigin, $"/api/design/applications/hr/definitions/DataModel/{entity}"),
            new { content = """{"fields": [{"name": "x"}]}""", expectedRevision = 0 });
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        Assert.Equal(0L, await AdminScalarAsync<long>(
            $"SELECT count(*) FROM records.data_model_versions WHERE entity = '{entity}'"));
        Assert.Equal(0L, await AdminScalarAsync<long>(
            $"SELECT count(*) FROM applications.definition_versions WHERE key = '{entity}'"));

        // The Draft saves, but its Publish is a Reviewer's act.
        using var saved = await SendAsync(creator, HttpMethod.Put,
            new Uri(PlatformOrigin, $"/api/design/applications/hr/definitions/DataModel/{entity}"),
            new { content = DisclosureModel, expectedRevision = 0 });
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        using var denied = await SendAsync(creator, HttpMethod.Post,
            new Uri(PlatformOrigin, "/api/design/applications/hr/publish"));
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        Assert.Equal(0L, await AdminScalarAsync<long>(
            $"SELECT count(*) FROM records.data_model_versions WHERE entity = '{entity}'"));

        // A Reviewer's Publish pins Version 1 into records.data_model_versions.
        using var published = await SendAsync(admin, HttpMethod.Post,
            new Uri(PlatformOrigin, "/api/design/applications/hr/publish"));
        Assert.Equal(HttpStatusCode.OK, published.StatusCode);
        Assert.Equal(1L, await AdminScalarAsync<long>(
            $"SELECT count(*) FROM records.data_model_versions WHERE application_id = '{hr}' " +
            $"AND entity = '{entity}' AND version = 1"));
    }

    [Fact]
    public async Task Stale_revision_is_409()
    {
        var (clerk, partner, entity) = await SeedAsync();
        using var _clerk = clerk; using var _partner = partner;

        using var created = await SendAsync(clerk, HttpMethod.Post,
            new Uri(BffLoginFixture.HrOrigin, $"/api/records/{entity}"), new { amount = 500, reason = "fees" });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var url = new Uri(BffLoginFixture.HrOrigin, created.Headers.Location!);

        using var first = await SendAsync(clerk, HttpMethod.Put, url, new { revision = 1, data = new { amount = 600 } });
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(2, JsonDocument.Parse(await first.Content.ReadAsStringAsync()).RootElement.GetProperty("revision").GetInt32());

        using var stale = await SendAsync(clerk, HttpMethod.Put, url, new { revision = 1, data = new { amount = 700 } });
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        Assert.Equal("application/problem+json", stale.Content.Headers.ContentType?.MediaType);
        var problem = JsonDocument.Parse(await stale.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal(409, problem.GetProperty("status").GetInt32());
        Assert.Equal("stale_revision", problem.GetProperty("title").GetString());
        Assert.Equal("stale_revision", problem.GetProperty("error").GetString());
        Assert.Equal(2, problem.GetProperty("currentRevision").GetInt32());
    }

    [Fact]
    public async Task Unwritable_field_is_403()
    {
        var (clerk, partner, entity) = await SeedAsync();
        using var _clerk = clerk; using var _partner = partner;

        using var created = await SendAsync(clerk, HttpMethod.Post,
            new Uri(BffLoginFixture.HrOrigin, $"/api/records/{entity}"), new { amount = 500, reason = "fees" });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var url = new Uri(BffLoginFixture.HrOrigin, created.Headers.Location!);

        using var unwritable = await SendAsync(clerk, HttpMethod.Put, url,
            new { revision = 1, data = new { examinerNotes = "sneaky" } });
        Assert.Equal(HttpStatusCode.Forbidden, unwritable.StatusCode);
        Assert.Equal("application/problem+json", unwritable.Content.Headers.ContentType?.MediaType);
        var problem = JsonDocument.Parse(await unwritable.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal(403, problem.GetProperty("status").GetInt32());
        Assert.Equal("unwritable_fields", problem.GetProperty("error").GetString());
        Assert.Equal("examinerNotes", problem.GetProperty("fields").EnumerateArray().Single().GetString());

        // A user with no entity-level write grant at all is refused before existence leaks.
        using var noGrant = await SendAsync(partner, HttpMethod.Put, url, new { revision = 1, data = new { amount = 1 } });
        Assert.Equal(HttpStatusCode.Forbidden, noGrant.StatusCode);
    }

    [Fact]
    public async Task Unknown_field_is_400()
    {
        var (clerk, partner, entity) = await SeedAsync();
        using var _clerk = clerk; using var _partner = partner;

        using var created = await SendAsync(clerk, HttpMethod.Post,
            new Uri(BffLoginFixture.HrOrigin, $"/api/records/{entity}"), new { amount = 500, reason = "fees" });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var url = new Uri(BffLoginFixture.HrOrigin, created.Headers.Location!);

        using var unknown = await SendAsync(clerk, HttpMethod.Put, url, new { revision = 1, data = new { bogus = 1 } });
        Assert.Equal(HttpStatusCode.BadRequest, unknown.StatusCode);
        Assert.Equal("application/problem+json", unknown.Content.Headers.ContentType?.MediaType);
        var problem = JsonDocument.Parse(await unknown.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal(400, problem.GetProperty("status").GetInt32());
        Assert.True(problem.GetProperty("errors").TryGetProperty("bogus", out _));
    }

    [Fact]
    public async Task Update_audit_names_fields_only()
    {
        var (clerk, partner, entity) = await SeedAsync();
        using var _clerk = clerk; using var _partner = partner;
        var clerkSub = await SubOfAsync(KeycloakRealm.Username);
        var hr = await AdminScalarAsync<Guid>("SELECT id FROM applications.applications WHERE slug = 'hr'");

        using var created = await SendAsync(clerk, HttpMethod.Post,
            new Uri(BffLoginFixture.HrOrigin, $"/api/records/{entity}"), new { amount = 500.25m, reason = "fees" });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var id = JsonDocument.Parse(await created.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetGuid();
        var url = new Uri(BffLoginFixture.HrOrigin, $"/api/records/{entity}/{id}");

        // "amount" is resubmitted unchanged; only "reason" changes.
        using var updated = await SendAsync(clerk, HttpMethod.Put, url,
            new { revision = 1, data = new { amount = 500.25m, reason = "dues" } });
        Assert.Equal(HttpStatusCode.OK, updated.StatusCode);

        var row = await AdminQuerySingleAsync(
            """
            SELECT actor, details::text FROM audit.audit_records
            WHERE event_type = 'record.updated' AND details->>'recordId' = $1
            """,
            reader => (Actor: reader.GetString(0), Details: reader.GetString(1)), id.ToString());
        Assert.Equal(clerkSub.ToString(), row.Actor);
        using var document = JsonDocument.Parse(row.Details);
        var details = document.RootElement;
        Assert.Equal(hr.ToString(), details.GetProperty("application").GetString());
        Assert.Equal(entity, details.GetProperty("entity").GetString());
        Assert.Equal(id.ToString(), details.GetProperty("recordId").GetString());
        Assert.Equal(1, details.GetProperty("fromRevision").GetInt32());
        Assert.Equal(2, details.GetProperty("toRevision").GetInt32());
        Assert.Equal("reason", details.GetProperty("fields").EnumerateArray().Single().GetString());
        Assert.Equal("api", details.GetProperty("path").GetString());
        Assert.DoesNotContain("dues", row.Details);
        // The decimal point keeps this from matching the random hex in the entity name and ids.
        Assert.DoesNotContain("500.25", row.Details);
    }

    private static async Task LoginAsync(HttpClient browser, Uri origin, string username, string password)
    {
        var attempt = await KeycloakBrowser.TryLoginAsync(
            browser, new Uri(origin, "/bff/login"), username, password);
        Assert.True(attempt.LoggedIn, $"Login as {username} did not complete.");
    }

    // Cookie-authenticated writes carry the antiforgery pair, like every SPA call.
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

    // The user's stable subject id, as the audit trail recorded it at login.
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
        await using var conn = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        foreach (var arg in args) cmd.Parameters.AddWithValue(arg);
        return (T)(await cmd.ExecuteScalarAsync())!;
    }

    private static async Task<T> AdminQuerySingleAsync<T>(string sql, Func<NpgsqlDataReader, T> read, params object[] args)
    {
        await using var conn = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        foreach (var arg in args) cmd.Parameters.AddWithValue(arg);
        await using var reader = await cmd.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        return read(reader);
    }
}
