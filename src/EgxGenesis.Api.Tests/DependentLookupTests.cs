using System.Net;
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
/// Issue #159: a Lookup's inputs are mapped from Form fields or constants, reach the Data
/// Operation as typed parameters, filter display and submission, and a hidden parent empties
/// or rejects the child. Publish rejects bad mappings, cycles, depth above 3 and reserved or
/// undeclared input names.</summary>
[Collection("Postgres")]
public sealed class DependentLookupTests(BffLoginFixture fixture) : IClassFixture<BffLoginFixture>
{
    private sealed record Seeded(WebApplicationFactory<Program> Host, HttpClient Clerk,
        FakeDataOperation Fake, string Entity, string LookupKey, Guid ApplicationId);

    private static ServiceProvider Provider()
    {
        var services = new ServiceCollection();
        services.AddAccessModule(_ => SharedTablesFixture.ConnectionStringFor("access"));
        services.AddRecordsModule(_ => SharedTablesFixture.ConnectionStringFor("records"));
        services.AddApplicationsModule(_ => SharedTablesFixture.ConnectionStringFor("applications"),
            _ => SharedTablesFixture.ConnectionStringFor("app"));
        return services.BuildServiceProvider();
    }

    private const string OperationKey = "company-op";

    private static string Operation(params string[] inputNames) =>
        $$"""
        {"dataSource":"company-db","kind":"sql",
         "sql":"select value, name_ar, name_en from companies where :lang is not null",
         "inputs":[{{string.Join(",", inputNames.Prepend("lang").Select(name => $$"""{"name":"{{name}}","type":"string"}"""))}}],
         "outputs":[{"name":"value","type":"string","column":"value"},
                    {"name":"nameAr","type":"string","column":"name_ar"},
                    {"name":"nameEn","type":"string","column":"name_en"}],
         "readOnly":true,"idempotent":true,"timeoutSeconds":30,"maxRows":100}
        """;

    private static string Lookup(string inputs) =>
        $$"""
        {"operationKey":"{{OperationKey}}","entity":"Company","valueColumn":"value",
         "labelAr":"nameAr","labelEn":"nameEn","external":false,"cacheSeconds":60,
         "inputs":{{inputs}}}
        """;

    private const string CompanyInput =
        """[{"name":"sector","from":"field","source":"sector","type":"string"}]""";

    private const string CompanyForm =
        """
        {"display":"form","components":[
          {"type":"textfield","key":"sector"},
          {"type":"select","key":"company","dataSrc":"values","lookup":"company"}]}
        """;

    [Theory]
    [InlineData("missing-field")]
    [InlineData("type-mismatch")]
    [InlineData("cycle")]
    [InlineData("depth")]
    [InlineData("reserved-q")]
    [InlineData("reserved-lang")]
    [InlineData("undeclared-input")]
    public async Task Publish_mapping_rules(string mapping)
    {
        await using var provider = Provider();
        var applications = provider.GetRequiredService<IApplications>();
        var records = provider.GetRequiredService<IRecords>();
        var application = (await applications.CreateAsync("dl-" + Guid.NewGuid().ToString("N")[..12], "Dependent"))!;
        var actor = Guid.NewGuid();
        var savedLookups = new List<(string Key, string Content)>();
        string form;

        switch (mapping)
        {
            case "missing-field":
                savedLookups.Add(("company", Lookup("""[{"name":"missing","from":"field","source":"missing","type":"string"}]""")));
                form = CompanyForm;
                break;
            case "type-mismatch":
                savedLookups.Add(("company", Lookup(CompanyInput)));
                form = """
                    {"display":"form","components":[
                      {"type":"number","key":"sector"},
                      {"type":"select","key":"company","dataSrc":"values","lookup":"company"}]}
                    """;
                break;
            case "cycle":
                savedLookups.Add(("a", Lookup("""[{"name":"parent","from":"field","source":"fieldB","type":"string"}]""")));
                savedLookups.Add(("b", Lookup("""[{"name":"parent","from":"field","source":"fieldA","type":"string"}]""")));
                form = """
                    {"display":"form","components":[
                      {"type":"select","key":"fieldA","dataSrc":"values","lookup":"a"},
                      {"type":"select","key":"fieldB","dataSrc":"values","lookup":"b"}]}
                    """;
                break;
            case "depth":
                savedLookups.Add(("a", Lookup("[]")));
                savedLookups.Add(("b", Lookup("""[{"name":"parent","from":"field","source":"fieldA","type":"string"}]""")));
                savedLookups.Add(("c", Lookup("""[{"name":"parent","from":"field","source":"fieldB","type":"string"}]""")));
                savedLookups.Add(("d", Lookup("""[{"name":"parent","from":"field","source":"fieldC","type":"string"}]""")));
                form = """
                    {"display":"form","components":[
                      {"type":"select","key":"fieldA","dataSrc":"values","lookup":"a"},
                      {"type":"select","key":"fieldB","dataSrc":"values","lookup":"b"},
                      {"type":"select","key":"fieldC","dataSrc":"values","lookup":"c"},
                      {"type":"select","key":"fieldD","dataSrc":"values","lookup":"d"}]}
                    """;
                break;
            case "reserved-q":
                savedLookups.Add(("company", Lookup("""[{"name":"q","from":"field","source":"sector","type":"string"}]""")));
                form = CompanyForm;
                break;
            case "reserved-lang":
                savedLookups.Add(("company", Lookup("""[{"name":"lang","from":"field","source":"sector","type":"string"}]""")));
                form = CompanyForm;
                break;
            default:
                savedLookups.Add(("company", Lookup("""[{"name":"region","from":"field","source":"sector","type":"string"}]""")));
                form = CompanyForm;
                break;
        }

        var operationInputs = mapping switch
        {
            "reserved-q" => new[] { "q" },
            "reserved-lang" => Array.Empty<string>(),
            "cycle" or "depth" => new[] { "parent" },
            _ => new[] { "sector" },
        };
        await applications.SaveDraftAsync(application.Id, actor, DefinitionKind.DataOperation, OperationKey,
            Operation(operationInputs), 0);
        foreach (var (key, content) in savedLookups)
            await applications.SaveDraftAsync(application.Id, actor, DefinitionKind.Lookup, key, content, 0);
        await applications.SaveDraftAsync(application.Id, actor, DefinitionKind.Form, "main", form, 0);

        var drafts = await applications.GetChangedDraftsAsync(application.Id);
        var errors = await DefinitionValidator.ValidateAsync(application.Id, drafts, records, applications,
            dataOperations: new ValidDataOperations());

        var error = Assert.Throws<DefinitionValidationException>(() => DefinitionValidator.ThrowIfInvalid(errors));
        Assert.Equal(DefinitionKind.Lookup, error.Kind);
        switch (mapping)
        {
            case "missing-field":
                Assert.Contains(error.Errors, message => message.Contains("missing"));
                break;
            case "type-mismatch":
                Assert.Contains(error.Errors, message => message.Contains("sector") && message.Contains("number"));
                break;
            case "cycle":
                Assert.Contains(error.Errors, message => message.Contains("cycle"));
                break;
            case "depth":
                Assert.Contains(error.Errors, message => message.Contains("depth") && message.Contains("3"));
                break;
            case "reserved-q":
                Assert.Contains(error.Errors, message => message.Contains("\"q\"") && message.Contains("reserved"));
                break;
            case "reserved-lang":
                Assert.Contains(error.Errors, message => message.Contains("\"lang\"") && message.Contains("reserved"));
                break;
            default:
                Assert.Contains(error.Errors, message => message.Contains("region") && message.Contains("input"));
                break;
        }
    }

    [Fact]
    public async Task Child_value_for_another_parent_is_400()
    {
        var seed = await SeedDependentAsync();
        using var _host = seed.Host;
        using var _clerk = seed.Clerk;
        seed.Fake.Handler = (_, input) =>
            input.TryGetValue("sector", out var sector) && sector as string == "banking"
                ? OperationResult.Ok([LookupRouteTests.Row("bank-co", "بنك", "Bank")])
                : OperationResult.Ok([
                    LookupRouteTests.Row("bank-co", "بنك", "Bank"),
                    LookupRouteTests.Row("cement-co", "أسمنت", "Cement"),
                ]);

        using var response = await LookupRouteTests.SendAsync(seed.Clerk, HttpMethod.Post,
            new Uri(BffLoginFixture.HrOrigin, $"/api/records/{seed.Entity}"),
            new { sector = "banking", company = "cement-co" });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("lookup_value_not_found",
            problem.GetProperty("errors").GetProperty("company")[0].GetString());
        var call = Assert.Single(seed.Fake.Calls);
        Assert.Equal("banking", call.Input["sector"]);
        Assert.Equal("cement-co", call.Input["q"]);
        Assert.Equal(0L, await LookupRouteTests.AdminScalarAsync<long>(
            $"SELECT count(*) FROM records.business_records WHERE entity = '{seed.Entity}'"));
    }

    [Fact]
    public async Task Parameters_only()
    {
        var seed = await SeedDependentAsync();
        using var _host = seed.Host;
        using var _clerk = seed.Clerk;
        seed.Fake.EnqueueOk(LookupRouteTests.Row("bank-co", "بنك", "Bank"));
        const string hostile = "banking'; drop table records.business_records; --";

        using var response = await seed.Clerk.GetAsync(new Uri(BffLoginFixture.HrOrigin,
            $"/api/lookups/{seed.LookupKey}?sector={Uri.EscapeDataString(hostile)}&evil=1&lang=en"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var call = Assert.Single(seed.Fake.Calls);
        Assert.Equal(hostile, call.Input["sector"]);
        Assert.Equal("en", call.Input["lang"]);
        Assert.Equal(["lang", "sector"], call.Input.Keys.OrderBy(key => key, StringComparer.Ordinal).ToArray());
        Assert.Contains(":sector", call.Operation.Sql);
        Assert.DoesNotContain(hostile, call.Operation.Sql);
    }

    [Fact]
    public async Task Hidden_parent_empties_child()
    {
        var seed = await SeedDependentAsync(hiddenParentRule: true);
        using var _host = seed.Host;
        using var _clerk = seed.Clerk;
        seed.Fake.Handler = (_, _) => OperationResult.Ok(
            [LookupRouteTests.Row("bank-co", "بنك", "Bank")]);

        // The display route sees no parent value and returns an empty list, never the
        // unfiltered options.
        using (var display = await seed.Clerk.GetAsync(
                   new Uri(BffLoginFixture.HrOrigin, $"/api/lookups/{seed.LookupKey}?lang=en")))
        {
            Assert.Equal(HttpStatusCode.OK, display.StatusCode);
            var body = JsonDocument.Parse(await display.Content.ReadAsStringAsync()).RootElement;
            Assert.Empty(body.GetProperty("items").EnumerateArray());
        }
        Assert.Empty(seed.Fake.Calls);

        // The server Rule hides sector, so the child value is rejected for every value and
        // the operation is never asked without a parent filter.
        using var response = await LookupRouteTests.SendAsync(seed.Clerk, HttpMethod.Post,
            new Uri(BffLoginFixture.HrOrigin, $"/api/records/{seed.Entity}"),
            new { trigger = "hide", sector = "banking", company = "bank-co" });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("lookup_value_not_found",
            problem.GetProperty("errors").GetProperty("company")[0].GetString());
        Assert.Empty(seed.Fake.Calls);
        Assert.Equal(0L, await LookupRouteTests.AdminScalarAsync<long>(
            $"SELECT count(*) FROM records.business_records WHERE entity = '{seed.Entity}'"));
    }

    private async Task<Seeded> SeedDependentAsync(bool hiddenParentRule = false)
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var lookup = await LookupRouteTests.PublishLookupAsync(fixture, "hr", "company-" + suffix,
            lookupInputsJson: CompanyInput, operationInputs: ["sector"]);
        var entity = "Company" + suffix;
        var formKey = "dep-form-" + suffix;
        var role = "dep-clerk-" + suffix;
        using var admin = fixture.CreateBrowser();
        await LookupRouteTests.LoginAsync(admin, LookupRouteTests.PlatformOrigin,
            LookupRouteTests.AdminUsername, LookupRouteTests.AdminPassword);
        var adminSub = await LookupRouteTests.SubOfAsync(LookupRouteTests.AdminUsername);
        var applications = fixture.Factory.Services.GetRequiredService<IApplications>();

        IReadOnlyList<string> fields = hiddenParentRule ? ["trigger", "sector", "company"] : ["sector", "company"];
        var model = $$"""
            {"fields":[{{string.Join(",", fields.Select(field => $$"""{"name":"{{field}}","type":"string"}"""))}}]}
            """;
        var permissionsList = new List<string>
        {
            $$"""{"action":"create","entity":"{{entity}}"}""",
            $$"""{"action":"read","entity":"{{entity}}"}""",
        };
        foreach (var field in fields)
        {
            permissionsList.Add($$"""{"action":"write","entity":"{{entity}}","field":"{{field}}"}""");
            permissionsList.Add($$"""{"action":"read","entity":"{{entity}}","field":"{{field}}"}""");
        }
        var permissions = $$"""{"permissions":[{{string.Join(",", permissionsList)}}]}""";
        var trigger = hiddenParentRule ? """{"type":"textfield","key":"trigger"},""" : "";
        var rules = hiddenParentRule
            ? """
              "rules":[{"key":"hide-sector","kind":"visibility","target":"sector",
                "expression":{"op":"eq","args":[{"field":"trigger"},{"lit":{"t":"string","v":"show"}}]},
                "tests":[
                  {"name":"hide","data":{"trigger":{"t":"string","v":"hide"}},"expect":{"value":{"t":"bool","v":false}}},
                  {"name":"show","data":{"trigger":{"t":"string","v":"show"}},"expect":{"value":{"t":"bool","v":true}}}]}],
              """
            : "";
        var form = $$"""
            {"display":"form","entity":"{{entity}}",
             {{rules}}
             "components":[
               {{trigger}}
               {"type":"textfield","key":"sector"},
               {"type":"select","key":"company","dataSrc":"values","lookup":"{{lookup.Key}}"}]}
            """;

        await applications.SaveDraftAsync(lookup.ApplicationId, adminSub, DefinitionKind.DataModel, entity, model, 0);
        await applications.SaveDraftAsync(lookup.ApplicationId, adminSub, DefinitionKind.Form, formKey, form, 0);
        await applications.SaveDraftAsync(lookup.ApplicationId, adminSub, DefinitionKind.RolePermissions, role, permissions, 0);
        using (var published = await LookupRouteTests.SendAsync(admin, HttpMethod.Post,
                   new Uri(LookupRouteTests.PlatformOrigin, "/api/design/applications/hr/publish")))
            Assert.True(published.StatusCode == HttpStatusCode.OK, await published.Content.ReadAsStringAsync());

        var fake = new FakeDataOperation();
        var host = LookupRouteTests.FakeHost(fixture, fake);
        var clerk = fixture.CreateBrowser(host);
        await LookupRouteTests.LoginAsync(clerk, BffLoginFixture.HrOrigin,
            KeycloakRealm.Username, KeycloakRealm.UserPassword);
        var clerkSub = await LookupRouteTests.SubOfAsync(KeycloakRealm.Username);
        var access = host.Services.GetRequiredService<IAccess>();
        await access.GrantMembershipAsync(lookup.ApplicationId, clerkSub, creator: false, reviewer: false);
        await access.GrantRoleToUserAsync(lookup.ApplicationId, role, clerkSub);
        var lookupRole = "lookup-read-" + suffix;
        await access.DefineRoleAsync(lookup.ApplicationId, lookupRole);
        await access.GrantPermissionAsync(lookup.ApplicationId, lookupRole, "read", lookup.Entity);
        await access.GrantRoleToUserAsync(lookup.ApplicationId, lookupRole, clerkSub);
        return new Seeded(host, clerk, fake, entity, lookup.Key, lookup.ApplicationId);
    }

    private sealed class ValidDataOperations : IDataOperationValidator
    {
        public Task<IReadOnlyList<string>> ValidateAsync(Guid applicationId, string content,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<string>>([]);
    }
}
