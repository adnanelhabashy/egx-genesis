using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using EgxGenesis.Api.Tests.Bff;
using EgxGenesis.Modules.Applications;
using EgxGenesis.Modules.Records;
using EgxGenesis.Reporting;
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
public sealed class ReportingTests(ReportingFixture fixture) : IClassFixture<ReportingFixture>
{
    [Fact]
    public async Task Report_reads_only_its_view()
    {
        var result = await fixture.Reports.RunAsync(fixture.HrId, fixture.AdminId, ["reader"], "orders-raw",
            new Dictionary<string, string?>(), ReportFormat.Pdf);
        Assert.Equal(ReportRunOutcome.InvalidSource, result.Outcome);
        Assert.Equal("reporting_view_required", result.Error);
    }

    [Fact]
    public async Task Report_definition_in_release()
    {
        var (appId, _, _) = await fixture.SeedReportAppAsync("orders-by-partner");
        var definition = await fixture.Applications.GetActiveDefinitionAsync(appId, DefinitionKind.Report,
            "orders-by-partner");
        Assert.NotNull(definition);
        Assert.Equal(1, definition.Version);
        Assert.Equal("Orders by Partner", ReportDefinitionParser.Parse(definition.Content)!.Title);

        var slug = $"bad{Guid.NewGuid():N}"[..12];
        var bad = (await fixture.Applications.CreateAsync(slug, "Bad Report"))!;
        await fixture.SaveDraftAsync(bad.Id, DefinitionKind.Report, "raw",
            """{"title":"Raw","view":"records.business_records","parameters":[],"layout":"<Report />"}""");
        var drafts = await fixture.Applications.GetChangedDraftsAsync(bad.Id);
        var error = await Assert.ThrowsAsync<ReportingViewValidationException>(() =>
            DefinitionValidator.ValidateAsync(bad.Id, drafts, fixture.Records, fixture.Applications));
        Assert.Equal("reporting_view_required", error.Code);
        Assert.Empty(await fixture.Applications.GetActiveDefinitionsAsync(bad.Id));
    }
}

[Collection("Postgres")]
public sealed class ReportingApiTests(BffLoginFixture fixture) : IClassFixture<BffLoginFixture>, IAsyncLifetime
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

    [SkippableFact]
    public async Task Report_run_audited()
    {
        Skip.IfNot(ReportingFixture.MirrorAvailable, "Requires the licensed Telerik mirror.");
        var (appId, slug, _) = await reporting.SeedReportAppAsync("orders-by-partner", withParameters: true);
        var origin = new Uri($"https://{slug}.egx.test");
        await fixture.Realm.AllowOriginAsync(origin);
        var access = host!.Services.GetRequiredService<EgxGenesis.Modules.Access.IAccess>();
        var userId = await fixture.Realm.GetUserIdAsync(KeycloakRealm.Username);
        await access.GrantMembershipAsync(appId, userId, creator: false, reviewer: false);
        await access.GrantRoleToUserAsync(appId, "reader", userId);

        using var browser = fixture.CreateBrowser(host);
        await LoginAsync(browser, origin);
        var before = await CountAuditAsync(appId);

        using var missing = await PostRunAsync(browser, origin, new { from = "" });
        Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
        using var missingBody = JsonDocument.Parse(await missing.Content.ReadAsStringAsync());
        Assert.Equal("report_parameter_invalid", missingBody.RootElement.GetProperty("error").GetString());
        Assert.Equal("from", missingBody.RootElement.GetProperty("field").GetString());
        Assert.Equal(before, await CountAuditAsync(appId));

        using var pdf = await PostRunAsync(browser, origin, new { from = "2026-01-01" });
        Assert.True(pdf.StatusCode == HttpStatusCode.OK, await pdf.Content.ReadAsStringAsync());
        Assert.Equal("application/pdf", pdf.Content.Headers.ContentType?.MediaType);
        Assert.Equal("%PDF", System.Text.Encoding.ASCII.GetString((await pdf.Content.ReadAsByteArrayAsync())[..4]));

        using var xlsx = await PostRunAsync(browser, origin, new { from = "2026-01-01" }, format: "xlsx");
        Assert.True(xlsx.StatusCode == HttpStatusCode.OK, $"{xlsx.StatusCode}: {await xlsx.Content.ReadAsStringAsync()}");
        Assert.Equal("application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            xlsx.Content.Headers.ContentType?.MediaType);
        Assert.Equal("PK", System.Text.Encoding.ASCII.GetString((await xlsx.Content.ReadAsByteArrayAsync())[..2]));

        using var telerikService = await browser.GetAsync(
            new Uri(origin, "/api/runtime/reports/orders-by-partner/telerik/configuration"));
        Assert.True(telerikService.StatusCode == HttpStatusCode.OK,
            $"{telerikService.StatusCode}: {await telerikService.Content.ReadAsStringAsync()}");
        using var anonymousBrowser = fixture.CreateBrowser(host);
        using var anonymousTelerik = await anonymousBrowser
            .GetAsync(new Uri(origin, "/api/runtime/reports/orders-by-partner/telerik/configuration"));
        Assert.True(anonymousTelerik.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Found,
            anonymousTelerik.StatusCode.ToString());

        var rows = await new SharedTablesFixture().AdminQueryAsync(
            "SELECT details::text FROM audit.audit_records WHERE event_type = 'report.run' AND actor = $1 ORDER BY seq",
            reader => reader.GetString(0), userId.ToString());
        Assert.Equal(2, rows.Count);
        using var audit = JsonDocument.Parse(rows[0]);
        Assert.Equal("orders-by-partner", audit.RootElement.GetProperty("report_key").GetString());
        Assert.Equal("2026-01-01", audit.RootElement.GetProperty("parameters").GetProperty("from").GetString());
    }

    [Fact]
    public async Task Unpermitted_report_404()
    {
        var (appId, slug, _) = await reporting.SeedReportAppAsync("orders-by-partner");
        var origin = new Uri($"https://{slug}.egx.test");
        await fixture.Realm.AllowOriginAsync(origin);
        var access = host!.Services.GetRequiredService<EgxGenesis.Modules.Access.IAccess>();
        var userId = await fixture.Realm.GetUserIdAsync(KeycloakRealm.Username);
        await access.GrantMembershipAsync(appId, userId, creator: false, reviewer: false);

        using var browser = fixture.CreateBrowser(host);
        await LoginAsync(browser, origin);
        using var metadata = await browser.GetAsync(new Uri(origin, "/api/runtime/reports/orders-by-partner?lang=ar"));
        Assert.Equal(HttpStatusCode.NotFound, metadata.StatusCode);
        Assert.Equal("report_not_found", JsonDocument.Parse(await metadata.Content.ReadAsStringAsync())
            .RootElement.GetProperty("error").GetString());
        using var run = await PostRunAsync(browser, origin, new { });
        Assert.Equal(HttpStatusCode.NotFound, run.StatusCode);
        Assert.Equal("report_not_found", JsonDocument.Parse(await run.Content.ReadAsStringAsync())
            .RootElement.GetProperty("error").GetString());

        using var anonymous = fixture.CreateBrowser(host);
        using var unauthenticated = await anonymous.GetAsync(new Uri(origin, "/api/runtime/reports/orders-by-partner"));
        Assert.Equal(HttpStatusCode.Unauthorized, unauthenticated.StatusCode);
    }

    private static Task<HttpResponseMessage> PostRunAsync(HttpClient browser, Uri origin, object parameters,
        string format = "pdf") =>
        SendAsync(browser, new Uri(origin, "/api/runtime/reports/orders-by-partner/run"),
            new { parameters, format, lang = "ar" });

    private static async Task<HttpResponseMessage> SendAsync(HttpClient browser, Uri url, object body)
    {
        var token = await BffLoginFixture.CsrfTokenAsync(browser, url);
        using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = JsonContent.Create(body) };
        request.Headers.TryAddWithoutValidation("X-CSRF-Token", token);
        return await browser.SendAsync(request);
    }

    private static Task<long> CountAuditAsync(Guid appId) =>
        ReportingFixture.QueryAsync<long>(
            "SELECT count(*) FROM audit.audit_records WHERE event_type = 'report.run' AND details->>'report_key' = 'orders-by-partner'");

    private static async Task LoginAsync(HttpClient browser, Uri origin)
    {
        var attempt = await KeycloakBrowser.TryLoginAsync(browser, new Uri(origin, "/bff/login"),
            KeycloakRealm.Username, KeycloakRealm.UserPassword);
        Assert.True(attempt.LoggedIn, "Login did not complete.");
    }

    private sealed class OkHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
    }
}
