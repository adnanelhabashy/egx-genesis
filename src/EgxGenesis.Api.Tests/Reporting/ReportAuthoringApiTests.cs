using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using EgxGenesis.Api.Tests.Bff;
using EgxGenesis.Modules.Access;
using EgxGenesis.Modules.Applications;
using EgxGenesis.Worker;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace EgxGenesis.Api.Tests.Reporting;

[Collection("Postgres")]
public sealed class ReportAuthoringApiTests(BffLoginFixture fixture) : IClassFixture<BffLoginFixture>, IAsyncLifetime
{
    private static readonly Uri PlatformOrigin = new($"https://{BffLoginFixture.PlatformDomain}");
    private ReportingFixture reporting = null!;
    private WebApplication? worker;
    private WebApplicationFactory<Program>? host;

    public async Task InitializeAsync()
    {
        reporting = new ReportingFixture();
        await reporting.InitializeAsync();
        worker = WorkerHost.Build(
        [
            $"--Applications:ConnectionString={ModuleSchemaFixture.ConnectionStringFor("applications")}",
            $"--Access:ConnectionString={ModuleSchemaFixture.ConnectionStringFor("access")}",
            $"--Records:ConnectionString={ModuleSchemaFixture.ConnectionStringFor("records")}",
            $"--Endpoints:ConnectionString={ModuleSchemaFixture.ConnectionStringFor("app")}",
            $"--Audit:ConnectionString={ModuleSchemaFixture.ConnectionStringFor("audit")}",
            $"--Auth:Authority={fixture.Realm.Authority}",
            "--Auth:RequireHttpsMetadata=false",
            "--Platform:RuntimeAudience=egx-api",
            $"--Platform:DdlConnectionString={PostgresTestSettings.DdlConnectionString}",
        ], services => services.RemoveAll<IHostedService>());
        await worker.StartAsync();
        var address = worker.Services.GetRequiredService<IServer>().Features
            .Get<IServerAddressesFeature>()!.Addresses.Single();
        host = fixture.CreateHost(new Dictionary<string, string?>
        {
            ["Platform:WorkerUrl"] = new Uri(address).ToString(),
        }).WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.AddHttpClient(nameof(ReleaseRefreshClient))
                .ConfigurePrimaryHttpMessageHandler(() => new OkHandler())));
    }

    public async Task DisposeAsync()
    {
        await reporting.DisposeAsync();
        if (host is not null) await host.DisposeAsync();
        if (worker is not null)
        {
            await worker.StopAsync();
            await worker.DisposeAsync();
        }
    }

    [Fact]
    public async Task Wizard_lists_only_readable_views()
    {
        var (appId, slug, _) = await reporting.SeedReportAppAsync("orders-by-partner");
        var access = host!.Services.GetRequiredService<IAccess>();
        var userId = await fixture.Realm.GetUserIdAsync(KeycloakRealm.Username);
        await access.GrantMembershipAsync(appId, userId, creator: true, reviewer: false);

        await ReportingFixture.ExecuteAsync(
            "INSERT INTO records.reporting_views (application_id, release_no, definition_key, entity, role_name, view_name, columns) VALUES ($1, 1, 'orders_other', 'Order', 'other_role', 'v_other', ARRAY['amount'])",
            appId);

        var origin = PlatformOrigin;
        await fixture.Realm.AllowOriginAsync(origin);

        using var browser = fixture.CreateBrowser(host);
        await LoginAsync(browser, origin);
        using var response = await browser.GetAsync(new Uri(origin, "/api/design/applications/" + slug + "/reporting-views"));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Empty(doc.RootElement.GetProperty("views").EnumerateArray());

        using var deniedPreview = await SendAsync(browser, new Uri(origin, "/api/design/applications/" + slug + "/reports/orders-by-partner/preview"),
            new { format = "pdf" });
        Assert.Equal(HttpStatusCode.NotFound, deniedPreview.StatusCode);

        await access.GrantRoleToUserAsync(appId, "reader", userId);
        using var allowed = await browser.GetAsync(new Uri(origin, "/api/design/applications/" + slug + "/reporting-views"));
        using var allowedDoc = JsonDocument.Parse(await allowed.Content.ReadAsStringAsync());
        var keys = allowedDoc.RootElement.GetProperty("views").EnumerateArray()
            .Select(v => v.GetProperty("key").GetString()).ToArray();
        Assert.Equal(["orders_reader"], keys);
        var fields = allowedDoc.RootElement.GetProperty("views")[0].GetProperty("fields").EnumerateArray()
            .Select(f => f.GetProperty("name").GetString()).ToArray();
        Assert.Equal(["amount", "label"], fields);
    }

    [Fact]
    public async Task Report_authoring_creates_lists_and_duplicates_drafts()
    {
        var (appId, slug, _) = await SeedCreatorAsync();
        var origin = PlatformOrigin;
        using var browser = fixture.CreateBrowser(host);
        await LoginAsync(browser, origin);
        var url = new Uri(origin, "/api/design/applications/" + slug + "/reports");

        using var created = await SendAsync(browser, url, new
        {
            view = "orders_reader", template = "List", title = "Company disclosures", key = "company-disclosures", rightToLeft = true,
        });
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);
        var draft = await reporting.Applications.GetDraftAsync(appId, new DefinitionKey(DefinitionKind.Report, "company-disclosures"));
        Assert.NotNull(draft);
        using var content = JsonDocument.Parse(draft.Content);
        Assert.Equal("ar-EG", content.RootElement.GetProperty("layout").GetString()!.Contains("ar-EG") ? "ar-EG" : null);

        using var list = await browser.GetAsync(url);
        Assert.Equal(HttpStatusCode.OK, list.StatusCode);
        using var listDoc = JsonDocument.Parse(await list.Content.ReadAsStringAsync());
        var row = listDoc.RootElement.GetProperty("reports").EnumerateArray()
            .Single(r => r.GetProperty("key").GetString() == "company-disclosures");
        Assert.Equal("draft", row.GetProperty("state").GetString());
        Assert.Equal("orders_reader", row.GetProperty("view").GetString());

        using var duplicate = await SendAsync(browser, new Uri(url, url + "/company-disclosures/duplicate"),
            new { key = "company-disclosures-copy" });
        Assert.Equal(HttpStatusCode.OK, duplicate.StatusCode);
        Assert.NotNull(await reporting.Applications.GetDraftAsync(appId, new DefinitionKey(DefinitionKind.Report, "company-disclosures-copy")));

        using var conflict = await SendAsync(browser, url, new
        {
            view = "orders_reader", template = "List", title = "Duplicate key", key = "company-disclosures", rightToLeft = false,
        });
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
    }

    [Fact]
    public async Task Report_save_rejects_unsafe_layout()
    {
        var (_, slug, _) = await SeedCreatorAsync();
        var origin = PlatformOrigin;
        using var browser = fixture.CreateBrowser(host);
        await LoginAsync(browser, origin);
        var definitionUrl = new Uri(origin, $"/api/design/applications/{slug}/definitions/Report/unsafe-report");
        const string layout = """<Report Width="6in" Name="x"><DataSources><SqlDataSource Name="ds" ConnectionString="Host=db" SelectCommand="SELECT * FROM records.business_records" /></DataSources></Report>""";
        using var response = await SendAsync(browser, definitionUrl, new
        {
            content = JsonSerializer.Serialize(new { title = "Unsafe", view = "orders_reader", parameters = Array.Empty<object>(), layout }),
            expectedRevision = 0,
        }, HttpMethod.Put);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("report_layout_unsafe", doc.RootElement.GetProperty("error").GetString());
    }

    [Fact]
    public async Task Designer_save_is_a_draft_revision()
    {
        var (appId, slug, _) = await SeedCreatorAsync();
        var origin = PlatformOrigin;
        using var browser = fixture.CreateBrowser(host);
        await LoginAsync(browser, origin);
        var definitionUrl = new Uri(origin, $"/api/design/applications/{slug}/definitions/Report/draft-revision-report");
        var content = JsonSerializer.Serialize(new
        {
            title = "Draft revision",
            view = "orders_reader",
            parameters = Array.Empty<object>(),
            layout = ReportingFixture.DefaultLayout,
        });

        using var created = await SendAsync(browser, definitionUrl, new { content, expectedRevision = 0 }, HttpMethod.Put);
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);
        var revision = JsonDocument.Parse(await created.Content.ReadAsStringAsync())
            .RootElement.GetProperty("revision").GetInt32();

        using var saved = await SendAsync(browser, definitionUrl, new { content, expectedRevision = revision }, HttpMethod.Put);
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        var next = JsonDocument.Parse(await saved.Content.ReadAsStringAsync()).RootElement.GetProperty("revision").GetInt32();
        Assert.Equal(revision + 1, next);
        var draft = await reporting.Applications.GetDraftAsync(appId, new DefinitionKey(DefinitionKind.Report, "draft-revision-report"));
        Assert.Equal(next, draft!.Revision);

        using var stale = await SendAsync(browser, definitionUrl, new { content, expectedRevision = revision }, HttpMethod.Put);
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
    }

    [SkippableFact]
    public async Task Preview_reads_only_its_view()
    {
        Skip.IfNot(ReportingFixture.MirrorAvailable, "Requires the licensed Telerik mirror.");
        var (appId, slug, _) = await SeedCreatorAsync();
        var origin = PlatformOrigin;
        using var browser = fixture.CreateBrowser(host);
        await LoginAsync(browser, origin);

        using var preview = await SendAsync(browser,
            new Uri(origin, $"/api/design/applications/{slug}/reports/orders-by-partner/preview"), new { format = "pdf" });
        Assert.True(preview.StatusCode == HttpStatusCode.OK, await preview.Content.ReadAsStringAsync());
        Assert.Equal("application/pdf", preview.Content.Headers.ContentType?.MediaType);
        Assert.Equal("%PDF", System.Text.Encoding.ASCII.GetString((await preview.Content.ReadAsByteArrayAsync())[..4]));
        Assert.True(await ReportingFixture.QueryAsync<long>(
            "SELECT count(*) FROM audit.audit_records WHERE event_type = 'report.run' AND details->>'report_key' = 'orders-by-partner'") >= 1);
    }

    private async Task<(Guid AppId, string Slug, string ViewName)> SeedCreatorAsync()
    {
        var (appId, slug, viewName) = await reporting.SeedReportAppAsync("orders-by-partner");
        var access = host!.Services.GetRequiredService<IAccess>();
        var userId = await fixture.Realm.GetUserIdAsync(KeycloakRealm.Username);
        await access.GrantMembershipAsync(appId, userId, creator: true, reviewer: false);
        await access.GrantRoleToUserAsync(appId, "reader", userId);
        await fixture.Realm.AllowOriginAsync(PlatformOrigin);
        return (appId, slug, viewName);
    }

    private static async Task LoginAsync(HttpClient browser, Uri origin)
    {
        var attempt = await KeycloakBrowser.TryLoginAsync(browser, new Uri(origin, "/bff/login"),
            KeycloakRealm.Username, KeycloakRealm.UserPassword);
        Assert.True(attempt.LoggedIn, "Login did not complete.");
    }

    private static async Task<HttpResponseMessage> SendAsync(HttpClient browser, Uri url, object body,
        HttpMethod? method = null)
    {
        var token = await BffLoginFixture.CsrfTokenAsync(browser, url);
        using var request = new HttpRequestMessage(method ?? HttpMethod.Post, url) { Content = JsonContent.Create(body) };
        request.Headers.TryAddWithoutValidation("X-CSRF-Token", token);
        return await browser.SendAsync(request);
    }

    private sealed class OkHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
    }
}
