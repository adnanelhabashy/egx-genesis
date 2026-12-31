using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using EgxGenesis.Api.Tests.Bff;
using EgxGenesis.Export;
using EgxGenesis.Modules.Applications;
using EgxGenesis.Worker;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace EgxGenesis.Api.Tests;

/// <summary>
/// Issue #225 (ADR-0035): an Admin or a Reviewer imports an Application Package into another
/// Application. Import writes an inactive Release at the package's own number after dropping
/// every tenant property and mapping Data Sources; Publish on import runs the full validation
/// path against the target's own model — DDL, RolePermissions and Reporting Views included —
/// and leaves the active Release untouched when it refuses.
/// </summary>
[Collection("Postgres")]
public sealed class PackageImportTests(BffLoginFixture fixture) : IClassFixture<BffLoginFixture>, IAsyncLifetime
{
    private static readonly Uri PlatformOrigin = new($"https://{BffLoginFixture.PlatformDomain}");
    private const string AdminUsername = "sara.adel";
    private const string AdminPassword = "sara-dev-only";
    private const string ValidForm =
        """{"display":"form","components":[{"type":"textfield","key":"name","label":"Name"}]}""";
    private const string InvalidForm = """{"display":"form","components":[{"type":"editgrid"}]}""";
    private const string ManagedModel =
        """{"storage":"managed","fields":[{"name":"amount","type":"number","required":true},{"name":"reason","type":"string","maxLength":10}]}""";
    // The root activity Elsa's Json materializer reads; a Definition Draft may wrap it in "root".
    private const string WorkflowActivity =
        """{"type":"Elsa.Sequence","version":1,"metadata":{},"variables":[],"activities":[]}""";
    private static string WorkflowJson(string key) => $$"""{"id":"{{key}}","root":{{WorkflowActivity}}}""";

    private WebApplication? worker;
    private Uri? workerAddress;
    private WebApplicationFactory<Program>? workerHost;

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        if (workerHost is not null)
            await workerHost.DisposeAsync();
        if (worker is null)
            return;
        await worker.StopAsync();
        await worker.DisposeAsync();
    }

    [Fact]
    public async Task Zip_slip_rejected()
    {
        using var admin = fixture.CreateBrowser();
        await LoginAsync(admin, PlatformOrigin, AdminUsername, AdminPassword);
        var (applicationId, _) = await CreateApplicationAsync(admin);

        using var response = await SendPackageAsync(admin, applicationId,
            PackageZip(1, [("Form", "main", 1, ValidForm)], extraEntry: "../evil.json"));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("invalid_package", await ErrorAsync(response));

        // A payload that is not a zip at all is refused the same way, never a 500.
        using var notZip = await SendPackageAsync(admin, applicationId, Encoding.UTF8.GetBytes("not a package"));
        Assert.Equal(HttpStatusCode.BadRequest, notZip.StatusCode);
        Assert.Equal("invalid_package", await ErrorAsync(notZip));

        Assert.Equal(0L, await AdminScalarAsync<long>(
            "SELECT count(*) FROM applications.releases WHERE application_id = $1", applicationId));
    }

    [Fact]
    public async Task Embedded_tenant_is_overwritten()
    {
        using var admin = fixture.CreateBrowser();
        await LoginAsync(admin, PlatformOrigin, AdminUsername, AdminPassword);
        var (applicationId, _) = await CreateApplicationAsync(admin);
        var recordId = Guid.NewGuid();
        var foreignTenant = Guid.NewGuid();
        var content = $$"""
            {"display":"form","tenantId":"{{foreignTenant}}","applicationId":"{{Guid.NewGuid()}}",
             "components":[{"type":"textfield","key":"name","recordId":"{{recordId}}"}]}
            """;

        using var response = await SendPackageAsync(admin, applicationId,
            PackageZip(1, ("Form", "main", 1, content)));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);

        var stored = await AdminScalarAsync<string>(
            """
            SELECT content::text FROM applications.definition_versions
            WHERE application_id = $1 AND kind = 'Form' AND key = 'main' AND version = 1
            """, applicationId);
        // Every tenant property is gone, and an unrelated uuid is untouched.
        Assert.DoesNotContain("tenantId", stored);
        Assert.DoesNotContain("applicationId", stored);
        Assert.DoesNotContain(foreignTenant.ToString(), stored);
        Assert.Contains(recordId.ToString(), stored);
        // The row belongs to the target Application, and import activated nothing.
        Assert.Equal(applicationId, await AdminScalarAsync<Guid>(
            """
            SELECT application_id FROM applications.definition_versions
            WHERE application_id = $1 AND kind = 'Form' AND key = 'main' AND version = 1
            """, applicationId));
        Assert.True(await AdminScalarAsync<bool>(
            "SELECT active_release IS NULL FROM applications.applications WHERE id = $1", applicationId));
    }

    [Fact]
    public async Task Cannot_map_foreign_data_source()
    {
        using var admin = fixture.CreateBrowser();
        await LoginAsync(admin, PlatformOrigin, AdminUsername, AdminPassword);
        var (foreignId, _) = await CreateApplicationAsync(admin);
        var (applicationId, _) = await CreateApplicationAsync(admin);
        await SeedDataSourceAsync(foreignId, "erp");
        var package = PackageZip(1, ("DataOperation", "orders", 1,
            """{"dataSource":"erp","operation":"select","sql":"select 1"}"""));

        // The key exists only in another Application, so the target has no such Data Source.
        using var foreign = await SendPackageAsync(admin, applicationId, package,
            new Dictionary<string, string> { ["erp"] = "erp" });
        Assert.Equal(HttpStatusCode.BadRequest, foreign.StatusCode);
        Assert.Equal("data_source_not_found", await ErrorAsync(foreign));

        // A reference with no mapping at all is refused before anything is written.
        using var unmapped = await SendPackageAsync(admin, applicationId, package);
        Assert.Equal(HttpStatusCode.BadRequest, unmapped.StatusCode);
        Assert.Equal("unmapped_data_source", await ErrorAsync(unmapped));

        Assert.Equal(0L, await AdminScalarAsync<long>(
            "SELECT count(*) FROM applications.releases WHERE application_id = $1", applicationId));
    }

    [Fact]
    public async Task Round_trip_preserves_release_numbers()
    {
        // Elsa's (DefinitionId, Version) index is database-wide, so every run imports its own key.
        var workflowKey = "leave-" + Guid.NewGuid().ToString("N")[..8];
        var sourceId = Guid.NewGuid();
        await SeedSourceReleaseAsync(sourceId, workflowKey);
        var zip = await new ApplicationPackage(ModuleSchemaFixture.ConnectionStringFor("applications"))
            .ExportAsync(sourceId, 1);

        using var admin = fixture.CreateBrowser(await WorkerHostAsync());
        await LoginAsync(admin, PlatformOrigin, AdminUsername, AdminPassword);
        var (applicationId, _) = await CreateApplicationAsync(admin);

        using var response = await SendPackageAsync(admin, applicationId, zip);
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.Created, text);
        var body = JsonDocument.Parse(text).RootElement;
        Assert.Equal(1, body.GetProperty("releaseNo").GetInt32());
        Assert.False(body.GetProperty("active").GetBoolean());
        var hash = body.GetProperty("packageHash").GetString()!;
        Assert.StartsWith("sha256:", hash);
        var pin = Assert.Single(body.GetProperty("workflowPins").EnumerateArray().ToArray());
        Assert.Equal(workflowKey, pin.GetProperty("definitionId").GetString());
        Assert.Equal(3, pin.GetProperty("version").GetInt32());
        var versionId = pin.GetProperty("versionId").GetString()!;
        Assert.NotEmpty(versionId);

        // The Release number and every Definition Version are the package's own.
        Assert.Equal(hash, await AdminScalarAsync<string>(
            "SELECT package_hash FROM applications.releases WHERE application_id = $1 AND release_no = 1",
            applicationId));
        Assert.Equal($"Form/Disclosure@2,Workflow/{workflowKey}@3", await AdminScalarAsync<string>(
            """
            SELECT string_agg(kind || '/' || key || '@' || version, ',' ORDER BY kind, key)
            FROM applications.definition_versions WHERE application_id = $1
            """, applicationId));
        var form = await AdminScalarAsync<string>(
            """
            SELECT content::text FROM applications.definition_versions
            WHERE application_id = $1 AND kind = 'Form' AND key = 'Disclosure' AND version = 2
            """, applicationId);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(ValidForm), JsonNode.Parse(form)));

        // The Workflow version was saved in the target's own Elsa tenant, at the pinned version.
        Assert.Equal(1L, await AdminScalarAsync<long>(
            """
            SELECT count(*) FROM "Elsa"."WorkflowDefinitions"
            WHERE "DefinitionId" = $3 AND "Version" = 3 AND "TenantId" = $1 AND "Id" = $2
            """, applicationId.ToString(), versionId, workflowKey));
    }

    [Fact]
    public async Task Same_release_no_different_hash_refused()
    {
        using var admin = fixture.CreateBrowser();
        await LoginAsync(admin, PlatformOrigin, AdminUsername, AdminPassword);
        var (applicationId, _) = await CreateApplicationAsync(admin);
        var first = PackageZip(7, ("Form", "main", 1, ValidForm));

        using var imported = await SendPackageAsync(admin, applicationId, first);
        Assert.Equal(HttpStatusCode.Created, imported.StatusCode);
        var hash = JsonDocument.Parse(await imported.Content.ReadAsStringAsync()).RootElement
            .GetProperty("packageHash").GetString()!;

        // The same bytes again: the stored pins answer and nothing is written twice.
        using var again = await SendPackageAsync(admin, applicationId, first);
        Assert.Equal(HttpStatusCode.OK, again.StatusCode);
        Assert.Equal(hash, JsonDocument.Parse(await again.Content.ReadAsStringAsync()).RootElement
            .GetProperty("packageHash").GetString());

        // A different package at the same number is refused before anything is written.
        using var conflict = await SendPackageAsync(admin, applicationId,
            PackageZip(7, ("Form", "main", 1, ValidForm.Replace("Name", "Other"))));
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        var body = JsonDocument.Parse(await conflict.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("release_conflict", body.GetProperty("error").GetString());
        Assert.Equal(7, body.GetProperty("releaseNo").GetInt32());

        Assert.Equal(1L, await AdminScalarAsync<long>(
            "SELECT count(*) FROM applications.releases WHERE application_id = $1", applicationId));
        Assert.Equal(1L, await AdminScalarAsync<long>(
            "SELECT count(*) FROM applications.definition_versions WHERE application_id = $1", applicationId));
    }

    [Fact]
    public async Task Import_runs_full_publish_validation()
    {
        using var admin = fixture.CreateBrowser();
        await LoginAsync(admin, PlatformOrigin, AdminUsername, AdminPassword);
        var (applicationId, slug) = await CreateApplicationAsync(admin);
        await PublishDraftAsync(admin, slug, ValidForm);
        Assert.Equal(1, await ActiveReleaseAsync(applicationId));

        var marker = await AuditSeqMarkerAsync();
        using var response = await SendPackageAsync(admin, applicationId,
            PackageZip(2, ("Form", "imported", 1, InvalidForm)), publish: true);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        Assert.NotEmpty(body.GetProperty("errors").EnumerateArray().ToArray());

        // The active Release never moved, and no Publish was audited.
        Assert.Equal(1, await ActiveReleaseAsync(applicationId));
        Assert.Equal(0L, await AuditCountAfterAsync(marker, "release.published"));
        Assert.Equal(1L, await AdminScalarAsync<long>(
            """
            SELECT count(*) FROM applications.releases
            WHERE application_id = $1 AND release_no = 2 AND package_hash IS NOT NULL
            """, applicationId));
    }

    // #503: the same guard as Publish, whatever path stores the Data Model Version.
    [Fact]
    public async Task Import_of_a_switched_entity_is_refused()
    {
        const string model = """{"fields":[{"name":"amount","type":"number","required":true}]}""";
        using var admin = fixture.CreateBrowser();
        await LoginAsync(admin, PlatformOrigin, AdminUsername, AdminPassword);
        var (applicationId, _) = await CreateApplicationAsync(admin);
        using (var first = await SendPackageAsync(admin, applicationId,
                   PackageZip(1, ("DataModel", "Disclosure", 1, model)), publish: true))
            Assert.True(first.StatusCode == HttpStatusCode.OK, await first.Content.ReadAsStringAsync());
        await AdminExecuteAsync(
            """
            INSERT INTO records.storage_switches (application_id, entity, state, requested_by)
            VALUES ($1, 'Disclosure', 'Done', $2)
            """, applicationId, Guid.NewGuid());

        using var response = await SendPackageAsync(admin, applicationId, PackageZip(2,
            ("DataModel", "Disclosure", 2, model.Replace("]}", """,{"name":"note","type":"string"}]}"""))), publish: true);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var error = Assert.Single(JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement
            .GetProperty("errors").EnumerateArray()).GetString();
        Assert.Contains("Storage Mode switch of Entity \"Disclosure\" has started", error);
        Assert.Equal(1, await ActiveReleaseAsync(applicationId));
        Assert.Equal(1L, await AdminScalarAsync<long>(
            "SELECT count(*) FROM records.data_model_versions WHERE application_id = $1", applicationId));
    }

    [Fact]
    public async Task Imported_managed_table_is_created()
    {
        using var admin = fixture.CreateBrowser(await WorkerHostAsync());
        await LoginAsync(admin, PlatformOrigin, AdminUsername, AdminPassword);
        var (applicationId, slug) = await CreateApplicationAsync(admin);

        using var response = await SendPackageAsync(admin, applicationId,
            PackageZip(1, ("DataModel", "Disclosure", 1, ManagedModel)), publish: true);
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, text);
        Assert.True(JsonDocument.Parse(text).RootElement.GetProperty("active").GetBoolean());

        Assert.Equal(1, await ActiveReleaseAsync(applicationId));
        Assert.NotNull(await AdminScalarAsync<string>("SELECT to_regclass($1)::text", $"app_{slug}.\"Disclosure\""));
        Assert.Equal(1L, await AdminScalarAsync<long>(
            """
            SELECT count(*) FROM records.managed_tables
            WHERE schema_name = $1 AND entity = 'Disclosure'
            """, $"app_{slug}"));
    }

    [Fact]
    public async Task Reviewer_imports_and_publishes()
    {
        using var admin = fixture.CreateBrowser();
        await LoginAsync(admin, PlatformOrigin, AdminUsername, AdminPassword);
        var (applicationId, slug) = await CreateApplicationAsync(admin);

        using var reviewer = fixture.CreateBrowser();
        await LoginAsync(reviewer, PlatformOrigin, KeycloakRealm.Username, KeycloakRealm.UserPassword);
        var reviewerSub = await fixture.Realm.GetUserIdAsync(KeycloakRealm.Username);
        await GrantMembershipAsync(admin, slug, reviewerSub, creator: false, reviewer: true);

        using var response = await SendPackageAsync(reviewer, applicationId,
            PackageZip(1, ("Form", "main", 1, ValidForm)), publish: true);
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, text);
        var body = JsonDocument.Parse(text).RootElement;
        Assert.Equal(1, body.GetProperty("releaseNo").GetInt32());
        Assert.True(body.GetProperty("active").GetBoolean());
        Assert.Equal(1, await ActiveReleaseAsync(applicationId));
    }

    [Fact]
    public async Task Creator_cannot_import()
    {
        using var admin = fixture.CreateBrowser();
        await LoginAsync(admin, PlatformOrigin, AdminUsername, AdminPassword);
        var (applicationId, slug) = await CreateApplicationAsync(admin);

        using var creator = fixture.CreateBrowser();
        await LoginAsync(creator, PlatformOrigin, KeycloakRealm.Username, KeycloakRealm.UserPassword);
        var creatorSub = await fixture.Realm.GetUserIdAsync(KeycloakRealm.Username);
        await GrantMembershipAsync(admin, slug, creatorSub, creator: true, reviewer: false);

        using var denied = await SendPackageAsync(creator, applicationId,
            PackageZip(1, ("Form", "main", 1, ValidForm)), publish: true);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        Assert.Equal(0L, await AdminScalarAsync<long>(
            "SELECT count(*) FROM applications.releases WHERE application_id = $1", applicationId));

        // Anonymous callers are challenged before anything is read or written.
        using var anonymous = fixture.CreateBrowser();
        using var unauthenticated = await anonymous.PostAsync(
            new Uri(PlatformOrigin, $"/api/admin/applications/{applicationId}/packages/import"), content: null);
        Assert.Equal(HttpStatusCode.Unauthorized, unauthenticated.StatusCode);
    }

    [Fact]
    public async Task Import_is_audited()
    {
        using var admin = fixture.CreateBrowser();
        await LoginAsync(admin, PlatformOrigin, AdminUsername, AdminPassword);
        var (applicationId, _) = await CreateApplicationAsync(admin);
        await SeedDataSourceAsync(applicationId, "erp-target");
        var package = PackageZip(3, ("DataOperation", "orders", 1,
            """{"dataSource":"erp-source","operation":"select","sql":"select 1"}"""));

        using var response = await SendPackageAsync(admin, applicationId, package,
            new Dictionary<string, string> { ["erp-source"] = "erp-target" });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var hash = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement
            .GetProperty("packageHash").GetString()!;

        // ADR-0023: the audit row committed with the Release row and names the acting user —
        // the admin of this realm, whose id a shared audit table cannot confuse with another's.
        Assert.Equal((await fixture.Realm.GetUserIdAsync(AdminUsername)).ToString(),
            await AdminScalarAsync<string>(
                """
                SELECT actor FROM audit.audit_records
                WHERE event_type = 'package.imported' AND details->>'application' = $1
                ORDER BY seq DESC LIMIT 1
                """, applicationId.ToString()));
        var details = await AdminScalarAsync<string>(
            """
            SELECT details::text FROM audit.audit_records
            WHERE event_type = 'package.imported' AND details->>'application' = $1
            ORDER BY seq DESC LIMIT 1
            """, applicationId.ToString());
        using (var audit = JsonDocument.Parse(details!))
        {
            Assert.Equal(applicationId.ToString(), audit.RootElement.GetProperty("application").GetString());
            Assert.Equal("3", audit.RootElement.GetProperty("release").GetString());
            Assert.Equal(hash, audit.RootElement.GetProperty("packageHash").GetString());
            Assert.Equal("erp-target",
                audit.RootElement.GetProperty("dataSources").GetProperty("erp-source").GetString());
        }

        // The reference in the imported Definition now names the target's own Data Source.
        Assert.Contains("erp-target", await AdminScalarAsync<string>(
            """
            SELECT content::text FROM applications.definition_versions
            WHERE application_id = $1 AND kind = 'DataOperation' AND key = 'orders'
            """, applicationId));
    }

    [Fact]
    public async Task No_publisher_fails_publish()
    {
        await using var host = fixture.CreateHost(new Dictionary<string, string?>
        {
            ["Platform:WorkerUrl"] = "",
            ["Platform:InternalClient:ClientSecret"] = "",
        });
        using var admin = fixture.CreateBrowser(host);
        await LoginAsync(admin, PlatformOrigin, AdminUsername, AdminPassword);
        var (applicationId, slug) = await CreateApplicationAsync(admin);
        await PublishDraftAsync(admin, slug, ValidForm);

        using var response = await SendPackageAsync(admin, applicationId,
            PackageZip(2, ("Workflow", "leave-approval", 1, WorkflowJson("leave-approval"))), publish: true);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("publisher_not_configured", await ErrorAsync(response));
        Assert.Equal(1, await ActiveReleaseAsync(applicationId));
        Assert.Equal(0L, await AdminScalarAsync<long>(
            "SELECT count(*) FROM applications.releases WHERE application_id = $1 AND release_no = 2",
            applicationId));
    }

    // The in-process worker the import and DDL routes need: Elsa, the DDL login and the
    // platform-internal Service Identity of the throwaway realm. Started once per class, with
    // the Api host that talks to it.
    private async Task<WebApplicationFactory<Program>> WorkerHostAsync()
    {
        if (workerHost is not null)
            return workerHost;
        workerHost = fixture.CreateHost(WorkerOverrides(await WorkerAsync()));
        return workerHost;
    }

    // The Elsa and Quartz schemas are migrated once per database; a shared development database
    // already has them, with the runtime role's grants.
    private static async Task EnsureWorkflowSchemaAsync()
    {
        var ready = await AdminScalarAsync<bool>(
            """
            SELECT to_regclass('"Elsa"."WorkflowDefinitions"') IS NOT NULL
               AND to_regclass('quartz.qrtz_triggers') IS NOT NULL
               AND has_table_privilege('egx_workflows', '"Elsa"."WorkflowDefinitions"', 'INSERT')
            """);
        if (ready)
            return;
        await WorkerHost.MigrateWorkflowsAsync(
        [
            $"--Workflows:ConnectionString={PostgresTestSettings.AdminConnectionString}",
            "--Workflows:RuntimeRole=egx_workflows",
        ]);
    }

    private async Task<Uri> WorkerAsync()
    {
        if (workerAddress is not null)
            return workerAddress;
        await EnsureWorkflowSchemaAsync();
        static string Pooled(string module) =>
            ModuleSchemaFixture.ConnectionStringFor(module) + ";Maximum Pool Size=5";
        worker = WorkerHost.Build(
        [
            $"--Workflows:ConnectionString={Pooled("workflows")}",
            $"--Applications:ConnectionString={Pooled("applications")}",
            $"--Applications:AppConnectionString={Pooled("app")}",
            $"--Access:ConnectionString={Pooled("access")}",
            $"--Records:ConnectionString={Pooled("records")}",
            $"--Endpoints:ConnectionString={Pooled("app")}",
            $"--Audit:ConnectionString={Pooled("audit")}",
            $"--Integrations:ConnectionString={Pooled("integrations")}",
            $"--Auth:Authority={fixture.Realm.Authority}",
            "--Auth:RequireHttpsMetadata=false",
            "--Platform:RuntimeAudience=egx-api",
            $"--Platform:DdlConnectionString={PostgresTestSettings.DdlConnectionString}",
            "--Logging:LogLevel:Default=Warning",
        ]);
        await worker.StartAsync();
        workerAddress = new Uri(worker.Services.GetRequiredService<IServer>().Features
            .Get<IServerAddressesFeature>()!.Addresses.Single());
        return workerAddress;
    }

    private static Dictionary<string, string?> WorkerOverrides(Uri address) => new()
    {
        ["Platform:WorkerUrl"] = address.ToString(),
        ["Platform:InternalClient:ClientId"] = KeycloakRealm.PlatformInternalClientId,
        ["Platform:InternalClient:ClientSecret"] = KeycloakRealm.PlatformInternalClientSecret,
    };

    // A package in the #224 shape: manifest.json plus one file per pinned Definition Version.
    private static byte[] PackageZip(int releaseNo,
        params (string Kind, string Key, int Version, string Content)[] definitions) =>
        PackageZip(releaseNo, definitions, null);

    private static byte[] PackageZip(int releaseNo,
        (string Kind, string Key, int Version, string Content)[] definitions, string? extraEntry)
    {
        using var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            AddEntry(archive, "manifest.json", JsonSerializer.Serialize(new
            {
                packageVersion = 1,
                application = new { key = "source", name = "Source" },
                releaseNo,
                definitions = definitions.Select(definition => new
                {
                    kind = definition.Kind,
                    key = definition.Key,
                    version = definition.Version,
                }).ToArray(),
                workflows = Array.Empty<object>(),
                plugins = Array.Empty<object>(),
                contentSha256 = new string('0', 64),
            }));
            foreach (var definition in definitions)
                AddEntry(archive, $"definitions/{definition.Kind}/{definition.Key}.json", definition.Content);
            if (extraEntry is not null)
                AddEntry(archive, extraEntry, "{}");
        }
        return stream.ToArray();
    }

    private static void AddEntry(ZipArchive archive, string name, string content)
    {
        var entry = archive.CreateEntry(name, CompressionLevel.NoCompression);
        using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
        writer.Write(content);
    }

    private async Task<(Guid ApplicationId, string Slug)> CreateApplicationAsync(HttpClient admin)
    {
        var slug = "t" + Guid.NewGuid().ToString("N")[..12];
        using var created = await SendAsync(admin, HttpMethod.Post,
            new Uri(PlatformOrigin, "/api/admin/applications"), new { slug, name = "Import Target" });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        return (await ApplicationIdAsync(slug), slug);
    }

    private static async Task PublishDraftAsync(HttpClient admin, string slug, string content)
    {
        using var draft = await SendAsync(admin, HttpMethod.Put,
            new Uri(PlatformOrigin, $"/api/design/applications/{slug}/draft"), new { content });
        Assert.Equal(HttpStatusCode.NoContent, draft.StatusCode);
        using var published = await SendAsync(admin, HttpMethod.Post,
            new Uri(PlatformOrigin, $"/api/design/applications/{slug}/publish"));
        Assert.True(published.StatusCode == HttpStatusCode.OK, await published.Content.ReadAsStringAsync());
    }

    private static async Task GrantMembershipAsync(HttpClient admin, string slug, Guid userId,
        bool creator, bool reviewer)
    {
        using var granted = await SendAsync(admin, HttpMethod.Put,
            new Uri(PlatformOrigin, $"/api/admin/applications/{slug}/memberships/{userId}"),
            new { creator, reviewer });
        Assert.Equal(HttpStatusCode.NoContent, granted.StatusCode);
    }

    private static async Task<HttpResponseMessage> SendPackageAsync(HttpClient browser, Guid applicationId,
        byte[] package, IReadOnlyDictionary<string, string>? dataSources = null, bool publish = false)
    {
        using var csrf = await browser.GetAsync(new Uri(PlatformOrigin, "/bff/csrf"));
        csrf.EnsureSuccessStatusCode();
        var token = JsonDocument.Parse(await csrf.Content.ReadAsStringAsync()).RootElement
            .GetProperty("token").GetString()!;

        using var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(package);
        file.Headers.ContentType = new MediaTypeHeaderValue("application/zip");
        form.Add(file, "package", "package.zip");
        form.Add(new StringContent(JsonSerializer.Serialize(
            dataSources ?? new Dictionary<string, string>())), "dataSources");
        form.Add(new StringContent(publish ? "true" : "false"), "publish");

        using var request = new HttpRequestMessage(HttpMethod.Post,
            new Uri(PlatformOrigin, $"/api/admin/applications/{applicationId}/packages/import"))
        {
            Content = form,
        };
        request.Headers.TryAddWithoutValidation("X-CSRF-Token", token);
        return await browser.SendAsync(request);
    }

    // Cookie-authenticated writes carry the antiforgery pair, like every SPA call.
    private static async Task<HttpResponseMessage> SendAsync(HttpClient browser, HttpMethod method, Uri url,
        object? body = null)
    {
        using var csrf = await browser.GetAsync(new Uri(url, "/bff/csrf"));
        csrf.EnsureSuccessStatusCode();
        var token = JsonDocument.Parse(await csrf.Content.ReadAsStringAsync()).RootElement
            .GetProperty("token").GetString()!;

        using var request = new HttpRequestMessage(method, url);
        if (body is not null)
            request.Content = JsonContent.Create(body);
        request.Headers.TryAddWithoutValidation("X-CSRF-Token", token);
        return await browser.SendAsync(request);
    }

    private static async Task LoginAsync(HttpClient browser, Uri origin, string username, string password)
    {
        var attempt = await KeycloakBrowser.TryLoginAsync(
            browser, new Uri(origin, "/bff/login"), username, password);
        Assert.True(attempt.LoggedIn, $"Login as {username} did not complete.");
    }

    private static async Task<string?> ErrorAsync(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement
            .GetProperty("error").GetString();

    private static async Task<Guid> ApplicationIdAsync(string slug) =>
        await AdminScalarAsync<Guid>("SELECT id FROM applications.applications WHERE slug = $1", slug);

    private static async Task<int> ActiveReleaseAsync(Guid applicationId) =>
        await AdminScalarAsync<int>("SELECT active_release FROM applications.applications WHERE id = $1",
            applicationId);

    private static async Task<long> AuditSeqMarkerAsync() =>
        await AdminScalarAsync<long>("SELECT coalesce(max(seq), 0) FROM audit.audit_records");

    private static Task<long> AuditCountAfterAsync(long marker, string eventType) =>
        AdminScalarAsync<long>(
            "SELECT count(*) FROM audit.audit_records WHERE seq > $1 AND event_type = $2", marker, eventType);

    private static Task SeedDataSourceAsync(Guid applicationId, string key) =>
        AdminExecuteAsync(
            """
            INSERT INTO integrations.data_sources
                (application_id, key, name, kind, mode, is_production, secret_reference,
                 allowed_hosts, settings, created_by)
            VALUES ($1, $2, $2, 'postgres', 'read_only', false, 'ref/' || $2,
                    ARRAY['db.internal:5432'], '{}'::jsonb, $3)
            """, applicationId, key, Guid.NewGuid());

    // A source Application whose Release 1 pins a Form at Version 2 and a Workflow at Version 3,
    // the way an exported Application looks (#224).
    private static async Task SeedSourceReleaseAsync(Guid applicationId, string workflowKey)
    {
        var manifest = JsonSerializer.Serialize(new
        {
            schemaVersion = 2,
            definitions = new[]
            {
                new { kind = "Form", key = "Disclosure", version = 2 },
                new { kind = "Workflow", key = workflowKey, version = 3 },
            },
            workflows = new[]
            {
                new { definitionId = workflowKey, version = 3, versionId = Guid.NewGuid().ToString() },
            },
        });
        await AdminExecuteAsync(
            """
            INSERT INTO applications.applications (id, slug, name, active_release)
            VALUES ($1, $2, 'Source', 1)
            """, applicationId, "s" + applicationId.ToString("N")[..12]);
        await AdminExecuteAsync(
            """
            INSERT INTO applications.releases (application_id, release_no, manifest, published_by)
            VALUES ($1, 1, $2::jsonb, $3)
            """, applicationId, manifest, Guid.NewGuid());
        await AdminExecuteAsync(
            """
            INSERT INTO applications.definition_versions
                (application_id, kind, key, version, draft_revision, content, published_by)
            VALUES ($1, 'Form', 'Disclosure', 2, 1, $2::jsonb, $3)
            """, applicationId, ValidForm, Guid.NewGuid());
        await AdminExecuteAsync(
            """
            INSERT INTO applications.definition_versions
                (application_id, kind, key, version, draft_revision, content, published_by)
            VALUES ($1, 'Workflow', $4, 3, 1, $2::jsonb, $3)
            """, applicationId, WorkflowJson(workflowKey), Guid.NewGuid(), workflowKey);
    }

    private static async Task<T> AdminScalarAsync<T>(string sql, params object[] args)
    {
        await using var conn = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        foreach (var arg in args)
            cmd.Parameters.AddWithValue(arg);
        var result = await cmd.ExecuteScalarAsync();
        return result is null or DBNull ? default! : (T)result;
    }

    private static async Task AdminExecuteAsync(string sql, params object[] args)
    {
        await using var conn = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        foreach (var arg in args)
            cmd.Parameters.AddWithValue(arg);
        await cmd.ExecuteNonQueryAsync();
    }
}
