using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using EgxGenesis.Modules.Applications;
using EgxGenesis.Persistence;
using Npgsql;

namespace EgxGenesis.Api.Tests.Bff;

/// <summary>
/// Issue #209 (ADR-0006): Drafts are per-Definition rows keyed by kind and stable key, with an
/// optimistic revision, so an Application holds several Forms, models, workflows and role sets
/// and two Creators cannot silently overwrite each other. Definition Versions are insert-only
/// by grant; discarding a Draft restores the active Version and is audited.
/// In the Postgres collection because definitions, memberships and audit rows are shared tables.
/// </summary>
[Collection("Postgres")]
public sealed class DefinitionsTests(BffLoginFixture fixture) : IClassFixture<BffLoginFixture>
{
    private static readonly Uri PlatformOrigin = new($"https://{BffLoginFixture.PlatformDomain}");
    private const string AdminUsername = "sara.adel";
    private const string AdminPassword = "sara-dev-only";
    private const string Content = """{"display":"form","components":[]}""";

    [Fact]
    public async Task Application_picker_hides_other_applications()
    {
        using var admin = fixture.CreateBrowser();
        await LoginAsync(admin, PlatformOrigin, AdminUsername, AdminPassword);
        var alpha = NewSlug();
        var zulu = NewSlug();
        using var createdAlpha = await SendAsync(admin, HttpMethod.Post,
            new Uri(PlatformOrigin, "/api/admin/applications"), new { slug = alpha, name = "Alpha Picker" });
        Assert.Equal(HttpStatusCode.Created, createdAlpha.StatusCode);
        using var createdZulu = await SendAsync(admin, HttpMethod.Post,
            new Uri(PlatformOrigin, "/api/admin/applications"), new { slug = zulu, name = "Zulu Picker" });
        Assert.Equal(HttpStatusCode.Created, createdZulu.StatusCode);

        // No Membership anywhere: an empty list, never an error.
        using var member = fixture.CreateBrowser();
        await LoginAsync(member, PlatformOrigin, KeycloakRealm.Username, KeycloakRealm.UserPassword);
        await AdminExecuteAsync(
            "DELETE FROM access.application_memberships WHERE user_id = $1", await SubOfAsync(KeycloakRealm.Username));
        using var empty = await SendAsync(member, HttpMethod.Get, new Uri(PlatformOrigin, "/api/design/applications"));
        Assert.Equal(HttpStatusCode.OK, empty.StatusCode);
        Assert.Empty(JsonDocument.Parse(await empty.Content.ReadAsStringAsync())
            .RootElement.GetProperty("applications").EnumerateArray());

        // Creator on Zulu, Reviewer on Alpha: only those two, ordered by name, with their roles.
        await GrantMembershipAsync(admin, zulu, await SubOfAsync(KeycloakRealm.Username), creator: true, reviewer: false);
        await GrantMembershipAsync(admin, alpha, await SubOfAsync(KeycloakRealm.Username), creator: false, reviewer: true);
        using var listed = await SendAsync(member, HttpMethod.Get, new Uri(PlatformOrigin, "/api/design/applications"));
        Assert.Equal(HttpStatusCode.OK, listed.StatusCode);
        var applications = JsonDocument.Parse(await listed.Content.ReadAsStringAsync())
            .RootElement.GetProperty("applications").EnumerateArray()
            .Where(app => app.GetProperty("slug").GetString() is var slug && (slug == alpha || slug == zulu))
            .ToList();
        Assert.Equal(2, applications.Count);
        Assert.DoesNotContain(applications, app => app.GetProperty("slug").GetString() == "procurement");
        Assert.Equal("Alpha Picker", applications[0].GetProperty("name").GetString());
        Assert.Equal("reviewer", Assert.Single(applications[0].GetProperty("roles").EnumerateArray()).GetString());
        Assert.Equal("Zulu Picker", applications[1].GetProperty("name").GetString());
        Assert.Equal("creator", Assert.Single(applications[1].GetProperty("roles").EnumerateArray()).GetString());

        // Platform Admin sees every Application as admin, also one where they hold a plain
        // Membership (checkpoint 3: the Releases screen hid Rollback from such an Admin).
        await GrantMembershipAsync(admin, alpha, await SubOfAsync(AdminUsername), creator: false, reviewer: false);
        using var all = await SendAsync(admin, HttpMethod.Get, new Uri(PlatformOrigin, "/api/design/applications"));
        Assert.Equal(HttpStatusCode.OK, all.StatusCode);
        var adminApps = JsonDocument.Parse(await all.Content.ReadAsStringAsync())
            .RootElement.GetProperty("applications").EnumerateArray().ToList();
        Assert.True(adminApps.Count >= 4);
        Assert.All(adminApps, app => Assert.Contains("admin",
            app.GetProperty("roles").EnumerateArray().Select(role => role.GetString())));

        // Anonymous callers are refused.
        using var anonymous = fixture.CreateBrowser();
        using var unauthenticated = await anonymous.GetAsync(new Uri(PlatformOrigin, "/api/design/applications"));
        Assert.Equal(HttpStatusCode.Unauthorized, unauthenticated.StatusCode);
    }

    [Fact]
    public async Task Second_stale_save_is_409()
    {
        using var admin = fixture.CreateBrowser();
        await LoginAsync(admin, PlatformOrigin, AdminUsername, AdminPassword);
        var slug = await CreateApplicationAsync(admin);
        var url = DefinitionUrl(PlatformOrigin, slug, "Form", "disclosure.submit");
        var body = new { content = Content, expectedRevision = 0 };
        using var created = await SendAsync(admin, HttpMethod.Put, url, body);
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);
        using var stale = await SendAsync(admin, HttpMethod.Put, url, body);
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        var current = JsonDocument.Parse(await stale.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal(1, current.GetProperty("currentRevision").GetInt32());
    }

    [Fact]
    public async Task Discard_restores_and_audits()
    {
        using var admin = fixture.CreateBrowser();
        await LoginAsync(admin, PlatformOrigin, AdminUsername, AdminPassword);
        var slug = await CreateApplicationAsync(admin);
        var applicationId = await ApplicationIdAsync(slug);
        var url = DefinitionUrl(PlatformOrigin, slug, "Form", "disclosure.submit");

        // A published Version exists; the Creator then edits a Draft on top of it.
        await AdminExecuteAsync(
            """
            INSERT INTO applications.definition_versions
                (application_id, kind, key, version, draft_revision, content, published_by)
            VALUES ($1, 'Form', 'disclosure.submit', 1, 0, '{"display":"form","components":[{"type":"textfield","key":"active"}]}'::jsonb, gen_random_uuid())
            """,
            applicationId);
        using var saved = await SendAsync(admin, HttpMethod.Put, url,
            new { content = """{"display":"form","components":[{"type":"textfield","key":"draft"}]}""", expectedRevision = 0 });
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);

        var marker = await AuditSeqMarkerAsync();
        using var discarded = await SendAsync(admin, HttpMethod.Delete, url);
        Assert.Equal(HttpStatusCode.NoContent, discarded.StatusCode);

        // The Draft is readable again with the active Version's content and a new revision.
        using var restored = await SendAsync(admin, HttpMethod.Get, url);
        Assert.Equal(HttpStatusCode.OK, restored.StatusCode);
        var draft = JsonDocument.Parse(await restored.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal(2, draft.GetProperty("revision").GetInt32());
        Assert.Contains("\"key\":\"active\"", draft.GetProperty("content").GetString());
        Assert.Equal(2, await AdminScalarAsync<int>(
            "SELECT draft_revision FROM applications.definitions WHERE application_id = $1", applicationId));

        // Dispose is discarded is audited with the revision it restored (ADR-0023).
        var discardEvent = Assert.Single(await AuditEventsAfterAsync(marker, "definition.draft_discarded"));
        Assert.Equal(await SubOfAsync(AdminUsername), Guid.Parse(discardEvent.Actor));
        Assert.Equal("Form", discardEvent.Kind);
        Assert.Equal("disclosure.submit", discardEvent.Key);
        Assert.Equal("2", discardEvent.Revision);
    }

    [Fact]
    public async Task Versions_are_insert_only()
    {
        // ADR-0006: a published Definition Version is never changed. egx_applications holds
        // SELECT and INSERT only, so even a module bug cannot rewrite or remove a Version.
        using var admin = fixture.CreateBrowser();
        await LoginAsync(admin, PlatformOrigin, AdminUsername, AdminPassword);
        var slug = await CreateApplicationAsync(admin);
        var applicationId = await ApplicationIdAsync(slug);
        await AdminExecuteAsync(
            """
            INSERT INTO applications.definition_versions
                (application_id, kind, key, version, draft_revision, content, published_by)
            VALUES ($1, 'Form', 'disclosure.submit', 1, 0, '{}'::jsonb, gen_random_uuid())
            """,
            applicationId);

        var connStr = SharedTablesFixture.ConnectionStringFor("applications");
        var update = await Assert.ThrowsAsync<PostgresException>(() =>
            ApplicationScope.RunAsync(connStr, applicationId, null, PartnerScope.Internal, conn => ExecuteAsync(conn,
                "UPDATE applications.definition_versions SET content = '{\"tampered\": true}'::jsonb")));
        Assert.Equal("42501", update.SqlState);
        var delete = await Assert.ThrowsAsync<PostgresException>(() =>
            ApplicationScope.RunAsync(connStr, applicationId, null, PartnerScope.Internal, conn => ExecuteAsync(conn,
                "DELETE FROM applications.definition_versions")));
        Assert.Equal("42501", delete.SqlState);

        // Without an Application scope even the read is denied (RLS fails closed).
        var visible = await ApplicationScope.RunAsync(connStr, null, null, PartnerScope.Internal, conn =>
            ScalarAsync<long>(conn, "SELECT count(*) FROM applications.definition_versions"));
        Assert.Equal(0L, visible);
    }

    [Fact]
    public async Task Draft_round_trips_each_kind()
    {
        using var admin = fixture.CreateBrowser();
        await LoginAsync(admin, PlatformOrigin, AdminUsername, AdminPassword);
        var slug = await CreateApplicationAsync(admin);

        foreach (var kind in Enum.GetValues<DefinitionKind>())
        {
            // A Data Model (#175) and a Report (#401) validate their content on save.
            var content = kind switch
            {
                DefinitionKind.DataModel => """{"fields":[{"name":"amount","type":"number"}]}""",
                DefinitionKind.Report => """{"view":"orders_reader","title":"Round trip","layout":"<Report Width=\"6in\" Name=\"round-trip\" />","parameters":[]}""",
                _ => Content,
            };
            var url = DefinitionUrl(PlatformOrigin, slug, kind.ToString(), $"round.trip.{kind}");
            using var saved = await SendAsync(admin, HttpMethod.Put, url,
                new { content, expectedRevision = 0 });
            Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
            Assert.Equal(1, JsonDocument.Parse(await saved.Content.ReadAsStringAsync())
                .RootElement.GetProperty("revision").GetInt32());

            using var loaded = await SendAsync(admin, HttpMethod.Get, url);
            Assert.Equal(HttpStatusCode.OK, loaded.StatusCode);
            var draft = JsonDocument.Parse(await loaded.Content.ReadAsStringAsync()).RootElement;
            Assert.Equal(kind.ToString(), draft.GetProperty("kind").GetString());
            var loadedContent = draft.GetProperty("content").GetString()!;
            if (kind == DefinitionKind.Report)
                Assert.True(JsonNode.DeepEquals(JsonNode.Parse(content), JsonNode.Parse(loadedContent)));
            else
                Assert.Equal(content, loadedContent);
        }
    }

    [Fact]
    public async Task Get_draft_by_kind_and_key()
    {
        using var admin = fixture.CreateBrowser();
        await LoginAsync(admin, PlatformOrigin, AdminUsername, AdminPassword);
        var slug = await CreateApplicationAsync(admin);
        var url = DefinitionUrl(PlatformOrigin, slug, "Form", "disclosure.submit");
        using var saved = await SendAsync(admin, HttpMethod.Put, url,
            new { content = Content, expectedRevision = 0 });
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);

        using var loaded = await SendAsync(admin, HttpMethod.Get, url);
        Assert.Equal(HttpStatusCode.OK, loaded.StatusCode);
        var draft = JsonDocument.Parse(await loaded.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("Form", draft.GetProperty("kind").GetString());
        Assert.Equal("disclosure.submit", draft.GetProperty("key").GetString());
        Assert.Equal(1, draft.GetProperty("revision").GetInt32());
        Assert.Equal(Content, draft.GetProperty("content").GetString());
        Assert.True(draft.GetProperty("canEdit").GetBoolean());

        using var missing = await SendAsync(admin, HttpMethod.Get,
            DefinitionUrl(PlatformOrigin, slug, "Form", "disclosure.missing"));
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.Equal("no_draft", JsonDocument.Parse(await missing.Content.ReadAsStringAsync())
            .RootElement.GetProperty("error").GetString());
    }

    [Fact]
    public async Task List_drafts_by_kind()
    {
        using var admin = fixture.CreateBrowser();
        await LoginAsync(admin, PlatformOrigin, AdminUsername, AdminPassword);
        var slug = await CreateApplicationAsync(admin);
        var applicationId = await ApplicationIdAsync(slug);

        var form = DefinitionUrl(PlatformOrigin, slug, "Form", "disclosure.submit");
        using var first = await SendAsync(admin, HttpMethod.Put, form,
            new { content = Content, expectedRevision = 0 });
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        var edited = """{"display":"form","components":[{"type":"textfield","key":"name"}]}""";
        using var second = await SendAsync(admin, HttpMethod.Put, form,
            new { content = edited, expectedRevision = 1 });
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        using var page = await SendAsync(admin,
            HttpMethod.Put, DefinitionUrl(PlatformOrigin, slug, "Page", "home"), new { content = Content, expectedRevision = 0 });
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);

        using var forms = await SendAsync(admin, HttpMethod.Get,
            new Uri(PlatformOrigin, $"/api/design/applications/{slug}/definitions?kind=Form"));
        Assert.Equal(HttpStatusCode.OK, forms.StatusCode);
        var listed = JsonDocument.Parse(await forms.Content.ReadAsStringAsync())
            .RootElement.GetProperty("definitions").EnumerateArray().ToList();
        var entry = Assert.Single(listed);
        Assert.Equal("Form", entry.GetProperty("kind").GetString());
        Assert.Equal("disclosure.submit", entry.GetProperty("key").GetString());
        Assert.Equal(2, entry.GetProperty("draftRevision").GetInt32());
        Assert.Equal(JsonValueKind.Null, entry.GetProperty("activeVersion").ValueKind);
        Assert.False(entry.GetProperty("differsFromActive").GetBoolean());

        // A shape the active Version does not match differs from it.
        await AdminExecuteAsync(
            """
            INSERT INTO applications.definition_versions
                (application_id, kind, key, version, draft_revision, content, published_by)
            VALUES ($1, 'Form', 'disclosure.submit', 1, 0, '{}'::jsonb, gen_random_uuid())
            """,
            applicationId);
        using var withVersion = await SendAsync(admin, HttpMethod.Get,
            new Uri(PlatformOrigin, $"/api/design/applications/{slug}/definitions?kind=Form"));
        var versioned = Assert.Single(JsonDocument.Parse(await withVersion.Content.ReadAsStringAsync())
            .RootElement.GetProperty("definitions").EnumerateArray());
        Assert.Equal(1, versioned.GetProperty("activeVersion").GetInt32());
        Assert.True(versioned.GetProperty("differsFromActive").GetBoolean());

        // Without a kind every Draft of the Application is listed.
        using var all = await SendAsync(admin, HttpMethod.Get,
            new Uri(PlatformOrigin, $"/api/design/applications/{slug}/definitions"));
        Assert.Equal(HttpStatusCode.OK, all.StatusCode);
        Assert.Equal(2, JsonDocument.Parse(await all.Content.ReadAsStringAsync())
            .RootElement.GetProperty("definitions").GetArrayLength());

        // The kind is the enum's exact spelling, like the route segment.
        foreach (var unknown in new[] { "Nope", "form" })
        {
            using var invalid = await SendAsync(admin, HttpMethod.Get,
                new Uri(PlatformOrigin, $"/api/design/applications/{slug}/definitions?kind={unknown}"));
            Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
            Assert.Equal("invalid_definition", JsonDocument.Parse(await invalid.Content.ReadAsStringAsync())
                .RootElement.GetProperty("error").GetString());
        }
    }

    [Fact]
    public async Task Draft_save_is_audited()
    {
        using var admin = fixture.CreateBrowser();
        await LoginAsync(admin, PlatformOrigin, AdminUsername, AdminPassword);
        var slug = await CreateApplicationAsync(admin);
        var marker = await AuditSeqMarkerAsync();

        using var saved = await SendAsync(admin, HttpMethod.Put,
            DefinitionUrl(PlatformOrigin, slug, "Workflow", "disclosure.review"),
            new { content = Content, expectedRevision = 0 });
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);

        var savedEvent = Assert.Single(await AuditEventsAfterAsync(marker, "definition.draft_saved"));
        Assert.Equal(await SubOfAsync(AdminUsername), Guid.Parse(savedEvent.Actor));
        Assert.Equal("Workflow", savedEvent.Kind);
        Assert.Equal("disclosure.review", savedEvent.Key);
        Assert.Equal("1", savedEvent.Revision);
    }

    [Fact]
    public async Task Non_creator_save_is_403()
    {
        using var admin = fixture.CreateBrowser();
        await LoginAsync(admin, PlatformOrigin, AdminUsername, AdminPassword);
        var slug = await CreateApplicationAsync(admin);
        var applicationId = await ApplicationIdAsync(slug);

        using var reviewer = fixture.CreateBrowser();
        // #358: the design API is on the platform domain, never the Application host.
        await LoginAsync(reviewer, PlatformOrigin, KeycloakRealm.Username, KeycloakRealm.UserPassword);
        await GrantMembershipAsync(admin, slug, await SubOfAsync(KeycloakRealm.Username),
            creator: false, reviewer: true);
        var url = DefinitionUrl(PlatformOrigin, slug, "Form", "disclosure.submit");

        // A Reviewer may read but never save or discard a Draft (ADR-0015).
        using var denied = await SendAsync(reviewer, HttpMethod.Put, url,
            new { content = Content, expectedRevision = 0 });
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        using var deniedDiscard = await SendAsync(reviewer, HttpMethod.Delete, url);
        Assert.Equal(HttpStatusCode.Forbidden, deniedDiscard.StatusCode);

        // An anonymous caller is challenged before anything is validated.
        using var anonymous = fixture.CreateBrowser();
        using var unauthenticated = await anonymous.PutAsJsonAsync(url,
            new { content = Content, expectedRevision = 0 });
        Assert.Equal(HttpStatusCode.Unauthorized, unauthenticated.StatusCode);

        // A member of nothing is denied on another Application (deny by default).
        var otherSlug = await CreateApplicationAsync(admin);
        using var notMember = await SendAsync(reviewer, HttpMethod.Put,
            DefinitionUrl(PlatformOrigin, otherSlug, "Form", "disclosure.submit"),
            new { content = Content, expectedRevision = 0 });
        Assert.Equal(HttpStatusCode.Forbidden, notMember.StatusCode);

        Assert.Equal(0L, await AdminScalarAsync<long>(
            "SELECT count(*) FROM applications.definitions WHERE application_id = $1", applicationId));
    }

    [Fact]
    public async Task Data_model_errors_are_keyed_by_field()
    {
        using var admin = fixture.CreateBrowser();
        await LoginAsync(admin, PlatformOrigin, AdminUsername, AdminPassword);
        var slug = await CreateApplicationAsync(admin);
        var content =
            """
            {"fields": [
              {"name": "amount", "type": "number"},
              {"name": "reason", "type": "string"},
              {"name": "examinerNotes", "type": "string", "minLength": "10"}
            ]}
            """;

        using var rejected = await SendAsync(admin, HttpMethod.Put,
            DefinitionUrl(PlatformOrigin, slug, "DataModel", "Disclosure"),
            new { content, expectedRevision = 0 });
        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        Assert.Equal("application/problem+json", rejected.Content.Headers.ContentType?.MediaType);
        var problem = JsonDocument.Parse(await rejected.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("One or more validation errors occurred.", problem.GetProperty("title").GetString());
        var message = Assert.Single(problem.GetProperty("errors")
            .GetProperty("fields[2].minLength").EnumerateArray().Select(value => value.GetString()));
        Assert.Equal("""Field "examinerNotes": "minLength" must be a whole number.""", message);

        // A rejected Data Model is never stored as the Draft.
        Assert.Equal(0L, await AdminScalarAsync<long>(
            "SELECT count(*) FROM applications.definitions WHERE application_id = $1",
            await ApplicationIdAsync(slug)));
    }

    [Fact]
    public async Task Business_user_403()
    {
        using var admin = fixture.CreateBrowser();
        await LoginAsync(admin, PlatformOrigin, AdminUsername, AdminPassword);
        var slug = await CreateApplicationAsync(admin);
        var url = DefinitionUrl(PlatformOrigin, slug, "DataModel", "Disclosure");

        // Authenticated, but a Business User is neither Creator nor Reviewer (deny by default).
        using var businessUser = fixture.CreateBrowser();
        await LoginAsync(businessUser, PlatformOrigin,
            KeycloakRealm.Username, KeycloakRealm.UserPassword);
        using var read = await SendAsync(businessUser, HttpMethod.Get, url);
        Assert.Equal(HttpStatusCode.Forbidden, read.StatusCode);
        using var save = await SendAsync(businessUser, HttpMethod.Put, url,
            new { content = """{"fields":[]}""", expectedRevision = 0 });
        Assert.Equal(HttpStatusCode.Forbidden, save.StatusCode);
    }

    [Fact]
    public async Task Invalid_definition_requests_are_400()
    {
        using var admin = fixture.CreateBrowser();
        await LoginAsync(admin, PlatformOrigin, AdminUsername, AdminPassword);
        var slug = await CreateApplicationAsync(admin);

        var invalid = new List<(HttpMethod Method, Uri Url, object? Body)>
        {
            // An unknown kind is not a Definition.
            (HttpMethod.Put, DefinitionUrl(PlatformOrigin, slug, "Nope", "disclosure.submit"),
                new { content = Content, expectedRevision = 0 }),
            (HttpMethod.Delete, DefinitionUrl(PlatformOrigin, slug, "Nope", "disclosure.submit"), null),
            // The key is a stable, dotted identifier; spaces and leading punctuation are not.
            (HttpMethod.Put, DefinitionUrl(PlatformOrigin, slug, "Form", "bad%20key"), new { content = Content, expectedRevision = 0 }),
            (HttpMethod.Put, DefinitionUrl(PlatformOrigin, slug, "Form", ".leading"), new { content = Content, expectedRevision = 0 }),
            // The content must be a JSON object: an array, a scalar or garbage is not a Definition.
            (HttpMethod.Put, DefinitionUrl(PlatformOrigin, slug, "Form", "disclosure.submit"),
                new { content = "[]", expectedRevision = 0 }),
            (HttpMethod.Put, DefinitionUrl(PlatformOrigin, slug, "Form", "disclosure.submit"),
                new { content = "not json", expectedRevision = 0 }),
            // The revision is required and never negative.
            (HttpMethod.Put, DefinitionUrl(PlatformOrigin, slug, "Form", "disclosure.submit"), new { content = Content }),
            (HttpMethod.Put, DefinitionUrl(PlatformOrigin, slug, "Form", "disclosure.submit"),
                new { content = Content, expectedRevision = -1 }),
        };
        foreach (var (method, url, body) in invalid)
        {
            using var response = await SendAsync(admin, method, url, body);
            Assert.True(response.StatusCode == HttpStatusCode.BadRequest, $"{method} {url} gave {(int)response.StatusCode}");
            Assert.Equal("invalid_definition", JsonDocument.Parse(await response.Content.ReadAsStringAsync())
                .RootElement.GetProperty("error").GetString());
        }

        Assert.Equal(0L, await AdminScalarAsync<long>(
            "SELECT count(*) FROM applications.definitions WHERE application_id = $1",
            await ApplicationIdAsync(slug)));
    }

    private sealed record AuditRow(string EventType, string Actor, string? Kind, string? Key, string? Revision);

    private static async Task<List<AuditRow>> AuditEventsAfterAsync(long marker, string eventType)
    {
        await using var conn = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(
            """
            SELECT event_type, actor, details->>'kind', details->>'key', details->>'revision'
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
                reader.IsDBNull(4) ? null : reader.GetString(4)));
        return rows;
    }

    private static Uri DefinitionUrl(Uri origin, string slug, string kind, string key) =>
        new(origin, $"/api/design/applications/{slug}/definitions/{kind}/{key}");

    private static string NewSlug() => "t" + Guid.NewGuid().ToString("N")[..12];

    private async Task<string> CreateApplicationAsync(HttpClient admin)
    {
        var slug = NewSlug();
        using var created = await SendAsync(admin, HttpMethod.Post,
            new Uri(PlatformOrigin, "/api/admin/applications"), new { slug, name = "Definitions Target" });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        return slug;
    }

    private static async Task GrantMembershipAsync(
        HttpClient admin, string slug, Guid userId, bool creator, bool reviewer)
    {
        using var granted = await SendAsync(admin, HttpMethod.Put,
            new Uri(PlatformOrigin, $"/api/admin/applications/{slug}/memberships/{userId}"),
            new { creator, reviewer });
        Assert.Equal(HttpStatusCode.NoContent, granted.StatusCode);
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

    private static async Task<Guid> ApplicationIdAsync(string slug) =>
        await AdminScalarAsync<Guid>("SELECT id FROM applications.applications WHERE slug = $1", slug);

    // The user's stable subject id, as the audit trail recorded it at login.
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

    private static async Task<T> AdminScalarAsync<T>(string sql, params object[] args)
    {
        await using var conn = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        foreach (var arg in args) cmd.Parameters.AddWithValue(arg);
        return (T)(await cmd.ExecuteScalarAsync())!;
    }

    private static async Task AdminExecuteAsync(string sql, params object[] args)
    {
        await using var conn = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        foreach (var arg in args) cmd.Parameters.AddWithValue(arg);
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task<int> ExecuteAsync(NpgsqlConnection conn, string sql)
    {
        await using var cmd = new NpgsqlCommand(sql, conn);
        return await cmd.ExecuteNonQueryAsync();
    }

    private static async Task<T> ScalarAsync<T>(NpgsqlConnection conn, string sql)
    {
        await using var cmd = new NpgsqlCommand(sql, conn);
        return (T)(await cmd.ExecuteScalarAsync())!;
    }
}
