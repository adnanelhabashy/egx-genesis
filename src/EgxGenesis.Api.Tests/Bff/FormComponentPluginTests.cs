using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using EgxGenesis.Api.Tests.Bff;
using EgxGenesis.Modules.Access;
using EgxGenesis.Modules.Applications;
using EgxGenesis.Modules.Records;
using EgxGenesis.Plugins;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace EgxGenesis.Api.Tests.Bff;

// Form component Code Plugins (#238, ADR-0056): the stars component is built into the
// platform bundles, its manifest and TypeScript list agree, the palette route and Publish
// honour per-Application enablement, and a Release keeps serving after disable.
[Collection("Postgres")]
public sealed class FormComponentPluginTests(BffLoginFixture fixture) : IClassFixture<BffLoginFixture>
{
    private static readonly Uri PlatformOrigin = new($"https://{BffLoginFixture.PlatformDomain}");
    private const string AdminUsername = "sara.adel";
    private const string AdminPassword = "sara-dev-only";
    private const string StarsPluginId = "egx.stars";
    private const string StarsForm = """
        {"display":"form","components":[{"type":"stars","key":"stars","label":"تقييم (Stars)"}]}
        """;
    private const string StarsModel = """
        {"fields":[{"name":"rating","type":"integer","required":true,"min":1,"max":5}]}
        """;
    private const string BoundStarsForm = """
        {"display":"form","entity":"Review","components":[
          {"type":"stars","key":"rating","label":"Rating","validate":{"required":true}}
        ]}
        """;

    [Fact]
    public void Plugin_manifest_matches_adapter()
    {
        var manifest = JsonNode.Parse(
            File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "stars-plugin.json")))!.AsObject();

        Assert.Equal(FormComponentAdapter.Stars.Id, manifest["id"]!.GetValue<string>());
        Assert.Equal("FormComponent", manifest["kind"]!.GetValue<string>());
        Assert.Equal(FormComponentAdapter.Stars.Key, manifest["key"]!.GetValue<string>());
        Assert.Equal(FormComponentAdapter.StarsPlugin.Version, manifest["version"]!.GetValue<string>());
        Assert.Equal(FormComponentAdapter.StarsPlugin.Licence, manifest["licence"]!.GetValue<string>());
        Assert.Equal(FormComponentAdapter.StarsPlugin.MinimumPlatformVersion,
            manifest["minimumPlatformVersion"]!.GetValue<string>());
        Assert.Empty(manifest["contributions"]!.AsArray());
    }

    [Fact]
    public async Task Adapter_maps_known_and_enabled_plugin_ids_to_component_keys()
    {
        var stars = new HashSet<string>(StringComparer.Ordinal) { "egx.stars" };
        var none = new HashSet<string>(StringComparer.Ordinal);

        var enabled = new FormComponentAdapter(new FakeRegistry(stars, stars));
        Assert.Equal(["stars"], enabled.KnownComponents());
        Assert.Equal(["stars"], await enabled.EnabledComponentsAsync(Guid.NewGuid()));

        var disabled = new FormComponentAdapter(new FakeRegistry(stars, none));
        Assert.Equal(["stars"], disabled.KnownComponents());
        Assert.Empty(await disabled.EnabledComponentsAsync(Guid.NewGuid()));

        var other = new FormComponentAdapter(new FakeRegistry(
            new HashSet<string>(StringComparer.Ordinal) { "egx.other" },
            new HashSet<string>(StringComparer.Ordinal) { "egx.other" }));
        Assert.Empty(other.KnownComponents());
        Assert.Empty(await other.EnabledComponentsAsync(Guid.NewGuid()));
    }

    [Fact]
    public async Task Enabled_component_publishes()
    {
        using var admin = fixture.CreateBrowser();
        await LoginAsync(admin, PlatformOrigin, AdminUsername, AdminPassword);
        var slug = await CreateApplicationAsync(admin);
        var applicationId = await ApplicationIdAsync(slug);
        await EnablePluginAsync(admin, applicationId, StarsPluginId, true);

        using var draft = await SendAsync(admin, HttpMethod.Put, DesignUrl(PlatformOrigin, slug, "draft"),
            new { content = StarsForm });
        Assert.Equal(HttpStatusCode.NoContent, draft.StatusCode);
        using var published = await SendAsync(admin, HttpMethod.Post,
            DesignUrl(PlatformOrigin, slug, "publish"));
        Assert.Equal(HttpStatusCode.OK, published.StatusCode);
        Assert.Equal(1, JsonDocument.Parse(await published.Content.ReadAsStringAsync())
            .RootElement.GetProperty("release").GetInt32());

        var applications = fixture.Factory.Services.GetRequiredService<IApplications>();
        var active = await applications.GetActiveDefinitionAsync(applicationId, DefinitionKind.Form, "main");
        Assert.NotNull(active);
        Assert.Equal("stars", JsonNode.Parse(active!.Content)!["components"]![0]!["type"]!.GetValue<string>());
    }

    [Fact]
    public async Task Disabled_component_fails_publish()
    {
        using var admin = fixture.CreateBrowser();
        await LoginAsync(admin, PlatformOrigin, AdminUsername, AdminPassword);
        var enabledSlug = await CreateApplicationAsync(admin);
        var disabledSlug = await CreateApplicationAsync(admin);
        var disabledId = await ApplicationIdAsync(disabledSlug);
        await EnablePluginAsync(admin, await ApplicationIdAsync(enabledSlug), StarsPluginId, true);

        using var draft = await SendAsync(admin, HttpMethod.Put,
            DesignUrl(PlatformOrigin, disabledSlug, "draft"), new { content = StarsForm });
        Assert.Equal(HttpStatusCode.NoContent, draft.StatusCode);
        using var rejected = await SendAsync(admin, HttpMethod.Post,
            DesignUrl(PlatformOrigin, disabledSlug, "publish"));
        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        var body = JsonDocument.Parse(await rejected.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("invalid_form", body.GetProperty("error").GetString());
        Assert.Contains(body.GetProperty("errors").EnumerateArray().Select(error => error.GetString()!),
            error => error.Contains("component 'stars' is not enabled for this Application"));
        Assert.Equal(0L, await AdminScalarAsync<long>(
            "SELECT count(*) FROM applications.releases WHERE application_id = $1", disabledId));
        var applications = fixture.Factory.Services.GetRequiredService<IApplications>();
        Assert.Null(await applications.GetActiveReleaseNoAsync(disabledId));
    }

    [Fact]
    public async Task Release_keeps_serving_after_disable_and_next_publish_is_refused()
    {
        using var admin = fixture.CreateBrowser();
        await LoginAsync(admin, PlatformOrigin, AdminUsername, AdminPassword);
        var slug = await CreateApplicationAsync(admin);
        var applicationId = await ApplicationIdAsync(slug);
        await EnablePluginAsync(admin, applicationId, StarsPluginId, true);

        var applications = fixture.Factory.Services.GetRequiredService<IApplications>();
        var adminSub = await SubOfAsync(AdminUsername);
        await applications.SaveDraftAsync(applicationId, adminSub, DefinitionKind.DataModel, "Review",
            StarsModel, 0);
        await applications.SaveDraftAsync(applicationId, adminSub, DefinitionKind.Form, "main",
            BoundStarsForm, 0);
        using var published = await SendAsync(admin, HttpMethod.Post,
            DesignUrl(PlatformOrigin, slug, "publish"));
        Assert.Equal(HttpStatusCode.OK, published.StatusCode);

        // Disabling the plugin leaves the published Release and its Form active.
        await EnablePluginAsync(admin, applicationId, StarsPluginId, false);
        var active = await applications.GetActiveDefinitionAsync(applicationId, DefinitionKind.Form, "main");
        Assert.NotNull(active);
        Assert.Equal("stars", JsonNode.Parse(active!.Content)!["components"]![0]!["type"]!.GetValue<string>());

        // Submissions to that Release still work and the server validates the stars value.
        var access = fixture.Factory.Services.GetRequiredService<IAccess>();
        await access.GrantMembershipAsync(applicationId, adminSub, creator: false, reviewer: false);
        await access.DefineRoleAsync(applicationId, "stars-clerk");
        await access.GrantPermissionAsync(applicationId, "stars-clerk", "create", "Review");
        await access.GrantPermissionAsync(applicationId, "stars-clerk", "write", "Review", "rating");
        await access.GrantRoleToUserAsync(applicationId, "stars-clerk", adminSub);
        var records = fixture.Factory.Services.GetRequiredService<IRecords>();
        var saved = await records.CreateAsync(applicationId, adminSub, [], "Review", 1,
            """{"rating":4}""", active.Content);
        Assert.Equal(RecordOutcome.Ok, saved.Outcome);
        var invalid = await records.CreateAsync(applicationId, adminSub, [], "Review", 1,
            """{"rating":6}""", active.Content);
        Assert.Equal(RecordOutcome.Invalid, invalid.Outcome);

        // A changed Form containing stars cannot be published while the plugin is disabled.
        await applications.SaveDraftAsync(applicationId, adminSub, DefinitionKind.Form, "main",
            BoundStarsForm.Replace("Rating", "Rating v2"), 1);
        using var rejected = await SendAsync(admin, HttpMethod.Post,
            DesignUrl(PlatformOrigin, slug, "publish"));
        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        var body = JsonDocument.Parse(await rejected.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("invalid_form", body.GetProperty("error").GetString());
        Assert.Contains(body.GetProperty("errors").EnumerateArray().Select(error => error.GetString()!),
            error => error.Contains("component 'stars' is not enabled for this Application"));
        Assert.Equal(1, await applications.GetActiveReleaseNoAsync(applicationId));
    }

    [Fact]
    public async Task Design_plugin_route_is_authorized_scoped_and_validates_kind()
    {
        using var admin = fixture.CreateBrowser();
        await LoginAsync(admin, PlatformOrigin, AdminUsername, AdminPassword);
        var slugA = await CreateApplicationAsync(admin);
        var slugB = await CreateApplicationAsync(admin);
        await EnablePluginAsync(admin, await ApplicationIdAsync(slugA), StarsPluginId, true);

        using var listedA = await admin.GetAsync(PluginUrl(slugA));
        Assert.Equal(HttpStatusCode.OK, listedA.StatusCode);
        Assert.Equal(["stars"], JsonDocument.Parse(await listedA.Content.ReadAsStringAsync())
            .RootElement.GetProperty("keys").EnumerateArray().Select(key => key.GetString()!).ToArray());
        using var listedB = await admin.GetAsync(PluginUrl(slugB));
        Assert.Equal(HttpStatusCode.OK, listedB.StatusCode);
        Assert.Empty(JsonDocument.Parse(await listedB.Content.ReadAsStringAsync())
            .RootElement.GetProperty("keys").EnumerateArray());

        using var missingKind = await admin.GetAsync(
            new Uri(PlatformOrigin, $"/api/design/applications/{slugA}/plugins"));
        Assert.Equal(HttpStatusCode.BadRequest, missingKind.StatusCode);
        using var unknownKind = await admin.GetAsync(
            new Uri(PlatformOrigin, $"/api/design/applications/{slugA}/plugins?kind=Bogus"));
        Assert.Equal(HttpStatusCode.BadRequest, unknownKind.StatusCode);

        // A user with no role on the Application is refused (deny by default).
        using var outsider = fixture.CreateBrowser();
        await LoginAsync(outsider, PlatformOrigin, KeycloakRealm.Username, KeycloakRealm.UserPassword);
        using var denied = await outsider.GetAsync(PluginUrl(slugA));
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
    }

    [Fact]
    public async Task Import_does_not_enable_plugins_and_publish_waits_for_enable()
    {
        using var admin = fixture.CreateBrowser();
        await LoginAsync(admin, PlatformOrigin, AdminUsername, AdminPassword);
        var slug = await CreateApplicationAsync(admin);
        var applicationId = await ApplicationIdAsync(slug);
        var package = PackageZip(1,
            ("DataModel", "Review", 1, StarsModel),
            ("Form", "main", 1, BoundStarsForm));

        using var imported = await SendPackageAsync(admin, applicationId, package, publish: false);
        Assert.Equal(HttpStatusCode.Created, imported.StatusCode);
        Assert.Equal(0L, await AdminScalarAsync<long>(
            "SELECT count(*) FROM applications.enabled_plugins WHERE application_id = $1", applicationId));

        using var refused = await SendPackageAsync(admin, applicationId, package, publish: true);
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Contains(JsonDocument.Parse(await refused.Content.ReadAsStringAsync())
            .RootElement.GetProperty("errors").EnumerateArray().Select(error => error.GetString()!),
            error => error.Contains("component 'stars' is not enabled for this Application"));
        var applications = fixture.Factory.Services.GetRequiredService<IApplications>();
        Assert.Null(await applications.GetActiveReleaseNoAsync(applicationId));
        Assert.Equal(0L, await AdminScalarAsync<long>(
            "SELECT count(*) FROM applications.enabled_plugins WHERE application_id = $1", applicationId));

        await EnablePluginAsync(admin, applicationId, StarsPluginId, true);
        using var published = await SendPackageAsync(admin, applicationId, package, publish: true);
        Assert.Equal(HttpStatusCode.OK, published.StatusCode);
        Assert.True(JsonDocument.Parse(await published.Content.ReadAsStringAsync())
            .RootElement.GetProperty("active").GetBoolean());
        Assert.Equal(1, await applications.GetActiveReleaseNoAsync(applicationId));
    }

    private static Uri PluginUrl(string slug) =>
        new(PlatformOrigin, $"/api/design/applications/{slug}/plugins?kind=FormComponent");

    private static async Task EnablePluginAsync(HttpClient admin, Guid applicationId, string pluginId,
        bool enabled)
    {
        using var response = await SendAsync(admin, HttpMethod.Put,
            new Uri(PlatformOrigin, $"/api/admin/applications/{applicationId}/plugins/{pluginId}"),
            new { enabled });
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
    }

    private async Task<string> CreateApplicationAsync(HttpClient admin)
    {
        var slug = "s" + Guid.NewGuid().ToString("N")[..12];
        using var created = await SendAsync(admin, HttpMethod.Post,
            new Uri(PlatformOrigin, "/api/admin/applications"), new { slug, name = "Stars Target" });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        return slug;
    }

    private static async Task LoginAsync(HttpClient browser, Uri origin, string username, string password)
    {
        var attempt = await KeycloakBrowser.TryLoginAsync(browser, new Uri(origin, "/bff/login"),
            username, password);
        Assert.True(attempt.LoggedIn, $"Login as {username} did not complete.");
    }

    private static async Task<HttpResponseMessage> SendAsync(HttpClient browser, HttpMethod method,
        Uri url, object? body = null)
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

    private static async Task<HttpResponseMessage> SendPackageAsync(HttpClient browser, Guid applicationId,
        byte[] package, bool publish)
    {
        using var csrf = await browser.GetAsync(new Uri(PlatformOrigin, "/bff/csrf"));
        csrf.EnsureSuccessStatusCode();
        var token = JsonDocument.Parse(await csrf.Content.ReadAsStringAsync())
            .RootElement.GetProperty("token").GetString()!;
        using var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(package);
        file.Headers.ContentType = new MediaTypeHeaderValue("application/zip");
        form.Add(file, "package", "package.zip");
        form.Add(new StringContent("{}"), "dataSources");
        form.Add(new StringContent(publish ? "true" : "false"), "publish");
        using var request = new HttpRequestMessage(HttpMethod.Post,
            new Uri(PlatformOrigin, $"/api/admin/applications/{applicationId}/packages/import"))
        {
            Content = form,
        };
        request.Headers.TryAddWithoutValidation("X-CSRF-Token", token);
        return await browser.SendAsync(request);
    }

    private static byte[] PackageZip(int releaseNo,
        params (string Kind, string Key, int Version, string Content)[] definitions)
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
        }
        return stream.ToArray();
    }

    private static void AddEntry(ZipArchive archive, string name, string content)
    {
        var entry = archive.CreateEntry(name, CompressionLevel.NoCompression);
        using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
        writer.Write(content);
    }

    private static Uri DesignUrl(Uri origin, string slug, string operation) =>
        new(origin, $"/api/design/applications/{slug}/{operation}");

    private static async Task<Guid> ApplicationIdAsync(string slug) =>
        await AdminScalarAsync<Guid>("SELECT id FROM applications.applications WHERE slug = $1", slug);

    private static async Task<Guid> SubOfAsync(string username) =>
        Guid.Parse(await AdminScalarAsync<string>(
            """
            SELECT actor FROM audit.audit_records
            WHERE event_type = 'login' AND details->>'username' = $1
            ORDER BY seq DESC LIMIT 1
            """, username));

    private static async Task<T> AdminScalarAsync<T>(string sql, params object[] args)
    {
        await using var conn = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        foreach (var arg in args) cmd.Parameters.AddWithValue(arg);
        return (T)(await cmd.ExecuteScalarAsync())!;
    }

    private sealed class FakeRegistry(IReadOnlySet<string> known, IReadOnlySet<string> enabled)
        : IPluginRegistry
    {
        public IReadOnlySet<string> Known(PluginKind kind) =>
            kind == PluginKind.FormComponent ? known : new HashSet<string>(StringComparer.Ordinal);

        public Task<IReadOnlySet<string>> EnabledAsync(Guid applicationId, PluginKind kind,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlySet<string>>(
                kind == PluginKind.FormComponent ? enabled : new HashSet<string>(StringComparer.Ordinal));
    }
}
