using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using ClosedXML.Excel;
using EgxGenesis.Api.Tests.Bff;
using EgxGenesis.Modules.Access;
using EgxGenesis.Modules.Applications;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace EgxGenesis.Api.Tests;

/// <summary>#102: Grid aggregates and CSV/XLSX export over HTTP. Every path goes through
/// Records so field permissions and Partner scoping hold; CSV cells are formula-neutralised
/// and exports are capped at 10 000 rows.</summary>
[Collection("Postgres")]
public sealed class GridExportTests(BffLoginFixture fixture) : IClassFixture<BffLoginFixture>
{
    private static readonly Uri PlatformOrigin = new($"https://{BffLoginFixture.PlatformDomain}");
    private const string AdminUsername = "sara.adel";
    private const string AdminPassword = "sara-dev-only";

    private const string DisclosureModel =
        """
        {"fields":[
          {"name":"note","type":"string"},
          {"name":"amount","type":"number"},
          {"name":"examinerNotes","type":"string"}
        ]}
        """;

    private const string ReaderPermissions =
        """
        {"permissions":[
          {"action":"read","entity":"{{entity}}"},
          {"action":"read","entity":"{{entity}}","field":"note"},
          {"action":"read","entity":"{{entity}}","field":"amount"}
        ]}
        """;

    private async Task<(Guid Hr, Guid AdminSub, string Entity)> PublishAsync(
        string model, params (string Role, string Permissions)[] roles)
    {
        using var admin = fixture.CreateBrowser();
        await LoginAsync(admin, PlatformOrigin, AdminUsername, AdminPassword);
        var entity = "Exp" + Guid.NewGuid().ToString("N")[..8];
        var applications = fixture.Factory.Services.GetRequiredService<IApplications>();
        var hr = await AdminScalarAsync<Guid>("SELECT id FROM applications.applications WHERE slug = 'hr'");
        var adminSub = await SubOfAsync(AdminUsername);

        await applications.SaveDraftAsync(hr, adminSub, DefinitionKind.DataModel, entity, model, 0);
        foreach (var (role, permissions) in roles)
            await SaveRoleDraftAsync(applications, hr, adminSub,
                role.Replace("{{entity}}", entity), permissions.Replace("{{entity}}", entity));
        using var published = await SendAsync(admin, HttpMethod.Post,
            new Uri(PlatformOrigin, "/api/design/applications/hr/publish"));
        Assert.Equal(HttpStatusCode.OK, published.StatusCode);
        return (hr, adminSub, entity);
    }

    private async Task<HttpClient> LoginAsync(string username, string password)
    {
        var browser = fixture.CreateBrowser();
        var attempt = await KeycloakBrowser.TryLoginAsync(
            browser, new Uri(BffLoginFixture.HrOrigin, "/bff/login"), username, password);
        Assert.True(attempt.LoggedIn, $"Login as {username} did not complete.");
        return browser;
    }

    private async Task<HttpClient> ReaderAsync(Guid hr, string role, string username, string password)
    {
        var access = fixture.Factory.Services.GetRequiredService<IAccess>();
        var browser = await LoginAsync(username, password);
        var sub = await SubOfAsync(username);
        await access.GrantMembershipAsync(hr, sub, creator: false, reviewer: false);
        await access.GrantRoleToUserAsync(hr, role, sub);
        return browser;
    }

    private static async Task InsertRecordAsync(Guid hr, string entity, string json, Guid? partnerOwner = null)
    {
        await ExecuteAsync(
            """
            INSERT INTO records.business_records
                (id, application_id, entity, data, data_model_version, revision, partner_owner_id)
            VALUES (gen_random_uuid(), $1, $2, $3::jsonb, 1, 1, $4)
            """, hr, entity, json, partnerOwner is { } owner ? owner : DBNull.Value);
    }

    private async Task<(HttpClient Reader, string Entity)> SeedFormulaRecordAsync(BffLoginFixture fixture)
    {
        using var admin = fixture.CreateBrowser();
        await LoginAsync(admin, PlatformOrigin, AdminUsername, AdminPassword);
        var entity = "Exp" + Guid.NewGuid().ToString("N")[..8];
        var applications = fixture.Factory.Services.GetRequiredService<IApplications>();
        var access = fixture.Factory.Services.GetRequiredService<IAccess>();
        var hr = await AdminScalarAsync<Guid>("SELECT id FROM applications.applications WHERE slug = 'hr'");
        var adminSub = await SubOfAsync(AdminUsername);

        const string model = """{"fields":[{"name":"note","type":"string"}]}""";
        await applications.SaveDraftAsync(hr, adminSub, DefinitionKind.DataModel, entity, model, 0);
        var posterRole = "poster-" + entity;
        var readerRole = "reader-" + entity;
        await SaveRoleDraftAsync(applications, hr, adminSub, posterRole, $$"""
            {"permissions":[
              {"action":"create","entity":"{{entity}}"},
              {"action":"write","entity":"{{entity}}","field":"note"}
            ]}
            """);
        await SaveRoleDraftAsync(applications, hr, adminSub, readerRole, $$"""
            {"permissions":[
              {"action":"read","entity":"{{entity}}"},
              {"action":"read","entity":"{{entity}}","field":"note"}
            ]}
            """);
        using var published = await SendAsync(admin, HttpMethod.Post,
            new Uri(PlatformOrigin, "/api/design/applications/hr/publish"));
        Assert.Equal(HttpStatusCode.OK, published.StatusCode);

        using var poster = fixture.CreateBrowser();
        await LoginAsync(poster, BffLoginFixture.HrOrigin, KeycloakRealm.Username, KeycloakRealm.UserPassword);
        var posterSub = await SubOfAsync(KeycloakRealm.Username);
        await access.GrantMembershipAsync(hr, posterSub, creator: false, reviewer: false);
        await access.GrantRoleToUserAsync(hr, posterRole, posterSub);
        using (var created = await SendAsync(poster, HttpMethod.Post,
            new Uri(BffLoginFixture.HrOrigin, $"/api/records/{entity}"),
            new { note = "=HYPERLINK(\"https://evil.test\")" }))
        {
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        }

        var reader = fixture.CreateBrowser();
        await LoginAsync(reader, BffLoginFixture.HrOrigin, AdminUsername, AdminPassword);
        await access.GrantMembershipAsync(hr, adminSub, creator: false, reviewer: false);
        await access.GrantRoleToUserAsync(hr, readerRole, adminSub);
        return (reader, entity);
    }

    [Fact]
    public async Task Aggregates()
    {
        var (hr, _, entity) = await PublishAsync(DisclosureModel,
            ("reader-{{entity}}", ReaderPermissions));
        await InsertRecordAsync(hr, entity, """{"note":"n1","amount":10,"reason":"a","examinerNotes":"secret"}""");
        await InsertRecordAsync(hr, entity, """{"note":"n2","amount":30,"reason":"a"}""");
        await InsertRecordAsync(hr, entity, """{"note":"n3","amount":20,"reason":"b"}""");
        using var reader = await ReaderAsync(hr, "reader-" + entity, AdminUsername, AdminPassword);

        using (var count = await reader.GetAsync(new Uri(BffLoginFixture.HrOrigin,
                   $"/api/records/{entity}/aggregate?function=count")))
        {
            Assert.Equal(HttpStatusCode.OK, count.StatusCode);
            var group = JsonDocument.Parse(await count.Content.ReadAsStringAsync()).RootElement
                .GetProperty("groups").EnumerateArray().Single();
            Assert.Equal(JsonValueKind.Null, group.GetProperty("group").ValueKind);
            Assert.Equal(3m, group.GetProperty("value").GetDecimal());
        }

        foreach (var (function, expected) in new[]
                 {
                     ("sum", 60m), ("avg", 20m), ("min", 10m), ("max", 30m),
                 })
        {
            using var response = await reader.GetAsync(new Uri(BffLoginFixture.HrOrigin,
                $"/api/records/{entity}/aggregate?function={function}&valueField=amount"));
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var groups = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement
                .GetProperty("groups");
            Assert.Equal(expected, groups.EnumerateArray().Single().GetProperty("value").GetDecimal());
        }

        using (var grouped = await reader.GetAsync(new Uri(BffLoginFixture.HrOrigin,
                   $"/api/records/{entity}/aggregate?groupBy=note&function=sum&valueField=amount")))
        {
            Assert.Equal(HttpStatusCode.OK, grouped.StatusCode);
            var groups = JsonDocument.Parse(await grouped.Content.ReadAsStringAsync()).RootElement
                .GetProperty("groups").EnumerateArray().ToArray();
            Assert.Equal(["n1", "n2", "n3"],
                groups.Select(group => group.GetProperty("group").GetString()).ToArray());
            Assert.Equal([10m, 30m, 20m],
                groups.Select(group => group.GetProperty("value").GetDecimal()).ToArray());
        }

        // #538: totals follow the Grid's search, and never one that only a hidden field matches.
        foreach (var (search, expected) in new[] { ("N2", 1m), ("secret", 0m) })
        {
            using var searched = await reader.GetAsync(new Uri(BffLoginFixture.HrOrigin,
                $"/api/records/{entity}/aggregate?function=count&q={search}"));
            Assert.Equal(HttpStatusCode.OK, searched.StatusCode);
            var groups = JsonDocument.Parse(await searched.Content.ReadAsStringAsync()).RootElement
                .GetProperty("groups");
            Assert.Equal(expected, groups.EnumerateArray().Single().GetProperty("value").GetDecimal());
        }

        using (var filtered = await reader.GetAsync(new Uri(BffLoginFixture.HrOrigin,
                   $"/api/records/{entity}/aggregate?function=sum&valueField=amount&filter=note:eq:n1")))
        {
            Assert.Equal(HttpStatusCode.OK, filtered.StatusCode);
            var groups = JsonDocument.Parse(await filtered.Content.ReadAsStringAsync()).RootElement
                .GetProperty("groups");
            Assert.Equal(10m, groups.EnumerateArray().Single().GetProperty("value").GetDecimal());
        }

        // count ignores valueField, even a hidden one (#101).
        using (var countHidden = await reader.GetAsync(new Uri(BffLoginFixture.HrOrigin,
                   $"/api/records/{entity}/aggregate?function=count&valueField=examinerNotes")))
            Assert.Equal(HttpStatusCode.OK, countHidden.StatusCode);

        using (var hiddenGroup = await reader.GetAsync(new Uri(BffLoginFixture.HrOrigin,
                   $"/api/records/{entity}/aggregate?groupBy=examinerNotes&function=count")))
        {
            Assert.Equal(HttpStatusCode.BadRequest, hiddenGroup.StatusCode);
            var body = JsonDocument.Parse(await hiddenGroup.Content.ReadAsStringAsync()).RootElement;
            Assert.Equal("unreadable_field", body.GetProperty("error").GetString());
            Assert.Equal("examinerNotes", body.GetProperty("field").GetString());
        }

        using (var hiddenValue = await reader.GetAsync(new Uri(BffLoginFixture.HrOrigin,
                   $"/api/records/{entity}/aggregate?function=sum&valueField=examinerNotes")))
        {
            Assert.Equal(HttpStatusCode.BadRequest, hiddenValue.StatusCode);
            var body = JsonDocument.Parse(await hiddenValue.Content.ReadAsStringAsync()).RootElement;
            Assert.Equal("unreadable_field", body.GetProperty("error").GetString());
            Assert.Equal("examinerNotes", body.GetProperty("field").GetString());
        }

        using (var nonNumeric = await reader.GetAsync(new Uri(BffLoginFixture.HrOrigin,
                   $"/api/records/{entity}/aggregate?function=sum&valueField=note")))
        {
            Assert.Equal(HttpStatusCode.BadRequest, nonNumeric.StatusCode);
            var body = JsonDocument.Parse(await nonNumeric.Content.ReadAsStringAsync()).RootElement;
            Assert.Equal("invalid_aggregate", body.GetProperty("error").GetString());
            Assert.Equal("note", body.GetProperty("field").GetString());
        }

        using (var badFunction = await reader.GetAsync(new Uri(BffLoginFixture.HrOrigin,
                   $"/api/records/{entity}/aggregate?function=median&valueField=amount")))
        {
            Assert.Equal(HttpStatusCode.BadRequest, badFunction.StatusCode);
            var body = JsonDocument.Parse(await badFunction.Content.ReadAsStringAsync()).RootElement;
            Assert.Equal("invalid_aggregate", body.GetProperty("error").GetString());
            Assert.False(body.TryGetProperty("field", out _));
        }

        using (var missingFunction = await reader.GetAsync(new Uri(BffLoginFixture.HrOrigin,
                   $"/api/records/{entity}/aggregate")))
        {
            Assert.Equal(HttpStatusCode.BadRequest, missingFunction.StatusCode);
            Assert.Equal("invalid_aggregate",
                JsonDocument.Parse(await missingFunction.Content.ReadAsStringAsync())
                    .RootElement.GetProperty("error").GetString());
        }

        using (var unknown = await reader.GetAsync(new Uri(BffLoginFixture.HrOrigin,
                   "/api/records/NoSuchEntity/aggregate?function=count")))
        {
            Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
            Assert.Equal("unknown_entity",
                JsonDocument.Parse(await unknown.Content.ReadAsStringAsync())
                    .RootElement.GetProperty("error").GetString());
        }

        // Deny by default: a member without the read grant is 403.
        using var denied = await LoginAsync(KeycloakRealm.Username, KeycloakRealm.UserPassword);
        var deniedSub = await SubOfAsync(KeycloakRealm.Username);
        var access = fixture.Factory.Services.GetRequiredService<IAccess>();
        await access.GrantMembershipAsync(hr, deniedSub, creator: false, reviewer: false);
        using var deniedResponse = await denied.GetAsync(new Uri(BffLoginFixture.HrOrigin,
            $"/api/records/{entity}/aggregate?function=count"));
        Assert.Equal(HttpStatusCode.Forbidden, deniedResponse.StatusCode);
    }

    [Fact]
    public async Task Group_on_hidden_column()
    {
        var (hr, _, entity) = await PublishAsync(DisclosureModel,
            ("reader-{{entity}}", """
                {"permissions":[
                  {"action":"read","entity":"{{entity}}"},
                  {"action":"read","entity":"{{entity}}","field":"amount"}
                ]}
                """));
        await InsertRecordAsync(hr, entity,
            """{"note":"n","amount":10,"examinerNotes":"secret"}""");
        using var reader = await ReaderAsync(hr, "reader-" + entity, AdminUsername, AdminPassword);

        using var response = await reader.GetAsync(new Uri(BffLoginFixture.HrOrigin,
            $"/api/records/{entity}/aggregate?groupBy=examinerNotes&function=count"));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("unreadable_field", body.GetProperty("error").GetString());
        Assert.Equal("examinerNotes", body.GetProperty("field").GetString());
    }

    [Fact]
    public async Task Export_strips_and_scopes()
    {
        var (hr, _, entity) = await PublishAsync(DisclosureModel,
            ("reader-{{entity}}", ReaderPermissions));
        var partnerA = Guid.NewGuid();
        var partnerB = Guid.NewGuid();
        await InsertRecordAsync(hr, entity,
            """{"note":"mine","amount":10,"examinerNotes":"secret-a"}""", partnerA);
        await InsertRecordAsync(hr, entity,
            """{"note":"theirs","amount":20,"examinerNotes":"secret-b"}""", partnerB);

        using var reader = await LoginAsync(AdminUsername, AdminPassword);
        var readerSub = await SubOfAsync(AdminUsername);
        var access = fixture.Factory.Services.GetRequiredService<IAccess>();
        await ExecuteAsync("INSERT INTO access.partners (id, key, name) VALUES ($1, $2, 'Partner A')",
            partnerA, $"partner-{partnerA:N}");
        await ExecuteAsync("INSERT INTO access.partner_users (user_id, partner_id) VALUES ($1, $2)",
            readerSub, partnerA);
        try
        {
            await access.GrantMembershipAsync(hr, readerSub, creator: false, reviewer: false);
            await access.GrantRoleToUserAsync(hr, "reader-" + entity, readerSub);

            using var response = await reader.GetAsync(new Uri(BffLoginFixture.HrOrigin,
                $"/api/records/{entity}/export?format=csv"));
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("text/csv", response.Content.Headers.ContentType?.MediaType);
            Assert.Equal("utf-8", response.Content.Headers.ContentType?.CharSet);
            Assert.Equal("attachment", response.Content.Headers.ContentDisposition?.DispositionType);
            Assert.Equal($"{entity}.csv",
                response.Content.Headers.ContentDisposition?.FileName?.Trim('"'));
            var csv = await response.Content.ReadAsStringAsync();
            Assert.Contains("\"id\",\"note\",\"amount\"", csv);
            Assert.Contains("\"mine\"", csv);
            Assert.Contains("\"10\"", csv);
            Assert.DoesNotContain("theirs", csv);
            Assert.DoesNotContain("examinerNotes", csv);
            Assert.DoesNotContain("secret-a", csv);
            Assert.DoesNotContain("secret-b", csv);
        }
        finally
        {
            // The Partner membership would follow sara into every later HTTP test.
            await ExecuteAsync("DELETE FROM access.partner_users WHERE user_id = $1", readerSub);
            await ExecuteAsync("DELETE FROM access.partners WHERE id = $1", partnerA);
        }

        // A member without the read grant is denied by default.
        using var denied = await LoginAsync(KeycloakRealm.Username, KeycloakRealm.UserPassword);
        var deniedSub = await SubOfAsync(KeycloakRealm.Username);
        await access.GrantMembershipAsync(hr, deniedSub, creator: false, reviewer: false);
        using (var forbidden = await denied.GetAsync(new Uri(BffLoginFixture.HrOrigin,
                   $"/api/records/{entity}/export?format=csv")))
            Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);

        using var unknown = await denied.GetAsync(new Uri(BffLoginFixture.HrOrigin,
            "/api/records/NoSuchEntity/export?format=csv"));
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        Assert.Equal("unknown_entity",
            JsonDocument.Parse(await unknown.Content.ReadAsStringAsync())
                .RootElement.GetProperty("error").GetString());

        using var badFormat = await denied.GetAsync(new Uri(BffLoginFixture.HrOrigin,
            $"/api/records/{entity}/export?format=pdf"));
        Assert.Equal(HttpStatusCode.BadRequest, badFormat.StatusCode);
        Assert.Equal("invalid_format",
            JsonDocument.Parse(await badFormat.Content.ReadAsStringAsync())
                .RootElement.GetProperty("error").GetString());
    }

    [Fact]
    public async Task Export_cap()
    {
        var (hr, _, entity) = await PublishAsync(DisclosureModel,
            ("reader-{{entity}}", ReaderPermissions));
        await ExecuteAsync(
            """
            INSERT INTO records.business_records (id, application_id, entity, data_model_version, data)
            SELECT gen_random_uuid(), $1, $2, 1, jsonb_build_object('note', 'row ' || n)
            FROM generate_series(1, 10001) AS n
            """, hr, entity);
        using var reader = await ReaderAsync(hr, "reader-" + entity, AdminUsername, AdminPassword);

        using (var response = await reader.GetAsync(new Uri(BffLoginFixture.HrOrigin,
                   $"/api/records/{entity}/export?format=csv")))
        {
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Null(response.Content.Headers.ContentDisposition);
            var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
            Assert.Equal("export_too_large", body.GetProperty("error").GetString());
            Assert.Equal(10_000, body.GetProperty("limit").GetInt32());
        }

        // Exactly the cap is exported: header plus 10 000 rows.
        await ExecuteAsync(
            "DELETE FROM records.business_records WHERE id = (SELECT id FROM records.business_records " +
            "WHERE application_id = $1 AND entity = $2 LIMIT 1)", hr, entity);
        using var allowed = await reader.GetAsync(new Uri(BffLoginFixture.HrOrigin,
            $"/api/records/{entity}/export?format=csv"));
        Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
        var csv = await allowed.Content.ReadAsStringAsync();
        Assert.Equal(10_001, csv.Split('\n').Length);
    }

    [Fact]
    public async Task Sort_on_hidden_column()
    {
        var (hr, _, entity) = await PublishAsync(DisclosureModel,
            ("reader-{{entity}}", ReaderPermissions));
        await InsertRecordAsync(hr, entity,
            """{"note":"n","amount":10,"examinerNotes":"secret"}""");
        using var reader = await ReaderAsync(hr, "reader-" + entity, AdminUsername, AdminPassword);

        using (var hiddenSort = await reader.GetAsync(new Uri(BffLoginFixture.HrOrigin,
                   $"/api/records/{entity}/export?format=csv&sort=examinerNotes")))
        {
            Assert.Equal(HttpStatusCode.BadRequest, hiddenSort.StatusCode);
            var body = JsonDocument.Parse(await hiddenSort.Content.ReadAsStringAsync()).RootElement;
            Assert.Equal("unreadable_field", body.GetProperty("error").GetString());
            Assert.Equal("examinerNotes", body.GetProperty("field").GetString());
        }

        using (var hiddenFilter = await reader.GetAsync(new Uri(BffLoginFixture.HrOrigin,
                   $"/api/records/{entity}/export?format=csv&filter=examinerNotes:eq:secret")))
        {
            Assert.Equal(HttpStatusCode.BadRequest, hiddenFilter.StatusCode);
            var body = JsonDocument.Parse(await hiddenFilter.Content.ReadAsStringAsync()).RootElement;
            Assert.Equal("unreadable_field", body.GetProperty("error").GetString());
            Assert.Equal("examinerNotes", body.GetProperty("field").GetString());
        }

        using var visibleSort = await reader.GetAsync(new Uri(BffLoginFixture.HrOrigin,
            $"/api/records/{entity}/export?format=csv&sort=amount:desc&filter=note:eq:n"));
        Assert.Equal(HttpStatusCode.OK, visibleSort.StatusCode);
    }

    [Fact]
    public async Task Csv_neutralises_formula_cells()
    {
        var (reader, entity) = await SeedFormulaRecordAsync(fixture);
        using var _reader = reader;
        using var response = await reader.GetAsync(
            new Uri(BffLoginFixture.HrOrigin, $"/api/records/{entity}/export?format=csv"));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/csv", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal("attachment", response.Content.Headers.ContentDisposition?.DispositionType);
        Assert.Equal($"{entity}.csv",
            response.Content.Headers.ContentDisposition?.FileName?.Trim('"'));
        Assert.Contains("\"'=HYPERLINK(\"\"https://evil.test\"\")\"", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Xlsx_neutralises_formula_cells()
    {
        var (reader, entity) = await SeedFormulaRecordAsync(fixture);
        using var _reader = reader;
        using var response = await reader.GetAsync(
            new Uri(BffLoginFixture.HrOrigin, $"/api/records/{entity}/export?format=xlsx"));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            response.Content.Headers.ContentType?.MediaType);
        Assert.Equal("attachment", response.Content.Headers.ContentDisposition?.DispositionType);
        Assert.Equal($"{entity}.xlsx",
            response.Content.Headers.ContentDisposition?.FileName?.Trim('"'));

        var bytes = await response.Content.ReadAsByteArrayAsync();
        using var workbook = new XLWorkbook(new MemoryStream(bytes));
        var sheet = workbook.Worksheets.First();
        Assert.Equal("id", sheet.Cell(1, 1).GetString());
        Assert.Equal("note", sheet.Cell(1, 2).GetString());
        var cell = sheet.Cell(2, 2);
        Assert.False(cell.HasFormula);
        Assert.Equal(XLDataType.Text, cell.DataType);
        Assert.Equal("=HYPERLINK(\"https://evil.test\")", cell.GetString());
    }

    private static async Task SaveRoleDraftAsync(IApplications applications, Guid applicationId,
        Guid actor, string role, string content)
    {
        var draft = await applications.GetDraftAsync(applicationId,
            new DefinitionKey(DefinitionKind.RolePermissions, role));
        await applications.SaveDraftAsync(applicationId, actor, DefinitionKind.RolePermissions, role,
            content, draft?.Revision ?? 0);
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

    private static async Task ExecuteAsync(string sql, params object[] args)
    {
        await using var conn = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        foreach (var arg in args) cmd.Parameters.AddWithValue(arg);
        await cmd.ExecuteNonQueryAsync();
    }
}
