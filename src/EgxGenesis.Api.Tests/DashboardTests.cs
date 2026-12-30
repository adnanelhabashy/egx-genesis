using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using EgxGenesis.Api.Tests.Bff;
using EgxGenesis.Modules.Access;
using EgxGenesis.Modules.Applications;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace EgxGenesis.Api.Tests;

/// <summary>
/// Issue #104: Dashboards render KPI cards and charts from the active Release's Page
/// Definition. Component data comes from Records, so field permissions, Partner scope and
/// per-user caching hold on every request; the route never reads a Business Record itself.
/// </summary>
[Collection("Postgres")]
public sealed class DashboardTests(BffLoginFixture fixture) : IClassFixture<BffLoginFixture>
{
    private static readonly Uri PlatformOrigin = new($"https://{BffLoginFixture.PlatformDomain}");
    private const string AdminUsername = "sara.adel";
    private const string AdminPassword = "sara-dev-only";
    private const string PartnerUsername = KeycloakRealm.Username;
    private const string PartnerPassword = KeycloakRealm.UserPassword;
    private const string OtherPartnerUsername = "ahmed.mahmoud";
    private const string OtherPartnerPassword = "ahmed-dev-only";

    private sealed record RoleSpec(bool Create, string[] Read, string[] Write);

    private sealed record ChartSeed(HttpClient Admin, Guid ApplicationId, Guid AdminSub, string Entity,
        string PageKey, string[] RoleNames);

    [Fact]
    public async Task Chart_series_respect_field_permissions()
    {
        // SeedChartAsync publishes a Page with a chart over the Disclosure model:
        // groupBy readable "reason", valueField hidden "amount", aggregate "sum".
        var (partner, pageKey) = await SeedChartAsync(fixture, readable: ["reason"], hidden: ["amount"]);
        using var _partner = partner;

        using var response = await partner.GetAsync(new Uri(
            BffLoginFixture.HrOrigin, $"/api/runtime/pages/{pageKey}/components/by-reason/data"));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("unreadable_field", problem.GetProperty("code").GetString());
        Assert.Equal("amount", problem.GetProperty("field").GetString());

        // A hidden grouping field is refused just like a hidden value field.
        var (groupPartner, groupPageKey) = await SeedChartAsync(fixture, readable: ["amount"], hidden: ["reason"]);
        using var _groupPartner = groupPartner;
        using var grouped = await groupPartner.GetAsync(new Uri(
            BffLoginFixture.HrOrigin, $"/api/runtime/pages/{groupPageKey}/components/by-reason/data"));
        Assert.Equal(HttpStatusCode.BadRequest, grouped.StatusCode);
        var groupProblem = JsonDocument.Parse(await grouped.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("unreadable_field", groupProblem.GetProperty("code").GetString());
        Assert.Equal("reason", groupProblem.GetProperty("field").GetString());
    }

    [Fact]
    public async Task Partner_rows_only()
    {
        var seed = await SeedChartSeedAsync(fixture,
            new RoleSpec(Create: true, Read: ["amount", "reason"], Write: ["amount", "reason"]));
        using var _admin = seed.Admin;
        var (amira, amiraSub) = await MemberAsync(seed, PartnerUsername, PartnerPassword, seed.RoleNames[0]);
        var (ahmed, ahmedSub) = await MemberAsync(seed, OtherPartnerUsername, OtherPartnerPassword, seed.RoleNames[0]);
        using var _amira = amira;
        using var _ahmed = ahmed;

        _ = await SeedPartnerAsync(amiraSub);
        _ = await SeedPartnerAsync(ahmedSub);
        try
        {
            using (var mine = await SendAsync(amira, HttpMethod.Post,
                       new Uri(BffLoginFixture.HrOrigin, $"/api/records/{seed.Entity}"),
                       new { amount = 10, reason = "fees" }))
                Assert.Equal(HttpStatusCode.Created, mine.StatusCode);
            using (var theirs = await SendAsync(ahmed, HttpMethod.Post,
                       new Uri(BffLoginFixture.HrOrigin, $"/api/records/{seed.Entity}"),
                       new { amount = 99, reason = "licensing" }))
                Assert.Equal(HttpStatusCode.Created, theirs.StatusCode);

            using var mineChart = await amira.GetAsync(new Uri(BffLoginFixture.HrOrigin,
                $"/api/runtime/pages/{seed.PageKey}/components/by-reason/data"));
            Assert.Equal(HttpStatusCode.OK, mineChart.StatusCode);
            var mineBody = JsonDocument.Parse(await mineChart.Content.ReadAsStringAsync()).RootElement;
            Assert.Equal(["fees"], Categories(mineBody));
            Assert.Equal([10m], Values(mineBody));

            using var theirChart = await ahmed.GetAsync(new Uri(BffLoginFixture.HrOrigin,
                $"/api/runtime/pages/{seed.PageKey}/components/by-reason/data"));
            Assert.Equal(HttpStatusCode.OK, theirChart.StatusCode);
            var theirBody = JsonDocument.Parse(await theirChart.Content.ReadAsStringAsync()).RootElement;
            Assert.Equal(["licensing"], Categories(theirBody));
            Assert.Equal([99m], Values(theirBody));
        }
        finally
        {
            await DeletePartnerUsersAsync(amiraSub, ahmedSub);
        }
    }

    [Fact]
    public async Task Unpermitted_page_data_is_404()
    {
        var seed = await SeedChartSeedAsync(fixture,
            new RoleSpec(Create: false, Read: ["amount", "reason"], Write: []));
        using var _admin = seed.Admin;
        var (amira, _) = await MemberAsync(seed, PartnerUsername, PartnerPassword, seed.RoleNames[0]);
        using var _amira = amira;
        var (ahmed, ahmedSub) = await MemberAsync(seed, OtherPartnerUsername, OtherPartnerPassword);
        using var _ahmed = ahmed;
        var componentUrl = $"/api/runtime/pages/{seed.PageKey}/components/by-reason/data";

        // The permitted user gets data, which caches under that user only.
        using (var allowed = await amira.GetAsync(new Uri(BffLoginFixture.HrOrigin, componentUrl)))
            Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);

        // Another user without the Page role gets the same 404 as an unknown Page, never the cache.
        using var denied = await ahmed.GetAsync(new Uri(BffLoginFixture.HrOrigin, componentUrl));
        Assert.Equal(HttpStatusCode.NotFound, denied.StatusCode);
        var deniedBody = await denied.Content.ReadAsStringAsync();
        Assert.Equal("page_not_found", JsonDocument.Parse(deniedBody).RootElement.GetProperty("error").GetString());

        using var missingPage = await amira.GetAsync(new Uri(BffLoginFixture.HrOrigin,
            $"/api/runtime/pages/missing-{Guid.NewGuid():N}/components/by-reason/data"));
        Assert.Equal(HttpStatusCode.NotFound, missingPage.StatusCode);
        Assert.Equal(deniedBody, await missingPage.Content.ReadAsStringAsync());

        // Unknown component id on a permitted Page is its own 404.
        using var missingComponent = await amira.GetAsync(new Uri(BffLoginFixture.HrOrigin,
            $"/api/runtime/pages/{seed.PageKey}/components/missing/data"));
        Assert.Equal(HttpStatusCode.NotFound, missingComponent.StatusCode);
        Assert.Equal("component_not_found", JsonDocument.Parse(await missingComponent.Content.ReadAsStringAsync())
            .RootElement.GetProperty("error").GetString());

        // Unauthenticated callers get 401.
        using var anonymous = fixture.CreateBrowser();
        using var unauthenticated = await anonymous.GetAsync(new Uri(BffLoginFixture.HrOrigin, componentUrl));
        Assert.Equal(HttpStatusCode.Unauthorized, unauthenticated.StatusCode);

        // The 404 was not cached: granting the role opens the same request.
        var access = fixture.Factory.Services.GetRequiredService<IAccess>();
        await access.GrantRoleToUserAsync(seed.ApplicationId, seed.RoleNames[0], ahmedSub);
        using var opened = await ahmed.GetAsync(new Uri(BffLoginFixture.HrOrigin, componentUrl));
        Assert.Equal(HttpStatusCode.OK, opened.StatusCode);
    }

    [Fact]
    public async Task Component_data_cache_is_per_user()
    {
        // Role 0 may read amount and reason; role 1 may read only reason.
        var seed = await SeedChartSeedAsync(fixture,
            new RoleSpec(Create: true, Read: ["amount", "reason"], Write: ["amount", "reason"]),
            new RoleSpec(Create: false, Read: ["reason"], Write: []));
        using var _admin = seed.Admin;
        var (amira, amiraSub) = await MemberAsync(seed, PartnerUsername, PartnerPassword, seed.RoleNames[0]);
        var (ahmed, _) = await MemberAsync(seed, OtherPartnerUsername, OtherPartnerPassword, seed.RoleNames[1]);
        using var _amira = amira;
        using var _ahmed = ahmed;

        _ = await SeedPartnerAsync(amiraSub);
        try
        {
            using (var first = await SendAsync(amira, HttpMethod.Post,
                       new Uri(BffLoginFixture.HrOrigin, $"/api/records/{seed.Entity}"),
                       new { amount = 10, reason = "fees" }))
                Assert.Equal(HttpStatusCode.Created, first.StatusCode);
            var componentUrl = $"/api/runtime/pages/{seed.PageKey}/components/by-reason/data";

            using (var initial = await amira.GetAsync(new Uri(BffLoginFixture.HrOrigin, componentUrl)))
            {
                Assert.Equal(HttpStatusCode.OK, initial.StatusCode);
                Assert.Equal([10m], Values(JsonDocument.Parse(await initial.Content.ReadAsStringAsync()).RootElement));
            }

            using (var second = await SendAsync(amira, HttpMethod.Post,
                       new Uri(BffLoginFixture.HrOrigin, $"/api/records/{seed.Entity}"),
                       new { amount = 5, reason = "fees" }))
                Assert.Equal(HttpStatusCode.Created, second.StatusCode);

            // Within 30 seconds the cached response still has the old value.
            using (var cached = await amira.GetAsync(new Uri(BffLoginFixture.HrOrigin, componentUrl)))
            {
                Assert.Equal(HttpStatusCode.OK, cached.StatusCode);
                Assert.Equal([10m], Values(JsonDocument.Parse(await cached.Content.ReadAsStringAsync()).RootElement));
            }

            // ?refresh=1 skips the cached read and stores the fresh response.
            using (var refreshed = await amira.GetAsync(
                       new Uri(BffLoginFixture.HrOrigin, componentUrl + "?refresh=1")))
            {
                Assert.Equal(HttpStatusCode.OK, refreshed.StatusCode);
                Assert.Equal([15m], Values(JsonDocument.Parse(await refreshed.Content.ReadAsStringAsync()).RootElement));
            }

            // A second user must never receive the first user's cached response: the hidden
            // valueField is refused for them even though the page and component match.
            using var other = await ahmed.GetAsync(new Uri(BffLoginFixture.HrOrigin, componentUrl));
            Assert.Equal(HttpStatusCode.BadRequest, other.StatusCode);
            var problem = JsonDocument.Parse(await other.Content.ReadAsStringAsync()).RootElement;
            Assert.Equal("unreadable_field", problem.GetProperty("code").GetString());
            Assert.Equal("amount", problem.GetProperty("field").GetString());
        }
        finally
        {
            await DeletePartnerUsersAsync(amiraSub);
        }
    }

    // #504: a filter means the same in a KPI, a chart and a Grid.
    [Fact]
    public async Task Number_and_boolean_filters_apply_and_others_are_refused()
    {
        (string Id, string Filter, decimal Sum)[] accepted =
        [
            ("number", """{"field":"amount","op":"gte","value":1000}""", 1000m),
            ("fraction", """{"field":"amount","op":"lt","value":10.5}""", -5m),
            ("negative", """{"field":"amount","op":"gt","value":-5}""", 1250m),
            ("true", """{"field":"urgent","op":"eq","value":true}""", 1000m),
            ("false", """{"field":"urgent","op":"eq","value":false}""", 245m),
            ("text", """{"field":"reason","op":"eq","value":"fees"}""", 1000m),
        ];
        (string Id, string Filter)[] refused =
        [
            ("object", """{"field":"amount","op":"gte","value":{"min":1000}}"""),
            ("list", """{"field":"amount","op":"gte","value":[1000]}"""),
            ("null", """{"field":"amount","op":"gte","value":null}"""),
            ("missing", """{"field":"amount","op":"gte"}"""),
            ("bad-field", """{"field":1,"op":"gte","value":1000}"""),
            ("bad-entry", "\"amount:gte:1000\""),
        ];
        var filters = accepted.Select(item => (item.Id, item.Filter)).Concat(refused).ToArray();
        var seed = await SeedChartSeedAsync(fixture, filters,
            new RoleSpec(Create: true, Read: ["amount", "reason", "urgent"], Write: ["amount", "reason", "urgent"]));
        using var _admin = seed.Admin;
        var (amira, amiraSub) = await MemberAsync(seed, PartnerUsername, PartnerPassword, seed.RoleNames[0]);
        using var _amira = amira;
        _ = await SeedPartnerAsync(amiraSub);
        try
        {
            foreach (var row in new object[]
                     {
                         new { amount = 1000, reason = "fees", urgent = true },
                         new { amount = 250, reason = "other", urgent = false },
                         new { amount = -5, reason = "other", urgent = false },
                     })
            {
                using var created = await SendAsync(amira, HttpMethod.Post,
                    new Uri(BffLoginFixture.HrOrigin, $"/api/records/{seed.Entity}"), row);
                Assert.Equal(HttpStatusCode.Created, created.StatusCode);
            }

            foreach (var (id, _, sum) in accepted)
            {
                var (kpiStatus, kpi) = await DataAsync("kpi-" + id);
                Assert.True(kpiStatus == HttpStatusCode.OK, $"kpi {id}: {kpi}");
                Assert.Equal(sum, kpi.GetProperty("value").GetDecimal());
                var (chartStatus, chart) = await DataAsync("chart-" + id);
                Assert.True(chartStatus == HttpStatusCode.OK, $"chart {id}: {chart}");
                Assert.Equal(sum, Values(chart).Sum());
            }
            foreach (var (id, _) in refused)
                foreach (var component in new[] { "kpi-", "chart-" })
                {
                    var (status, problem) = await DataAsync(component + id);
                    Assert.True(status == HttpStatusCode.BadRequest, $"{component}{id}: {problem}");
                    Assert.Equal("invalid_filter", problem.GetProperty("code").GetString());
                }
        }
        finally
        {
            await DeletePartnerUsersAsync(amiraSub);
        }

        async Task<(HttpStatusCode Status, JsonElement Body)> DataAsync(string id)
        {
            using var response = await amira.GetAsync(new Uri(BffLoginFixture.HrOrigin,
                $"/api/runtime/pages/{seed.PageKey}/components/{id}/data"));
            return (response.StatusCode,
                JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement);
        }
    }

    private async Task<(HttpClient Partner, string PageKey)> SeedChartAsync(
        BffLoginFixture fixture, string[] readable, string[] hidden)
    {
        var seed = await SeedChartSeedAsync(fixture, new RoleSpec(false, readable, []));
        using var _admin = seed.Admin;
        var (partner, _) = await MemberAsync(seed, PartnerUsername, PartnerPassword, seed.RoleNames[0]);
        // `hidden` names the columns the role deliberately lacks; only `readable` is granted.
        Assert.NotEmpty(hidden);
        return (partner, seed.PageKey);
    }

    private Task<ChartSeed> SeedChartSeedAsync(BffLoginFixture fixture, params RoleSpec[] roles) =>
        SeedChartSeedAsync(fixture, [], roles);

    // Each filter adds one KPI and one chart, "kpi-{Id}" and "chart-{Id}", beside "by-reason".
    private async Task<ChartSeed> SeedChartSeedAsync(BffLoginFixture fixture,
        (string Id, string Filter)[] filters, params RoleSpec[] roles)
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var entity = "Disclosure" + suffix;
        var pageKey = "sales-" + suffix;

        var admin = fixture.CreateBrowser();
        await LoginAsync(admin, PlatformOrigin, AdminUsername, AdminPassword);
        var applications = fixture.Factory.Services.GetRequiredService<IApplications>();
        var hr = await applications.FindBySlugAsync("hr")
            ?? throw new InvalidOperationException("The hr Application is not seeded.");
        var adminSub = await SubOfAsync(AdminUsername);

        await applications.SaveDraftAsync(hr.Id, adminSub, DefinitionKind.DataModel, entity,
            """
            {"fields": [
              {"name": "amount", "type": "number"},
              {"name": "reason", "type": "string"},
              {"name": "urgent", "type": "boolean"}
            ]}
            """, 0);

        var roleNames = new string[roles.Length];
        for (var index = 0; index < roles.Length; index++)
        {
            var role = $"dash-role-{suffix}-{index}";
            roleNames[index] = role;
            var permissions = new List<object> { new { action = "read", entity } };
            foreach (var field in roles[index].Read)
                permissions.Add(new { action = "read", entity, field });
            if (roles[index].Create)
                permissions.Add(new { action = "create", entity });
            foreach (var field in roles[index].Write)
                permissions.Add(new { action = "write", entity, field });
            await applications.SaveDraftAsync(hr.Id, adminSub, DefinitionKind.RolePermissions, role,
                JsonSerializer.Serialize(new { permissions }), 0);
        }

        var filtered = string.Concat(filters.Select(item => $$$"""
            ,"kpi-{{{item.Id}}}":{"component":"kpi","version":1,"props":{
               "label":"{{{item.Id}}}","entity":"{{{entity}}}","valueField":"amount","aggregate":"sum",
               "filters":[{{{item.Filter}}}]},"children":[]}
            ,"chart-{{{item.Id}}}":{"component":"chart","version":1,"props":{
               "label":"{{{item.Id}}}","entity":"{{{entity}}}","groupBy":"reason",
               "valueField":"amount","aggregate":"sum","chartType":"bar",
               "filters":[{{{item.Filter}}}]},"children":[]}
            """));
        var page = $$$"""
            {"root":{"component":"page","props":{"title":"Operations"}},
             "components":{
               "by-reason":{"component":"chart","version":1,"props":{
                 "label":"Amount by reason","entity":"{{{entity}}}","groupBy":"reason",
                 "valueField":"amount","aggregate":"sum","chartType":"bar","filters":[]},"children":[]}{{{filtered}}}
             },
             "roles": {{{JsonSerializer.Serialize(roleNames)}}} }
            """;
        await applications.SaveDraftAsync(hr.Id, adminSub, DefinitionKind.Page, pageKey, page, 0);

        using var published = await SendAsync(admin, HttpMethod.Post,
            new Uri(PlatformOrigin, "/api/design/applications/hr/publish"));
        Assert.Equal(HttpStatusCode.OK, published.StatusCode);

        return new ChartSeed(admin, hr.Id, adminSub, entity, pageKey, roleNames);
    }

    private async Task<(HttpClient Browser, Guid Sub)> MemberAsync(ChartSeed seed, string username,
        string password, params string[] roleNames)
    {
        var browser = fixture.CreateBrowser();
        await LoginAsync(browser, BffLoginFixture.HrOrigin, username, password);
        var sub = await SubOfAsync(username);
        var access = fixture.Factory.Services.GetRequiredService<IAccess>();
        await access.GrantMembershipAsync(seed.ApplicationId, sub, creator: false, reviewer: false);
        foreach (var role in roleNames)
            await access.GrantRoleToUserAsync(seed.ApplicationId, role, sub);
        return (browser, sub);
    }

    private static string[] Categories(JsonElement chart) =>
        chart.GetProperty("categories").EnumerateArray().Select(entry => entry.GetString()!).ToArray();

    private static decimal[] Values(JsonElement chart) =>
        chart.GetProperty("series")[0].GetProperty("values").EnumerateArray()
            .Select(entry => entry.GetDecimal()).ToArray();

    private static async Task<Guid> SeedPartnerAsync(Guid userId)
    {
        var partnerId = Guid.NewGuid();
        await using var conn = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await conn.OpenAsync();
        await using (var partner = new NpgsqlCommand(
                         "INSERT INTO access.partners (id, key, name) VALUES ($1, $2, 'Partner')", conn))
        {
            partner.Parameters.AddWithValue(partnerId);
            partner.Parameters.AddWithValue($"partner-{partnerId:N}");
            await partner.ExecuteNonQueryAsync();
        }
        await using (var member = new NpgsqlCommand(
                         """
                         INSERT INTO access.partner_users (user_id, partner_id) VALUES ($1, $2)
                         ON CONFLICT (user_id) DO UPDATE SET partner_id = EXCLUDED.partner_id
                         """, conn))
        {
            member.Parameters.AddWithValue(userId);
            member.Parameters.AddWithValue(partnerId);
            await member.ExecuteNonQueryAsync();
        }
        return partnerId;
    }

    private static async Task DeletePartnerUsersAsync(params Guid[] userIds)
    {
        await using var conn = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await conn.OpenAsync();
        foreach (var userId in userIds)
        {
            await using var delete = new NpgsqlCommand(
                "DELETE FROM access.partner_users WHERE user_id = $1", conn);
            delete.Parameters.AddWithValue(userId);
            await delete.ExecuteNonQueryAsync();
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
