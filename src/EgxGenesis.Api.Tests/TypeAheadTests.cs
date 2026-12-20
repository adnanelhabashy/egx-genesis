using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using EgxGenesis.Api.Tests.Bff;
using EgxGenesis.Modules.Access;
using EgxGenesis.Modules.Applications;
using EgxGenesis.Modules.Integrations;
using EgxGenesis.Modules.Records;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace EgxGenesis.Api.Tests;

/// <summary>
/// Issue #160: type-ahead Lookups search the Release-pinned Data Operation with a normalised
/// query, resolve an exact key for reopen and submit validation, and rate-limit searches only.
/// </summary>
[Collection("Postgres")]
public sealed class TypeAheadTests(BffLoginFixture fixture) : IClassFixture<BffLoginFixture>
{
    private const string SearchJson = """{"input":"name","minLength":2,"pageSize":20}""";
    private const string SectorInput =
        """[{"name":"sector","from":"field","source":"sector","type":"string"}]""";
    private const string SettingsOperation =
        """
        {"dataSource":"options-db","kind":"sql","sql":"select value, name_ar, name_en from options",
         "inputs":[{"name":"lang","type":"string"},{"name":"name","type":"string"},{"name":"sector","type":"string"}],
         "outputs":[{"name":"value","type":"string","column":"value"},
                    {"name":"nameAr","type":"string","column":"name_ar"},
                    {"name":"nameEn","type":"string","column":"name_en"}],
         "readOnly":true,"idempotent":true,"timeoutSeconds":30,"maxRows":100}
        """;

    private sealed record Seeded(
        WebApplicationFactory<Program> Host, HttpClient Browser, FakeDataOperation Fake,
        string Entity, string LookupKey, Guid ApplicationId);

    private sealed record SeededForm(
        WebApplicationFactory<Program> Host, HttpClient Browser, FakeDataOperation Fake,
        string Entity, string LookupKey, string FormKey, Guid ApplicationId);

    private async Task<Seeded> SeedSearchLookupAsync(
        string? searchJson = SearchJson, string lookupInputsJson = "[]",
        IReadOnlyList<string>? operationInputs = null, bool grantRead = true,
        Func<DataOperation, IReadOnlyDictionary<string, object?>, OperationResult>? handler = null)
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var lookup = await LookupRouteTests.PublishLookupAsync(fixture, "hr", "ta-" + suffix,
            lookupInputsJson: lookupInputsJson,
            operationInputs: operationInputs ?? ["name"], searchJson: searchJson);
        var fake = new FakeDataOperation();
        if (handler is not null)
            fake.Handler = handler;
        var host = LookupRouteTests.FakeHost(fixture, fake);
        var browser = fixture.CreateBrowser(host);
        await LookupRouteTests.LoginAsync(browser, BffLoginFixture.HrOrigin,
            KeycloakRealm.Username, KeycloakRealm.UserPassword);
        if (grantRead)
            await LookupRouteTests.GrantReadAsync(fixture, lookup.ApplicationId, lookup.Entity);
        return new Seeded(host, browser, fake, lookup.Entity, lookup.Key, lookup.ApplicationId);
    }

    [Fact]
    public async Task Search_settings_capped()
    {
        var capped = LookupContent("""{"input":"name","pageSize":51}""");
        Assert.Empty(LookupDefinition.Validate(capped));
        var parsed = LookupDefinition.Parse(capped);
        Assert.NotNull(parsed.Search);
        Assert.Equal("name", parsed.Search!.Input);
        Assert.Equal(2, parsed.Search.MinLength);
        Assert.Equal(50, parsed.Search.PageSize);

        var invalidSearches = new[]
        {
            """{"input":"name","minLength":0,"pageSize":20}""",
            """{"input":"name","minLength":2,"pageSize":0}""",
            """{"input":" ","minLength":2,"pageSize":20}""",
            """{"input":"q","minLength":2,"pageSize":20}""",
            """{"input":"lang","minLength":2,"pageSize":20}""",
            """{"input":"name","minLength":2}""",
            """[]""",
        };
        foreach (var search in invalidSearches)
            Assert.NotEmpty(LookupDefinition.Validate(LookupContent(search)));

        Assert.Empty(await PublishErrorsAsync(capped));
        var minLength = await PublishErrorsAsync(
            LookupContent("""{"input":"name","minLength":0,"pageSize":20}"""));
        Assert.Contains(Assert.Throws<DefinitionValidationException>(
                () => DefinitionValidator.ThrowIfInvalid(minLength)).Errors,
            message => message.Contains("minLength", StringComparison.Ordinal));
        var reserved = await PublishErrorsAsync(
            LookupContent("""{"input":"q","minLength":2,"pageSize":20}"""));
        Assert.Contains(Assert.Throws<DefinitionValidationException>(
                () => DefinitionValidator.ThrowIfInvalid(reserved)).Errors,
            message => message.Contains("\"q\"", StringComparison.Ordinal)
                && message.Contains("reserved", StringComparison.Ordinal));
        var undeclared = await PublishErrorsAsync(
            LookupContent("""{"input":"missing","minLength":2,"pageSize":20}"""));
        Assert.Contains(Assert.Throws<DefinitionValidationException>(
                () => DefinitionValidator.ThrowIfInvalid(undeclared)).Errors,
            message => message.Contains("missing", StringComparison.Ordinal)
                && message.Contains("input", StringComparison.Ordinal));
        var collision = await PublishErrorsAsync(
            LookupContent("""{"input":"sector","minLength":2,"pageSize":20}""", SectorInput));
        Assert.Contains(Assert.Throws<DefinitionValidationException>(
                () => DefinitionValidator.ThrowIfInvalid(collision)).Errors,
            message => message.Contains("sector", StringComparison.Ordinal)
                && message.Contains("collide", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Arabic_search_normalised()
    {
        var db = new SharedTablesFixture();
        var inputs = new[]
        {
            "أحمدٌ", "إبراهيم", "آمال", "ٱلله", "مصطفى", "مدرسة", "مُحَمَّد", "عــلي",
            "  محمد   علي  ", "محمد\tعلي\nسالم", "آ أ إ ٱ ى ة",
        };
        foreach (var input in inputs)
        {
            var escaped = input.Replace("'", "''", StringComparison.Ordinal);
            var sql = await db.AdminQuerySingleAsync<string>(
                $"SELECT records.arabic_normalize('{escaped}')");
            Assert.Equal(sql, ArabicText.Normalize(input));
        }
        Assert.Equal("احمد", ArabicText.Normalize("أحمدٌ"));
        Assert.Equal("مصطفي", ArabicText.Normalize("مصطفى"));
        Assert.Equal("مدرسه", ArabicText.Normalize("مدرسة"));
        Assert.Equal("محمد علي", ArabicText.Normalize("  محمد   علي  "));
    }

    [Fact]
    public async Task Under_min_length_is_400_and_no_query_runs()
    {
        var seed = await SeedSearchLookupAsync(handler: (_, _) =>
            OperationResult.Ok([LookupRouteTests.Row("cement-co", "أسمنت", "Cement")]));
        using var _host = seed.Host;
        using var _browser = seed.Browser;

        using var response = await _browser.GetAsync(new Uri(BffLoginFixture.HrOrigin,
            $"/api/lookups/{seed.LookupKey}?q=a&lang=en"));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("query_too_short", body.GetProperty("error").GetString());
        Assert.Equal(2, body.GetProperty("minLength").GetInt32());
        Assert.Empty(seed.Fake.Calls);
    }

    [Fact]
    public async Task Empty_query_sends_null_search_input()
    {
        var seed = await SeedSearchLookupAsync(handler: (_, _) =>
            OperationResult.Ok([LookupRouteTests.Row("cement-co", "أسمنت", "Cement")]));
        using var _host = seed.Host;
        using var _browser = seed.Browser;

        using var response = await _browser.GetAsync(new Uri(BffLoginFixture.HrOrigin,
            $"/api/lookups/{seed.LookupKey}?q=&lang=en"));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var call = Assert.Single(seed.Fake.Calls);
        Assert.True(call.Input.ContainsKey("name"));
        Assert.Null(call.Input["name"]);
    }

    [Fact]
    public async Task Resolve_returns_label()
    {
        const string key = "option-mohammed";
        var seed = await SeedSearchLookupAsync(lookupInputsJson: SectorInput,
            operationInputs: ["sector", "name"], handler: (_, input) =>
                input.TryGetValue("name", out var name) && name as string == key
                    ? OperationResult.Ok([LookupRouteTests.Row(key, "محمد", "Mohammed")])
                    : OperationResult.Ok([LookupRouteTests.Row("other", "آخر", "Other")]));
        using var _host = seed.Host;
        using var _browser = seed.Browser;

        using var response = await _browser.GetAsync(new Uri(BffLoginFixture.HrOrigin,
            $"/api/lookups/{seed.LookupKey}/resolve?value={key}&sector=banking&lang=en"));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal(["value", "label"], body.EnumerateObject().Select(p => p.Name).ToArray());
        Assert.Equal(key, body.GetProperty("value").GetString());
        Assert.Equal("Mohammed", body.GetProperty("label").GetString());
        var call = Assert.Single(seed.Fake.Calls);
        Assert.Equal(key, call.Input["name"]);
        Assert.Equal("banking", call.Input["sector"]);
        Assert.Equal("en", call.Input["lang"]);
        Assert.DoesNotContain("q", call.Input.Keys);

        using var unknownValue = await _browser.GetAsync(new Uri(BffLoginFixture.HrOrigin,
            $"/api/lookups/{seed.LookupKey}/resolve?value=missing&sector=banking&lang=en"));
        Assert.Equal(HttpStatusCode.NotFound, unknownValue.StatusCode);
        var unknownBody = JsonDocument.Parse(await unknownValue.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("lookup_value_not_found", unknownBody.GetProperty("error").GetString());

        using var foreign = await _browser.GetAsync(new Uri(BffLoginFixture.HrOrigin,
            $"/api/lookups/no-such-lookup/resolve?value=x&lang=en"));
        Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode);
        var foreignBody = JsonDocument.Parse(await foreign.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("lookup_not_found", foreignBody.GetProperty("error").GetString());
    }

    [Fact]
    public async Task Resolve_without_read_is_403()
    {
        var seed = await SeedSearchLookupAsync(grantRead: false, handler: (_, _) =>
            OperationResult.Ok([LookupRouteTests.Row("open", "مفتوح", "Open")]));
        using var _host = seed.Host;
        using var _browser = seed.Browser;

        using var response = await _browser.GetAsync(new Uri(BffLoginFixture.HrOrigin,
            $"/api/lookups/{seed.LookupKey}/resolve?value=open&lang=en"));
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("forbidden", body.GetProperty("error").GetString());
        Assert.Empty(seed.Fake.Calls);
    }

    [Fact]
    public async Task Key_absent_from_last_page_still_valid()
    {
        const string hidden = "hidden-from-page";
        var seed = await SeedFormLookupAsync(handler: (_, input) =>
            input.TryGetValue("name", out var name) && name as string == hidden
                ? OperationResult.Ok([LookupRouteTests.Row(hidden, "مخفي", "Hidden")])
                : OperationResult.Ok([
                    LookupRouteTests.Row("page-a", "أ", "A"),
                    LookupRouteTests.Row("page-b", "ب", "B"),
                ]));
        using var _host = seed.Host;
        using var _browser = seed.Browser;

        using (var search = await _browser.GetAsync(new Uri(BffLoginFixture.HrOrigin,
                   $"/api/lookups/{seed.LookupKey}?q=ce&lang=en")))
        {
            Assert.Equal(HttpStatusCode.OK, search.StatusCode);
            var items = JsonDocument.Parse(await search.Content.ReadAsStringAsync()).RootElement
                .GetProperty("items").EnumerateArray()
                .Select(item => item.GetProperty("value").GetString()!).ToArray();
            Assert.Equal(["page-a", "page-b"], items);
        }

        using (var formResponse = await _browser.GetAsync(new Uri(BffLoginFixture.HrOrigin,
                   $"/api/runtime/forms/{seed.FormKey}")))
        {
            Assert.Equal(HttpStatusCode.OK, formResponse.StatusCode);
            var lookup = JsonDocument.Parse(await formResponse.Content.ReadAsStringAsync()).RootElement
                .GetProperty("lookups").GetProperty(seed.LookupKey);
            var search = lookup.GetProperty("search");
            Assert.Equal("name", search.GetProperty("input").GetString());
            Assert.Equal(2, search.GetProperty("minLength").GetInt32());
            Assert.Equal(20, search.GetProperty("pageSize").GetInt32());
            Assert.Equal(JsonValueKind.Array, lookup.GetProperty("inputs").ValueKind);
        }

        using var response = await LookupRouteTests.SendAsync(_browser, HttpMethod.Post,
            new Uri(BffLoginFixture.HrOrigin, $"/api/records/{seed.Entity}"),
            new { status = hidden });
        Assert.True(response.StatusCode == HttpStatusCode.Created, await response.Content.ReadAsStringAsync());

        var stored = await LookupRouteTests.AdminScalarAsync<string>(
            $"SELECT data->>'status' FROM records.business_records WHERE entity = '{seed.Entity}'");
        Assert.Equal(hidden, stored);
        var call = seed.Fake.Calls[^1];
        Assert.Equal(hidden, call.Input["name"]);
        Assert.DoesNotContain("q", call.Input.Keys);
    }

    [Fact]
    public async Task Rate_limit_429()
    {
        var seed = await SeedSearchLookupAsync(handler: (_, _) =>
            OperationResult.Ok([LookupRouteTests.Row("cement-co", "أسمنت", "Cement")]));
        using var _host = seed.Host;
        using var _browser = seed.Browser;

        for (var index = 0; index < 25; index++)
        {
            using var empty = await _browser.GetAsync(new Uri(BffLoginFixture.HrOrigin,
                $"/api/lookups/{seed.LookupKey}?q=&lang=en"));
            Assert.Equal(HttpStatusCode.OK, empty.StatusCode);
        }
        var emptyCall = Assert.Single(seed.Fake.Calls);
        Assert.Contains("name", emptyCall.Input.Keys);
        Assert.Null(emptyCall.Input["name"]);
        Assert.DoesNotContain("q", emptyCall.Input.Keys);

        for (var index = 0; index < 20; index++)
        {
            using var search = await _browser.GetAsync(new Uri(BffLoginFixture.HrOrigin,
                $"/api/lookups/{seed.LookupKey}?q=ce&lang=en"));
            Assert.Equal(HttpStatusCode.OK, search.StatusCode);
        }

        using var limited = await _browser.GetAsync(new Uri(BffLoginFixture.HrOrigin,
            $"/api/lookups/{seed.LookupKey}?q=ce&lang=en"));
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        Assert.True(limited.Headers.TryGetValues("Retry-After", out var retryAfter));
        Assert.Equal("60", Assert.Single(retryAfter));

        using var stillEmpty = await _browser.GetAsync(new Uri(BffLoginFixture.HrOrigin,
            $"/api/lookups/{seed.LookupKey}?q=&lang=en"));
        Assert.Equal(HttpStatusCode.OK, stillEmpty.StatusCode);
    }

    [Fact]
    public async Task Search_within_parent()
    {
        var seed = await SeedSearchLookupAsync(lookupInputsJson: SectorInput,
            operationInputs: ["sector", "name"], handler: (_, input) =>
                OperationResult.Ok([LookupRouteTests.Row(
                    $"{input.GetValueOrDefault("sector")}-{input.GetValueOrDefault("name")}",
                    "عربي", "English")]));
        using var _host = seed.Host;
        using var _browser = seed.Browser;

        async Task<List<string>> SearchAsync(string q, string sector)
        {
            using var response = await _browser.GetAsync(new Uri(BffLoginFixture.HrOrigin,
                $"/api/lookups/{seed.LookupKey}?q={Uri.EscapeDataString(q)}&sector={sector}&lang=en"));
            Assert.True(response.StatusCode == HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
            return JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement
                .GetProperty("items").EnumerateArray()
                .Select(item => item.GetProperty("value").GetString()!).ToList();
        }

        Assert.Equal(["banking-ce"], await SearchAsync("ce", "banking"));
        var call = Assert.Single(seed.Fake.Calls);
        Assert.Equal("ce", call.Input["name"]);
        Assert.Equal("banking", call.Input["sector"]);
        Assert.DoesNotContain("q", call.Input.Keys);

        // The cache key includes the query and the parent inputs.
        Assert.Equal(["banking-ce"], await SearchAsync("ce", "banking"));
        Assert.Single(seed.Fake.Calls);
        Assert.Equal(["banking-cement"], await SearchAsync("cement", "banking"));
        Assert.Equal(2, seed.Fake.Calls.Count);
        Assert.Equal("cement", seed.Fake.Calls[1].Input["name"]);
        Assert.Equal(["cement-ce"], await SearchAsync("ce", "cement"));
        Assert.Equal(3, seed.Fake.Calls.Count);
        Assert.Equal("cement", seed.Fake.Calls[2].Input["sector"]);

        // Arabic input reaches the operation normalised, and both spellings share one cache page.
        Assert.Equal(["banking-احمد"], await SearchAsync("أحمد", "banking"));
        Assert.Equal(4, seed.Fake.Calls.Count);
        Assert.Equal("احمد", seed.Fake.Calls[3].Input["name"]);
        Assert.Equal(["banking-احمد"], await SearchAsync("احمد", "banking"));
        Assert.Equal(4, seed.Fake.Calls.Count);

        // Search terms reach the Data Operation only as typed inputs, never string-built SQL.
        const string hostile = "cement'; drop table records.business_records; --";
        await SearchAsync(hostile, "banking");
        var hostileCall = seed.Fake.Calls[^1];
        Assert.Equal(hostile, hostileCall.Input["name"]);
        Assert.DoesNotContain(hostile, hostileCall.Operation.Sql);
    }

    private static string LookupContent(string search, string inputs = "[]") =>
        $$"""
        {"operationKey":"options-op","entity":"Option","valueColumn":"value",
         "labelAr":"nameAr","labelEn":"nameEn","external":false,"cacheSeconds":60,
         "inputs":{{inputs}},"search":{{search}}}
        """;

    private static ServiceProvider Provider()
    {
        var services = new ServiceCollection();
        services.AddAccessModule(_ => SharedTablesFixture.ConnectionStringFor("access"));
        services.AddRecordsModule(_ => SharedTablesFixture.ConnectionStringFor("records"));
        services.AddApplicationsModule(_ => SharedTablesFixture.ConnectionStringFor("applications"),
            _ => SharedTablesFixture.ConnectionStringFor("app"));
        return services.BuildServiceProvider();
    }

    private static async Task<IReadOnlyList<DefinitionError>> PublishErrorsAsync(string lookupContent)
    {
        await using var provider = Provider();
        var applications = provider.GetRequiredService<IApplications>();
        var records = provider.GetRequiredService<IRecords>();
        var application = (await applications.CreateAsync(
            "ta-" + Guid.NewGuid().ToString("N")[..12], "TypeAhead"))!;
        var actor = Guid.NewGuid();
        await applications.SaveDraftAsync(application.Id, actor, DefinitionKind.DataOperation,
            "options-op", SettingsOperation, 0);
        await applications.SaveDraftAsync(application.Id, actor, DefinitionKind.Lookup,
            "status", lookupContent, 0);
        var drafts = await applications.GetChangedDraftsAsync(application.Id);
        return await DefinitionValidator.ValidateAsync(application.Id, drafts, records, applications,
            dataOperations: new ValidDataOperations());
    }

    private sealed class ValidDataOperations : IDataOperationValidator
    {
        public Task<IReadOnlyList<string>> ValidateAsync(Guid applicationId, string content,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<string>>([]);
    }

    private async Task<SeededForm> SeedFormLookupAsync(
        Func<DataOperation, IReadOnlyDictionary<string, object?>, OperationResult> handler)
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var lookupKey = "ta-form-" + suffix;
        var lookup = await LookupRouteTests.PublishLookupAsync(fixture, "hr", lookupKey,
            operationInputs: ["name"], searchJson: SearchJson);
        var entity = "TypeAhead" + suffix;
        var formKey = "ta-form-key-" + suffix;
        var role = "ta-clerk-" + suffix;
        using var admin = fixture.CreateBrowser();
        await LookupRouteTests.LoginAsync(admin, LookupRouteTests.PlatformOrigin,
            LookupRouteTests.AdminUsername, LookupRouteTests.AdminPassword);
        var adminSub = await LookupRouteTests.SubOfAsync(LookupRouteTests.AdminUsername);
        var applications = fixture.Factory.Services.GetRequiredService<IApplications>();

        var model = """{"fields":[{"name":"status","type":"string"}]}""";
        var form = $$"""
            {"display":"form","entity":"{{entity}}","components":[
              {"type":"select","key":"status","label":"Status","dataSrc":"values","lookup":"{{lookup.Key}}"}]}
            """;
        var permissions = $$"""
            {"permissions":[
              {"action":"create","entity":"{{entity}}"},
              {"action":"read","entity":"{{entity}}"},
              {"action":"write","entity":"{{entity}}","field":"status"},
              {"action":"read","entity":"{{entity}}","field":"status"},
              {"action":"view","entity":"Form"}]}
            """;
        await applications.SaveDraftAsync(lookup.ApplicationId, adminSub, DefinitionKind.DataModel,
            entity, model, 0);
        await applications.SaveDraftAsync(lookup.ApplicationId, adminSub, DefinitionKind.Form,
            formKey, form, 0);
        await applications.SaveDraftAsync(lookup.ApplicationId, adminSub, DefinitionKind.RolePermissions,
            role, permissions, 0);
        using (var published = await LookupRouteTests.SendAsync(admin, HttpMethod.Post,
                   new Uri(LookupRouteTests.PlatformOrigin, "/api/design/applications/hr/publish")))
            Assert.True(published.StatusCode == HttpStatusCode.OK, await published.Content.ReadAsStringAsync());

        var fake = new FakeDataOperation { Handler = handler };
        var host = LookupRouteTests.FakeHost(fixture, fake);
        var clerk = fixture.CreateBrowser(host);
        await LookupRouteTests.LoginAsync(clerk, BffLoginFixture.HrOrigin,
            KeycloakRealm.Username, KeycloakRealm.UserPassword);
        var clerkSub = await LookupRouteTests.SubOfAsync(KeycloakRealm.Username);
        var access = host.Services.GetRequiredService<IAccess>();
        await access.GrantMembershipAsync(lookup.ApplicationId, clerkSub, creator: false, reviewer: false);
        await access.GrantRoleToUserAsync(lookup.ApplicationId, role, clerkSub);
        await access.GrantPermissionAsync(lookup.ApplicationId, role, "read", lookup.Entity);
        return new SeededForm(host, clerk, fake, entity, lookup.Key, formKey, lookup.ApplicationId);
    }
}
