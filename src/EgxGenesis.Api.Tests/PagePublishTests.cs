using EgxGenesis.Modules.Access;
using EgxGenesis.Modules.Applications;
using EgxGenesis.Modules.Records;
using EgxGenesis.Pages;
using Microsoft.Extensions.DependencyInjection;

namespace EgxGenesis.Api.Tests;

/// <summary>#203: Publish stores a Page only from registered Components and defined roles;
/// the roles then become Page read permissions (#205 reads them through CanAsync). Parallel
/// workers share this PostgreSQL, so each test owns an Application id and resets nothing.</summary>
[Collection("Postgres")]
public sealed class PagePublishTests(SharedTablesFixture db) : IClassFixture<SharedTablesFixture>
{
    private const string ClerkRole = """{"permissions":[]}""";

    private static ServiceProvider Provider()
    {
        var services = new ServiceCollection();
        services.AddAccessModule(_ => SharedTablesFixture.ConnectionStringFor("access"));
        services.AddRecordsModule(_ => SharedTablesFixture.ConnectionStringFor("records"));
        services.AddApplicationsModule(_ => SharedTablesFixture.ConnectionStringFor("applications"),
            _ => SharedTablesFixture.ConnectionStringFor("app"));
        return services.BuildServiceProvider();
    }

    private static string PageWithRoles(string roles) => $$$"""
        {"root":{"component":"page","props":{"title":"Disclosures"}},
         "components":{"greeting":{"component":"text","version":1,"props":{"text":"Hello"},"children":[]}},
         "roles":[{{{roles}}}]}
        """;

    [Fact]
    public async Task Unknown_component_fails_publish()
    {
        await using var provider = Provider();
        var applications = provider.GetRequiredService<IApplications>();
        var application = (await applications.CreateAsync("p" + Guid.NewGuid().ToString("N")[..12], "Pages"))!;
        var actor = Guid.NewGuid();
        await applications.SaveDraftAsync(application.Id, actor, DefinitionKind.Page, "landing",
            """{"root":{"component":"page","props":{}},"components":{"c1":{"component":"grid","version":99,"props":{}}},"roles":[]}""",
            0);

        var drafts = await applications.GetChangedDraftsAsync(application.Id);
        // The pre-write validation phase (#210 step 2) rejects it before the Elsa call too.
        await Assert.ThrowsAsync<InvalidPageSchemaException>(
            () => DefinitionValidator.ValidateAsync(application.Id, drafts,
                provider.GetRequiredService<IRecords>(), applications));
        var error = await Assert.ThrowsAsync<InvalidPageSchemaException>(
            () => applications.PublishAsync(application.Id, actor, "sara", drafts, []));

        Assert.Contains(error.Errors, message => message.Contains("\"grid\"") && message.Contains("99"));
        Assert.Null(await applications.GetActiveReleaseNoAsync(application.Id));
        Assert.Equal(0L, await db.AdminQuerySingleAsync<long>(
            $"SELECT count(*) FROM applications.releases WHERE application_id = '{application.Id}'"));
    }

    [Fact]
    public async Task Bad_role_fails_publish()
    {
        await using var provider = Provider();
        var applications = provider.GetRequiredService<IApplications>();
        var application = (await applications.CreateAsync("p" + Guid.NewGuid().ToString("N")[..12], "Pages"))!;
        var actor = Guid.NewGuid();
        await applications.SaveDraftAsync(application.Id, actor, DefinitionKind.RolePermissions, "clerk",
            ClerkRole, 0);
        await applications.SaveDraftAsync(application.Id, actor, DefinitionKind.Page, "landing",
            PageWithRoles("\"manager\""), 0);

        var drafts = await applications.GetChangedDraftsAsync(application.Id);
        // The pre-write validation phase (#210 step 2) rejects it before the Elsa call too.
        await Assert.ThrowsAsync<InvalidPageSchemaException>(
            () => DefinitionValidator.ValidateAsync(application.Id, drafts,
                provider.GetRequiredService<IRecords>(), applications));
        var error = await Assert.ThrowsAsync<InvalidPageSchemaException>(
            () => applications.PublishAsync(application.Id, actor, "sara", drafts, []));

        Assert.Contains(error.Errors, message => message.Contains("\"manager\"") && message.Contains("does not exist"));
        Assert.Null(await applications.GetActiveReleaseNoAsync(application.Id));
        Assert.Equal(0L, await db.AdminQuerySingleAsync<long>(
            $"SELECT count(*) FROM applications.releases WHERE application_id = '{application.Id}'"));
    }

    [Fact]
    public async Task Page_roles_become_read_permissions()
    {
        await using var provider = Provider();
        var applications = provider.GetRequiredService<IApplications>();
        var application = (await applications.CreateAsync("p" + Guid.NewGuid().ToString("N")[..12], "Pages"))!;
        var actor = Guid.NewGuid();
        await applications.SaveDraftAsync(application.Id, actor, DefinitionKind.RolePermissions, "clerk",
            ClerkRole, 0);
        await applications.SaveDraftAsync(application.Id, actor, DefinitionKind.Page, "landing",
            PageWithRoles("\"clerk\""), 0);

        Assert.Equal(1, await PublishAsync(applications, application.Id, actor));
        Assert.Equal(new[] { "clerk" }, await PageRolesAsync(application.Id));

        // The next Release lists no role for this Page: nothing may open it.
        await applications.SaveDraftAsync(application.Id, actor, DefinitionKind.Page, "landing",
            PageWithRoles(""), 1);
        Assert.Equal(2, await PublishAsync(applications, application.Id, actor));
        Assert.Empty(await PageRolesAsync(application.Id));

        // Rollback re-materialises the target Release's own Page roles.
        Assert.True(await applications.RollbackAsync(application.Id, 1));
        Assert.Equal(new[] { "clerk" }, await PageRolesAsync(application.Id));
    }


    [Fact]
    public async Task Publish_components()
    {
        await using var provider = Provider();
        var applications = provider.GetRequiredService<IApplications>();
        var application = (await applications.CreateAsync("p" + Guid.NewGuid().ToString("N")[..12], "Pages"))!;
        var actor = Guid.NewGuid();
        await applications.SaveDraftAsync(application.Id, actor, DefinitionKind.RolePermissions, "clerk",
            ClerkRole, 0);
        const string components = """
            {
              "root": { "component": "page", "props": { "title": "Operations" } },
              "components": {
                "open-cases": { "component": "kpi", "version": 1, "props": { "label": "Open cases", "entity": "Disclosure", "aggregate": "count", "filters": [] }, "children": [] },
                "by-reason": { "component": "chart", "version": 1, "props": { "label": "Amount by reason", "entity": "Disclosure", "groupBy": "reason", "valueField": "amount", "aggregate": "sum", "chartType": "bar", "filters": [] }, "children": [] }
              },
              "roles": ["clerk"]
            }
            """;
        await applications.SaveDraftAsync(application.Id, actor, DefinitionKind.Page, "operations", components, 0);
        Assert.Equal(1, await PublishAsync(applications, application.Id, actor));

        // A chart requires chartType; a non-count KPI requires valueField.
        var missingChartType = components.Replace(",\n        \"chartType\": \"bar\"", "")
            .Replace(", \"chartType\": \"bar\"", "");
        Assert.DoesNotContain("chartType", missingChartType);
        Assert.Contains(PageSchema.ValidatePublish(missingChartType, ["clerk"]),
            error => error.Contains("\"chartType\"") && error.Contains("is required"));

        var kpiWithoutValue = components.Replace(
            "\"aggregate\": \"count\"", "\"aggregate\": \"sum\"");
        Assert.Contains(PageSchema.ValidatePublish(kpiWithoutValue, ["clerk"]),
            error => error.Contains("\"valueField\"") && error.Contains("\"open-cases\""));
    }

    private static async Task<int?> PublishAsync(IApplications applications, Guid applicationId, Guid actor)
    {
        var drafts = await applications.GetChangedDraftsAsync(applicationId);
        return await applications.PublishAsync(applicationId, actor, "sara", drafts, []);
    }

    private async Task<IReadOnlyList<string>> PageRolesAsync(Guid applicationId) =>
        (await db.AdminQueryAsync(
                "SELECT application_id, role_name, field FROM access.role_permissions WHERE entity = 'Page' AND action = 'read'",
                reader => (Application: reader.GetGuid(0), Role: reader.GetString(1), Page: reader.GetString(2))))
            .Where(row => row.Application == applicationId)
            .OrderBy(row => row.Role, StringComparer.Ordinal)
            .Select(row => row.Role)
            .ToArray();
}
