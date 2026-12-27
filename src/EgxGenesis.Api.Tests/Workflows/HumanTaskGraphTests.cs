using System.Text.Json;
using EgxGenesis.Modules.Access;
using EgxGenesis.Modules.Applications;
using EgxGenesis.Modules.Records;
using EgxGenesis.Forms;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace EgxGenesis.Api.Tests.Workflows;

/// <summary>#176 Publish validation: every Human Task has an Assignment, every allowed
/// outcome is wired, and every key it names (Form, Application Role, DistinctFrom step)
/// exists in the Release or the Workflow.</summary>
[Collection("Postgres")]
public sealed class HumanTaskGraphTests(SharedTablesFixture db) : IClassFixture<SharedTablesFixture>
{
    private static readonly Guid App = Guid.Parse("17617617-0000-0000-0000-000000000001");
    private static readonly Guid Actor = Guid.Parse("17617617-0000-0000-0000-0000000000a0");

    [Theory]
    [InlineData("assignment", "an Assignment is required.")]
    [InlineData("outcome", """Outcome "Return" has no connection.""")]
    [InlineData("form", """Form "missing-form" is not a Form Definition in this Release.""")]
    [InlineData("role", """Application Role "missing-role" is not a Role in this Release.""")]
    [InlineData("distinct", """DistinctFrom step "missing-step" is not a Human Task step in this Workflow.""")]
    public async Task Graph_validation(string defect, string message)
    {
        await db.ResetDataAsync();
        await SeedReleaseAsync();
        var applications = Applications();
        await applications.SaveDraftAsync(App, Actor, DefinitionKind.Workflow, "intake",
            defect switch
            {
                "assignment" => Workflow(formKey: "review", assignee: null),
                "outcome" => Workflow(formKey: "review", outcomes: ["Accept", "Return"], ports: ["Accept"]),
                "form" => Workflow(formKey: "missing-form"),
                "role" => Workflow(formKey: "review", assignee: null, role: "missing-role", rule: "role"),
                _ => Workflow(formKey: "review", distinct: "missing-step"),
            }, 0);

        var drafts = await applications.GetChangedDraftsAsync(App);
        var errors = await DefinitionValidator.ValidateAsync(App, drafts, Records(), applications);
        var error = Assert.Throws<DefinitionValidationException>(() => DefinitionValidator.ThrowIfInvalid(errors));

        Assert.Equal(DefinitionKind.Workflow, error.Kind);
        Assert.Equal("intake", error.Key);
        Assert.Contains(error.Errors, item => item.Contains(message, StringComparison.Ordinal));
        Assert.Equal(1, await applications.GetActiveReleaseNoAsync(App));
    }

    [Fact]
    public async Task Publish_refuses_unknown_field_access_key()
    {
        await db.ResetDataAsync();
        await SeedReleaseAsync();
        var applications = Applications();
        await applications.SaveDraftAsync(App, Actor, DefinitionKind.Workflow, "intake",
            Workflow(formKey: "review", fieldAccess: """{"unknown":"read"}"""), 0);

        var drafts = await applications.GetChangedDraftsAsync(App);
        var errors = await DefinitionValidator.ValidateAsync(App, drafts, Records(), applications);
        var error = Assert.Throws<DefinitionValidationException>(() => DefinitionValidator.ThrowIfInvalid(errors));

        Assert.Equal(DefinitionKind.Workflow, error.Kind);
        Assert.Equal("intake", error.Key);
        Assert.Contains(error.Errors, item => item.Contains("field_access_unknown_field", StringComparison.Ordinal)
            && item.Contains("task-1", StringComparison.Ordinal)
            && item.Contains("unknown", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("""{"note":"owner"}""", "field_access_invalid_value")]
    [InlineData("""{"note":"hidden"}""", "field_access_hidden_required")]
    public async Task Publish_refuses_invalid_or_unfillable_hidden_field_access(string fieldAccess, string code)
    {
        await db.ResetDataAsync();
        await SeedReleaseAsync();
        var applications = Applications();
        await applications.SaveDraftAsync(App, Actor, DefinitionKind.Workflow, "intake",
            Workflow(formKey: "review", fieldAccess: fieldAccess), 0);

        var drafts = await applications.GetChangedDraftsAsync(App);
        var errors = await DefinitionValidator.ValidateAsync(App, drafts, Records(), applications);
        var error = Assert.Throws<DefinitionValidationException>(() => DefinitionValidator.ThrowIfInvalid(errors));

        Assert.Contains(error.Errors, item => item.Contains(code, StringComparison.Ordinal)
            && item.Contains("note", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("""{"components":[{"type":"textfield","key":"a"},{"type":"textfield","key":"a"}]}""", "a")]
    [InlineData("""{"components":[{"type":"datagrid","key":"lines","components":[{"type":"textfield","key":"a"},{"type":"number","key":"a"}]}]}""", "lines.a")]
    public async Task Publish_refuses_duplicate_component_keys_with_a_clear_error(string formContent, string key)
    {
        await db.ResetDataAsync();
        await SeedReleaseAsync();
        var applications = Applications();
        await applications.SaveDraftAsync(App, Actor, DefinitionKind.Form, "review", formContent, 0);

        var drafts = await applications.GetChangedDraftsAsync(App);
        var errors = await DefinitionValidator.ValidateAsync(App, drafts, Records(), applications);
        var error = Assert.Throws<DefinitionValidationException>(() => DefinitionValidator.ThrowIfInvalid(errors));

        Assert.Equal(DefinitionKind.Form, error.Kind);
        Assert.Contains(error.Errors, item => item.Contains("defined twice", StringComparison.Ordinal)
            && item.Contains(key, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Publish_refuses_a_hidden_required_grid_whose_default_rows_are_empty()
    {
        await db.ResetDataAsync();
        await SeedReleaseAsync();
        var applications = Applications();
        const string gridForm = """
            {"title":"v1","components":[{"type":"datagrid","key":"lines",
              "validate":{"required":true,"minLength":1},"defaultValue":[{}],
              "components":[{"type":"textfield","key":"sku"}]}]}
            """;
        await applications.SaveDraftAsync(App, Actor, DefinitionKind.Form, "review", gridForm, 0);
        await applications.SaveDraftAsync(App, Actor, DefinitionKind.Workflow, "intake",
            Workflow(formKey: "review", fieldAccess: """{"lines":"hidden"}"""), 0);

        var drafts = await applications.GetChangedDraftsAsync(App);
        var errors = await DefinitionValidator.ValidateAsync(App, drafts, Records(), applications);
        var error = Assert.Throws<DefinitionValidationException>(() => DefinitionValidator.ThrowIfInvalid(errors));

        Assert.Contains(error.Errors, item => item.Contains("field_access_hidden_required", StringComparison.Ordinal)
            && item.Contains("lines", StringComparison.Ordinal));
    }

    private IApplications Applications() => Provider().GetRequiredService<IApplications>();
    private IRecords Records() => Provider().GetRequiredService<IRecords>();
    private static ServiceProvider Provider()
    {
        var services = new ServiceCollection();
        services.AddAccessModule(_ => SharedTablesFixture.ConnectionStringFor("access"));
        services.AddRecordsModule(_ => SharedTablesFixture.ConnectionStringFor("records"));
        services.AddApplicationsModule(_ => SharedTablesFixture.ConnectionStringFor("applications"),
            _ => SharedTablesFixture.ConnectionStringFor("app"));
        return services.BuildServiceProvider();
    }

    private async Task SeedReleaseAsync()
    {
        await using var admin = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await admin.OpenAsync();
        await ExecuteAsync(admin,
            """
            INSERT INTO applications.applications (id, slug, name, active_release)
            VALUES ($1, 'human-task-graph', 'Human Task Graph', 1)
            ON CONFLICT (id) DO UPDATE SET active_release = 1
            """, App);
        await ExecuteAsync(admin,
            """
            INSERT INTO applications.definition_versions
                (application_id, kind, key, version, draft_revision, content, published_by)
            VALUES ($1, 'Form', 'review', 1, 0, $2::jsonb, $3)
            """, App,
            """{"title":"v1","entity":"Disclosure","components":[{"type":"textfield","key":"note","label":"Note","validate":{"required":true}}]}""",
            Actor);
        await ExecuteAsync(admin,
            """
            INSERT INTO applications.definition_versions
                (application_id, kind, key, version, draft_revision, content, published_by)
            VALUES ($1, 'RolePermissions', 'examiner', 1, 0, '{"permissions":[]}'::jsonb, $2)
            """, App, Actor);
        await ExecuteAsync(admin,
            """
            INSERT INTO applications.releases (application_id, release_no, manifest, published_by)
            VALUES ($1, 1,
                    '{"schemaVersion":"2","definitions":[{"kind":"Form","key":"review","version":1},{"kind":"RolePermissions","key":"examiner","version":1}],"workflows":[]}'::jsonb,
                    $2)
            """, App, Actor);
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, string sql, params object[] args)
    {
        await using var cmd = new NpgsqlCommand(sql, connection);
        foreach (var arg in args) cmd.Parameters.AddWithValue(arg);
        await cmd.ExecuteNonQueryAsync();
    }

    // The Studio model: an Input is {"typeName":..., "expression":{"type":"Literal","value":...}}.
    private static string Workflow(string formKey, string? assignee = "17617617-0000-0000-0000-0000000000b0",
        string? role = null, string? rule = "user", string? distinct = null, string[]? outcomes = null,
        string[]? ports = null, string? fieldAccess = null)
    {
        outcomes ??= ["Accept"];
        ports ??= outcomes;
        var connections = string.Join(",", ports.Select(port =>
            "{\"source\":{\"activity\":\"task-1\",\"port\":" + JsonSerializer.Serialize(port)
            + "},\"target\":{\"activity\":\"end\",\"port\":null}}"));
        var inputs = new List<string>
        {
            "\"taskName\":{\"typeName\":\"String\",\"expression\":{\"type\":\"Literal\",\"value\":\"Review\"}}",
            "\"formKey\":{\"typeName\":\"String\",\"expression\":{\"type\":\"Literal\",\"value\":"
                + JsonSerializer.Serialize(formKey) + "}}",
            "\"allowedOutcomes\":{\"typeName\":\"String[]\",\"expression\":{\"type\":\"Literal\",\"value\":"
                + JsonSerializer.Serialize(outcomes) + "}}",
        };
        if (assignee is not null)
            inputs.Add("\"assigneeId\":{\"typeName\":\"Guid\",\"expression\":{\"type\":\"Literal\",\"value\":"
                + JsonSerializer.Serialize(assignee) + "}}");
        if (role is not null)
            inputs.Add("\"assignmentRole\":{\"typeName\":\"String\",\"expression\":{\"type\":\"Literal\",\"value\":"
                + JsonSerializer.Serialize(role) + "}}");
        if (rule is not null)
            inputs.Add("\"assignmentRule\":{\"typeName\":\"String\",\"expression\":{\"type\":\"Literal\",\"value\":"
                + JsonSerializer.Serialize(rule) + "}}");
        if (distinct is not null)
        {
            inputs.Add("\"distinctFrom\":{\"typeName\":\"String\",\"expression\":{\"type\":\"Literal\",\"value\":"
                + JsonSerializer.Serialize(distinct) + "}}");
            inputs.Add("\"escalationRole\":{\"typeName\":\"String\",\"expression\":{\"type\":\"Literal\",\"value\":\"examiner\"}}");
        }
        if (fieldAccess is not null)
            inputs.Add("\"fieldAccess\":{\"typeName\":\"Dictionary`2\",\"expression\":{\"type\":\"Literal\",\"value\":"
                + fieldAccess + "}}");
        return "{\"root\":{\"type\":\"Elsa.Flowchart\",\"activities\":[{\"type\":\"EgxGenesis.Modules.Workflows.HumanTaskActivity\",\"id\":\"task-1\","
            + string.Join(",", inputs) + "},{\"type\":\"Elsa.Finish\",\"id\":\"end\"}],\"connections\":["
            + connections + "]}}";
    }
}
