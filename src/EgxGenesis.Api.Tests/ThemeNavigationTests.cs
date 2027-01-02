using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using EgxGenesis.Api.Tests.Bff;
using EgxGenesis.Modules.Access;
using EgxGenesis.Modules.Applications;
using Microsoft.Extensions.DependencyInjection;

namespace EgxGenesis.Api.Tests;

/// <summary>Issue #105 steps 4–5: the Runtime navigation returns the active Theme and only the
/// Menu items the member may open, and an Application host's root redirects to the landing page.</summary>
[Collection("Postgres")]
public sealed class ThemeNavigationTests(BffLoginFixture fixture) : IClassFixture<BffLoginFixture>
{
    private static readonly Uri PlatformOrigin = new($"https://{BffLoginFixture.PlatformDomain}");

    [Fact]
    public async Task Menu_permissions()
    {
        using var admin = fixture.CreateBrowser();
        await LoginAsync(admin, PlatformOrigin, "sara.adel", "sara-dev-only");
        var slug = "t" + Guid.NewGuid().ToString("N")[..12];
        using var created = await SendAsync(admin, HttpMethod.Post, new Uri(PlatformOrigin, "/api/admin/applications"),
            new { slug, name = "Nav Target" });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var applications = fixture.Factory.Services.GetRequiredService<IApplications>();
        var access = fixture.Factory.Services.GetRequiredService<IAccess>();
        var application = (await applications.FindBySlugAsync(slug))!;
        var actor = await SubOfAsync("sara.adel");

        await applications.SaveDraftAsync(application.Id, actor, DefinitionKind.DataModel, "Request",
            """{"fields":[{"name":"amount","type":"number"}]}""", 0);
        await applications.SaveDraftAsync(application.Id, actor, DefinitionKind.RolePermissions, "Examiner",
            """{"permissions":[{"action":"start","entity":"Workflow","field":"submit-request"}]}""", 0);
        await applications.SaveDraftAsync(application.Id, actor, DefinitionKind.RolePermissions, "Manager",
            """{"permissions":[]}""", 0);
        await applications.SaveDraftAsync(application.Id, actor, DefinitionKind.Page, "examiners",
            """{"root":{"component":"page","props":{"title":"Examiners"}},"components":{},"roles":["Examiner"]}""", 0);
        await applications.SaveDraftAsync(application.Id, actor, DefinitionKind.Page, "secret",
            """{"root":{"component":"page","props":{"title":"Secret"}},"components":{},"roles":["Manager"]}""", 0);
        await applications.SaveDraftAsync(application.Id, actor, DefinitionKind.EntryPoint, "submit-request",
            """{"formKey":"main","workflowKey":"submit-request","recordEntity":"Request"}""", 0);
        await applications.SaveDraftAsync(application.Id, actor, DefinitionKind.EntryPoint, "review-request",
            """{"formKey":"main","workflowKey":"review-request","recordEntity":"Request"}""", 0);
        await applications.SaveDraftAsync(application.Id, actor, DefinitionKind.Theme, "theme",
            """{"nameArabic":"الإفصاح","nameEnglish":"Disclosure","logo":{"contentType":"image/png","base64":"iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg=="},"primary":"#1d4ed8","secondary":"#b45309","background":"#ffffff","text":"#111827","font":"Noto Sans Arabic","cornerRadius":"0.5rem","density":"regular","mode":"light","layoutTemplate":"topbar","accent":"#0f766e","surface":"#f8fafc","elevation":"lifted","headerStyle":"brand"}""",
            0);
        await applications.SaveDraftAsync(application.Id, actor, DefinitionKind.Menu, "menu",
            """
            {
              "defaultLandingPage": "/entry-points/submit-request",
              "items": [
                {"key":"submit","label":{"ar":"تقديم","en":"Submit"},"kind":"EntryPoint","target":"submit-request","order":1},
                {"key":"secret","label":{"ar":"سرّي","en":"Secret"},"kind":"Page","target":"secret","order":2},
                {"key":"examiners","label":{"ar":"المراجعون","en":"Examiners"},"kind":"Page","target":"examiners","order":3},
                {"key":"review","label":{"ar":"مراجعة","en":"Review"},"kind":"EntryPoint","target":"review-request","order":4},
                {"key":"ghost","label":{"ar":"غائب","en":"Ghost"},"kind":"EntryPoint","target":"missing","order":5}
              ]
            }
            """, 0);
        using var published = await SendAsync(admin, HttpMethod.Post,
            new Uri(PlatformOrigin, $"/api/design/applications/{slug}/publish"));
        Assert.True(published.StatusCode == HttpStatusCode.OK, await published.Content.ReadAsStringAsync());

        var origin = new Uri($"https://{slug}.{BffLoginFixture.PlatformDomain}");
        await fixture.Realm.AllowOriginAsync(origin);
        using var browser = fixture.CreateBrowser();
        await LoginAsync(browser, origin, KeycloakRealm.Username, KeycloakRealm.UserPassword);
        var memberId = await SubOfAsync(KeycloakRealm.Username);
        await access.GrantMembershipAsync(application.Id, memberId, creator: false, reviewer: false);
        await access.GrantRoleToUserAsync(application.Id, "Examiner", memberId);

        using var anonymous = fixture.CreateBrowser();
        using var denied = await anonymous.GetAsync(new Uri(origin, "/api/runtime/navigation"));
        Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);

        using var navigation = await browser.GetAsync(new Uri(origin, "/api/runtime/navigation"));
        Assert.Equal(HttpStatusCode.OK, navigation.StatusCode);
        var root = JsonDocument.Parse(await navigation.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("#1d4ed8", root.GetProperty("theme").GetProperty("primary").GetString());
        Assert.Equal("topbar", root.GetProperty("theme").GetProperty("layoutTemplate").GetString());
        Assert.Equal("#0f766e", root.GetProperty("theme").GetProperty("accent").GetString());
        Assert.Equal("#f8fafc", root.GetProperty("theme").GetProperty("surface").GetString());
        Assert.Equal("lifted", root.GetProperty("theme").GetProperty("elevation").GetString());
        Assert.Equal("brand", root.GetProperty("theme").GetProperty("headerStyle").GetString());
        Assert.Equal("/entry-points/submit-request", root.GetProperty("landingPage").GetString());
        var items = root.GetProperty("menu").EnumerateArray().ToArray();
        Assert.Equal(new[] { "submit", "examiners" }, items.Select(item => item.GetProperty("key").GetString()));
        Assert.Equal("/runtime/entry-points/submit-request", items[0].GetProperty("path").GetString());
        Assert.Equal("تقديم", items[0].GetProperty("label").GetProperty("ar").GetString());
        Assert.Equal("/runtime/pages/examiners", items[1].GetProperty("path").GetString());

        // Hiding is not authorization: opening a hidden target directly is still refused.
        using var hiddenStart = await SendAsync(browser, HttpMethod.Post,
            new Uri(origin, "/api/runtime/entry-points/review-request/start"),
            new { startId = Guid.NewGuid(), data = new { amount = 10 } });
        Assert.Equal(HttpStatusCode.Forbidden, hiddenStart.StatusCode);
        using var hiddenPage = await browser.GetAsync(new Uri(origin, "/api/runtime/pages/secret"));
        Assert.Equal(HttpStatusCode.NotFound, hiddenPage.StatusCode);
    }

    [Fact]
    public async Task Landing_page()
    {
        using var admin = fixture.CreateBrowser();
        await LoginAsync(admin, PlatformOrigin, "sara.adel", "sara-dev-only");
        var slug = "t" + Guid.NewGuid().ToString("N")[..12];
        using var created = await SendAsync(admin, HttpMethod.Post, new Uri(PlatformOrigin, "/api/admin/applications"),
            new { slug, name = "Landing Target" });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var applications = fixture.Factory.Services.GetRequiredService<IApplications>();
        var application = (await applications.FindBySlugAsync(slug))!;
        var origin = new Uri($"https://{slug}.{BffLoginFixture.PlatformDomain}");
        await fixture.Realm.AllowOriginAsync(origin);

        using var browser = fixture.CreateBrowser();
        await LoginAsync(browser, origin, KeycloakRealm.Username, KeycloakRealm.UserPassword);
        await fixture.Factory.Services.GetRequiredService<IAccess>()
            .GrantMembershipAsync(application.Id, await SubOfAsync(KeycloakRealm.Username), creator: false, reviewer: false);

        // #530: without a Theme the Application shows its own name, and no placeholder logo.
        using var navigation = await browser.GetAsync(new Uri(origin, "/api/runtime/navigation"));
        var theme = JsonDocument.Parse(await navigation.Content.ReadAsStringAsync()).RootElement.GetProperty("theme");
        Assert.Equal("Landing Target", theme.GetProperty("nameEnglish").GetString());
        Assert.Equal("Landing Target", theme.GetProperty("nameArabic").GetString());
        Assert.Equal(JsonValueKind.Null, theme.GetProperty("logo").ValueKind);
        Assert.Equal("sidebar", theme.GetProperty("layoutTemplate").GetString());

        // A Release without a defaultLandingPage answers 404 landing_page_not_set.
        await applications.SaveDraftAsync(application.Id, Guid.NewGuid(), DefinitionKind.Menu, "menu",
            """{"items":[]}""", 0);
        using var firstPublish = await SendAsync(admin, HttpMethod.Post,
            new Uri(PlatformOrigin, $"/api/design/applications/{slug}/publish"));
        Assert.True(firstPublish.StatusCode == HttpStatusCode.OK, await firstPublish.Content.ReadAsStringAsync());

        using var unset = await browser.GetAsync(origin);
        Assert.Equal(HttpStatusCode.NotFound, unset.StatusCode);
        Assert.Contains("landing_page_not_set", await unset.Content.ReadAsStringAsync());

        await applications.SaveDraftAsync(application.Id, Guid.NewGuid(), DefinitionKind.Menu, "menu",
            """{"defaultLandingPage":"/entry-points/submit-request","items":[]}""", 1);
        using var published = await SendAsync(admin, HttpMethod.Post,
            new Uri(PlatformOrigin, $"/api/design/applications/{slug}/publish"));
        Assert.True(published.StatusCode == HttpStatusCode.OK, await published.Content.ReadAsStringAsync());

        using var redirected = await browser.GetAsync(origin);
        Assert.Equal(HttpStatusCode.Found, redirected.StatusCode);
        Assert.Equal("/runtime/entry-points/submit-request", redirected.Headers.Location?.ToString());

        // #524: the Menu editor saves the path with its /runtime prefix.
        await applications.SaveDraftAsync(application.Id, Guid.NewGuid(), DefinitionKind.Menu, "menu",
            """{"defaultLandingPage":"/runtime/entry-points/submit-request","items":[]}""", 2);
        using var republished = await SendAsync(admin, HttpMethod.Post,
            new Uri(PlatformOrigin, $"/api/design/applications/{slug}/publish"));
        Assert.True(republished.StatusCode == HttpStatusCode.OK, await republished.Content.ReadAsStringAsync());
        using var prefixed = await browser.GetAsync(origin);
        Assert.Equal("/runtime/entry-points/submit-request", prefixed.Headers.Location?.ToString());

        using var platformBrowser = fixture.CreateBrowser();
        await LoginAsync(platformBrowser, PlatformOrigin, KeycloakRealm.Username, KeycloakRealm.UserPassword);
        using var profile = await platformBrowser.GetAsync(new Uri(PlatformOrigin, "/"));
        Assert.Equal(HttpStatusCode.OK, profile.StatusCode);
        Assert.Contains("profile", await profile.Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);

        using var guest = fixture.CreateBrowser();
        using var unauthenticated = await guest.GetAsync(origin);
        Assert.Equal(HttpStatusCode.Found, unauthenticated.StatusCode);
        Assert.Contains("/realms/", unauthenticated.Headers.Location?.ToString());
    }

    private static async Task LoginAsync(HttpClient browser, Uri origin, string username, string password)
    {
        var attempt = await KeycloakBrowser.TryLoginAsync(browser, new Uri(origin, "/bff/login"), username, password);
        Assert.True(attempt.LoggedIn, $"Login as {username} did not complete.");
    }

    private static async Task<HttpResponseMessage> SendAsync(HttpClient browser, HttpMethod method, Uri url, object? body = null)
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

    private static async Task<Guid> SubOfAsync(string username)
    {
        await using var conn = new Npgsql.NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await conn.OpenAsync();
        await using var cmd = new Npgsql.NpgsqlCommand(
            "SELECT actor FROM audit.audit_records WHERE event_type = 'login' AND details->>'username' = $1 ORDER BY seq DESC LIMIT 1",
            conn);
        cmd.Parameters.AddWithValue(username);
        return Guid.Parse((string)(await cmd.ExecuteScalarAsync())!);
    }
}
