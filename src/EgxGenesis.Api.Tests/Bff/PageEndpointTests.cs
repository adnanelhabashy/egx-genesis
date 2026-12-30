using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using EgxGenesis.Modules.Access;
using EgxGenesis.Modules.Applications;
using Microsoft.Extensions.DependencyInjection;

namespace EgxGenesis.Api.Tests.Bff;

/// <summary>
/// Issue #205: the Runtime serves a published Page from the active Release only to the roles
/// its Definition lists; an unpermitted or missing Page is the same 404 and navigation lists
/// only permitted Pages.
/// </summary>
[Collection("Postgres")]
public sealed class PageEndpointTests(BffLoginFixture fixture) : IClassFixture<BffLoginFixture>
{
    private static readonly Uri PlatformOrigin = new($"https://{BffLoginFixture.PlatformDomain}");
    private const string AdminUsername = "sara.adel";
    private const string AdminPassword = "sara-dev-only";

    [Fact]
    public async Task Unpermitted_role_gets_404()
    {
        var (applicationId, origin) = await PublishPageAsync("examiners",
            """{"root":{"component":"page","props":{"title":"Examiners"}},"components":{},"roles":["Examiner"]}""");
        using var browser = fixture.CreateBrowser();
        await LoginAsync(browser, origin, KeycloakRealm.Username, KeycloakRealm.UserPassword);
        var actorId = await SubOfAsync(KeycloakRealm.Username);
        var access = fixture.Factory.Services.GetRequiredService<IAccess>();
        await access.GrantMembershipAsync(applicationId, actorId, creator: false, reviewer: false);
        await access.DefineRoleAsync(applicationId, "Preparer");
        await access.GrantRoleToUserAsync(applicationId, "Preparer", actorId);
        using var response = await browser.GetAsync(new Uri(origin, "/api/runtime/pages/examiners"));
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Equal("page_not_found", JsonDocument.Parse(body).RootElement.GetProperty("error").GetString());

        // A missing Page answers the exact same body, so the caller cannot tell them apart.
        using var missing = await browser.GetAsync(new Uri(origin, "/api/runtime/pages/missing"));
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.Equal(body, await missing.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Permitted_role_gets_200()
    {
        var (applicationId, origin) = await PublishPageAsync("examiners",
            """
            {"root":{"component":"page","props":{"title":"Examiners"}},
             "components":{"h1":{"component":"text","version":1,"props":{"text":"Examiners","headingLevel":1},"children":[]}},
             "roles":["Examiner"]}
            """);
        using var browser = fixture.CreateBrowser();
        await LoginAsync(browser, origin, KeycloakRealm.Username, KeycloakRealm.UserPassword);
        var actorId = await SubOfAsync(KeycloakRealm.Username);
        var access = fixture.Factory.Services.GetRequiredService<IAccess>();
        await access.GrantMembershipAsync(applicationId, actorId, creator: false, reviewer: false);
        await access.GrantRoleToUserAsync(applicationId, "Examiner", actorId);

        using var response = await browser.GetAsync(new Uri(origin, "/api/runtime/pages/examiners"));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var root = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("examiners", root.GetProperty("key").GetString());
        var schema = root.GetProperty("schema");
        Assert.Equal("page", schema.GetProperty("root").GetProperty("component").GetString());
        Assert.Equal("Examiners",
            schema.GetProperty("components").GetProperty("h1").GetProperty("props").GetProperty("text").GetString());
        Assert.Contains(schema.GetProperty("roles").EnumerateArray().Select(role => role.GetString()),
            role => role == "Examiner");
    }

    [Fact]
    public async Task Unauthenticated_page_is_401()
    {
        var (_, origin) = await PublishPageAsync("examiners",
            """{"root":{"component":"page","props":{}},"components":{},"roles":["Examiner"]}""");
        using var anonymous = fixture.CreateBrowser();
        using var page = await anonymous.GetAsync(new Uri(origin, "/api/runtime/pages/examiners"));
        Assert.Equal(HttpStatusCode.Unauthorized, page.StatusCode);
        using var list = await anonymous.GetAsync(new Uri(origin, "/api/runtime/pages"));
        Assert.Equal(HttpStatusCode.Unauthorized, list.StatusCode);
    }

    [Fact]
    public async Task Nav_hides_unpermitted_pages()
    {
        var (applicationId, origin) = await PublishPagesAsync(
            [
                ("secret", """{"root":{"component":"page","props":{"title":"Secret","order":1}},"components":{},"roles":["Manager"]}"""),
                ("disclosures", ExaminerPage("Disclosures", 10)),
                ("dashboard", ExaminerPage("Dashboard", 5)),
            ],
            [("Examiner", """{"permissions":[]}"""), ("Manager", """{"permissions":[]}""")]);
        using var browser = fixture.CreateBrowser();
        await LoginAsync(browser, origin, KeycloakRealm.Username, KeycloakRealm.UserPassword);
        var actorId = await SubOfAsync(KeycloakRealm.Username);
        var access = fixture.Factory.Services.GetRequiredService<IAccess>();
        await access.GrantMembershipAsync(applicationId, actorId, creator: false, reviewer: false);
        await access.GrantRoleToUserAsync(applicationId, "Examiner", actorId);

        using var response = await browser.GetAsync(new Uri(origin, "/api/runtime/pages"));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var items = JsonDocument.Parse(await response.Content.ReadAsStringAsync())
            .RootElement.GetProperty("items").EnumerateArray().ToArray();
        Assert.Equal(new[] { "dashboard", "disclosures" },
            items.Select(item => item.GetProperty("key").GetString()).ToArray());
        Assert.Equal(new[] { "Dashboard", "Disclosures" },
            items.Select(item => item.GetProperty("title").GetProperty("en").GetString()).ToArray());
        Assert.Equal(new[] { 5, 10 }, items.Select(item => item.GetProperty("order").GetInt32()).ToArray());
    }

    /// <summary>#508: a link is never blank. Each language falls back to the other one, then to
    /// the Page key; an older text title counts for both languages.</summary>
    [Fact]
    public async Task Nav_title_is_filled_in_both_languages()
    {
        (string Key, string Title, string Ar, string En)[] cases =
        [
            ("both", """{"ar":"الطلبات","en":"Requests"}""", "الطلبات", "Requests"),
            ("text", "\"Old title\"", "Old title", "Old title"),
            ("only-ar", """{"ar":"الطلبات"}""", "الطلبات", "الطلبات"),
            ("only-en", """{"ar":"  ","en":"Requests"}""", "Requests", "Requests"),
            ("blank", """{"ar":" ","en":""}""", "blank", "blank"),
            ("blank-text", "\"  \"", "blank-text", "blank-text"),
            ("number", "5", "number", "number"),
            ("list", """["Requests"]""", "list", "list"),
            ("null", "null", "null", "null"),
            ("wrong-inside", """{"ar":5,"en":{"x":"y"}}""", "wrong-inside", "wrong-inside"),
        ];
        var pages = cases.Select(item => (item.Key,
                $$$"""{"root":{"component":"page","props":{"title":{{{item.Title}}}}},"components":{},"roles":["Examiner"]}"""))
            .Append(("untitled", """{"root":{"component":"page","props":{}},"components":{},"roles":["Examiner"]}"""))
            .ToArray();
        var (applicationId, origin) = await PublishPagesAsync(pages, [("Examiner", """{"permissions":[]}""")]);
        using var browser = fixture.CreateBrowser();
        await LoginAsync(browser, origin, KeycloakRealm.Username, KeycloakRealm.UserPassword);
        var actorId = await SubOfAsync(KeycloakRealm.Username);
        var access = fixture.Factory.Services.GetRequiredService<IAccess>();
        await access.GrantMembershipAsync(applicationId, actorId, creator: false, reviewer: false);
        await access.GrantRoleToUserAsync(applicationId, "Examiner", actorId);

        using var response = await browser.GetAsync(new Uri(origin, "/api/runtime/pages"));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var titles = JsonDocument.Parse(await response.Content.ReadAsStringAsync())
            .RootElement.GetProperty("items").EnumerateArray()
            .Select(item => (item.GetProperty("key").GetString()!,
                item.GetProperty("title").GetProperty("ar").GetString()!,
                item.GetProperty("title").GetProperty("en").GetString()!))
            .Order().ToArray();
        Assert.Equal(cases.Select(item => (item.Key, item.Ar, item.En)).Append(("untitled", "untitled", "untitled"))
            .Order().ToArray(), titles);
    }

    [Fact]
    public async Task Other_application_page_is_404()
    {
        const string schema = """{"root":{"component":"page","props":{"title":"Examiners"}},"components":{},"roles":["Examiner"]}""";
        var (applicationId, origin) = await PublishPageAsync("examiners", schema);
        using var browser = fixture.CreateBrowser();
        await LoginAsync(browser, origin, KeycloakRealm.Username, KeycloakRealm.UserPassword);
        var actorId = await SubOfAsync(KeycloakRealm.Username);
        var access = fixture.Factory.Services.GetRequiredService<IAccess>();
        await access.GrantMembershipAsync(applicationId, actorId, creator: false, reviewer: false);
        await access.GrantRoleToUserAsync(applicationId, "Examiner", actorId);

        // A second Application with the same Page key is isolated by its host and scope.
        var (_, otherOrigin) = await PublishPageAsync("examiners", schema);
        using var otherBrowser = fixture.CreateBrowser();
        await LoginAsync(otherBrowser, otherOrigin, KeycloakRealm.Username, KeycloakRealm.UserPassword);
        using var response = await otherBrowser.GetAsync(new Uri(otherOrigin, "/api/runtime/pages/examiners"));
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("page_not_found", JsonDocument.Parse(await response.Content.ReadAsStringAsync())
            .RootElement.GetProperty("error").GetString());
    }

    /// <summary>#107: the Page response is per caller. Columns and sorts the caller cannot read are
    /// removed with the field check Records uses, a filter is never dropped (that would show more
    /// rows), and the stored Definition stays whole.</summary>
    [Fact]
    public async Task Unreadable_fields_never_reach_the_browser()
    {
        const string page =
            """
            {"root":{"component":"page","props":{"title":"Requests"}},"components":{
              "all":{"component":"grid","version":1,"props":{"entity":"PageRequest",
                "columns":[{"field":"amount","header":"Amount"},{"field":"reason","header":"Reason"},{"field":"secret","header":"Hidden"}],
                "sort":[{"field":"secret"},{"field":"amount","descending":true}],
                "filters":[{"field":"amount","op":"gte","value":"0"}]},"children":[]},
              "pending":{"component":"grid","version":1,"props":{"entity":"PageRequest",
                "columns":[{"field":"secret","header":"Hidden"}],
                "filters":[{"field":"secret","op":"eq","value":"classified"}]},"children":[]},
              "chart":{"component":"chart","version":1,"props":{"entity":"PageRequest","groupBy":"secret",
                "valueField":"amount","aggregate":"sum","chartType":"bar",
                "filters":[{"field":"secret","op":"eq","value":"classified"}]},"children":[]}},
             "roles":["viewer","operations"]}
            """;
        static string Grants(params string[] fields) => JsonSerializer.Serialize(new
        {
            permissions = new object[] { new { action = "read", entity = "PageRequest" }, new { action = "create", entity = "PageRequest" } }
                .Concat(fields.SelectMany(field => new object[]
                {
                    new { action = "read", entity = "PageRequest", field },
                    new { action = "write", entity = "PageRequest", field },
                })),
        });
        var (applicationId, origin) = await PublishPagesAsync([("requests", page)],
            [("viewer", Grants("amount", "reason")), ("operations", Grants("amount", "reason", "secret"))],
            """{"fields":[{"name":"amount","type":"number"},{"name":"reason","type":"string"},{"name":"secret","type":"string"}]}""");
        var access = fixture.Factory.Services.GetRequiredService<IAccess>();

        // An Admin gets no bypass here, exactly as in Records: the role decides.
        using var viewer = await MemberAsync(AdminUsername, AdminPassword, "viewer");
        using var operations = await MemberAsync(KeycloakRealm.Username, KeycloakRealm.UserPassword, "operations");

        // Zero rows: readable columns stay. Both orders: no response is shared between users.
        await AssertViewerAsync();
        await AssertOperationsAsync();
        await AssertViewerAsync();

        // A row whose readable field is empty does not lose that column.
        using (var created = await SendAsync(operations, HttpMethod.Post,
                   new Uri(origin, "/api/records/PageRequest"), new { amount = 5, secret = "classified" }))
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        await AssertOperationsAsync();
        await AssertViewerAsync();

        // The Page agrees with Records, and the masked filter fails closed instead of widening.
        using var rows = await viewer.GetAsync(new Uri(origin, "/api/records/PageRequest"));
        Assert.Equal(["amount"], JsonDocument.Parse(await rows.Content.ReadAsStringAsync()).RootElement[0]
            .GetProperty("data").EnumerateObject().Select(property => property.Name));
        foreach (var path in new[] { "", "/export" })
        {
            using var masked = await viewer.GetAsync(
                new Uri(origin, $"/api/records/PageRequest{path}?format=csv&filter=%3A%3A"));
            Assert.Equal(HttpStatusCode.BadRequest, masked.StatusCode);
        }

        async Task AssertViewerAsync()
        {
            var (body, components) = await ReadAsync(viewer);
            Assert.DoesNotContain("secret", body);
            Assert.DoesNotContain("classified", body);
            Assert.Equal(["amount", "reason"], Fields(components, "all", "columns"));
            Assert.Equal(["amount"], Fields(components, "all", "sort"));
            Assert.Equal(["amount"], Fields(components, "all", "filters"));
            Assert.Empty(Fields(components, "pending", "columns"));
            Assert.Equal([""], Fields(components, "pending", "filters"));
            Assert.Equal("amount", components.GetProperty("chart").GetProperty("props").GetProperty("valueField").GetString());
        }

        async Task AssertOperationsAsync()
        {
            var (_, components) = await ReadAsync(operations);
            Assert.True(System.Text.Json.Nodes.JsonNode.DeepEquals(
                System.Text.Json.Nodes.JsonNode.Parse(page)!["components"],
                System.Text.Json.Nodes.JsonNode.Parse(components.GetRawText())));
        }

        async Task<(string Body, JsonElement Components)> ReadAsync(HttpClient browser)
        {
            using var response = await browser.GetAsync(new Uri(origin, "/api/runtime/pages/requests"));
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.True(response.Headers.CacheControl is { NoStore: true, Private: true });
            var body = await response.Content.ReadAsStringAsync();
            return (body, JsonDocument.Parse(body).RootElement.GetProperty("schema").GetProperty("components"));
        }

        async Task<HttpClient> MemberAsync(string username, string password, string role)
        {
            var browser = fixture.CreateBrowser();
            await LoginAsync(browser, origin, username, password);
            var actorId = await SubOfAsync(username);
            await access.GrantMembershipAsync(applicationId, actorId, creator: false, reviewer: false);
            await access.GrantRoleToUserAsync(applicationId, role, actorId);
            return browser;
        }

        static string?[] Fields(JsonElement components, string id, string prop) =>
            components.GetProperty(id).GetProperty("props").GetProperty(prop).EnumerateArray()
                .Select(entry => entry.GetProperty("field").GetString()).ToArray();
    }

    private static string ExaminerPage(string title, int order) =>
        """{"root":{"component":"page","props":{"title":"__TITLE__","order":__ORDER__}},"components":{},"roles":["Examiner"]}"""
            .Replace("__TITLE__", title)
            .Replace("__ORDER__", order.ToString(System.Globalization.CultureInfo.InvariantCulture));

    private async Task<(Guid ApplicationId, Uri Origin)> PublishPageAsync(string key, string schema)
    {
        var roles = JsonDocument.Parse(schema).RootElement.GetProperty("roles").EnumerateArray()
            .Select(role => role.GetString()!)
            .Distinct(StringComparer.Ordinal)
            .Select(role => (Role: role, Content: """{"permissions":[]}"""))
            .ToArray();
        return await PublishPagesAsync([(key, schema)], roles);
    }

    private async Task<(Guid ApplicationId, Uri Origin)> PublishPagesAsync(
        IReadOnlyList<(string Key, string Schema)> pages,
        IReadOnlyList<(string Role, string Content)> roles, string? pageRequestModel = null)
    {
        using var admin = fixture.CreateBrowser();
        await LoginAsync(admin, PlatformOrigin, AdminUsername, AdminPassword);
        var slug = "t" + Guid.NewGuid().ToString("N")[..12];
        using var created = await SendAsync(admin, HttpMethod.Post,
            new Uri(PlatformOrigin, "/api/admin/applications"), new { slug, name = "Page Target" });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var applicationId = await AdminScalarAsync<Guid>(
            "SELECT id FROM applications.applications WHERE slug = $1", slug);

        var applications = fixture.Factory.Services.GetRequiredService<IApplications>();
        var actor = await SubOfAsync(AdminUsername);
        if (pageRequestModel is not null)
            await applications.SaveDraftAsync(applicationId, actor, DefinitionKind.DataModel, "PageRequest",
                pageRequestModel, 0);
        foreach (var (role, content) in roles)
            await applications.SaveDraftAsync(applicationId, actor, DefinitionKind.RolePermissions, role, content, 0);
        foreach (var (key, schema) in pages)
            await applications.SaveDraftAsync(applicationId, actor, DefinitionKind.Page, key, schema, 0);
        using var published = await SendAsync(admin, HttpMethod.Post,
            new Uri(PlatformOrigin, $"/api/design/applications/{slug}/publish"));
        Assert.Equal(HttpStatusCode.OK, published.StatusCode);

        var origin = new Uri($"https://{slug}.{BffLoginFixture.PlatformDomain}");
        await fixture.Realm.AllowOriginAsync(origin);
        return (applicationId, origin);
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
        await using var conn = new Npgsql.NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await conn.OpenAsync();
        await using var cmd = new Npgsql.NpgsqlCommand(sql, conn);
        foreach (var arg in args) cmd.Parameters.AddWithValue(arg);
        return (T)(await cmd.ExecuteScalarAsync())!;
    }
}
