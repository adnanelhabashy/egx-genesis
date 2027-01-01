using System.Text.Json;
using EgxGenesis.Modules.Access;
using EgxGenesis.Modules.Applications;
using EgxGenesis.Modules.Records;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace EgxGenesis.Api.Tests.Workflows;

/// <summary>T8 Publish validation (ADR-0060): the Creator configures the Signature Step on the
/// Human Task activity; Publish refuses a missing/non-attachment/hidden field, an unknown
/// method or placement mode, an incomplete fixed placement, and a step with no signing outcome.
/// </summary>
[Collection("Postgres")]
public sealed class SignaturePublishTests(SharedTablesFixture db) : IClassFixture<SharedTablesFixture>
{
    private static readonly Guid App = Guid.Parse("17617617-0000-0000-0000-0000000000c8");
    private static readonly Guid Actor = Guid.Parse("17617617-0000-0000-0000-0000000000a0");

    [Theory]
    [InlineData("missing-field", "signature_field_required")]
    [InlineData("unknown-field", "signature_field_unknown")]
    [InlineData("not-attachment", "signature_field_not_attachment")]
    [InlineData("hidden-field", "signature_field_hidden")]
    [InlineData("bad-method", "signature_method_unknown")]
    [InlineData("bad-placement", "signature_placement_invalid")]
    [InlineData("fixed-missing-xy", "signature_placement_invalid")]
    [InlineData("no-signing-outcome", "signature_outcome_required")]
    public async Task Publish_refuses_invalid_signature_step(string defect, string code)
    {
        await db.ResetDataAsync();
        await SeedReleaseAsync();
        var applications = Applications();
        await applications.SaveDraftAsync(App, Actor, DefinitionKind.Workflow, "intake",
            Workflow(defect), 0);
        var drafts = await applications.GetChangedDraftsAsync(App);
        var errors = await DefinitionValidator.ValidateAsync(App, drafts, Records(), applications);
        var error = Assert.Throws<DefinitionValidationException>(() => DefinitionValidator.ThrowIfInvalid(errors));
        Assert.Equal(DefinitionKind.Workflow, error.Kind);
        Assert.Contains(error.Errors, item => item.Contains(code, StringComparison.Ordinal)
            && item.Contains("task-1", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("tap")]
    [InlineData("last-page")]
    [InlineData("fixed")]
    public async Task Publish_accepts_a_valid_signature_step(string mode)
    {
        await db.ResetDataAsync();
        await SeedReleaseAsync();
        var applications = Applications();
        await applications.SaveDraftAsync(App, Actor, DefinitionKind.Workflow, "intake",
            Workflow(mode), 0);
        var drafts = await applications.GetChangedDraftsAsync(App);
        var errors = await DefinitionValidator.ValidateAsync(App, drafts, Records(), applications);
        Assert.Empty(errors);
    }

    [Fact]
    public async Task Publish_accepts_the_unchanged_elsa_graphical_task_with_signature_and_email_approval()
    {
        await db.ResetDataAsync();
        await SeedReleaseAsync();
        var applications = Applications();
        const string graphical = """
            {"type":"Elsa.Flowchart","id":"flow","activities":[
              {"type":"EgxGenesis.Modules.Workflows.HumanTaskActivity","id":"task-1",
               "taskName":{"typeName":"String","expression":{"type":"Literal","value":"T27 Signature Review"}},
               "formKey":{"typeName":"String","expression":{"type":"Literal","value":"review"}},
               "assigneeId":{"typeName":"Guid","expression":{"type":"Literal","value":"17617617-0000-0000-0000-0000000000b0"}},
               "assignmentRule":{"typeName":"String","expression":{"type":"Literal","value":"user"}},
               "requireSignature":{"typeName":"Boolean","expression":{"type":"Literal","value":"True"}},
               "signatureField":{"typeName":"String","expression":{"type":"Literal","value":"document"}},
               "signaturePlacement":{"typeName":"String","expression":{"type":"Literal","value":"last-page"}},
               "emailApproval":{"typeName":"Boolean","expression":{"type":"Literal","value":"True"}},
               "emailApprovalTokenHours":{"typeName":"Int32","expression":{"type":"Literal","value":"24"}},
               "allowedOutcomes":{"typeName":"String[]","expression":{"type":"Object","value":"[\"Accept\",\"Reject\"]"}},
               "fieldAccess":null},
              {"type":"Elsa.Finish","id":"end"}],
             "connections":[
              {"source":{"activity":"task-1","port":"Accept"},"target":{"activity":"end","port":"In"}},
              {"source":{"activity":"task-1","port":"Reject"},"target":{"activity":"end","port":"In"}}]}
            """;
        await applications.SaveDraftAsync(App, Actor, DefinitionKind.Workflow, "graphical", graphical, 0);
        var saved = await applications.GetDraftAsync(App, new DefinitionKey(DefinitionKind.Workflow, "graphical"));
        Assert.NotNull(saved);
        using var normalized = JsonDocument.Parse(saved!.Content);
        var task = normalized.RootElement.GetProperty("activities")[0];
        Assert.Equal("Literal", task.GetProperty("allowedOutcomes").GetProperty("expression").GetProperty("type").GetString());
        Assert.False(task.TryGetProperty("fieldAccess", out _));
        var drafts = await applications.GetChangedDraftsAsync(App);
        var errors = await DefinitionValidator.ValidateAsync(App, drafts, Records(), applications);
        Assert.Empty(errors);
    }

    [Fact]
    public async Task Normalized_elsa_graph_still_refuses_an_unwired_reject_outcome()
    {
        await db.ResetDataAsync();
        await SeedReleaseAsync();
        var applications = Applications();
        const string graphical = """
            {"type":"Elsa.Flowchart","id":"flow","activities":[
              {"type":"EgxGenesis.Modules.Workflows.HumanTaskActivity","id":"task-1",
               "formKey":{"typeName":"String","expression":{"type":"Literal","value":"review"}},
               "assigneeId":{"typeName":"Guid","expression":{"type":"Literal","value":"17617617-0000-0000-0000-0000000000b0"}},
               "assignmentRule":{"typeName":"String","expression":{"type":"Literal","value":"user"}},
               "requireSignature":{"typeName":"Boolean","expression":{"type":"Literal","value":"True"}},
               "signatureField":{"typeName":"String","expression":{"type":"Literal","value":"document"}},
               "emailApproval":{"typeName":"Boolean","expression":{"type":"Literal","value":"True"}},
               "allowedOutcomes":{"typeName":"String[]","expression":{"type":"Object","value":"[\"Accept\",\"Reject\"]"}},
               "fieldAccess":null}],
             "connections":[{"source":{"activity":"task-1","port":"Accept"},"target":{"activity":"end","port":"In"}}]}
            """;
        await applications.SaveDraftAsync(App, Actor, DefinitionKind.Workflow, "graphical", graphical, 0);
        var drafts = await applications.GetChangedDraftsAsync(App);
        var errors = await DefinitionValidator.ValidateAsync(App, drafts, Records(), applications);
        Assert.Contains(errors, error => error.Message.Contains("Outcome \"Reject\" has no connection", StringComparison.Ordinal));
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
            VALUES ($1, 'signature-publish', 'Signature Publish', 1)
            ON CONFLICT (id) DO UPDATE SET active_release = 1
            """, App);
        await ExecuteAsync(admin,
            """
            INSERT INTO applications.definition_versions
                (application_id, kind, key, version, draft_revision, content, published_by)
            VALUES ($1, 'Form', 'review', 1, 0, $2::jsonb, $3)
            """, App,
            """{"title":"v1","entity":"Disclosure","components":[{"type":"textfield","key":"note","label":"Note"},{"type":"attachment","key":"document","label":"Document","input":true}]}""",
            Actor);
        await ExecuteAsync(admin,
            """
            INSERT INTO applications.releases (application_id, release_no, manifest, published_by)
            VALUES ($1, 1,
                    '{"schemaVersion":"2","definitions":[{"kind":"Form","key":"review","version":1}],"workflows":[]}'::jsonb,
                    $2)
            """, App, Actor);
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, string sql, params object[] args)
    {
        await using var cmd = new NpgsqlCommand(sql, connection);
        foreach (var arg in args) cmd.Parameters.AddWithValue(arg);
        await cmd.ExecuteNonQueryAsync();
    }

    private static string Workflow(string defect)
    {
        var outcomes = defect == "no-signing-outcome" ? new[] { "Reject", "Return" } : new[] { "Accept" };
        var inputs = new List<string>
        {
            Literal("taskName", "String", "Sign review"),
            Literal("formKey", "String", "review"),
            Literal("allowedOutcomes", "String[]", outcomes),
            Literal("assigneeId", "Guid", "17617617-0000-0000-0000-0000000000b0"),
            Literal("assignmentRule", "String", "user"),
            Literal("requireSignature", "Boolean", true),
        };
        switch (defect)
        {
            case "missing-field":
                break;
            case "unknown-field":
                inputs.Add(Literal("signatureField", "String", "absent"));
                break;
            case "not-attachment":
                inputs.Add(Literal("signatureField", "String", "note"));
                break;
            default:
                inputs.Add(Literal("signatureField", "String", "document"));
                break;
        }
        if (defect == "bad-method")
            inputs.Add(Literal("signatureMethods", "String[]", new[] { "scribble" }));
        if (defect == "bad-placement")
            inputs.Add(Literal("signaturePlacement", "String", "somewhere"));
        if (defect == "fixed-missing-xy")
        {
            inputs.Add(Literal("signaturePlacement", "String", "fixed"));
            inputs.Add(Literal("signaturePage", "Int32", 1));
        }
        if (defect == "hidden-field")
            inputs.Add("\"fieldAccess\":{\"typeName\":\"Dictionary`2\",\"expression\":{\"type\":\"Literal\",\"value\":{\"document\":\"hidden\"}}}");
        if (defect == "tap" || defect == "last-page" || defect == "fixed")
        {
            inputs.Add(Literal("signatureMethods", "String[]", new[] { "draw", "saved-image" }));
            inputs.Add(Literal("signaturePlacement", "String", defect));
            if (defect == "fixed")
            {
                inputs.Add(Literal("signaturePage", "Int32", 1));
                inputs.Add(Literal("signatureX", "Double", 0.8));
                inputs.Add(Literal("signatureY", "Double", 0.15));
            }
        }
        var connections = string.Join(",", outcomes.Select(port =>
            "{\"source\":{\"activity\":\"task-1\",\"port\":" + JsonSerializer.Serialize(port)
            + "},\"target\":{\"activity\":\"end\",\"port\":null}}"));
        return "{\"root\":{\"type\":\"Elsa.Flowchart\",\"activities\":[{\"type\":\"EgxGenesis.Modules.Workflows.HumanTaskActivity\",\"id\":\"task-1\","
            + string.Join(",", inputs) + "},{\"type\":\"Elsa.Finish\",\"id\":\"end\"}],\"connections\":["
            + connections + "]}}";
    }

    private static string Literal(string name, string typeName, object value) =>
        JsonSerializer.Serialize(name) + ":{\"typeName\":" + JsonSerializer.Serialize(typeName)
        + ",\"expression\":{\"type\":\"Literal\",\"value\":" + JsonSerializer.Serialize(value) + "}}";
}
