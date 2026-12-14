using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using EgxGenesis.Api.Tests.Bff;
using EgxGenesis.Modules.Applications;
using EgxGenesis.Themes;
using Microsoft.Extensions.DependencyInjection;

namespace EgxGenesis.Api.Tests;

/// <summary>Issue #105 step 2: a Theme Draft saves through the Definitions store and Publish
/// rejects raw CSS, disallowed logo types and unknown Layout Templates without a Release.</summary>
[Collection("Postgres")]
public sealed class ThemePublishTests(BffLoginFixture fixture) : IClassFixture<BffLoginFixture>
{
    private static readonly Uri PlatformOrigin = new($"https://{BffLoginFixture.PlatformDomain}");

    [Fact]
    public async Task Raw_css_rejected()
    {
        var json = JsonNode.Parse(JsonSerializer.Serialize(ThemeDefinition.Default, ThemeDefinition.JsonOptions))!.AsObject();
        json["customCss"] = "body { display: none }";
        var (published, applicationId) = await TryPublishAsync(json.ToJsonString());
        Assert.Equal(HttpStatusCode.BadRequest, published.StatusCode);
        var body = JsonDocument.Parse(await published.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("Theme", body.GetProperty("kind").GetString());
        Assert.Equal("theme", body.GetProperty("key").GetString());
        Assert.Contains("unknown_token", body.GetProperty("errors").EnumerateArray().Select(e => e.GetString()));
        Assert.Null(await fixture.Factory.Services.GetRequiredService<IApplications>()
            .GetActiveReleaseNoAsync(applicationId));
    }

    [Fact]
    public async Task Svg_logo_rejected()
    {
        var theme = ThemeDefinition.Default with
        {
            Logo = new ThemeLogo("image/svg+xml", Convert.ToBase64String("<svg onload=\"alert(1)\"></svg>"u8.ToArray())),
        };
        var (published, _) = await TryPublishAsync(theme);
        Assert.Equal(HttpStatusCode.BadRequest, published.StatusCode);
        Assert.Contains("logo_type_not_allowed", await published.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Mismatched_logo_bytes_rejected()
    {
        // Flip the PNG signature byte (0x89) while keeping valid Base64.
        var bytes = Convert.FromBase64String(ThemeDefinition.Default.Logo.Base64);
        bytes[0] = 0x00;
        var bad = ThemeDefinition.Default with { Logo = new ThemeLogo("image/png", Convert.ToBase64String(bytes)) };
        var (published, _) = await TryPublishAsync(bad);
        Assert.Equal(HttpStatusCode.BadRequest, published.StatusCode);
        Assert.Contains("logo_content_invalid", await published.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Unknown_template_fails_publish()
    {
        var (published, _) = await TryPublishAsync(
            ThemeDefinition.Default with { LayoutTemplate = "mega-menu" });
        Assert.Equal(HttpStatusCode.BadRequest, published.StatusCode);
        Assert.Contains("unknown_template", await published.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Valid_theme_publishes()
    {
        var (published, applicationId) = await TryPublishAsync(ThemeDefinition.Default);
        Assert.True(published.StatusCode == HttpStatusCode.OK, await published.Content.ReadAsStringAsync());
        var active = await fixture.Factory.Services.GetRequiredService<IApplications>()
            .GetActiveDefinitionAsync(applicationId, DefinitionKind.Theme, "theme");
        Assert.NotNull(active);
        Assert.Equal(ThemeDefinition.Default.LayoutTemplate,
            JsonDocument.Parse(active!.Content).RootElement.GetProperty("layoutTemplate").GetString());
    }

    private async Task<(HttpResponseMessage Response, Guid ApplicationId)> TryPublishAsync(object theme)
    {
        using var admin = fixture.CreateBrowser();
        var login = await KeycloakBrowser.TryLoginAsync(
            admin, new Uri(PlatformOrigin, "/bff/login"), "sara.adel", "sara-dev-only");
        Assert.True(login.LoggedIn);
        var slug = "t" + Guid.NewGuid().ToString("N")[..12];
        using var created = await SendAsync(admin, HttpMethod.Post, new Uri(PlatformOrigin, "/api/admin/applications"),
            new { slug, name = "Theme Target" });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var applications = fixture.Factory.Services.GetRequiredService<IApplications>();
        var applicationId = (await applications.FindBySlugAsync(slug))!.Id;
        var actor = Guid.NewGuid();
        var content = theme is string text ? text : JsonSerializer.Serialize(theme, ThemeDefinition.JsonOptions);
        await applications.SaveDraftAsync(applicationId, actor, DefinitionKind.Theme, "theme", content, 0);
        return (await SendAsync(admin, HttpMethod.Post,
            new Uri(PlatformOrigin, $"/api/design/applications/{slug}/publish")), applicationId);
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
}
