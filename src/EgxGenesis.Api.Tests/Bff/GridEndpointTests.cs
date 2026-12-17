using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using EgxGenesis.Modules.Access;
using EgxGenesis.Modules.Applications;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace EgxGenesis.Api.Tests.Bff;

/// <summary>#101: the Records query route parses paging, sort, filter and search, returns
/// X-Total-Count, and answers 400 for caps and hidden fields without building SQL in the route.</summary>
[Collection("Postgres")]
public sealed class GridEndpointTests(BffLoginFixture fixture) : IClassFixture<BffLoginFixture>
{
    private static readonly Uri PlatformOrigin = new($"https://{BffLoginFixture.PlatformDomain}");
    private const string AdminUsername = "sara.adel";
    private const string AdminPassword = "sara-dev-only";

    private const string DisclosureModel =
        """
        {
          "fields": [
            {"name": "amount", "type": "number", "required": true, "min": 0},
            {"name": "reason", "type": "string", "required": true, "maxLength": 20},
            {"name": "examinerNotes", "type": "string"}
          ]
        }
        """;

    private async Task<(HttpClient Clerk, HttpClient Partner, string Entity)> SeedAsync()
    {
        using var admin = fixture.CreateBrowser();
        await LoginAsync(admin, PlatformOrigin, AdminUsername, AdminPassword);
        var entity = "Grid" + Guid.NewGuid().ToString("N")[..8];
        var applications = fixture.Factory.Services.GetRequiredService<IApplications>();
        var access = fixture.Factory.Services.GetRequiredService<IAccess>();
        var hr = await AdminScalarAsync<Guid>("SELECT id FROM applications.applications WHERE slug = 'hr'");
        var adminSub = await SubOfAsync(AdminUsername);

        await applications.SaveDraftAsync(hr, adminSub, DefinitionKind.DataModel, entity, DisclosureModel, 0);
        await SaveRoleDraftAsync(applications, hr, adminSub, "clerk", $$"""
            {"permissions":[
              {"action":"create","entity":"{{entity}}"},
              {"action":"write","entity":"{{entity}}","field":"amount"},
              {"action":"write","entity":"{{entity}}","field":"reason"}
            ]}
            """);
        await SaveRoleDraftAsync(applications, hr, adminSub, "partner-user", $$"""
            {"permissions":[
              {"action":"read","entity":"{{entity}}"},
              {"action":"read","entity":"{{entity}}","field":"amount"},
              {"action":"read","entity":"{{entity}}","field":"reason"}
            ]}
            """);
        using var published = await SendAsync(admin, HttpMethod.Post,
            new Uri(PlatformOrigin, "/api/design/applications/hr/publish"));
        Assert.Equal(HttpStatusCode.OK, published.StatusCode);

        var clerk = fixture.CreateBrowser();
        await LoginAsync(clerk, BffLoginFixture.HrOrigin, KeycloakRealm.Username, KeycloakRealm.UserPassword);
        var clerkSub = await SubOfAsync(KeycloakRealm.Username);
        await access.GrantMembershipAsync(hr, clerkSub, creator: false, reviewer: false);
        await access.GrantRoleToUserAsync(hr, "clerk", clerkSub);

        var partner = fixture.CreateBrowser();
        await LoginAsync(partner, BffLoginFixture.HrOrigin, AdminUsername, AdminPassword);
        var partnerSub = await SubOfAsync(AdminUsername);
        await access.GrantMembershipAsync(hr, partnerSub, creator: false, reviewer: false);
        await access.GrantRoleToUserAsync(hr, "partner-user", partnerSub);
        return (clerk, partner, entity);
    }

    private static async Task SaveRoleDraftAsync(IApplications applications, Guid applicationId,
        Guid actor, string role, string content)
    {
        var draft = await applications.GetDraftAsync(applicationId,
            new DefinitionKey(DefinitionKind.RolePermissions, role));
        await applications.SaveDraftAsync(applicationId, actor, DefinitionKind.RolePermissions, role,
            content, draft?.Revision ?? 0);
    }

    [Fact]
    public async Task Page_and_sort_caps()
    {
        var (clerk, partner, entity) = await SeedAsync();
        using var _clerk = clerk;
        using var _partner = partner;
        foreach (var (amount, reason) in new[] { (500, "fees"), (300, "fees"), (200, "dues") })
        {
            using var created = await SendAsync(clerk, HttpMethod.Post,
                new Uri(BffLoginFixture.HrOrigin, $"/api/records/{entity}"), new { amount, reason });
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        }
        var baseUrl = new Uri(BffLoginFixture.HrOrigin, $"/api/records/{entity}");

        using (var filtered = await partner.GetAsync(
                   new Uri(baseUrl, $"{baseUrl.PathAndQuery}?take=50&sort=amount:desc&filter=reason:eq:fees")))
        {
            Assert.Equal(HttpStatusCode.OK, filtered.StatusCode);
            Assert.Equal("2", filtered.Headers.GetValues("X-Total-Count").Single());
            var items = JsonDocument.Parse(await filtered.Content.ReadAsStringAsync()).RootElement;
            Assert.Equal([500m, 300m], items.EnumerateArray()
                .Select(item => item.GetProperty("data").GetProperty("amount").GetDecimal()).ToArray());
            Assert.False(items[0].GetProperty("data").TryGetProperty("examinerNotes", out _));
        }

        using (var page = await partner.GetAsync(new Uri(baseUrl,
                   $"{baseUrl.PathAndQuery}?take=1&skip=1&sort=amount:desc&filter=reason:eq:fees")))
        {
            Assert.Equal(HttpStatusCode.OK, page.StatusCode);
            Assert.Equal("2", page.Headers.GetValues("X-Total-Count").Single());
            var item = JsonDocument.Parse(await page.Content.ReadAsStringAsync()).RootElement.EnumerateArray().Single();
            Assert.Equal(300m, item.GetProperty("data").GetProperty("amount").GetDecimal());
        }

        using (var overCap = await partner.GetAsync(new Uri(baseUrl, $"{baseUrl.PathAndQuery}?take=101")))
        {
            Assert.Equal(HttpStatusCode.BadRequest, overCap.StatusCode);
            var body = JsonDocument.Parse(await overCap.Content.ReadAsStringAsync()).RootElement;
            Assert.Equal("take_out_of_range", body.GetProperty("error").GetString());
        }

        using (var hiddenSort = await partner.GetAsync(new Uri(baseUrl, $"{baseUrl.PathAndQuery}?sort=examinerNotes")))
        {
            Assert.Equal(HttpStatusCode.BadRequest, hiddenSort.StatusCode);
            var body = JsonDocument.Parse(await hiddenSort.Content.ReadAsStringAsync()).RootElement;
            Assert.Equal("unreadable_field", body.GetProperty("error").GetString());
            Assert.Equal("examinerNotes", body.GetProperty("field").GetString());
        }

        using (var badDirection = await partner.GetAsync(new Uri(baseUrl, $"{baseUrl.PathAndQuery}?sort=amount:sideways")))
        {
            Assert.Equal(HttpStatusCode.BadRequest, badDirection.StatusCode);
            Assert.Equal("invalid_sort", JsonDocument.Parse(await badDirection.Content.ReadAsStringAsync())
                .RootElement.GetProperty("error").GetString());
        }

        using (var badOp = await partner.GetAsync(new Uri(baseUrl, $"{baseUrl.PathAndQuery}?filter=amount:like:1")))
        {
            Assert.Equal(HttpStatusCode.BadRequest, badOp.StatusCode);
            Assert.Equal("invalid_filter", JsonDocument.Parse(await badOp.Content.ReadAsStringAsync())
                .RootElement.GetProperty("error").GetString());
        }
    }

    private static async Task LoginAsync(HttpClient browser, Uri origin, string username, string password)
    {
        var attempt = await KeycloakBrowser.TryLoginAsync(
            browser, new Uri(origin, "/bff/login"), username, password);
        Assert.True(attempt.LoggedIn, $"Login as {username} did not complete.");
    }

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

    private static async Task<Guid> SubOfAsync(string username) =>
        Guid.Parse(await AdminScalarAsync<string>(
            """
            SELECT actor FROM audit.audit_records
            WHERE event_type = 'login' AND details->>'username' = $1
            ORDER BY seq DESC LIMIT 1
            """,
            username));

    private static async Task<T> AdminScalarAsync<T>(string sql, params object[] args)
    {
        await using var conn = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        foreach (var arg in args) cmd.Parameters.AddWithValue(arg);
        return (T)(await cmd.ExecuteScalarAsync())!;
    }
}
