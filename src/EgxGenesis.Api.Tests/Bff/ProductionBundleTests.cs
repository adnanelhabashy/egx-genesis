using System.Net;
using EgxGenesis.Api.Auth;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;

namespace EgxGenesis.Api.Tests.Bff;

/// <summary>
/// Issue #219 (ADR-0035): a production-profile host serves the Runtime shell — the Admin area
/// with it — and none of the Studio. The bundle it serves holds runtime.html alone, which is
/// what a production build emits (web/tests/production-build.mjs), so /studio and /elsa answer
/// 404 while a signed-in platform Admin reads /admin.
/// </summary>
[Collection("Postgres")]
public sealed class ProductionBundleTests(BffLoginFixture fixture) : IClassFixture<BffLoginFixture>
{
    private static readonly Uri PlatformOrigin = new($"https://{BffLoginFixture.PlatformDomain}");
    private const string AdminUsername = "sara.adel";
    private const string AdminPassword = "sara-dev-only";

    [Fact]
    public async Task Admin_reachable_in_production()
    {
        // A production build's entry manifest: runtime.html and nothing else.
        var dist = Directory.CreateTempSubdirectory("egx-production-dist-");
        try
        {
            await File.WriteAllTextAsync(Path.Combine(dist.FullName, "runtime.html"),
                "<!doctype html><html><body><div id=\"root\"></div></body></html>");
            await File.WriteAllTextAsync(Path.Combine(dist.FullName, "Adobe-Arabic1-0.bcmap"), "map");
            await File.WriteAllTextAsync(Path.Combine(dist.FullName, "LICENSE"), "text");

            await using var host = fixture.Factory.WithWebHostBuilder(builder =>
            {
                builder.UseEnvironment("Production");
                builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(
                    new Dictionary<string, string?>
                    {
                        ["Web:DistPath"] = dist.FullName,
                        // Outside Development the host refuses a plain-HTTP OIDC authority
                        // (BffAuthentication, validated on start) and the throwaway realm is HTTP,
                        // so the host starts with an HTTPS authority and the handler is pointed at
                        // the realm once that check has passed.
                        ["Auth:Authority"] = fixture.Realm.Authority.Replace("http://", "https://"),
                        ["Auth:RequireHttpsMetadata"] = "true",
                    }));
                builder.ConfigureTestServices(services => services.PostConfigure<OpenIdConnectOptions>(
                    BffAuthentication.OidcScheme, options =>
                    {
                        options.Authority = fixture.Realm.Authority;
                        options.RequireHttpsMetadata = false;
                        options.ConfigurationManager = new ConfigurationManager<OpenIdConnectConfiguration>(
                            $"{fixture.Realm.Authority}/.well-known/openid-configuration",
                            new OpenIdConnectConfigurationRetriever(),
                            new HttpDocumentRetriever(new HttpClient()) { RequireHttps = false });
                    }));
            });
            using var browser = fixture.CreateBrowser(host);

            using var studio = await browser.GetAsync(new Uri(PlatformOrigin, "/studio/builder"));
            Assert.Equal(HttpStatusCode.NotFound, studio.StatusCode);
            using var elsa = await browser.GetAsync(new Uri(PlatformOrigin, "/elsa/api/workflows/definitions"));
            Assert.Equal(HttpStatusCode.NotFound, elsa.StatusCode);

            // pdf.js reads its character maps by name; a type nobody declared stays unserved.
            using var map = await browser.GetAsync(new Uri(PlatformOrigin, "/Adobe-Arabic1-0.bcmap"));
            Assert.Equal(HttpStatusCode.OK, map.StatusCode);
            Assert.Equal("application/octet-stream", map.Content.Headers.ContentType?.MediaType);
            using var unknown = await browser.GetAsync(new Uri(PlatformOrigin, "/LICENSE"));
            Assert.NotEqual("text", await unknown.Content.ReadAsStringAsync());

            var attempt = await KeycloakBrowser.TryLoginAsync(browser,
                new Uri(PlatformOrigin, "/bff/login?returnUrl=%2Fadmin"), AdminUsername, AdminPassword);
            attempt.Callback?.Dispose();
            Assert.True(attempt.LoggedIn, "Production admin login did not complete.");

            using var admin = await browser.GetAsync(new Uri(PlatformOrigin, "/admin"));
            Assert.Equal(HttpStatusCode.OK, admin.StatusCode);
            Assert.Equal("text/html", admin.Content.Headers.ContentType?.MediaType);
        }
        finally
        {
            dist.Delete(recursive: true);
        }
    }
}
