using System.Net;
using System.Text.Json;
using EgxGenesis.Api.Tests.Bff;
using EgxGenesis.Modules.Access;
using EgxGenesis.Modules.Applications;
using EgxGenesis.Modules.Integrations;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace EgxGenesis.Api.Tests;

/// <summary>
/// Issue #235: a Form Lookup's submitted value is re-checked against a fresh Data Operation
/// call through Records — the key only, never the cache, and fail-closed on outage (#157).
/// </summary>
[Collection("Postgres")]
public sealed class LookupSubmitTests(BffLoginFixture fixture) : IClassFixture<BffLoginFixture>
{
    private sealed record Seeded(WebApplicationFactory<Program> Host, HttpClient Clerk,
        FakeDataOperation Fake, string Entity, string LookupKey, Guid ApplicationId);

    [Fact]
    public async Task Crafted_value_not_in_the_list_is_400()
    {
        var seed = await SeedLookupAsync("status", timeoutSeconds: 30);
        using var _host = seed.Host;
        using var _clerk = seed.Clerk;
        seed.Fake.EnqueueOk(LookupRouteTests.Row("open", "مفتوح", "Open"));

        using var response = await LookupRouteTests.SendAsync(seed.Clerk, HttpMethod.Post,
            new Uri(BffLoginFixture.HrOrigin, $"/api/records/{seed.Entity}"),
            new { status = "forged" });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("lookup_value_not_found",
            problem.GetProperty("errors").GetProperty("status")[0].GetString());
        Assert.Equal(0L, await LookupRouteTests.AdminScalarAsync<long>(
            $"SELECT count(*) FROM records.business_records WHERE entity = '{seed.Entity}'"));
    }

    [Fact]
    public async Task Stored_value_is_key_only()
    {
        var seed = await SeedLookupAsync("status");
        using var _host = seed.Host;
        using var _clerk = seed.Clerk;
        seed.Fake.EnqueueOk(LookupRouteTests.Row("open", "مفتوح", "Open"));

        using var response = await LookupRouteTests.SendAsync(seed.Clerk, HttpMethod.Post,
            new Uri(BffLoginFixture.HrOrigin, $"/api/records/{seed.Entity}"),
            new { status = "open" });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);

        var stored = await LookupRouteTests.AdminScalarAsync<string>(
            $"SELECT jsonb_typeof(data->'status') || ':' || (data->>'status') " +
            $"FROM records.business_records WHERE entity = '{seed.Entity}'");
        Assert.Equal("string:open", stored);

        var call = Assert.Single(seed.Fake.Calls);
        Assert.Equal("open", call.Input["q"]);
        Assert.True(call.Input["lang"] is "ar" or "en");

        var id = JsonDocument.Parse(await response.Content.ReadAsStringAsync())
            .RootElement.GetProperty("id").GetGuid();
        using var read = await seed.Clerk.GetAsync(
            new Uri(BffLoginFixture.HrOrigin, $"/api/records/{seed.Entity}/{id}"));
        Assert.Equal(HttpStatusCode.OK, read.StatusCode);
        Assert.Equal(JsonValueKind.String, JsonDocument.Parse(await read.Content.ReadAsStringAsync())
            .RootElement.GetProperty("data").GetProperty("status").ValueKind);
    }

    [Fact]
    public async Task Submit_fails_closed_on_outage()
    {
        var seed = await SeedLookupAsync("status");
        using var _host = seed.Host;
        using var _clerk = seed.Clerk;
        OperationResult[] outages =
        [
            OperationResult.Timeout(),
            OperationResult.Refused("unknown_data_source"),
            OperationResult.SourceError("down"),
            OperationResult.InvalidResult("bad result"),
        ];
        foreach (var outage in outages)
        {
            seed.Fake.Enqueue(outage);
            using var response = await LookupRouteTests.SendAsync(seed.Clerk, HttpMethod.Post,
                new Uri(BffLoginFixture.HrOrigin, $"/api/records/{seed.Entity}"),
                new { status = "open" });
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
            Assert.Equal("lookup_unavailable",
                problem.GetProperty("errors").GetProperty("status")[0].GetString());
        }
        Assert.Equal(0L, await LookupRouteTests.AdminScalarAsync<long>(
            $"SELECT count(*) FROM records.business_records WHERE entity = '{seed.Entity}'"));
    }

    [Fact]
    public async Task Submit_fails_closed_when_the_operation_times_out()
    {
        var seed = await SeedLookupAsync("status", timeoutSeconds: 1);
        using var _host = seed.Host;
        using var _clerk = seed.Clerk;
        seed.Fake.EnqueueWait();

        using var response = await LookupRouteTests.SendAsync(seed.Clerk, HttpMethod.Post,
            new Uri(BffLoginFixture.HrOrigin, $"/api/records/{seed.Entity}"),
            new { status = "open" });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("lookup_unavailable",
            problem.GetProperty("errors").GetProperty("status")[0].GetString());
        Assert.Equal(0L, await LookupRouteTests.AdminScalarAsync<long>(
            $"SELECT count(*) FROM records.business_records WHERE entity = '{seed.Entity}'"));
    }

    [Fact]
    public async Task Update_with_forged_value_is_400()
    {
        var seed = await SeedLookupAsync("status");
        using var _host = seed.Host;
        using var _clerk = seed.Clerk;
        seed.Fake.EnqueueOk(LookupRouteTests.Row("open", "مفتوح", "Open"));
        using var created = await LookupRouteTests.SendAsync(seed.Clerk, HttpMethod.Post,
            new Uri(BffLoginFixture.HrOrigin, $"/api/records/{seed.Entity}"),
            new { status = "open" });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var id = JsonDocument.Parse(await created.Content.ReadAsStringAsync())
            .RootElement.GetProperty("id").GetGuid();

        seed.Fake.EnqueueOk(LookupRouteTests.Row("open", "مفتوح", "Open"));
        using var updated = await LookupRouteTests.SendAsync(seed.Clerk, HttpMethod.Put,
            new Uri(BffLoginFixture.HrOrigin, $"/api/records/{seed.Entity}/{id}"),
            new { revision = 1, data = new { status = "forged" } });
        Assert.Equal(HttpStatusCode.BadRequest, updated.StatusCode);
        var problem = JsonDocument.Parse(await updated.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("lookup_value_not_found",
            problem.GetProperty("errors").GetProperty("status")[0].GetString());

        var stored = await LookupRouteTests.AdminScalarAsync<string>(
            $"SELECT revision || ':' || (data->>'status') FROM records.business_records WHERE id = '{id}'");
        Assert.Equal("1:open", stored);
    }

    [Fact]
    public async Task Object_value_is_rejected_as_must_be_a_string()
    {
        var seed = await SeedLookupAsync("status");
        using var _host = seed.Host;
        using var _clerk = seed.Clerk;

        using var response = await LookupRouteTests.SendAsync(seed.Clerk, HttpMethod.Post,
            new Uri(BffLoginFixture.HrOrigin, $"/api/records/{seed.Entity}"),
            new { status = new { value = "open", label = "Open" } });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("Must be a string.",
            problem.GetProperty("errors").GetProperty("status")[0].GetString());
        Assert.Empty(seed.Fake.Calls);
        Assert.Equal(0L, await LookupRouteTests.AdminScalarAsync<long>(
            $"SELECT count(*) FROM records.business_records WHERE entity = '{seed.Entity}'"));
    }

    private async Task<Seeded> SeedLookupAsync(string lookupKey, int timeoutSeconds = 30)
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var lookup = await LookupRouteTests.PublishLookupAsync(fixture, "hr", lookupKey + "-" + suffix,
            timeoutSeconds: timeoutSeconds);
        var entity = "Status" + suffix;
        var formKey = "lookup-form-" + suffix;
        var role = "lookup-clerk-" + suffix;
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
              {"action":"read","entity":"{{entity}}","field":"status"}]}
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

        var fake = new FakeDataOperation();
        var host = LookupRouteTests.FakeHost(fixture, fake);
        var clerk = fixture.CreateBrowser(host);
        await LookupRouteTests.LoginAsync(clerk, BffLoginFixture.HrOrigin,
            KeycloakRealm.Username, KeycloakRealm.UserPassword);
        var clerkSub = await LookupRouteTests.SubOfAsync(KeycloakRealm.Username);
        var access = host.Services.GetRequiredService<IAccess>();
        await access.GrantMembershipAsync(lookup.ApplicationId, clerkSub, creator: false, reviewer: false);
        await access.GrantRoleToUserAsync(lookup.ApplicationId, role, clerkSub);
        return new Seeded(host, clerk, fake, entity, lookup.Key, lookup.ApplicationId);
    }
}
