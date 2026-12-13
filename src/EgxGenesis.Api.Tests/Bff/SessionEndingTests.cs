using System.Net;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace EgxGenesis.Api.Tests.Bff;

[Collection("Postgres")]
public sealed class SessionEndingTests(BffLoginFixture fixture) : IClassFixture<BffLoginFixture>
{
    [Fact]
    public async Task Disabled_user_loses_every_subdomain_session()
    {
        await fixture.Realm.EnableUserAsync(KeycloakRealm.Username);
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        using var host = fixture.CreateHost().WithWebHostBuilder(b =>
            b.ConfigureServices(s => s.AddSingleton<TimeProvider>(clock)));
        using var browser = fixture.CreateBrowser(host);
        await LoginAsync(browser, BffLoginFixture.HrOrigin, KeycloakRealm.Username, KeycloakRealm.UserPassword);
        await LoginAsync(browser, BffLoginFixture.ProcurementOrigin, KeycloakRealm.Username, KeycloakRealm.UserPassword);
        await fixture.Realm.DisableUserAsync(KeycloakRealm.Username);
        try
        {
            clock.Advance(TimeSpan.FromMinutes(5));
            foreach (var origin in new[] { BffLoginFixture.HrOrigin, BffLoginFixture.ProcurementOrigin })
                using (var response = await browser.GetAsync(new Uri(origin, "/bff/user")))
                    Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        }
        finally
        {
            await fixture.Realm.EnableUserAsync(KeycloakRealm.Username);
        }
    }

    private static async Task LoginAsync(HttpClient browser, Uri origin, string username, string password)
    {
        var attempt = await KeycloakBrowser.TryLoginAsync(
            browser, new Uri(origin, "/bff/login"), username, password);
        Assert.True(attempt.LoggedIn, $"Login as {username} did not complete.");
    }
}
