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
        // #174: the Runtime Form needs the "view" permission on Form, published with the Form.
        await SaveRoleDraftAsync(applications, applicationId, actor, "viewer",
            """{"permissions":[{"action":"view","entity":"Form"}]}""");
        var drafts = await applications.GetChangedDraftsAsync(applicationId);
        Assert.Equal(1, await applications.PublishAsync(applicationId, actor, "sara.adel", drafts, []));

        var access = fixture.Factory.Services.GetRequiredService<IAccess>();
        await access.GrantMembershipAsync(applicationId, actor, false, false);
        await access.GrantRoleToUserAsync(applicationId, "viewer", actor);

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

    [Fact]
    public async Task Unpublished_model_never_served()
    {
        using var admin = fixture.CreateBrowser();
        await LoginAsync(admin, PlatformOrigin, AdminUsername, AdminPassword);
        var slug = await CreateApplicationAsync(admin);
        var applicationId = await ApplicationIdAsync(slug);
        var applications = fixture.Factory.Services.GetRequiredService<IApplications>();
        var adminSub = await SubOfAsync(AdminUsername);
        await applications.SaveDraftAsync(applicationId, adminSub, DefinitionKind.DataModel, "Disclosure",
            """{"fields":[{"name":"amount","type":"number","required":true,"max":100}]}""", 0);
        // #174: runtime permissions are published RolePermissions Definitions, not rows behind Publish.
        await SaveRoleDraftAsync(applications, applicationId, adminSub, "clerk", $$"""
            {"permissions":[
              {"action":"create","entity":"Disclosure"},
              {"action":"write","entity":"Disclosure","field":"amount"}
            ]}
            """);
        using var first = await SendAsync(admin, HttpMethod.Post, DesignUrl(slug, "publish"));
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);

        var origin = new Uri($"https://{slug}.{BffLoginFixture.PlatformDomain}");
        await fixture.Realm.AllowOriginAsync(origin);
        using var clerk = fixture.CreateBrowser();
        await LoginAsync(clerk, origin, KeycloakRealm.Username, KeycloakRealm.UserPassword);
        var clerkSub = await SubOfAsync(KeycloakRealm.Username);
        var access = fixture.Factory.Services.GetRequiredService<IAccess>();
        await access.GrantMembershipAsync(applicationId, clerkSub, creator: false, reviewer: false);
        await access.GrantRoleToUserAsync(applicationId, "clerk", clerkSub);

        var recordUrl = new Uri(origin, "/api/records/Disclosure");
        using var created = await SendAsync(clerk, HttpMethod.Post, recordUrl, new { amount = 50 });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        Assert.Equal(1, JsonDocument.Parse(await created.Content.ReadAsStringAsync())
            .RootElement.GetProperty("dataModelVersion").GetInt32());

        // A tighter Data Model saved as a Draft is not live: writes still use Version 1.
        await applications.SaveDraftAsync(applicationId, adminSub, DefinitionKind.DataModel, "Disclosure",
            """{"fields":[{"name":"amount","type":"number","required":true,"max":10}]}""", 1);
        using var unpublished = await SendAsync(clerk, HttpMethod.Post, recordUrl, new { amount = 50 });
        Assert.Equal(HttpStatusCode.Created, unpublished.StatusCode);
        Assert.Equal(1, JsonDocument.Parse(await unpublished.Content.ReadAsStringAsync())
            .RootElement.GetProperty("dataModelVersion").GetInt32());
        Assert.Equal(1L, await AdminScalarAsync<long>(
            "SELECT count(*) FROM records.data_model_versions WHERE application_id = $1 AND entity = 'Disclosure'",
            applicationId));

        // ADR-0018: Publish rejects the narrower Draft, so Version 1 stays the stored schema.
        using var narrowed = await SendAsync(admin, HttpMethod.Post, DesignUrl(slug, "publish"));
        Assert.Equal(HttpStatusCode.BadRequest, narrowed.StatusCode);
        Assert.Equal(1L, await AdminScalarAsync<long>(
            "SELECT count(*) FROM records.data_model_versions WHERE application_id = $1 AND entity = 'Disclosure'",
            applicationId));

        // An additive Version 2 is what Publish accepts; Rollback still restores Version 1.
        await applications.SaveDraftAsync(applicationId, adminSub, DefinitionKind.DataModel, "Disclosure",
            """{"fields":[{"name":"amount","type":"number","required":true,"max":100},{"name":"note","type":"string"}]}""", 2);
        using var second = await SendAsync(admin, HttpMethod.Post, DesignUrl(slug, "publish"));
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        using var underV2 = await SendAsync(clerk, HttpMethod.Post, recordUrl, new { amount = 50 });
        Assert.Equal(HttpStatusCode.Created, underV2.StatusCode);
        Assert.Equal(2, JsonDocument.Parse(await underV2.Content.ReadAsStringAsync())
            .RootElement.GetProperty("dataModelVersion").GetInt32());

        // Rollback makes Version 1 live again, though 2 is still the newest stored row.
        using var rolledBack = await SendAsync(admin, HttpMethod.Post, DesignUrl(slug, "rollback"),
            new { releaseNo = 1, reason = "back to the earlier Release" });
        Assert.Equal(HttpStatusCode.OK, rolledBack.StatusCode);
        using var underV1 = await SendAsync(clerk, HttpMethod.Post, recordUrl, new { amount = 50 });
        Assert.Equal(HttpStatusCode.Created, underV1.StatusCode);
        Assert.Equal(1, JsonDocument.Parse(await underV1.Content.ReadAsStringAsync())
            .RootElement.GetProperty("dataModelVersion").GetInt32());
    }

    [Fact]
    public async Task V1_record_under_v2()
    {
        using var admin = fixture.CreateBrowser();
        await LoginAsync(admin, PlatformOrigin, AdminUsername, AdminPassword);
        var slug = await CreateApplicationAsync(admin);
        var applicationId = await ApplicationIdAsync(slug);
        var applications = fixture.Factory.Services.GetRequiredService<IApplications>();
        var adminSub = await SubOfAsync(AdminUsername);
        await applications.SaveDraftAsync(applicationId, adminSub, DefinitionKind.DataModel, "Disclosure",
            """
            {"fields":[
              {"name":"amount","type":"number","required":true},
              {"name":"reason","type":"string"}
            ]}
            """, 0);
        await SaveRoleDraftAsync(applications, applicationId, adminSub, "clerk", ClerkPermissions(notes: false));
        using var first = await SendAsync(admin, HttpMethod.Post, DesignUrl(slug, "publish"));
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);

        var origin = new Uri($"https://{slug}.{BffLoginFixture.PlatformDomain}");
        await fixture.Realm.AllowOriginAsync(origin);
        using var clerk = fixture.CreateBrowser();
        await LoginAsync(clerk, origin, KeycloakRealm.Username, KeycloakRealm.UserPassword);
        var clerkSub = await SubOfAsync(KeycloakRealm.Username);
        var access = fixture.Factory.Services.GetRequiredService<IAccess>();
        await access.GrantMembershipAsync(applicationId, clerkSub, creator: false, reviewer: false);
        await access.GrantRoleToUserAsync(applicationId, "clerk", clerkSub);

        var recordUrl = new Uri(origin, "/api/records/Disclosure");
        using var v1 = await SendAsync(clerk, HttpMethod.Post, recordUrl, new { amount = 1, reason = "first" });
        Assert.Equal(HttpStatusCode.Created, v1.StatusCode);

        // ADR-0018: Version 2 only adds an optional field; the v1 record keeps its Version.
        await applications.SaveDraftAsync(applicationId, adminSub, DefinitionKind.DataModel, "Disclosure",
            """
            {"fields":[
              {"name":"amount","type":"number","required":true},
              {"name":"reason","type":"string"},
              {"name":"notes","type":"string"}
            ]}
            """, 1);
        // The notes field exists only from v2, so its permission publishes with v2 (#174).
        await SaveRoleDraftAsync(applications, applicationId, adminSub, "clerk", ClerkPermissions(notes: true));
        using var second = await SendAsync(admin, HttpMethod.Post, DesignUrl(slug, "publish"));
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        using var v2 = await SendAsync(clerk, HttpMethod.Post, recordUrl,
            new { amount = 2, reason = "second", notes = "later" });
        Assert.Equal(HttpStatusCode.Created, v2.StatusCode);
        Assert.Equal(2, JsonDocument.Parse(await v2.Content.ReadAsStringAsync())
            .RootElement.GetProperty("dataModelVersion").GetInt32());

        using var queried = await clerk.GetAsync(recordUrl);
        Assert.Equal(HttpStatusCode.OK, queried.StatusCode);
        var records = JsonDocument.Parse(await queried.Content.ReadAsStringAsync())
            .RootElement.EnumerateArray().ToList();
        Assert.Equal(2, records.Count);
        var underV1 = Assert.Single(records, record => record.GetProperty("dataModelVersion").GetInt32() == 1);
        var data = underV1.GetProperty("data");
        Assert.Equal(1m, data.GetProperty("amount").GetDecimal());
        Assert.Equal("first", data.GetProperty("reason").GetString());
        Assert.False(data.TryGetProperty("notes", out _));
        Assert.Single(records, record => record.GetProperty("dataModelVersion").GetInt32() == 2);

        // Rollback re-pins Version 1: the newer Version's field is unknown to that Release.
        using var rolledBack = await SendAsync(admin, HttpMethod.Post, DesignUrl(slug, "rollback"),
            new { releaseNo = 1, reason = "back to the earlier Release" });
        Assert.Equal(HttpStatusCode.OK, rolledBack.StatusCode);
        using var reread = await clerk.GetAsync(recordUrl);
        var rereadRecords = JsonDocument.Parse(await reread.Content.ReadAsStringAsync())
            .RootElement.EnumerateArray().ToList();
        Assert.Equal(1m, Assert.Single(rereadRecords,
            record => record.GetProperty("dataModelVersion").GetInt32() == 1)
            .GetProperty("data").GetProperty("amount").GetDecimal());
        Assert.False(Assert.Single(rereadRecords,
            record => record.GetProperty("dataModelVersion").GetInt32() == 2)
            .GetProperty("data").TryGetProperty("notes", out _));
    }

    [Fact]
    public void No_latest_resolution()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "web", "package.json")))
            root = root.Parent;
        Assert.NotNull(root);

        static IEnumerable<string> Matches(string directory, string needle) =>
            Directory.EnumerateFiles(directory, "*.cs", SearchOption.AllDirectories)
                .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")
                    && !path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"))
                .SelectMany(path => File.ReadLines(path).Select((line, index) => (line, lineNumber: index + 1))
                    .Where(entry => entry.line.Contains(needle, StringComparison.Ordinal))
                    .Select(entry => $"{path}:{entry.lineNumber}: {entry.line.Trim()}"));

        var hits = Matches(Path.Combine(root.FullName, "src", "EgxGenesis.Api"), "/api/forms/active")
            .Concat(Matches(Path.Combine(root.FullName, "src", "EgxGenesis.Modules.Records"), "max(version)"))
            // Split so the grep test does not match itself.
            .Concat(Matches(Path.Combine(root.FullName, "src", "EgxGenesis.Modules.Applications"),
                "GetActiveRelease" + "ContentAsync"))
            .ToArray();
        Assert.Empty(hits);
    }

    private static string ClerkPermissions(bool notes) => notes
        ? """
          {"permissions":[
            {"action":"create","entity":"Disclosure"},
            {"action":"read","entity":"Disclosure"},
            {"action":"write","entity":"Disclosure","field":"amount"},
            {"action":"read","entity":"Disclosure","field":"amount"},
            {"action":"write","entity":"Disclosure","field":"reason"},
            {"action":"read","entity":"Disclosure","field":"reason"},
            {"action":"write","entity":"Disclosure","field":"notes"},
            {"action":"read","entity":"Disclosure","field":"notes"}
          ]}
          """
        : """
          {"permissions":[
            {"action":"create","entity":"Disclosure"},
            {"action":"read","entity":"Disclosure"},
            {"action":"write","entity":"Disclosure","field":"amount"},
            {"action":"read","entity":"Disclosure","field":"amount"},
            {"action":"write","entity":"Disclosure","field":"reason"},
            {"action":"read","entity":"Disclosure","field":"reason"}
          ]}
          """;

    private static async Task SaveRoleDraftAsync(IApplications applications, Guid applicationId,
        Guid actor, string role, string content)
    {
        var draft = await applications.GetDraftAsync(applicationId,
            new DefinitionKey(DefinitionKind.RolePermissions, role));
        await applications.SaveDraftAsync(applicationId, actor, DefinitionKind.RolePermissions, role,
            content, draft?.Revision ?? 0);
    }

    private static Uri DesignUrl(string slug, string operation) =>
        new(PlatformOrigin, $"/api/design/applications/{slug}/{operation}");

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
