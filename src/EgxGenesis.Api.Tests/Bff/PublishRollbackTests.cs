using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using EgxGenesis.Api;
using EgxGenesis.Api.Tests.Workflows;
using Microsoft.AspNetCore.TestHost;
using EgxGenesis.Modules.Access;
using EgxGenesis.Modules.Applications;
using EgxGenesis.Modules.Records;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace EgxGenesis.Api.Tests.Bff;

/// <summary>
/// Issue #61 (ADR-0006, ADR-0015, ADR-0045): Creators save Drafts, Reviewers and Admins
/// Publish immutable Releases and roll them back; Publish refreshes every host and reports
/// success only when all confirm, while a host that missed it reloads on start-up or at the
/// next safety-net pass. Publish and Rollback are audited.
/// In the Postgres collection because releases, memberships and audit rows are shared tables.
/// </summary>
[Collection("Postgres")]
public sealed class PublishRollbackTests(BffLoginFixture fixture) : IClassFixture<BffLoginFixture>
{
    private static readonly Uri PlatformOrigin = new($"https://{BffLoginFixture.PlatformDomain}");
    private const string AdminUsername = "sara.adel";
    private const string AdminPassword = "sara-dev-only";

    [Fact]
    public async Task Creator_saves_a_draft_but_cannot_publish()
    {
        using var admin = fixture.CreateBrowser();
        await LoginAsync(admin, PlatformOrigin, AdminUsername, AdminPassword);
        var slug = await CreateApplicationAsync(admin);
        var applicationId = await ApplicationIdAsync(slug);

        using var creator = fixture.CreateBrowser();
        await LoginAsync(creator, BffLoginFixture.PlatformOrigin, KeycloakRealm.Username, KeycloakRealm.UserPassword);
        var creatorSub = await SubOfAsync(KeycloakRealm.Username);
        await GrantMembershipAsync(admin, slug, creatorSub, creator: true, reviewer: false);

        // The Creator saves a Draft (ADR-0015).
        var v1 = FormSchema("v1");
        using var saved = await SendAsync(creator, HttpMethod.Put, DesignUrl(BffLoginFixture.PlatformOrigin, slug, "draft"),
            new { content = v1 });
        Assert.Equal(HttpStatusCode.NoContent, saved.StatusCode);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(v1), JsonNode.Parse(await AdminScalarAsync<string>(
            "SELECT draft_content::text FROM applications.definitions WHERE application_id = $1 AND kind = 'Form' AND key = 'main'",
            applicationId))));

        // ...but cannot Publish: 403, and no Release exists.
        using var denied = await SendAsync(creator, HttpMethod.Post,
            DesignUrl(BffLoginFixture.PlatformOrigin, slug, "publish"));
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        Assert.Equal(0L, await AdminScalarAsync<long>(
            "SELECT count(*) FROM applications.releases WHERE application_id = $1", applicationId));

        // Anonymous callers get 401 before anything is validated or written.
        using var anonymous = fixture.CreateBrowser();
        using var unauthenticated = await anonymous.PutAsJsonAsync(
            DesignUrl(BffLoginFixture.PlatformOrigin, slug, "draft"), new { content = "x" });
        Assert.Equal(HttpStatusCode.Unauthorized, unauthenticated.StatusCode);

        // A member of nothing is denied on another Application (deny by default).
        var otherSlug = await CreateApplicationAsync(admin);
        using var notMember = await SendAsync(creator, HttpMethod.Put,
            DesignUrl(BffLoginFixture.PlatformOrigin, otherSlug, "draft"), new { content = "x" });
        Assert.Equal(HttpStatusCode.Forbidden, notMember.StatusCode);
    }

    [Fact]
    public async Task One_invalid_definition_activates_nothing()
    {
        using var admin = fixture.CreateBrowser();
        await LoginAsync(admin, PlatformOrigin, AdminUsername, AdminPassword);
        var slug = await CreateApplicationAsync(admin);
        var applicationId = await ApplicationIdAsync(slug);
        var apps = fixture.Factory.Services.GetRequiredService<IApplications>();
        var actor = await SubOfAsync(AdminUsername);
        await apps.SaveDraftAsync(applicationId, actor, DefinitionKind.DataModel, "Good",
            """{"fields":[{"name":"name","type":"string"}]}""", 0);
        await apps.SaveDraftAsync(applicationId, actor, DefinitionKind.Form, "good", FormSchema("good"), 0);
        await apps.SaveDraftAsync(applicationId, actor, DefinitionKind.Form, "bad",
            """{"components":[{"type":"textfield","key":"name","logic":[{"==":[1,1]}]}]}""", 0);

        var marker = await AuditSeqMarkerAsync();
        using var published = await SendAsync(admin, HttpMethod.Post, DesignUrl(PlatformOrigin, slug, "publish"));
        Assert.Equal(HttpStatusCode.BadRequest, published.StatusCode);
        var body = JsonDocument.Parse(await published.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("invalid_form", body.GetProperty("error").GetString());
        Assert.Equal("Form", body.GetProperty("kind").GetString());
        Assert.Equal("bad", body.GetProperty("key").GetString());
        Assert.Contains(body.GetProperty("errors").EnumerateArray().Select(error => error.GetString()!),
            error => error.Contains("logic"));
        Assert.Null(await apps.GetActiveReleaseNoAsync(applicationId));
        Assert.Equal(0L, await AdminScalarAsync<long>(
            "SELECT count(*) FROM applications.definition_versions WHERE application_id = $1", applicationId));
        Assert.Empty(await AuditEventsAfterAsync(marker, "release.published"));
    }

    [Fact]
    public async Task Removal_is_rejected()
    {
        using var admin = fixture.CreateBrowser();
        await LoginAsync(admin, PlatformOrigin, AdminUsername, AdminPassword);
        var slug = await CreateApplicationAsync(admin);
        var applicationId = await ApplicationIdAsync(slug);
        var applications = fixture.Factory.Services.GetRequiredService<IApplications>();
        var actor = Guid.NewGuid();
        const string v1 = """{"fields":[{"name":"amount","type":"number","required":true}]}""";
        await applications.SaveDraftAsync(applicationId, actor, DefinitionKind.DataModel, "Disclosure", v1, 0);
        Assert.Equal(1, await PublishAsync(applications, applicationId));
        await applications.SaveDraftAsync(applicationId, actor, DefinitionKind.DataModel, "Disclosure", """{"fields":[]}""", 1);
        using var rejected = await SendAsync(admin, HttpMethod.Post, DesignUrl(PlatformOrigin, slug, "publish"));
        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        Assert.Contains("amount", await rejected.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Nothing_activated_on_reject()
    {
        using var admin = fixture.CreateBrowser();
        await LoginAsync(admin, PlatformOrigin, AdminUsername, AdminPassword);
        var slug = await CreateApplicationAsync(admin);
        var applicationId = await ApplicationIdAsync(slug);
        var applications = fixture.Factory.Services.GetRequiredService<IApplications>();
        var actor = Guid.NewGuid();
        await applications.SaveDraftAsync(applicationId, actor, DefinitionKind.DataModel, "Disclosure",
            """{"fields":[{"name":"amount","type":"number","required":true}]}""", 0);
        Assert.Equal(1, await PublishAsync(applications, applicationId));
        var versions = await AdminScalarAsync<long>(
            "SELECT count(*) FROM records.data_model_versions WHERE application_id = $1", applicationId);
        await applications.SaveDraftAsync(applicationId, actor, DefinitionKind.DataModel, "Disclosure",
            """{"fields":[]}""", 1);
        using var rejected = await SendAsync(admin, HttpMethod.Post, DesignUrl(PlatformOrigin, slug, "publish"));
        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        var body = JsonDocument.Parse(await rejected.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("invalid_data_model_change", body.GetProperty("error").GetString());
        var error = Assert.Single(body.GetProperty("errors").EnumerateArray());
        Assert.Equal("amount", error.GetProperty("field").GetString());
        Assert.Equal("removed", error.GetProperty("rule").GetString());
        Assert.Equal(1, await ActiveReleaseAsync(applicationId));
        Assert.Equal(versions, await AdminScalarAsync<long>(
            "SELECT count(*) FROM records.data_model_versions WHERE application_id = $1", applicationId));
    }

    [Fact]
    public async Task Publish_pins_model()
    {
        using var admin = fixture.CreateBrowser();
        await LoginAsync(admin, PlatformOrigin, AdminUsername, AdminPassword);
        var slug = await CreateApplicationAsync(admin);
        var applicationId = await ApplicationIdAsync(slug);
        var adminSub = await SubOfAsync(AdminUsername);
        var apps = fixture.Factory.Services.GetRequiredService<IApplications>();

        await apps.SaveDraftAsync(applicationId, adminSub, DefinitionKind.DataModel, "Disclosure",
            """{"fields":[{"name":"amount","type":"number","required":true}]}""", 0);
        var marker = await AuditSeqMarkerAsync();
        using var first = await SendAsync(admin, HttpMethod.Post, DesignUrl(PlatformOrigin, slug, "publish"));
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);

        Assert.Equal(1L, await AdminScalarAsync<long>(
            "SELECT count(*) FROM records.data_model_versions WHERE application_id = $1 AND entity = 'Disclosure' AND version = 1",
            applicationId));
        Assert.Equal(1L, await AdminScalarAsync<long>(
            "SELECT count(*) FROM applications.definition_versions WHERE application_id = $1 AND kind = 'DataModel' AND key = 'Disclosure' AND version = 1",
            applicationId));
        var audit = Assert.Single(await AuditEventsAfterAsync(marker, "release.published"));
        Assert.Equal(adminSub.ToString(), audit.Actor);
        Assert.Equal(AdminUsername, audit.Username);
        Assert.Equal(applicationId.ToString(), audit.Application);
        Assert.Equal(slug, audit.ApplicationSlug);
        Assert.Equal("1", audit.Release);

        // A newer Data Model Draft goes live only through Publish and pins its own Version.
        var v1Model = await apps.GetActiveDefinitionAsync(applicationId, DefinitionKind.DataModel, "Disclosure");
        Assert.Equal(1, v1Model!.Version);
        await apps.SaveDraftAsync(applicationId, adminSub, DefinitionKind.DataModel, "Disclosure",
            """{"fields":[{"name":"amount","type":"number","required":true},{"name":"reason","type":"string"}]}""", 1);
        Assert.Equal(1, (await apps.GetActiveDefinitionAsync(applicationId, DefinitionKind.DataModel, "Disclosure"))!.Version);

        using var second = await SendAsync(admin, HttpMethod.Post, DesignUrl(PlatformOrigin, slug, "publish"));
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        Assert.Equal(2, (await apps.GetActiveDefinitionAsync(applicationId, DefinitionKind.DataModel, "Disclosure"))!.Version);

        // Rollback groundwork: re-activating Release 1 resolves Data Model Version 1 again.
        Assert.True(await apps.RollbackAsync(applicationId, 1));
        Assert.Equal(1, (await apps.GetActiveDefinitionAsync(applicationId, DefinitionKind.DataModel, "Disclosure"))!.Version);
    }

    // Issue #174: RolePermissions are Definitions, published with the Release and restored
    // by Rollback; grants are left alone.
    [Fact]
    public async Task Permissions_rollback_restores()
    {
        using var admin = fixture.CreateBrowser();
        await LoginAsync(admin, PlatformOrigin, AdminUsername, AdminPassword);
        var slug = await CreateApplicationAsync(admin);
        var applicationId = await ApplicationIdAsync(slug);
        var adminSub = await SubOfAsync(AdminUsername);
        var apps = fixture.Factory.Services.GetRequiredService<IApplications>();

        await apps.SaveDraftAsync(applicationId, adminSub, DefinitionKind.DataModel, "Disclosure",
            """
            {"fields":[{"name":"amount","type":"number"},{"name":"examinerNotes","type":"string"}]}
            """, 0);
        await apps.SaveDraftAsync(applicationId, adminSub, DefinitionKind.RolePermissions, "examiner",
            """{"permissions":[{"action":"read","entity":"Disclosure"}]}""", 0);
        using var first = await SendAsync(admin, HttpMethod.Post, DesignUrl(PlatformOrigin, slug, "publish"));
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal("read:Disclosure:", await PermissionAsync(applicationId, "examiner"));

        // A grant survives the next Release and the Rollback.
        var access = fixture.Factory.Services.GetRequiredService<IAccess>();
        var examiner = Guid.NewGuid();
        await access.GrantRoleToUserAsync(applicationId, "examiner", examiner);

        await apps.SaveDraftAsync(applicationId, adminSub, DefinitionKind.RolePermissions, "examiner",
            """{"permissions":[{"action":"read","entity":"Disclosure","field":"examinerNotes"}]}""", 1);
        using var second = await SendAsync(admin, HttpMethod.Post, DesignUrl(PlatformOrigin, slug, "publish"));
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        Assert.Equal("read:Disclosure:examinerNotes", await PermissionAsync(applicationId, "examiner"));

        // Rollback re-materialises Release 1's RolePermissions.
        Assert.True(await apps.RollbackAsync(applicationId, 1));
        Assert.Equal("read:Disclosure:", await PermissionAsync(applicationId, "examiner"));
        Assert.Equal(1L, await AdminScalarAsync<long>(
            "SELECT count(*) FROM access.role_grants WHERE application_id = $1 AND role_name = 'examiner' AND grantee = $2",
            applicationId, examiner.ToString()));
    }

    // #212: Rollback re-points the active Release, so every kind moves together: the Data
    // Model, Form and RolePermissions the earlier Release pinned are the active Versions
    // again, and nothing was deleted.
    [Fact]
    public async Task Rollback_restores_model_and_permissions()
    {
        using var admin = fixture.CreateBrowser();
        await LoginAsync(admin, PlatformOrigin, AdminUsername, AdminPassword);
        var slug = await CreateApplicationAsync(admin);
        var applicationId = await ApplicationIdAsync(slug);
        var actor = await SubOfAsync(AdminUsername);
        var applications = fixture.Factory.Services.GetRequiredService<IApplications>();
        await PublishKindsAsync(applications, applicationId, actor, revision: 0, marker: "v1");
        await PublishKindsAsync(applications, applicationId, actor, revision: 1, marker: "v2");

        Assert.True(await applications.RollbackAsync(applicationId, 1));
        var active = await applications.GetActiveDefinitionsAsync(applicationId);
        Assert.Equal(new[] { "DataModel/customer@1", "Form/customer@1", "RolePermissions/sales@1" },
            active.Select(definition => $"{definition.Kind}/{definition.Key}@{definition.Version}"));
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(FormSchema("v1")),
            JsonNode.Parse(active.Single(definition => definition.Kind == DefinitionKind.Form).Content)));
        Assert.Equal(2L, await AdminScalarAsync<long>(
            "SELECT count(*) FROM applications.releases WHERE application_id = $1", applicationId));
    }

    // #212: the read the diff screen makes resolves the target Release's pinned Version, not
    // the newest Version or the Draft, and a Definition the Release does not pin is absent.
    [Fact]
    public async Task Rollback_target_resolves()
    {
        using var admin = fixture.CreateBrowser();
        await LoginAsync(admin, PlatformOrigin, AdminUsername, AdminPassword);
        var slug = await CreateApplicationAsync(admin);
        var applicationId = await ApplicationIdAsync(slug);
        var actor = await SubOfAsync(AdminUsername);
        var applications = fixture.Factory.Services.GetRequiredService<IApplications>();

        // Release 1 pins the Form alone.
        await applications.SaveDraftAsync(applicationId, actor, DefinitionKind.Form, "main", FormSchema("v1"), 0);
        Assert.Equal(1, await PublishAsync(applications, applicationId));

        // Release 2 adds a Data Model and edits the Form; a newer Draft follows both.
        await applications.SaveDraftAsync(applicationId, actor, DefinitionKind.Form, "main", FormSchema("v2"), 1);
        await applications.SaveDraftAsync(applicationId, actor, DefinitionKind.DataModel, "customer",
            """{"fields":[{"name":"name","type":"string"}]}""", 0);
        Assert.Equal(2, await PublishAsync(applications, applicationId));
        await applications.SaveDraftAsync(applicationId, actor, DefinitionKind.Form, "main", FormSchema("v3"), 2);

        Assert.True(await applications.RollbackAsync(applicationId, 1));

        var form = await applications.GetActiveDefinitionAsync(applicationId, DefinitionKind.Form, "main");
        Assert.Equal(1, form!.Version);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(FormSchema("v1")), JsonNode.Parse(form.Content)));
        Assert.Null(await applications.GetActiveDefinitionAsync(applicationId, DefinitionKind.DataModel, "customer"));
    }

    [Fact]
    public async Task Old_version_resolves()
    {
        using var admin = fixture.CreateBrowser();
        await LoginAsync(admin, PlatformOrigin, AdminUsername, AdminPassword);
        var slug = await CreateApplicationAsync(admin);
        var applicationId = await ApplicationIdAsync(slug);
        var adminSub = await SubOfAsync(AdminUsername);
        var apps = fixture.Factory.Services.GetRequiredService<IApplications>();

        await apps.SaveDraftAsync(applicationId, adminSub, DefinitionKind.Form, "main", FormSchema("v1"), 0);
        using var first = await SendAsync(admin, HttpMethod.Post, DesignUrl(PlatformOrigin, slug, "publish"));
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);

        await apps.SaveDraftAsync(applicationId, adminSub, DefinitionKind.Form, "main", FormSchema("v2"), 1);
        using var second = await SendAsync(admin, HttpMethod.Post, DesignUrl(PlatformOrigin, slug, "publish"));
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);

        var active = await apps.GetActiveDefinitionAsync(applicationId, DefinitionKind.Form, "main");
        Assert.Equal(2, active!.Version);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(FormSchema("v2")), JsonNode.Parse(active.Content)));

        var old = await apps.GetReleaseDefinitionAsync(applicationId, 1, DefinitionKind.Form, "main");
        Assert.Equal(1, old!.Version);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(FormSchema("v1")), JsonNode.Parse(old.Content)));
        Assert.Equal(2L, await AdminScalarAsync<long>(
            "SELECT count(*) FROM applications.definition_versions WHERE application_id = $1 AND kind = 'Form' AND key = 'main'",
            applicationId));
    }

    [Fact]
    public async Task Duplicate_release_number_is_409()
    {
        using var admin = fixture.CreateBrowser();
        await LoginAsync(admin, PlatformOrigin, AdminUsername, AdminPassword);
        var slug = await CreateApplicationAsync(admin);
        var applicationId = await ApplicationIdAsync(slug);
        var adminSub = await SubOfAsync(AdminUsername);
        var apps = fixture.Factory.Services.GetRequiredService<IApplications>();
        await apps.SaveDraftAsync(applicationId, adminSub, DefinitionKind.Form, "main", FormSchema("v1"), 0);

        // An uncommitted Release 1 on a separate connection holds the unique index without
        // holding the registry row lock, so Publish computes 1 and hits 23505 when it commits.
        await using var blocker = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await blocker.OpenAsync();
        await using var blockerTx = await blocker.BeginTransactionAsync();
        await using (var insert = new NpgsqlCommand(
            """
            INSERT INTO applications.releases (application_id, release_no, manifest, published_by)
            VALUES ($1, 1, '{"schemaVersion":2,"definitions":[],"workflows":[]}'::jsonb, $2)
            """, blocker, blockerTx))
        {
            insert.Parameters.AddWithValue(applicationId);
            insert.Parameters.AddWithValue(adminSub);
            await insert.ExecuteNonQueryAsync();
        }

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var publishTask = SendAsync(admin, HttpMethod.Post, DesignUrl(PlatformOrigin, slug, "publish"), null, cts.Token);
        await Eventually.WaitAsync(async () => await AdminScalarAsync<long>(
            "SELECT count(*) FROM pg_locks WHERE locktype = 'transactionid' AND NOT granted") > 0,
            "Publish to wait on the uncommitted Release number");
        await blockerTx.CommitAsync(cts.Token);

        using var published = await publishTask;
        Assert.Equal(HttpStatusCode.Conflict, published.StatusCode);
        Assert.Equal("duplicate_release_number",
            JsonDocument.Parse(await published.Content.ReadAsStringAsync()).RootElement.GetProperty("error").GetString());
    }

    [Fact]
    public async Task Reviewer_publishes_and_the_release_is_immutable()
    {
        using var admin = fixture.CreateBrowser();
        await LoginAsync(admin, PlatformOrigin, AdminUsername, AdminPassword);
        var slug = await CreateApplicationAsync(admin);
        var applicationId = await ApplicationIdAsync(slug);

        using var reviewer = fixture.CreateBrowser();
        await LoginAsync(reviewer, BffLoginFixture.PlatformOrigin, KeycloakRealm.Username, KeycloakRealm.UserPassword);
        var reviewerSub = await SubOfAsync(KeycloakRealm.Username);
        await GrantMembershipAsync(admin, slug, reviewerSub, creator: false, reviewer: true);

        // No Draft yet: Publish conflicts instead of releasing nothing.
        using var noDraft = await SendAsync(reviewer, HttpMethod.Post,
            DesignUrl(BffLoginFixture.PlatformOrigin, slug, "publish"));
        Assert.Equal(HttpStatusCode.Conflict, noDraft.StatusCode);

        var v1 = FormSchema("v1");
        using var draft = await SendAsync(admin, HttpMethod.Put, DesignUrl(PlatformOrigin, slug, "draft"),
            new { content = v1 });
        Assert.Equal(HttpStatusCode.NoContent, draft.StatusCode);

        var marker = await AuditSeqMarkerAsync();
        using var published = await SendAsync(reviewer, HttpMethod.Post,
            DesignUrl(BffLoginFixture.PlatformOrigin, slug, "publish"));
        Assert.Equal(HttpStatusCode.OK, published.StatusCode);
        Assert.Equal(1, JsonDocument.Parse(await published.Content.ReadAsStringAsync())
            .RootElement.GetProperty("release").GetInt32());

        // The Release pins the Draft's content and is active; the publish is audited (ADR-0023).
        var release = await ReleaseAsync(applicationId, 1);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(v1), JsonNode.Parse(release.Content)));
        Assert.Equal(reviewerSub, release.PublishedBy);
        Assert.Equal(1, await ActiveReleaseAsync(applicationId));
        var publishedEvent = Assert.Single(await AuditEventsAfterAsync(marker, "release.published"));
        Assert.Equal(reviewerSub.ToString(), publishedEvent.Actor);
        Assert.Equal(KeycloakRealm.Username, publishedEvent.Username);
        Assert.Equal(slug, publishedEvent.ApplicationSlug);
        Assert.Equal("1", publishedEvent.Release);

        // A newer Release never rewrites an older one (ADR-0006); the grant-level proof that
        // no UPDATE/DELETE can touch a Release lives in SharedTableIsolationTests.
        var v2 = FormSchema("v2");
        using var draft2 = await SendAsync(admin, HttpMethod.Put, DesignUrl(PlatformOrigin, slug, "draft"),
            new { content = v2 });
        Assert.Equal(HttpStatusCode.NoContent, draft2.StatusCode);
        using var published2 = await SendAsync(reviewer, HttpMethod.Post,
            DesignUrl(BffLoginFixture.PlatformOrigin, slug, "publish"));
        Assert.Equal(HttpStatusCode.OK, published2.StatusCode);

        Assert.Equal(2, await ActiveReleaseAsync(applicationId));
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(v1), JsonNode.Parse((await ReleaseAsync(applicationId, 1)).Content)));
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(v2), JsonNode.Parse((await ReleaseAsync(applicationId, 2)).Content)));
    }

    [Fact]
    public async Task Publish_confirms_this_host_and_a_host_that_missed_it_reloads_on_start_up()
    {
        using var admin = fixture.CreateBrowser();
        await LoginAsync(admin, PlatformOrigin, AdminUsername, AdminPassword);
        var slug = await CreateApplicationAsync(admin);
        var applicationId = await ApplicationIdAsync(slug);

        using var draft = await SendAsync(admin, HttpMethod.Put, DesignUrl(PlatformOrigin, slug, "draft"),
            new { content = FormSchema("v1") });
        Assert.Equal(HttpStatusCode.NoContent, draft.StatusCode);
        using var published = await SendAsync(admin, HttpMethod.Post, DesignUrl(PlatformOrigin, slug, "publish"));
        Assert.Equal(HttpStatusCode.OK, published.StatusCode); // no peers configured: all zero confirm

        // This host confirmed the refresh (ADR-0045).
        Assert.Equal(1, CacheOf(fixture.Factory).Get(applicationId));

        // A host that was down for the publish reloads the active Release on start-up.
        await using var downHost = fixture.CreateHost();
        Assert.Equal(1, CacheOf(downHost).Get(applicationId));

        // The 30-second safety net: a Release activated elsewhere is picked up by the next
        // pass (here triggered directly; the timer wiring is the framework's).
        var applications = fixture.Factory.Services.GetRequiredService<IApplications>();
        await applications.SaveDraftAsync(applicationId, Guid.NewGuid(), DefinitionKind.Form, "main", FormSchema("v2"), 1);
        Assert.Equal(2, await PublishAsync(applications, applicationId));
        Assert.Equal(1, CacheOf(downHost).Get(applicationId)); // not yet
        await downHost.Services.GetRequiredService<ActiveReleaseSync>().SyncOnceAsync(default);
        Assert.Equal(2, CacheOf(downHost).Get(applicationId));
    }

    [Fact]
    public async Task Publish_refreshes_Elsa_on_both_hosts_before_confirming()
    {
        await using var cluster = new TwoHostElsaCluster(ModuleSchemaFixture.ConnectionStringFor("applications"), realm: fixture.Realm);
        await cluster.StartAsync();

        const string definition = nameof(P3WaitingWorkflow);
        var workers = new[] { cluster.HostA, cluster.HostB };
        var original = (await workers[0].RunAsync("start", definition))!;
        var originalVersion = await cluster.InstanceVersionAsync(original);
        foreach (var worker in workers)
        {
            Assert.Equal("P3 waiting", await worker.RunAsync("store-name", definition));
            await AssertVersionAsync(worker, originalVersion);
        }

        await using var peer = fixture.CreateHost(new Dictionary<string, string?>
        {
            ["Platform:WorkerUrl"] = workers[1].Address.ToString(),
        });
        var peerUrl = new Uri("http://peer.test");
        await using var host = fixture.CreateHost(new Dictionary<string, string?>
        {
            ["Platform:WorkerUrl"] = workers[0].Address.ToString(),
            ["Platform:Hosts"] = peerUrl.ToString(),
        }).WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.AddHttpClient(nameof(ReleaseRefreshClient)).ConfigurePrimaryHttpMessageHandler(
                () => new PeerTransport(peerUrl, peer.Server.CreateHandler()))));

        using var admin = fixture.CreateBrowser(host);
        await LoginAsync(admin, PlatformOrigin, AdminUsername, AdminPassword);
        var slug = await CreateApplicationAsync(admin);
        using var draft = await SendAsync(admin, HttpMethod.Put, DesignUrl(PlatformOrigin, slug, "draft"),
            new { content = FormSchema("Updated Workflow") });
        Assert.Equal(HttpStatusCode.NoContent, draft.StatusCode);

        var releasedVersion = await cluster.PublishNewVersionAsync(definition);
        using var published = await SendAsync(admin, HttpMethod.Post, DesignUrl(PlatformOrigin, slug, "publish"));
        Assert.Equal(HttpStatusCode.OK, published.StatusCode);
        foreach (var worker in workers)
        {
            Assert.Equal("P3 released v2", await worker.RunAsync("store-name", definition));
            await AssertVersionAsync(worker, releasedVersion);
        }

        var bookmark = (await workers[1].RunAsync("bookmark", original))!;
        await workers[1].RunAsync("resume", original, bookmark);
        Assert.Equal(originalVersion, await cluster.InstanceVersionAsync(original));
        Assert.Equal(TwoHostElsaWorker.WaitActivity, Assert.Single(await cluster.ActivitiesAsync(original)).Activity);

        var newInstance = (await workers[1].RunAsync("start", definition))!;
        var newBookmark = (await workers[1].RunAsync("bookmark", newInstance))!;
        await workers[1].RunAsync("resume", newInstance, newBookmark);
        Assert.Equal(TwoHostElsaWorker.UpdatedWaitActivity, Assert.Single(await cluster.ActivitiesAsync(newInstance)).Activity);

        // The peer API is still reachable after its worker stops. It must not acknowledge Publish.
        await cluster.StopHostBAsync();
        using var unconfirmed = await SendAsync(admin, HttpMethod.Post, DesignUrl(PlatformOrigin, slug, "publish"));
        Assert.Equal(HttpStatusCode.BadGateway, unconfirmed.StatusCode);
        var failure = JsonDocument.Parse(await unconfirmed.Content.ReadAsStringAsync()).RootElement;
        Assert.Contains("peer.test", Assert.Single(failure.GetProperty("hosts").EnumerateArray()).GetString());
        Assert.Equal(2, await ActiveReleaseAsync(await ApplicationIdAsync(slug)));

        async Task AssertVersionAsync(ClusterHost worker, string version)
        {
            var instance = (await worker.RunAsync("start", definition))!;
            Assert.Equal(version, await cluster.InstanceVersionAsync(instance));
        }
    }

    // #212: a running instance keeps its Workflow Version across a Rollback; only new work
    // follows the re-activated Release (ADR-0006, #178 pins each start's Release).
    [Fact]
    public async Task Instance_keeps_release()
    {
        await using var cluster = new TwoHostElsaCluster(ModuleSchemaFixture.ConnectionStringFor("applications"), realm: fixture.Realm);
        await cluster.StartAsync();
        await using var host = fixture.CreateHost(new Dictionary<string, string?>
        {
            ["Platform:WorkerUrl"] = cluster.HostA.Address.ToString(),
        });

        using var admin = fixture.CreateBrowser(host);
        await LoginAsync(admin, PlatformOrigin, AdminUsername, AdminPassword);
        var slug = await CreateApplicationAsync(admin);

        // Release 1 is active; the instance starts on the Worker's current Version.
        using var drafted = await SendAsync(admin, HttpMethod.Put, DesignUrl(PlatformOrigin, slug, "draft"),
            new { content = FormSchema("v1") });
        Assert.Equal(HttpStatusCode.NoContent, drafted.StatusCode);
        using var released = await SendAsync(admin, HttpMethod.Post, DesignUrl(PlatformOrigin, slug, "publish"));
        Assert.Equal(HttpStatusCode.OK, released.StatusCode);

        const string definition = nameof(P3WaitingWorkflow);
        var instance = (await cluster.HostA.RunAsync("start", definition))!;
        var originalVersion = await cluster.InstanceVersionAsync(instance);

        // Release 2 loads the newer Workflow Version on the Worker.
        using var secondDraft = await SendAsync(admin, HttpMethod.Put, DesignUrl(PlatformOrigin, slug, "draft"),
            new { content = FormSchema("v2") });
        Assert.Equal(HttpStatusCode.NoContent, secondDraft.StatusCode);
        var newerVersion = await cluster.PublishNewVersionAsync(definition);
        using var second = await SendAsync(admin, HttpMethod.Post, DesignUrl(PlatformOrigin, slug, "publish"));
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        Assert.Equal("P3 released v2", await cluster.HostA.RunAsync("store-name", definition));

        using var rolledBack = await SendAsync(admin, HttpMethod.Post,
            DesignUrl(PlatformOrigin, slug, "rollback"), new { releaseNo = 1, reason = "instance kept its Version" });
        Assert.Equal(HttpStatusCode.OK, rolledBack.StatusCode);

        // The resumed instance keeps its own Version; the newer one is available to new work.
        var bookmark = (await cluster.HostA.RunAsync("bookmark", instance))!;
        await cluster.HostA.RunAsync("resume", instance, bookmark);
        Assert.Equal(originalVersion, await cluster.InstanceVersionAsync(instance));
        Assert.NotEqual(newerVersion, originalVersion);
        Assert.Equal(TwoHostElsaWorker.WaitActivity,
            Assert.Single(await cluster.ActivitiesAsync(instance)).Activity);
    }

    [Fact]
    public async Task Workers_that_miss_the_push_reload_after_the_active_Release_changes()
    {
        var applications = fixture.Factory.Services.GetRequiredService<IApplications>();
        var application = (await applications.CreateAsync(NewSlug(), "Workflow Release"))!;
        var actor = Guid.NewGuid();
        await applications.SaveDraftAsync(application.Id, actor, DefinitionKind.Form, "main", FormSchema("v1"), 0);
        Assert.Equal(1, await PublishAsync(applications, application.Id));

        await using var cluster = new TwoHostElsaCluster(ModuleSchemaFixture.ConnectionStringFor("applications"), realm: fixture.Realm);
        await cluster.StartAsync();
        const string definition = nameof(P3WaitingWorkflow);

        var hosts = new[] { cluster.HostA, cluster.HostB };
        foreach (var host in hosts)
            Assert.Equal("P3 waiting", await host.RunAsync("store-name", definition));

        var version = await cluster.PublishNewVersionAsync(definition);
        await applications.SaveDraftAsync(application.Id, actor, DefinitionKind.Form, "main", FormSchema("v2"), 1);
        Assert.Equal(2, await PublishAsync(applications, application.Id));

        foreach (var host in hosts)
        {
            await Eventually.WaitAsync(async () => await host.RunAsync("store-name", definition) == "P3 released v2",
                "the worker's Release safety net to reload Elsa");
            var instance = (await host.RunAsync("start", definition))!;
            Assert.Equal(version, await cluster.InstanceVersionAsync(instance));
        }
    }

    private sealed class PeerTransport(Uri peer, HttpMessageHandler server) : DelegatingHandler(new SocketsHttpHandler())
    {
        private readonly HttpMessageInvoker inMemoryApi = new(server);

        /// <summary>False makes the peer refuse every call, the way a host that is down does.</summary>
        public bool Open { get; set; } = true;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (!Open)
                throw new HttpRequestException("connection refused");
            return request.RequestUri!.Host == peer.Host
                ? inMemoryApi.SendAsync(request, cancellationToken)
                : base.SendAsync(request, cancellationToken);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                inMemoryApi.Dispose();
            base.Dispose(disposing);
        }
    }

    [Fact]
    public async Task Publish_reports_failure_when_a_peer_cannot_confirm_but_the_release_stays_active()
    {
        // A peer that is down (nothing listens on 127.0.0.1:9): Publish must not report
        // success (ADR-0045), yet the Release is active and this host has confirmed — the
        // peer catches up on start-up or at the next safety-net pass.
        await using var host = fixture.CreateHost(new Dictionary<string, string?>
        {
            ["Platform:Hosts"] = "http://127.0.0.1:9",
        });
        using var admin = fixture.CreateBrowser(host);
        await LoginAsync(admin, PlatformOrigin, AdminUsername, AdminPassword);
        var slug = await CreateApplicationAsync(admin);
        var applicationId = await ApplicationIdAsync(slug);

        using var draft = await SendAsync(admin, HttpMethod.Put, DesignUrl(PlatformOrigin, slug, "draft"),
            new { content = FormSchema("v1") });
        Assert.Equal(HttpStatusCode.NoContent, draft.StatusCode);
        using var published = await SendAsync(admin, HttpMethod.Post, DesignUrl(PlatformOrigin, slug, "publish"));
        Assert.Equal(HttpStatusCode.BadGateway, published.StatusCode);
        var body = JsonDocument.Parse(await published.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("host_refresh_failed", body.GetProperty("error").GetString());
        Assert.Contains("127.0.0.1:9", body.GetProperty("hosts").EnumerateArray().Single().GetString());

        Assert.Equal(1, await ActiveReleaseAsync(applicationId));
        Assert.Equal(1, CacheOf(host).Get(applicationId));
    }

    [Fact]
    public async Task Internal_refresh_requires_the_platform_internal_service_identity()
    {
        using var browser = fixture.CreateBrowser();
        var applicationId = Guid.NewGuid();
        var url = new Uri(PlatformOrigin, "/internal/releases/refresh");

        using var noToken = await browser.PostAsJsonAsync(url, new { applicationId, releaseNo = 1 });
        Assert.Equal(HttpStatusCode.Unauthorized, noToken.StatusCode);
        using var wrongToken = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = JsonContent.Create(new { applicationId, releaseNo = 1 }),
        };
        wrongToken.Headers.TryAddWithoutValidation("X-Internal-Token", "not-the-token");
        using var refused = await browser.SendAsync(wrongToken);
        Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);
        Assert.Null(CacheOf(fixture.Factory).Get(applicationId));

        // Peers call by private address, not by subdomain: the host middleware exempts
        // /internal, and the platform-internal Service Identity is the guard.
        var token = await fixture.Realm.ClientCredentialsTokenAsync(
            KeycloakRealm.PlatformInternalClientId, KeycloakRealm.PlatformInternalClientSecret);
        using var refresh = new HttpRequestMessage(HttpMethod.Post,
            new Uri("http://10.10.0.5:8080/internal/releases/refresh"))
        {
            Content = JsonContent.Create(new { applicationId, releaseNo = 7 }),
        };
        refresh.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        using var confirmed = await browser.SendAsync(refresh);
        Assert.Equal(HttpStatusCode.NoContent, confirmed.StatusCode);
        // #152: the database, not the request body, says which Release is active; an
        // Application with no active Release stays unset whatever number the body claims.
        Assert.Null(CacheOf(fixture.Factory).Get(applicationId));
    }

    [Fact]
    public async Task Rollback_reactivates_an_earlier_release_and_is_audited()
    {
        using var admin = fixture.CreateBrowser();
        await LoginAsync(admin, PlatformOrigin, AdminUsername, AdminPassword);
        var slug = await CreateApplicationAsync(admin);
        var applicationId = await ApplicationIdAsync(slug);

        foreach (var content in new[] { FormSchema("v1"), FormSchema("v2") })
        {
            using var draft = await SendAsync(admin, HttpMethod.Put, DesignUrl(PlatformOrigin, slug, "draft"),
                new { content });
            Assert.Equal(HttpStatusCode.NoContent, draft.StatusCode);
            using var published = await SendAsync(admin, HttpMethod.Post, DesignUrl(PlatformOrigin, slug, "publish"));
            Assert.Equal(HttpStatusCode.OK, published.StatusCode);
        }
        Assert.Equal(2, await ActiveReleaseAsync(applicationId));

        var marker = await AuditSeqMarkerAsync();
        using var rolledBack = await SendAsync(admin, HttpMethod.Post,
            DesignUrl(PlatformOrigin, slug, "rollback"), new { releaseNo = 1, reason = "bad totals" });
        Assert.Equal(HttpStatusCode.OK, rolledBack.StatusCode);

        // The earlier Release is active again for new work; nothing was deleted (ADR-0006).
        Assert.Equal(1, await ActiveReleaseAsync(applicationId));
        Assert.Equal(2L, await AdminScalarAsync<long>(
            "SELECT count(*) FROM applications.releases WHERE application_id = $1", applicationId));
        Assert.Equal(1, CacheOf(fixture.Factory).Get(applicationId));

        // #152: Release 2's Publish refresh arriving late, after the Rollback, cannot put the
        // host back on Release 2, and neither can a sync pass that read before the Rollback.
        var token = await fixture.Realm.ClientCredentialsTokenAsync(
            KeycloakRealm.PlatformInternalClientId, KeycloakRealm.PlatformInternalClientSecret);
        using (var late = new HttpRequestMessage(HttpMethod.Post, new Uri("http://10.10.0.5:8080/internal/releases/refresh"))
        {
            Content = JsonContent.Create(new { applicationId, releaseNo = 2 }),
        })
        {
            late.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
            using var lateRefresh = await admin.SendAsync(late);
            Assert.Equal(HttpStatusCode.NoContent, lateRefresh.StatusCode);
        }
        CacheOf(fixture.Factory).Set(applicationId, new ActiveRelease(2, Sequence: 2)); // stale read
        Assert.Equal(1, CacheOf(fixture.Factory).Get(applicationId));

        var rollbackEvent = Assert.Single(await AuditEventsAfterAsync(marker, "release.rolled_back"));
        Assert.False(string.IsNullOrWhiteSpace(rollbackEvent.Actor));
        Assert.Equal(slug, rollbackEvent.ApplicationSlug);
        Assert.Equal("1", rollbackEvent.Release);
        Assert.Equal("2", rollbackEvent.Previous);

        // Rolling back to a Release that does not exist changes nothing.
        using var unknown = await SendAsync(admin, HttpMethod.Post,
            DesignUrl(PlatformOrigin, slug, "rollback"), new { releaseNo = 99, reason = "no such Release" });
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        Assert.Equal(1, await ActiveReleaseAsync(applicationId));

        // A Creator-only member cannot roll back (same authority as Publish).
        using var creator = fixture.CreateBrowser();
        await LoginAsync(creator, BffLoginFixture.PlatformOrigin, KeycloakRealm.Username, KeycloakRealm.UserPassword);
        var creatorSub = await SubOfAsync(KeycloakRealm.Username);
        await GrantMembershipAsync(admin, slug, creatorSub, creator: true, reviewer: false);
        using var denied = await SendAsync(creator, HttpMethod.Post,
            DesignUrl(BffLoginFixture.PlatformOrigin, slug, "rollback"), new { releaseNo = 2, reason = "not a Reviewer" });
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        Assert.Equal(1, await ActiveReleaseAsync(applicationId));
    }

    // #217: a Rollback carries a reason; without one nothing changes and the audit row keeps it.
    [Fact]
    public async Task Rollback_requires_a_reason()
    {
        using var admin = fixture.CreateBrowser();
        await LoginAsync(admin, PlatformOrigin, AdminUsername, AdminPassword);
        var (slug, applicationId) = await TwoReleasesAsync(admin);
        var marker = await AuditSeqMarkerAsync();

        using var without = await SendAsync(admin, HttpMethod.Post,
            DesignUrl(PlatformOrigin, slug, "rollback"), new { releaseNo = 1 });
        Assert.Equal(HttpStatusCode.BadRequest, without.StatusCode);
        Assert.Equal("reason_required",
            (await without.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString());
        Assert.Equal(2, await ActiveReleaseAsync(applicationId));
        Assert.Empty(await AuditEventsAfterAsync(marker, "release.rolled_back"));

        using var withReason = await SendAsync(admin, HttpMethod.Post,
            DesignUrl(PlatformOrigin, slug, "rollback"), new { releaseNo = 1, reason = "bad totals" });
        Assert.Equal(HttpStatusCode.OK, withReason.StatusCode);
        Assert.Equal(1, await ActiveReleaseAsync(applicationId));
        Assert.Equal("bad totals", await AdminScalarAsync<string>(
            "SELECT details->>'reason' FROM audit.audit_records WHERE seq > $1 AND event_type = 'release.rolled_back'",
            marker));
    }

    // #217: the Releases screen's list — number, publisher, UTC publish time and Manifest v2.
    [Fact]
    public async Task Releases_list_returns_releases()
    {
        using var admin = fixture.CreateBrowser();
        await LoginAsync(admin, PlatformOrigin, AdminUsername, AdminPassword);
        var (slug, _) = await TwoReleasesAsync(admin);

        using var listed = await admin.GetAsync(DesignUrl(PlatformOrigin, slug, "releases"));
        Assert.Equal(HttpStatusCode.OK, listed.StatusCode);
        var releases = (await listed.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("releases");
        Assert.Equal([2, 1], releases.EnumerateArray().Select(row => row.GetProperty("releaseNo").GetInt32()));

        var newest = releases.EnumerateArray().First();
        Assert.Equal(await SubOfAsync(AdminUsername), Guid.Parse(newest.GetProperty("publishedBy").GetString()!));
        Assert.Equal(TimeSpan.Zero, newest.GetProperty("publishedAt").GetDateTimeOffset().Offset);
        var manifest = newest.GetProperty("manifest");
        Assert.Equal(2, manifest.GetProperty("schemaVersion").GetInt32());
        var pin = Assert.Single(manifest.GetProperty("definitions").EnumerateArray());
        Assert.Equal("Form", pin.GetProperty("kind").GetString());
        Assert.Equal("main", pin.GetProperty("key").GetString());
        Assert.Equal(2, pin.GetProperty("version").GetInt32());

        // Deny by default: an unknown Application is 404, a Creator-only member is 403.
        using var unknown = await admin.GetAsync(DesignUrl(PlatformOrigin, NewSlug(), "releases"));
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        using var creator = fixture.CreateBrowser();
        await LoginAsync(creator, BffLoginFixture.PlatformOrigin, KeycloakRealm.Username, KeycloakRealm.UserPassword);
        var creatorSub = await SubOfAsync(KeycloakRealm.Username);
        await GrantMembershipAsync(admin, slug, creatorSub, creator: true, reviewer: false);
        using var denied = await creator.GetAsync(DesignUrl(BffLoginFixture.PlatformOrigin, slug, "releases"));
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
    }

    // #217: a peer that missed a refresh is listed with the Release it still serves, and a
    // peer that cannot be asked at all is listed as unreachable.
    [Fact]
    public async Task Stale_host_listed()
    {
        var peerUrl = new Uri("http://peer.test");
        await using var peer = fixture.CreateHost(new Dictionary<string, string?>
        {
            ["Platform:HostName"] = "egx-web-2",
        });
        var gate = new PeerTransport(peerUrl, peer.Server.CreateHandler());
        await using var host = fixture.CreateHost(new Dictionary<string, string?>
        {
            ["Platform:HostName"] = "egx-web-1",
            ["Platform:Hosts"] = $"{peerUrl},http://127.0.0.1:9",
        }).WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.AddHttpClient(nameof(ReleaseRefreshClient)).ConfigurePrimaryHttpMessageHandler(() => gate)));

        using var admin = fixture.CreateBrowser(host);
        await LoginAsync(admin, PlatformOrigin, AdminUsername, AdminPassword);
        var slug = await CreateApplicationAsync(admin);
        var applicationId = await ApplicationIdAsync(slug);

        // Release 1 reaches the peer; the down host is named and the Release is active anyway.
        using var draft = await SendAsync(admin, HttpMethod.Put, DesignUrl(PlatformOrigin, slug, "draft"),
            new { content = FormSchema("v1") });
        Assert.Equal(HttpStatusCode.NoContent, draft.StatusCode);
        using var first = await SendAsync(admin, HttpMethod.Post, DesignUrl(PlatformOrigin, slug, "publish"));
        Assert.Equal(HttpStatusCode.BadGateway, first.StatusCode);
        Assert.Equal(1, CacheOf(peer).Get(applicationId));

        // The peer misses Release 2, so it keeps serving Release 1 until its own safety net.
        gate.Open = false;
        using var secondDraft = await SendAsync(admin, HttpMethod.Put, DesignUrl(PlatformOrigin, slug, "draft"),
            new { content = FormSchema("v2") });
        Assert.Equal(HttpStatusCode.NoContent, secondDraft.StatusCode);
        using var second = await SendAsync(admin, HttpMethod.Post, DesignUrl(PlatformOrigin, slug, "publish"));
        Assert.Equal(HttpStatusCode.BadGateway, second.StatusCode);
        Assert.Equal(2, await ActiveReleaseAsync(applicationId));
        Assert.Equal(1, CacheOf(peer).Get(applicationId));

        gate.Open = true;
        using var hosts = await admin.GetAsync(new Uri(PlatformOrigin, $"/api/admin/hosts?application={slug}"));
        Assert.Equal(HttpStatusCode.OK, hosts.StatusCode);
        var rows = (await hosts.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("hosts")
            .EnumerateArray().ToDictionary(row => row.GetProperty("name").GetString()!);
        Assert.Equal(2, rows["egx-web-1"].GetProperty("activeRelease").GetInt32());
        Assert.Equal("confirmed", rows["egx-web-1"].GetProperty("lastResult").GetString());
        Assert.Equal(1, rows["egx-web-2"].GetProperty("activeRelease").GetInt32());
        Assert.Equal("unreachable", rows["127.0.0.1:9"].GetProperty("lastResult").GetString());

        // The host route is Admin-only; a Reviewer who is no Admin is refused.
        using var reviewer = fixture.CreateBrowser(host);
        await LoginAsync(reviewer, BffLoginFixture.PlatformOrigin, KeycloakRealm.Username, KeycloakRealm.UserPassword);
        using var denied = await reviewer.GetAsync(new Uri(BffLoginFixture.PlatformOrigin,
            $"/api/admin/hosts?application={slug}"));
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);

        // The internal status route keeps the token gate: no token, no host list.
        using var anonymous = fixture.CreateBrowser(host);
        using var noToken = await anonymous.GetAsync(
            new Uri("http://10.10.0.5:8080/internal/releases/status?application=" + applicationId));
        Assert.Equal(HttpStatusCode.Unauthorized, noToken.StatusCode);
    }

    [Fact]
    public async Task Publish_rejects_a_form_outside_the_supported_subset()
    {
        using var admin = fixture.CreateBrowser();
        await LoginAsync(admin, PlatformOrigin, AdminUsername, AdminPassword);
        var slug = await CreateApplicationAsync(admin);
        var applicationId = await ApplicationIdAsync(slug);

        // ADR-0017 layer 3: JavaScript validation, calculated values, logic and a component
        // outside the subset are rejected at Publish, whatever the builder hid.
        var unsupported = """
            {"display":"form","components":[
              {"type":"textfield","key":"name","label":"Name",
               "validate":{"required":true,"custom":"valid = true;"},
               "calculateValue":"window.canary = 1",
               "logic":[{"name":"hide","trigger":{"type":"event"},"actions":[{"type":"value"}]}]},
              {"type":"html","key":"banner","html":"<b>raw</b>"}
            ]}
            """;
        using var draft = await SendAsync(admin, HttpMethod.Put, DesignUrl(PlatformOrigin, slug, "draft"),
            new { content = unsupported });
        Assert.Equal(HttpStatusCode.NoContent, draft.StatusCode);

        var marker = await AuditSeqMarkerAsync();
        using var rejected = await SendAsync(admin, HttpMethod.Post, DesignUrl(PlatformOrigin, slug, "publish"));
        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        var body = JsonDocument.Parse(await rejected.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("invalid_form", body.GetProperty("error").GetString());
        var errors = body.GetProperty("errors").EnumerateArray().Select(e => e.GetString()!).ToList();
        Assert.Contains(errors, e => e.Contains("validate.custom"));
        Assert.Contains(errors, e => e.Contains("calculateValue"));
        Assert.Contains(errors, e => e.Contains("logic"));
        Assert.Contains(errors, e => e.Contains("component 'html'"));

        // Nothing was released and the Draft survives for the Creator to fix.
        Assert.Equal(0L, await AdminScalarAsync<long>(
            "SELECT count(*) FROM applications.releases WHERE application_id = $1", applicationId));
        Assert.Equal(0L, await AdminScalarAsync<long>(
            "SELECT count(*) FROM applications.applications WHERE id = $1 AND active_release IS NOT NULL",
            applicationId));
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(unsupported), JsonNode.Parse(await AdminScalarAsync<string>(
            "SELECT draft_content::text FROM applications.definitions WHERE application_id = $1 AND kind = 'Form' AND key = 'main'",
            applicationId))));
        Assert.Empty(await AuditEventsAfterAsync(marker, "release.published"));
    }

    [Fact]
    public async Task Rules_block_publish_on_disagreement_and_hidden_fields_are_not_submitted()
    {
        using var admin = fixture.CreateBrowser();
        await LoginAsync(admin, PlatformOrigin, AdminUsername, AdminPassword);
        var slug = await CreateApplicationAsync(admin);
        var applicationId = await ApplicationIdAsync(slug);

        await PublishModelAsync(admin, slug, applicationId, "Disclosure", """
            {"fields":[
              {"name":"kind","type":"string","required":true},
              {"name":"amount","type":"number"},
              {"name":"reason","type":"string"}
            ]}
            """);

        const string ruleForm = """
            {"display":"form","entity":"Disclosure","components":[
              {"type":"select","key":"kind","validate":{"required":true}},
              {"type":"number","key":"amount"},
              {"type":"textfield","key":"reason"}
            ],
            "rules":[
              {"key":"show-amount","kind":"visibility","target":"amount",
               "expression":{"op":"eq","args":[{"field":"kind"},{"lit":{"t":"string","v":"senior"}}]},
               "tests":[
                 {"name":"senior","data":{"kind":{"t":"string","v":"senior"}},
                  "expect":{"value":{"t":"bool","v":true}}},
                 {"name":"clerk","data":{"kind":{"t":"string","v":"clerk"}},
                  "expect":{"value":{"t":"bool","v":false}}}
               ]}
            ]}
            """;
        using var draft = await SendAsync(admin, HttpMethod.Put, DesignUrl(PlatformOrigin, slug, "draft"),
            new { content = ruleForm });
        Assert.Equal(HttpStatusCode.NoContent, draft.StatusCode);
        using var published = await SendAsync(admin, HttpMethod.Post, DesignUrl(PlatformOrigin, slug, "publish"));
        Assert.Equal(HttpStatusCode.OK, published.StatusCode);

        var memberOrigin = new Uri($"https://{slug}.egx.test");
        await fixture.Realm.AllowOriginAsync(memberOrigin);
        using var member = fixture.CreateBrowser();
        await LoginAsync(member, memberOrigin, KeycloakRealm.Username, KeycloakRealm.UserPassword);
        var memberSub = await SubOfAsync(KeycloakRealm.Username);
        var access = fixture.Factory.Services.GetRequiredService<IAccess>();
        await access.GrantMembershipAsync(applicationId, memberSub, creator: false, reviewer: false);
        await access.DefineRoleAsync(applicationId, "clerk");
        await access.GrantPermissionAsync(applicationId, "clerk", "create", "Disclosure");
        foreach (var field in new[] { "kind", "amount", "reason" })
            await access.GrantPermissionAsync(applicationId, "clerk", "write", "Disclosure", field);
        await access.GrantRoleToUserAsync(applicationId, "clerk", memberSub);

        // A crafted request still carries the hidden amount; Records re-runs the Rule and
        // stores only the fields that were really submitted.
        using var record = await SendAsync(member, HttpMethod.Post,
            new Uri(memberOrigin, "/api/records/Disclosure"),
            new { kind = "clerk", amount = 999, reason = "ok" });
        Assert.Equal(HttpStatusCode.Created, record.StatusCode);
        var stored = await AdminScalarAsync<string>(
            "SELECT data::text FROM records.business_records WHERE application_id = $1", applicationId);
        Assert.DoesNotContain("amount", stored);

        // The recorded expectation is what the browser computed; a disagreement blocks
        // the Release and leaves the previous one active.
        var disagreeing = ruleForm.Replace(
            "\"expect\":{\"value\":{\"t\":\"bool\",\"v\":false}}",
            "\"expect\":{\"value\":{\"t\":\"bool\",\"v\":true}}");
        using var badDraft = await SendAsync(admin, HttpMethod.Put, DesignUrl(PlatformOrigin, slug, "draft"),
            new { content = disagreeing });
        Assert.Equal(HttpStatusCode.NoContent, badDraft.StatusCode);
        using var rejected = await SendAsync(admin, HttpMethod.Post, DesignUrl(PlatformOrigin, slug, "publish"));
        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        var body = JsonDocument.Parse(await rejected.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("invalid_form", body.GetProperty("error").GetString());
        Assert.Contains(body.GetProperty("errors").EnumerateArray().Select(error => error.GetString()!),
            error => error.Contains("evaluator disagreement"));
        Assert.Equal(2, await ActiveReleaseAsync(applicationId));
    }

    [Fact]
    public async Task Draft_and_published_form_are_served_only_to_members()
    {
        using var admin = fixture.CreateBrowser();
        await LoginAsync(admin, PlatformOrigin, AdminUsername, AdminPassword);
        var slug = await CreateApplicationAsync(admin);
        var applicationId = await ApplicationIdAsync(slug);
        var memberOrigin = new Uri($"https://{slug}.egx.test");
        await fixture.Realm.AllowOriginAsync(memberOrigin);

        using var member = fixture.CreateBrowser();
        // #358: the Studio's design API lives on the platform domain; the Runtime on the slug host.
        await LoginAsync(member, PlatformOrigin, KeycloakRealm.Username, KeycloakRealm.UserPassword);
        await LoginAsync(member, memberOrigin, KeycloakRealm.Username, KeycloakRealm.UserPassword);
        var memberSub = await SubOfAsync(KeycloakRealm.Username);
        await GrantMembershipAsync(admin, slug, memberSub, creator: true, reviewer: false);

        // The Studio loads the Draft through the design API.
        using var empty = await member.GetAsync(DesignUrl(PlatformOrigin, slug, "draft"));
        Assert.Equal(HttpStatusCode.NotFound, empty.StatusCode);

        var content = FormSchema("draft");
        using var saved = await SendAsync(member, HttpMethod.Put, DesignUrl(PlatformOrigin, slug, "draft"),
            new { content });
        Assert.Equal(HttpStatusCode.NoContent, saved.StatusCode);
        using var loaded = await member.GetAsync(DesignUrl(PlatformOrigin, slug, "draft"));
        Assert.Equal(HttpStatusCode.OK, loaded.StatusCode);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(content), JsonNode.Parse(
            JsonDocument.Parse(await loaded.Content.ReadAsStringAsync())
                .RootElement.GetProperty("content").GetString()!)));

        // The Role that grants "view Form" is a Definition and publishes with the Form (#174).
        var roleUrl = new Uri(PlatformOrigin,
            $"/api/design/applications/{slug}/definitions/RolePermissions/viewer");
        using var roleDraft = await SendAsync(member, HttpMethod.Put, roleUrl,
            new { content = """{"permissions":[{"action":"view","entity":"Form"}]}""", expectedRevision = 0 });
        Assert.Equal(HttpStatusCode.OK, roleDraft.StatusCode);

        // The Runtime serves the active Release's Form by key on the Application subdomain.
        // Issue #174: Membership alone no longer opens it; the role's granted view permission does.
        var runtimeUrl = new Uri(memberOrigin, "/api/runtime/forms/main");
        using var beforePublish = await member.GetAsync(runtimeUrl);
        Assert.Equal(HttpStatusCode.Forbidden, beforePublish.StatusCode);

        using var published = await SendAsync(admin, HttpMethod.Post, DesignUrl(PlatformOrigin, slug, "publish"));
        Assert.Equal(HttpStatusCode.OK, published.StatusCode);
        var runtimeAccess = fixture.Factory.Services.GetRequiredService<IAccess>();
        await runtimeAccess.GrantRoleToUserAsync(applicationId, "viewer", memberSub);
        using var active = await member.GetAsync(runtimeUrl);
        Assert.Equal(HttpStatusCode.OK, active.StatusCode);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(content), JsonNode.Parse(
            JsonDocument.Parse(await active.Content.ReadAsStringAsync())
                .RootElement.GetProperty("content").GetString()!)));

        // Anonymous callers are challenged, not served.
        using var anonymous = fixture.CreateBrowser();
        using var unauthenticated = await anonymous.GetAsync(runtimeUrl);
        Assert.Equal(HttpStatusCode.Unauthorized, unauthenticated.StatusCode);

        // The platform domain has no Application to serve a Form for.
        using var platformForm = await admin.GetAsync(new Uri(PlatformOrigin, "/api/runtime/forms/main"));
        Assert.Equal(HttpStatusCode.BadRequest, platformForm.StatusCode);

        // A member of nothing is denied on another Application (deny by default).
        var otherSlug = await CreateApplicationAsync(admin);
        var otherOrigin = new Uri($"https://{otherSlug}.egx.test");
        await fixture.Realm.AllowOriginAsync(otherOrigin);
        await LoginAsync(member, otherOrigin, KeycloakRealm.Username, KeycloakRealm.UserPassword);
        using var otherDraft = await member.GetAsync(DesignUrl(PlatformOrigin, otherSlug, "draft"));
        Assert.Equal(HttpStatusCode.Forbidden, otherDraft.StatusCode);
        using var otherForm = await member.GetAsync(new Uri(otherOrigin, "/api/runtime/forms/main"));
        Assert.Equal(HttpStatusCode.Forbidden, otherForm.StatusCode);
    }

    // #539: a Form that keeps a Retired Field would go on filling the hidden field, not its replacement.
    [Fact]
    public async Task Retiring_a_field_is_refused_while_a_form_uses_it()
    {
        using var admin = fixture.CreateBrowser();
        await LoginAsync(admin, PlatformOrigin, AdminUsername, AdminPassword);
        var slug = await CreateApplicationAsync(admin);

        async Task<(HttpStatusCode Status, string Body)> PublishAsync(string? model, int revision, string? form)
        {
            if (model is not null)
            {
                using var draft = await SendAsync(admin, HttpMethod.Put, new Uri(PlatformOrigin,
                    $"/api/design/applications/{slug}/definitions/DataModel/Disclosure"),
                    new { content = model, expectedRevision = revision });
                Assert.Equal(HttpStatusCode.OK, draft.StatusCode);
            }
            if (form is not null)
            {
                using var draft = await SendAsync(admin, HttpMethod.Put,
                    DesignUrl(PlatformOrigin, slug, "draft"), new { content = form });
                Assert.Equal(HttpStatusCode.NoContent, draft.StatusCode);
            }
            using var published = await SendAsync(admin, HttpMethod.Post, DesignUrl(PlatformOrigin, slug, "publish"));
            return (published.StatusCode, await published.Content.ReadAsStringAsync());
        }

        static string Form(string key, string label) =>
            $$"""{"display":"form","entity":"Disclosure","components":[{"type":"textfield","key":"{{key}}","label":"{{label}}"}]}""";
        const string renamed = """
            {"fields":[{"name":"reason","type":"string","retired":true},
                       {"name":"motive","type":"string","copyFrom":"reason"}]}
            """;

        var first = await PublishAsync("""{"fields":[{"name":"reason","type":"string"}]}""", 0, Form("reason", "Reason"));
        Assert.True(first.Status == HttpStatusCode.OK, first.Body);

        // The live Form is not part of this Publish, and still writes the old field.
        var live = await PublishAsync(renamed, 1, null);
        Assert.Equal(HttpStatusCode.BadRequest, live.Status);
        Assert.Contains("Retired Field", live.Body);
        Assert.Contains("reason", live.Body);

        // A Form saved in the same Publish that still uses the old field.
        var stale = await PublishAsync(null, 0, Form("reason", "Why"));
        Assert.Equal(HttpStatusCode.BadRequest, stale.Status);
        Assert.Contains("Retired Field", stale.Body);

        var fixedForm = await PublishAsync(null, 0, Form("motive", "Motive"));
        Assert.True(fixedForm.Status == HttpStatusCode.OK, fixedForm.Body);
    }

    [Fact]
    public async Task A_bound_form_publishes_only_for_a_published_entity_and_submits_through_records()
    {
        using var admin = fixture.CreateBrowser();
        await LoginAsync(admin, PlatformOrigin, AdminUsername, AdminPassword);
        var slug = await CreateApplicationAsync(admin);
        var applicationId = await ApplicationIdAsync(slug);

        // The Entity exists only after a Data Model Version is published (#63, #211).
        await PublishModelAsync(admin, slug, applicationId, "Disclosure", """
            {"fields":[
              {"name":"amount","type":"number","required":true},
              {"name":"reason","type":"string"}
            ]}
            """);

        async Task<HttpResponseMessage> DraftAndPublishAsync(string content)
        {
            using var draft = await SendAsync(admin, HttpMethod.Put,
                DesignUrl(PlatformOrigin, slug, "draft"), new { content });
            Assert.Equal(HttpStatusCode.NoContent, draft.StatusCode);
            return await SendAsync(admin, HttpMethod.Post, DesignUrl(PlatformOrigin, slug, "publish"));
        }

        // An unknown Entity is rejected and names it.
        using var unknownEntity = await DraftAndPublishAsync("""
            {"display":"form","entity":"Missing","components":[{"type":"textfield","key":"amount"}]}
            """);
        Assert.Equal(HttpStatusCode.BadRequest, unknownEntity.StatusCode);
        var entityErrors = JsonDocument.Parse(await unknownEntity.Content.ReadAsStringAsync())
            .RootElement.GetProperty("errors").EnumerateArray().Select(e => e.GetString()!).ToList();
        Assert.Contains(entityErrors, error => error.Contains("Missing"));
        Assert.Contains(entityErrors, error => error.Contains("no published Data Model Version"));

        // A key the Entity does not define is rejected and named; layout keys are not data.
        using var unknownKey = await DraftAndPublishAsync("""
            {"display":"form","entity":"Disclosure","components":[
              {"type":"textfield","key":"nope"},
              {"type":"panel","key":"panel","components":[]}
            ]}
            """);
        Assert.Equal(HttpStatusCode.BadRequest, unknownKey.StatusCode);
        var keyErrors = JsonDocument.Parse(await unknownKey.Content.ReadAsStringAsync())
            .RootElement.GetProperty("errors").EnumerateArray().Select(e => e.GetString()!).ToList();
        Assert.Contains(keyErrors, error => error.Contains("\"nope\""));
        Assert.DoesNotContain(keyErrors, error => error.Contains("\"panel\""));

        // A Form bound to the Entity and its fields publishes.
        using var bound = await DraftAndPublishAsync("""
            {"display":"form","entity":"Disclosure","components":[
              {"type":"number","key":"amount","validate":{"required":true}},
              {"type":"textfield","key":"reason"}
            ]}
            """);
        Assert.Equal(HttpStatusCode.OK, bound.StatusCode);

        // A runtime user who may create and write the fields stores a Business Record.
        var memberOrigin = new Uri($"https://{slug}.egx.test");
        await fixture.Realm.AllowOriginAsync(memberOrigin);
        using var member = fixture.CreateBrowser();
        await LoginAsync(member, memberOrigin, KeycloakRealm.Username, KeycloakRealm.UserPassword);
        var memberSub = await SubOfAsync(KeycloakRealm.Username);

        var access = fixture.Factory.Services.GetRequiredService<IAccess>();
        await access.GrantMembershipAsync(applicationId, memberSub, creator: false, reviewer: false);
        await access.DefineRoleAsync(applicationId, "clerk");
        await access.GrantPermissionAsync(applicationId, "clerk", "create", "Disclosure");
        foreach (var field in new[] { "amount", "reason" })
            await access.GrantPermissionAsync(applicationId, "clerk", "write", "Disclosure", field);
        await access.GrantRoleToUserAsync(applicationId, "clerk", memberSub);

        using var record = await SendAsync(member, HttpMethod.Post,
            new Uri(memberOrigin, "/api/records/Disclosure"), new { amount = 250, reason = "ok" });
        Assert.Equal(HttpStatusCode.Created, record.StatusCode);
        var stored = JsonDocument.Parse(await record.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal(JsonValueKind.String, stored.GetProperty("id").ValueKind);
        Assert.Equal(1L, await AdminScalarAsync<long>(
            "SELECT count(*) FROM records.business_records WHERE application_id = $1 AND entity = 'Disclosure'",
            applicationId));
    }

    // #178 walkthrough: a Creator may introduce an Entity and the Form bound to it in one
    // Release; the Form validates against that Release's own Data Model Draft.
    [Fact]
    public async Task A_data_model_and_its_bound_form_publish_in_one_release()
    {
        using var admin = fixture.CreateBrowser();
        await LoginAsync(admin, PlatformOrigin, AdminUsername, AdminPassword);
        var slug = await CreateApplicationAsync(admin);
        var applicationId = await ApplicationIdAsync(slug);
        var applications = fixture.Factory.Services.GetRequiredService<IApplications>();
        var actor = await SubOfAsync(AdminUsername);

        await applications.SaveDraftAsync(applicationId, actor, DefinitionKind.DataModel, "Disclosure",
            """{"fields":[{"name":"amount","type":"decimal","precision":18,"scale":2,"required":true}]}""", 0);
        await applications.SaveDraftAsync(applicationId, actor, DefinitionKind.Form, "disclosure",
            """{"display":"form","entity":"Disclosure","components":[{"type":"number","key":"amount","validate":{"required":true}}]}""",
            0);

        using var published = await SendAsync(admin, HttpMethod.Post, DesignUrl(PlatformOrigin, slug, "publish"));
        Assert.True(published.StatusCode == HttpStatusCode.OK, await published.Content.ReadAsStringAsync());
        var form = await applications.GetActiveDefinitionAsync(applicationId, DefinitionKind.Form, "disclosure");
        Assert.NotNull(form);
        Assert.Equal(1, form!.Version);
        Assert.Equal(1, (await applications.GetActiveDefinitionAsync(applicationId, DefinitionKind.DataModel,
            "Disclosure"))!.Version);
    }

    // #211: a Data Model reaches the Runtime only through Release Publish; the Form validation
    // also reads the Release's own changed Data Model Drafts.
    private async Task PublishModelAsync(HttpClient admin, string slug, Guid applicationId,
        string entity, string content)
    {
        var applications = fixture.Factory.Services.GetRequiredService<IApplications>();
        var actor = await SubOfAsync(AdminUsername);
        await applications.SaveDraftAsync(applicationId, actor, DefinitionKind.DataModel, entity, content, 0);
        using var published = await SendAsync(admin, HttpMethod.Post, DesignUrl(PlatformOrigin, slug, "publish"));
        Assert.Equal(HttpStatusCode.OK, published.StatusCode);
    }

    private static ActiveReleaseCache CacheOf(WebApplicationFactory<Program> host) =>
        host.Services.GetRequiredService<ActiveReleaseCache>();

    private static Uri DesignUrl(Uri origin, string slug, string operation) =>
        new(origin, $"/api/design/applications/{slug}/{operation}");

    // A minimal publishable Form.io schema; a label distinguishes successive Versions.
    private static string FormSchema(string marker) => $$"""
        {"display":"form","components":[{"type":"textfield","key":"name","label":"{{marker}}"}]}
        """;

    private static string NewSlug() => "t" + Guid.NewGuid().ToString("N")[..12];

    // #217: two Releases through the design API, 2 active — the Rollback tests' starting point.
    private async Task<(string Slug, Guid ApplicationId)> TwoReleasesAsync(HttpClient admin)
    {
        var slug = await CreateApplicationAsync(admin);
        var applicationId = await ApplicationIdAsync(slug);
        foreach (var content in new[] { FormSchema("v1"), FormSchema("v2") })
        {
            using var draft = await SendAsync(admin, HttpMethod.Put, DesignUrl(PlatformOrigin, slug, "draft"),
                new { content });
            Assert.Equal(HttpStatusCode.NoContent, draft.StatusCode);
            using var published = await SendAsync(admin, HttpMethod.Post, DesignUrl(PlatformOrigin, slug, "publish"));
            Assert.Equal(HttpStatusCode.OK, published.StatusCode);
        }
        return (slug, applicationId);
    }

    private async Task<string> CreateApplicationAsync(HttpClient admin)
    {
        var slug = NewSlug();
        using var created = await SendAsync(admin, HttpMethod.Post,
            new Uri(PlatformOrigin, "/api/admin/applications"), new { slug, name = "Release Target" });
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
        HttpClient browser, HttpMethod method, Uri url, object? body = null, CancellationToken cancellationToken = default)
    {
        using var csrf = await browser.GetAsync(new Uri(url, "/bff/csrf"), cancellationToken);
        csrf.EnsureSuccessStatusCode();
        var token = JsonDocument.Parse(await csrf.Content.ReadAsStringAsync(cancellationToken))
            .RootElement.GetProperty("token").GetString()!;

        using var request = new HttpRequestMessage(method, url);
        if (body is not null)
            request.Content = JsonContent.Create(body);
        request.Headers.TryAddWithoutValidation("X-CSRF-Token", token);
        return await browser.SendAsync(request, cancellationToken);
    }

    private static async Task<Guid> ApplicationIdAsync(string slug) =>
        await AdminScalarAsync<Guid>("SELECT id FROM applications.applications WHERE slug = $1", slug);

    private static async Task<int> ActiveReleaseAsync(Guid applicationId) =>
        await AdminScalarAsync<int>(
            "SELECT active_release FROM applications.applications WHERE id = $1", applicationId);

    private static async Task<string> PermissionAsync(Guid applicationId, string role) =>
        await AdminScalarAsync<string>(
            """
            SELECT coalesce(string_agg(action || ':' || entity || ':' || field, ',' ORDER BY entity, field, action), '')
            FROM access.role_permissions WHERE application_id = $1 AND role_name = $2
            """, applicationId, role);

    private async Task<(string Content, Guid PublishedBy)> ReleaseAsync(Guid applicationId, int releaseNo)
    {
        var apps = fixture.Factory.Services.GetRequiredService<IApplications>();
        var definition = await apps.GetReleaseDefinitionAsync(applicationId, releaseNo, DefinitionKind.Form, "main");
        Assert.NotNull(definition);
        var publishedBy = await AdminScalarAsync<Guid>(
            "SELECT published_by FROM applications.releases WHERE application_id = $1 AND release_no = $2",
            applicationId, releaseNo);
        return (definition.Content, publishedBy);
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

    // #212: one Release carrying three kinds, so a Rollback proves every kind moves together.
    private async Task PublishKindsAsync(IApplications applications, Guid applicationId, Guid actor,
        int revision, string marker)
    {
        await applications.SaveDraftAsync(applicationId, actor, DefinitionKind.DataModel, "customer",
            """{"fields":[{"name":"name","type":"string"}]}""", revision);
        await applications.SaveDraftAsync(applicationId, actor, DefinitionKind.Form, "customer",
            FormSchema(marker), revision);
        await applications.SaveDraftAsync(applicationId, actor, DefinitionKind.RolePermissions, "sales",
            """{"permissions":[{"action":"read","entity":"customer"}]}""", revision);
        Assert.Equal(revision + 1, await PublishAsync(applications, applicationId));
    }

    private async Task<int?> PublishAsync(IApplications applications, Guid applicationId)
    {
        var actor = Guid.NewGuid();
        var drafts = await applications.GetChangedDraftsAsync(applicationId);
        var records = fixture.Factory.Services.GetRequiredService<IRecords>();
        DefinitionValidator.ThrowIfInvalid(await DefinitionValidator.ValidateAsync(applicationId, drafts, records, applications));
        return await applications.PublishAsync(applicationId, actor, "test", drafts, []);
    }

    private sealed record AuditRow(
        string EventType, string Actor, string? Username, string? Application,
        string? ApplicationSlug, string? Release, string? Previous);

    private static async Task<List<AuditRow>> AuditEventsAfterAsync(long marker, string eventType)
    {
        await using var conn = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(
            """
            SELECT event_type, actor, details->>'username', details->>'application',
                   coalesce(details->>'application_slug', details->>'application'),
                   details->>'release', details->>'previous'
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
                reader.IsDBNull(6) ? null : reader.GetString(6)));
        return rows;
    }
}
