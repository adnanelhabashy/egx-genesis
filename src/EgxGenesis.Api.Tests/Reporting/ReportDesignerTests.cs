using System.Net;
using EgxGenesis.Api.Tests.Bff;
using EgxGenesis.Api.Tests.Studio;
using EgxGenesis.Modules.Applications;
using Microsoft.Extensions.DependencyInjection;

namespace EgxGenesis.Api.Tests.Reporting;

[Collection("Postgres")]
public sealed class ReportDesignerTests(StudioFixture fixture) : IClassFixture<StudioFixture>
{
    [Fact]
    public async Task Report_designer_only_in_studio()
    {
        var applications = fixture.Bff.Factory.Services.GetRequiredService<IApplications>();
        var app = fixture.ApplicationA;
        var userId = await fixture.UserIdAsync();
        var existing = await applications.GetDraftAsync(app.Id, new DefinitionKey(DefinitionKind.Report, "orders-by-partner"));
        if (existing is null)
            await applications.SaveDraftAsync(app.Id, userId, DefinitionKind.Report, "orders-by-partner",
                """{"title":"Orders","view":"orders_reader","parameters":[],"layout":"<Report Width=\"6in\" Name=\"Orders\" />"}""", 0);

        using var api = fixture.CreateBffHost();
        var apiOrigin = new Uri($"https://{app.Slug}.egx.test");
        using (var browser = fixture.Bff.CreateBrowser(api))
        {
            var attempt = await Bff.KeycloakBrowser.TryLoginAsync(browser, new Uri(apiOrigin, "/bff/login"),
                Bff.KeycloakRealm.Username, Bff.KeycloakRealm.UserPassword);
            Assert.True(attempt.LoggedIn);
            using var apiResponse = await browser.GetAsync(new Uri(apiOrigin, "/reports/orders-by-partner/designer"));
            Assert.Equal(HttpStatusCode.NotFound, apiResponse.StatusCode);
        }

        await fixture.Access.GrantMembershipAsync(app.Id, userId, creator: true, reviewer: false);
        using var studio = fixture.CreateStudioBrowser();
        await fixture.LoginStudioAsync(studio, app);
        using var designer = await studio.GetAsync(new Uri(fixture.StudioOrigin(app), "/reports/orders-by-partner/designer"));
        Assert.Equal(HttpStatusCode.OK, designer.StatusCode);
        var html = await designer.Content.ReadAsStringAsync();
        Assert.Contains("skipCollectingUsageDataPrompt: true", html, StringComparison.Ordinal);
        Assert.Contains("/vendor/egx-report-theme.css", html, StringComparison.Ordinal);

        using var anonymous = fixture.CreateStudioBrowser();
        using var denied = await anonymous.GetAsync(new Uri(fixture.StudioOrigin(app), "/reports/orders-by-partner/designer"));
        Assert.NotEqual(HttpStatusCode.OK, denied.StatusCode);
    }
}
