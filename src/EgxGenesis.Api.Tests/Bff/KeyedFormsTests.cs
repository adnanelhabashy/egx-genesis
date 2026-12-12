using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using EgxGenesis.Modules.Access;
using EgxGenesis.Modules.Applications;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace EgxGenesis.Api.Tests.Bff;

/// <summary>
/// Issue #211 (ADR-0006): the Runtime reads Definitions by stable key from the active
/// Release. An Application holds several Forms, each addressed by key; Records validate
/// against the Data Model Version the Release pins, never the newest stored one.
/// </summary>
[Collection("Postgres")]
public sealed class KeyedFormsTests(BffLoginFixture fixture) : IClassFixture<BffLoginFixture>
{
    private static readonly Uri PlatformOrigin = new($"https://{BffLoginFixture.PlatformDomain}");
    private const string AdminUsername = "sara.adel";
    private const string AdminPassword = "sara-dev-only";

    [Fact]
    public async Task Two_forms_by_key_do_not_shadow()
    {
        using var admin = fixture.CreateBrowser();
        await LoginAsync(admin, PlatformOrigin, AdminUsername, AdminPassword);
        var slug = await CreateApplicationAsync(admin);
        var applicationId = await ApplicationIdAsync(slug);
        var applications = fixture.Factory.Services.GetRequiredService<IApplications>();
        var actor = await SubOfAsync(AdminUsername);
        foreach (var key in new[] { "intake", "review" })
            await applications.SaveDraftAsync(applicationId, actor, DefinitionKind.Form, key,
                $$"""{"name":"{{key}}","components":[]}""", 0);
        var drafts = await applications.GetChangedDraftsAsync(applicationId);
        Assert.Equal(1, await applications.PublishAsync(applicationId, actor, "sara.adel", drafts, []));

        // Membership is required on the Application subdomain until #174's Form permission.
        await fixture.Factory.Services.GetRequiredService<IAccess>()
            .GrantMembershipAsync(applicationId, actor, false, false);

        using var runtime = fixture.CreateBrowser();
        var origin = new Uri($"https://{slug}.{BffLoginFixture.PlatformDomain}");
        await fixture.Realm.AllowOriginAsync(origin);
        await LoginAsync(runtime, origin, AdminUsername, AdminPassword);
        var (intake, review) = (
            await runtime.GetFromJsonAsync<JsonElement>(new Uri(origin, "/api/runtime/forms/intake")),
            await runtime.GetFromJsonAsync<JsonElement>(new Uri(origin, "/api/runtime/forms/review")));
        static string Name(JsonElement e) =>
            JsonDocument.Parse(e.GetProperty("content").GetString()!).RootElement.GetProperty("name").GetString()!;
        Assert.Equal(("intake", "review"), (Name(intake), Name(review)));
    }

    private static async Task LoginAsync(HttpClient browser, Uri origin, string username, string password)
    {
        var attempt = await KeycloakBrowser.TryLoginAsync(
            browser, new Uri(origin, "/bff/login"), username, password);
        Assert.True(attempt.LoggedIn, $"Login as {username} did not complete.");
    }

    private async Task<string> CreateApplicationAsync(HttpClient admin)
    {
        var slug = "k" + Guid.NewGuid().ToString("N")[..12];
        using var created = await SendAsync(admin, HttpMethod.Post,
            new Uri(PlatformOrigin, "/api/admin/applications"), new { slug, name = "Keyed Forms Target" });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        return slug;
    }

    private static async Task<Guid> ApplicationIdAsync(string slug) =>
        await AdminScalarAsync<Guid>("SELECT id FROM applications.applications WHERE slug = $1", slug);

    // The user's stable subject id, as the audit trail recorded it at login.
    private static async Task<Guid> SubOfAsync(string username) =>
        Guid.Parse(await AdminScalarAsync<string>(
            """
            SELECT actor FROM audit.audit_records
            WHERE event_type = 'login' AND details->>'username' = $1
            ORDER BY seq DESC LIMIT 1
            """,
            username));

    // Cookie-authenticated writes carry the antiforgery pair, like every SPA call.
    private static async Task<HttpResponseMessage> SendAsync(
        HttpClient browser, HttpMethod method, Uri url, object? body = null)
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

    private static async Task<T> AdminScalarAsync<T>(string sql, params object[] args)
    {
        await using var conn = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        foreach (var arg in args) cmd.Parameters.AddWithValue(arg);
        return (T)(await cmd.ExecuteScalarAsync())!;
    }
}
