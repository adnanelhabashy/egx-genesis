using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using EgxGenesis.Modules.Access;
using EgxGenesis.Modules.Applications;
using EgxGenesis.Modules.Integrations;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Npgsql;

namespace EgxGenesis.Api.Tests.Bff;

/// <summary>
/// Issue #234: the Lookup options route is Application-scoped and deny-by-default, enforces
/// the Data Operation's timeout and row cap, caches full lists per Application, Release,
/// Lookup and language, serves a bounded stale list on outage and never returns SQL or secrets.
/// Runs against hr/procurement, the fixed dev subdomains the realm registers for login.
/// </summary>
[Collection("Postgres")]
public sealed class LookupRouteTests(BffLoginFixture fixture) : IClassFixture<BffLoginFixture>
{
    internal static readonly Uri PlatformOrigin = new($"https://{BffLoginFixture.PlatformDomain}");
    internal const string AdminUsername = "sara.adel";
    internal const string AdminPassword = "sara-dev-only";

    internal sealed record PublishedLookup(Guid ApplicationId, int ReleaseNo, string Entity, string Key);

    [Fact]
    public async Task Cache_key_includes_inputs()
    {
        var lookup = await PublishLookupAsync(fixture, "hr", "cache-" + Guid.NewGuid().ToString("N")[..8]);
        var fake = new FakeDataOperation();
        fake.EnqueueOk(Row("finance", "المالية", "Finance"));
        fake.EnqueueOk(Row("finance", "المالية", "Finance"));
        using var host = FakeHost(fixture, fake);
        using var browser = fixture.CreateBrowser(host);
        await LoginAsync(browser, BffLoginFixture.HrOrigin,
            KeycloakRealm.Username, KeycloakRealm.UserPassword);
        await GrantReadAsync(fixture, lookup.ApplicationId, lookup.Entity);
        var lookups = host.Services.GetRequiredService<ILookups>();
        var actorId = await SubOfAsync(KeycloakRealm.Username);
        IReadOnlyDictionary<string, string?> none = new Dictionary<string, string?>();

        var first = await lookups.GetAsync(lookup.ApplicationId, lookup.ReleaseNo, actorId, [],
            lookup.Key, null, "en", none);
        Assert.Equal(LookupOutcome.Ok, first.Outcome);
        Assert.Single(fake.Calls);

        var repeated = await lookups.GetAsync(lookup.ApplicationId, lookup.ReleaseNo, actorId, [],
            lookup.Key, null, "en", none);
        Assert.Equal(LookupOutcome.Ok, repeated.Outcome);
        Assert.Single(fake.Calls);

        var arabic = await lookups.GetAsync(lookup.ApplicationId, lookup.ReleaseNo, actorId, [],
            lookup.Key, null, "ar", none);
        Assert.Equal(LookupOutcome.Ok, arabic.Outcome);
        Assert.Equal(2, fake.Calls.Count);
        Assert.Equal("المالية", Assert.Single(arabic.Items).Label);

        // #159: the cache key includes the input values and the route forwards only declared inputs.
        var inputLookup = await PublishLookupAsync(fixture, "hr", "cache-input-" + Guid.NewGuid().ToString("N")[..8],
            lookupInputsJson: """[{"name":"sector","from":"field","source":"sector","type":"string"}]""",
            operationInputs: ["sector"]);
        var inputFake = new FakeDataOperation();
        inputFake.EnqueueOk(Row("bank-co", "بنك", "Bank"));
        inputFake.EnqueueOk(Row("cement-co", "أسمنت", "Cement"));
        using var inputHost = FakeHost(fixture, inputFake);
        using var inputBrowser = fixture.CreateBrowser(inputHost);
        await LoginAsync(inputBrowser, BffLoginFixture.HrOrigin,
            KeycloakRealm.Username, KeycloakRealm.UserPassword);
        await GrantReadAsync(fixture, inputLookup.ApplicationId, inputLookup.Entity);

        using (var bankingResponse = await inputBrowser.GetAsync(new Uri(BffLoginFixture.HrOrigin,
                   $"/api/lookups/{inputLookup.Key}?sector=banking&unknown=ignored&lang=en")))
            Assert.Equal("bank-co", Assert.Single(await ReadItemsAsync(bankingResponse)).Value);
        var routed = Assert.Single(inputFake.Calls);
        Assert.Equal("banking", routed.Input["sector"]);
        Assert.DoesNotContain("unknown", routed.Input.Keys);

        var inputLookups = inputHost.Services.GetRequiredService<ILookups>();
        IReadOnlyDictionary<string, string?> banking = new Dictionary<string, string?> { ["sector"] = "banking" };
        IReadOnlyDictionary<string, string?> cement = new Dictionary<string, string?> { ["sector"] = "cement" };
        var cachedBank = await inputLookups.GetAsync(inputLookup.ApplicationId, inputLookup.ReleaseNo, actorId, [],
            inputLookup.Key, null, "en", banking);
        Assert.Equal("bank-co", Assert.Single(cachedBank.Items).Value);
        Assert.Single(inputFake.Calls);

        var cementResult = await inputLookups.GetAsync(inputLookup.ApplicationId, inputLookup.ReleaseNo, actorId, [],
            inputLookup.Key, null, "en", cement);
        Assert.Equal("cement-co", Assert.Single(cementResult.Items).Value);
        Assert.Equal(2, inputFake.Calls.Count);
        Assert.Equal("cement", inputFake.Calls[1].Input["sector"]);

        var bankAgain = await inputLookups.GetAsync(inputLookup.ApplicationId, inputLookup.ReleaseNo, actorId, [],
            inputLookup.Key, null, "en", banking);
        Assert.Equal("bank-co", Assert.Single(bankAgain.Items).Value);
        Assert.Equal(2, inputFake.Calls.Count);
    }

    [Fact]
    public async Task Deny_by_default()
    {
        using var browser = fixture.CreateBrowser();
        await LoginAsync(browser, BffLoginFixture.HrOrigin,
            KeycloakRealm.Username, KeycloakRealm.UserPassword);
        await PublishLookupAsync(fixture, "hr", "department");
        using var response = await browser.GetAsync(
            new Uri(BffLoginFixture.HrOrigin, "/api/lookups/department?q=&lang=en"));
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task Foreign_lookup_404()
    {
        var key = "foreign-" + Guid.NewGuid().ToString("N")[..8];
        var published = await PublishLookupAsync(fixture, "procurement", key);
        var applications = fixture.Factory.Services.GetRequiredService<IApplications>();
        Assert.NotNull(await applications.GetReleaseDefinitionAsync(published.ApplicationId,
            published.ReleaseNo, DefinitionKind.Lookup, key));

        using var browser = fixture.CreateBrowser();
        await LoginAsync(browser, BffLoginFixture.HrOrigin,
            KeycloakRealm.Username, KeycloakRealm.UserPassword);
        using var response = await browser.GetAsync(
            new Uri(BffLoginFixture.HrOrigin, $"/api/lookups/{key}?lang=en"));
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("lookup_not_found", body.GetProperty("error").GetString());
    }

    [Fact]
    public async Task Limits_enforced()
    {
        var lookup = await PublishLookupAsync(fixture, "hr", "limits-" + Guid.NewGuid().ToString("N")[..8],
            timeoutSeconds: 60, maxRows: 500);
        var fake = new FakeDataOperation();
        fake.EnqueueOk(Enumerable.Range(1, 250).Reverse()
            .Select(number => Row($"v{number:D3}", $"اسم {number:D3}", $"Name {number:D3}"))
            .ToArray());
        using var host = FakeHost(fixture, fake);
        using var browser = fixture.CreateBrowser(host);
        await LoginAsync(browser, BffLoginFixture.HrOrigin,
            KeycloakRealm.Username, KeycloakRealm.UserPassword);
        await GrantReadAsync(fixture, lookup.ApplicationId, lookup.Entity);

        using var response = await browser.GetAsync(
            new Uri(BffLoginFixture.HrOrigin, $"/api/lookups/{lookup.Key}?lang=en"));
        var items = await ReadItemsAsync(response);
        Assert.Equal(200, items.Count);
        Assert.Equal("v001", items[0].Value);
        Assert.Equal("v200", items[^1].Value);

        using var filtered = await browser.GetAsync(
            new Uri(BffLoginFixture.HrOrigin, $"/api/lookups/{lookup.Key}?q=v250&lang=en"));
        Assert.Equal("v250", Assert.Single(await ReadItemsAsync(filtered)).Value);

        var call = Assert.Single(fake.Calls);
        Assert.Equal(["lang"], call.Input.Keys.ToArray());
        Assert.Equal("en", call.Input["lang"]);
    }

    [Fact]
    public async Task No_cross_app_cache_hit()
    {
        var key = "cross-" + Guid.NewGuid().ToString("N")[..8];
        var hr = await PublishLookupAsync(fixture, "hr", key);
        var procurement = await PublishLookupAsync(fixture, "procurement", key);
        var fake = new FakeDataOperation();
        fake.EnqueueOk(Row("hr-value", "عربي", "English"));
        fake.EnqueueOk(Row("proc-value", "عربي", "English"));
        using var host = FakeHost(fixture, fake);

        using var hrBrowser = fixture.CreateBrowser(host);
        await LoginAsync(hrBrowser, BffLoginFixture.HrOrigin,
            KeycloakRealm.Username, KeycloakRealm.UserPassword);
        using var procurementBrowser = fixture.CreateBrowser(host);
        await LoginAsync(procurementBrowser, BffLoginFixture.ProcurementOrigin,
            KeycloakRealm.Username, KeycloakRealm.UserPassword);
        await GrantReadAsync(fixture, hr.ApplicationId, hr.Entity);
        await GrantReadAsync(fixture, procurement.ApplicationId, procurement.Entity);

        using var hrResponse = await hrBrowser.GetAsync(
            new Uri(BffLoginFixture.HrOrigin, $"/api/lookups/{key}?lang=en"));
        Assert.Equal("hr-value", Assert.Single(await ReadItemsAsync(hrResponse)).Value);

        using var procurementResponse = await procurementBrowser.GetAsync(
            new Uri(BffLoginFixture.ProcurementOrigin, $"/api/lookups/{key}?lang=en"));
        Assert.Equal("proc-value", Assert.Single(await ReadItemsAsync(procurementResponse)).Value);
        Assert.Equal(2, fake.Calls.Count);
    }

    [Fact]
    public async Task Label_language()
    {
        var lookup = await PublishLookupAsync(fixture, "hr", "language-" + Guid.NewGuid().ToString("N")[..8]);
        var fake = new FakeDataOperation();
        var rows = new IReadOnlyDictionary<string, object?>[]
        {
            Row("finance", "المالية", "Finance"),
            Row("hr", "الموارد البشرية", "People"),
        };
        fake.EnqueueOk(rows);
        fake.EnqueueOk(rows);
        using var host = FakeHost(fixture, fake);
        using var browser = fixture.CreateBrowser(host);
        await LoginAsync(browser, BffLoginFixture.HrOrigin,
            KeycloakRealm.Username, KeycloakRealm.UserPassword);
        await GrantReadAsync(fixture, lookup.ApplicationId, lookup.Entity);

        using var arabic = await browser.GetAsync(
            new Uri(BffLoginFixture.HrOrigin, $"/api/lookups/{lookup.Key}?lang=ar"));
        Assert.Equal(
            [("finance", "المالية"), ("hr", "الموارد البشرية")],
            (await ReadItemsAsync(arabic)).ToArray());

        using var english = await browser.GetAsync(
            new Uri(BffLoginFixture.HrOrigin, $"/api/lookups/{lookup.Key}?lang=en"));
        Assert.Equal(
            [("finance", "Finance"), ("hr", "People")],
            (await ReadItemsAsync(english)).ToArray());

        using var invalid = await browser.GetAsync(
            new Uri(BffLoginFixture.HrOrigin, $"/api/lookups/{lookup.Key}?lang=fr"));
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        var invalidBody = JsonDocument.Parse(await invalid.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("invalid_language", invalidBody.GetProperty("error").GetString());

        using var defaulted = await browser.GetAsync(
            new Uri(BffLoginFixture.HrOrigin, $"/api/lookups/{lookup.Key}"));
        Assert.Equal(
            [("finance", "Finance"), ("hr", "People")],
            (await ReadItemsAsync(defaulted)).ToArray());
        Assert.Equal(2, fake.Calls.Count);
        Assert.All(fake.Calls, call => Assert.Equal(["lang"], call.Input.Keys.ToArray()));
    }

    [Fact]
    public async Task Outage_cached_then_blocked()
    {
        var lookup = await PublishLookupAsync(fixture, "hr", "outage-" + Guid.NewGuid().ToString("N")[..8]);
        var fake = new FakeDataOperation();
        fake.EnqueueOk(Row("finance", "المالية", "Finance"));
        fake.Enqueue(OperationResult.Timeout());
        fake.Enqueue(OperationResult.SourceError(FakeDataOperation.Sentinel));
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        using var host = FakeHost(fixture, fake, clock);
        using var browser = fixture.CreateBrowser(host);
        await LoginAsync(browser, BffLoginFixture.HrOrigin,
            KeycloakRealm.Username, KeycloakRealm.UserPassword);
        await GrantReadAsync(fixture, lookup.ApplicationId, lookup.Entity);

        // First successful call fills the display cache.
        using (var initial = await browser.GetAsync(
                   new Uri(BffLoginFixture.HrOrigin, $"/api/lookups/{lookup.Key}?lang=en")))
            Assert.Equal("finance", Assert.Single(await ReadItemsAsync(initial)).Value);
        using (var cached = await browser.GetAsync(
                   new Uri(BffLoginFixture.HrOrigin, $"/api/lookups/{lookup.Key}?lang=en")))
            Assert.Equal("finance", Assert.Single(await ReadItemsAsync(cached)).Value);
        Assert.Single(fake.Calls);

        // Past the 60 s display cache and inside the 300 s stale window: the outage serves stale.
        clock.Advance(TimeSpan.FromSeconds(61));
        using (var stale = await browser.GetAsync(
                   new Uri(BffLoginFixture.HrOrigin, $"/api/lookups/{lookup.Key}?lang=en")))
            Assert.Equal("finance", Assert.Single(await ReadItemsAsync(stale)).Value);
        Assert.Equal(2, fake.Calls.Count);

        // Past the 300 s stale window: the outage answers 503 and never leaks the source error.
        clock.Advance(TimeSpan.FromSeconds(240));
        using var blocked = await browser.GetAsync(
            new Uri(BffLoginFixture.HrOrigin, $"/api/lookups/{lookup.Key}?lang=en"));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, blocked.StatusCode);
        var body = JsonDocument.Parse(await blocked.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal(["error"], body.EnumerateObject().Select(property => property.Name).ToArray());
        Assert.Equal("lookup_unavailable", body.GetProperty("error").GetString());
        Assert.Equal(3, fake.Calls.Count);
    }

    [Fact]
    public async Task Refused_operation_is_unavailable()
    {
        var lookup = await PublishLookupAsync(fixture, "hr", "refused-" + Guid.NewGuid().ToString("N")[..8]);
        var fake = new FakeDataOperation();
        fake.EnqueueOk(Row("finance", "المالية", "Finance"));
        using var host = FakeHost(fixture, fake);
        using var browser = fixture.CreateBrowser(host);
        await LoginAsync(browser, BffLoginFixture.HrOrigin,
            KeycloakRealm.Username, KeycloakRealm.UserPassword);
        await GrantReadAsync(fixture, lookup.ApplicationId, lookup.Entity);
        var dataSources = fixture.Factory.Services.GetRequiredService<IDataSources>();
        var adminId = await SubOfAsync(AdminUsername);
        try
        {
            await dataSources.UpdateAsync(lookup.ApplicationId, adminId, FakeDataOperation.DataSourceKey,
                new UpdateDataSourceRequest(null, "read_write", null, null, null, null));
            using var response = await browser.GetAsync(
                new Uri(BffLoginFixture.HrOrigin, $"/api/lookups/{lookup.Key}?lang=en"));
            Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
            var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
            Assert.Equal("lookup_unavailable", body.GetProperty("error").GetString());
            Assert.Empty(fake.Calls);
        }
        finally
        {
            await dataSources.UpdateAsync(lookup.ApplicationId, adminId, FakeDataOperation.DataSourceKey,
                new UpdateDataSourceRequest(null, "read_only", null, null, null, null));
        }
    }

    [Fact]
    public async Task No_secrets_or_sql()
    {
        var lookup = await PublishLookupAsync(fixture, "hr", "secrets-" + Guid.NewGuid().ToString("N")[..8]);
        var fake = new FakeDataOperation();
        fake.EnqueueOk(Row("finance", "المالية", "Finance"));
        fake.Enqueue(OperationResult.SourceError(FakeDataOperation.Sentinel));
        using var host = FakeHost(fixture, fake);
        using var browser = fixture.CreateBrowser(host);
        await LoginAsync(browser, BffLoginFixture.HrOrigin,
            KeycloakRealm.Username, KeycloakRealm.UserPassword);
        await GrantReadAsync(fixture, lookup.ApplicationId, lookup.Entity);

        using var response = await browser.GetAsync(
            new Uri(BffLoginFixture.HrOrigin, $"/api/lookups/{lookup.Key}?lang=en"));
        var items = await ReadItemsAsync(response);
        Assert.Equal("finance", Assert.Single(items).Value);
        var body = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain(FakeDataOperation.Sentinel, body);
        Assert.DoesNotContain(FakeDataOperation.Sql, body);
        Assert.DoesNotContain(FakeDataOperation.DataSourceKey, body);

        // The Arabic list misses the cache and reaches the stopped source: a 503 with only error.
        using var failed = await browser.GetAsync(
            new Uri(BffLoginFixture.HrOrigin, $"/api/lookups/{lookup.Key}?lang=ar"));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, failed.StatusCode);
        var failedBody = await failed.Content.ReadAsStringAsync();
        var error = JsonDocument.Parse(failedBody).RootElement;
        Assert.Equal(["error"], error.EnumerateObject().Select(property => property.Name).ToArray());
        Assert.Equal("lookup_unavailable", error.GetProperty("error").GetString());
        Assert.DoesNotContain(FakeDataOperation.Sentinel, failedBody);
    }

    internal static async Task<PublishedLookup> PublishLookupAsync(BffLoginFixture fixture, string slug,
        string key, int timeoutSeconds = 30, int maxRows = 100, int cacheSeconds = 60,
        string lookupInputsJson = "[]", IReadOnlyList<string>? operationInputs = null,
        string? searchJson = null)
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var entity = "LookupEntity" + suffix;
        var operationKey = "lookup-op-" + suffix;
        using var admin = fixture.CreateBrowser();
        await LoginAsync(admin, PlatformOrigin, AdminUsername, AdminPassword);
        var adminId = await SubOfAsync(AdminUsername);
        var applications = fixture.Factory.Services.GetRequiredService<IApplications>();
        var application = await applications.FindBySlugAsync(slug)
            ?? throw new InvalidOperationException($"No Application {slug}.");
        var dataSources = fixture.Factory.Services.GetRequiredService<IDataSources>();
        var source = await dataSources.FindAsync(application.Id, FakeDataOperation.DataSourceKey);
        if (source is null)
            await dataSources.CreateAsync(application.Id, adminId,
                new CreateDataSourceRequest(FakeDataOperation.DataSourceKey, "Lookup source", "postgres",
                    "read_only", false, "bao://secret/data/applications/lookup-secret-sentinel", [], null,
                    """
                    {"host":"lookup-secret-sentinel-host","port":5432,"database":"lookup-secret-sentinel-db","username":"lookup-secret-sentinel-user"}
                    """));
        else if (source.Mode != "read_only")
            await dataSources.UpdateAsync(application.Id, adminId, FakeDataOperation.DataSourceKey,
                new UpdateDataSourceRequest(null, "read_only", null, null, null, null));
        var extraInputs = operationInputs ?? [];
        var operationInputList = new[] { """{"name":"lang","type":"string"}""" }
            .Concat(extraInputs.Select(name => $$"""{"name":"{{name}}","type":"string"}"""));
        var sql = extraInputs.Count == 0
            ? FakeDataOperation.Sql
            : FakeDataOperation.Sql + " and " + string.Join(" and ",
                extraInputs.Select(name => $":{name} is not null"));
        var operation = $$"""
            {"dataSource":"{{FakeDataOperation.DataSourceKey}}","kind":"sql","sql":"{{sql}}",
             "inputs":[{{string.Join(",", operationInputList)}}],
             "outputs":[{"name":"value","type":"string","column":"value"},
                        {"name":"nameAr","type":"string","column":"name_ar"},
                        {"name":"nameEn","type":"string","column":"name_en"}],
             "readOnly":true,"idempotent":true,"timeoutSeconds":{{timeoutSeconds}},"maxRows":{{maxRows}}}
            """;
        var operationRevision = (await applications.GetDraftAsync(application.Id,
            new DefinitionKey(DefinitionKind.DataOperation, operationKey)))?.Revision ?? 0;
        using (var saved = await SendAsync(admin, HttpMethod.Put,
                   new Uri(PlatformOrigin, $"/api/design/applications/{slug}/definitions/DataOperation/{operationKey}"),
                   new { content = operation, expectedRevision = operationRevision }))
            Assert.True(saved.StatusCode == HttpStatusCode.OK, await saved.Content.ReadAsStringAsync());

        var search = searchJson is null ? "" : $""","search":{searchJson}""";
        var lookup = $$"""
            {"operationKey":"{{operationKey}}","entity":"{{entity}}","valueColumn":"value",
             "labelAr":"nameAr","labelEn":"nameEn","external":false,"cacheSeconds":{{cacheSeconds}},
             "inputs":{{lookupInputsJson}}{{search}}}
            """;
        var lookupRevision = (await applications.GetDraftAsync(application.Id,
            new DefinitionKey(DefinitionKind.Lookup, key)))?.Revision ?? 0;
        using (var saved = await SendAsync(admin, HttpMethod.Put,
                   new Uri(PlatformOrigin, $"/api/design/applications/{slug}/definitions/Lookup/{key}"),
                   new { content = lookup, expectedRevision = lookupRevision }))
            Assert.True(saved.StatusCode == HttpStatusCode.OK, await saved.Content.ReadAsStringAsync());

        using var published = await SendAsync(admin, HttpMethod.Post,
            new Uri(PlatformOrigin, $"/api/design/applications/{slug}/publish"));
        Assert.True(published.StatusCode == HttpStatusCode.OK, await published.Content.ReadAsStringAsync());
        var releaseNo = JsonDocument.Parse(await published.Content.ReadAsStringAsync())
            .RootElement.GetProperty("release").GetInt32();
        return new PublishedLookup(application.Id, releaseNo, entity, key);
    }

    internal static WebApplicationFactory<Program> FakeHost(
        BffLoginFixture fixture, FakeDataOperation fake, FakeTimeProvider? clock = null) =>
        fixture.CreateHost().WithWebHostBuilder(builder =>
        {
            if (clock is not null)
                builder.ConfigureServices(services => services.AddSingleton<TimeProvider>(clock));
            builder.ConfigureTestServices(services =>
                services.AddKeyedSingleton<IDataSourceConnector>(DataOperationKind.Sql, fake));
        });

    internal static async Task GrantReadAsync(BffLoginFixture fixture, Guid applicationId, string entity)
    {
        var access = fixture.Factory.Services.GetRequiredService<IAccess>();
        var role = "lookup-role-" + Guid.NewGuid().ToString("N")[..8];
        var userId = await SubOfAsync(KeycloakRealm.Username);
        await access.DefineRoleAsync(applicationId, role);
        await access.GrantPermissionAsync(applicationId, role, "read", entity);
        await access.GrantMembershipAsync(applicationId, userId, creator: false, reviewer: false);
        await access.GrantRoleToUserAsync(applicationId, role, userId);
    }

    internal static Dictionary<string, object?> Row(string value, string labelAr, string labelEn) => new()
    {
        ["value"] = value,
        ["nameAr"] = labelAr,
        ["nameEn"] = labelEn,
    };

    private static async Task<List<(string Value, string Label)>> ReadItemsAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var root = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal(["items"], root.EnumerateObject().Select(property => property.Name).ToArray());
        return root.GetProperty("items").EnumerateArray().Select(item =>
        {
            Assert.Equal(["value", "label"], item.EnumerateObject().Select(property => property.Name).ToArray());
            return (item.GetProperty("value").GetString()!, item.GetProperty("label").GetString()!);
        }).ToList();
    }

    internal static async Task LoginAsync(HttpClient browser, Uri origin, string username, string password)
    {
        var attempt = await KeycloakBrowser.TryLoginAsync(
            browser, new Uri(origin, "/bff/login"), username, password);
        Assert.True(attempt.LoggedIn, $"Login as {username} did not complete.");
    }

    internal static async Task<HttpResponseMessage> SendAsync(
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

    internal static async Task<Guid> SubOfAsync(string username) =>
        Guid.Parse(await AdminScalarAsync<string>(
            """
            SELECT actor FROM audit.audit_records
            WHERE event_type = 'login' AND details->>'username' = $1
            ORDER BY seq DESC LIMIT 1
            """,
            username));

    internal static async Task<T> AdminScalarAsync<T>(string sql, params object[] args)
    {
        await using var conn = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        foreach (var arg in args) cmd.Parameters.AddWithValue(arg);
        return (T)(await cmd.ExecuteScalarAsync())!;
    }
}
