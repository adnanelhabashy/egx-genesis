using System.Net;
using System.Text.Json;
using EgxGenesis.Modules.Access;
using EgxGenesis.Modules.Applications;
using EgxGenesis.Modules.Records;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace EgxGenesis.Api.Tests.EmailApproval;

/// <summary>T9 Publish validation (ADR-0061): Email Approval requires a named Assignment
/// (never a role queue), the Signature Step for Approve, a Reject outcome and a token
/// lifetime between 1 and 72 hours; a valid step passes.</summary>
[Collection("Postgres")]
public sealed class EmailApprovalPublishTests(SharedTablesFixture db) : IClassFixture<SharedTablesFixture>
{
    private static readonly Guid App = Guid.Parse("15715715-0000-0000-0000-0000000000c9");
    private static readonly Guid Actor = Guid.Parse("15715715-0000-0000-0000-0000000000a1");

    [Theory]
    [InlineData("role-queue", "email_approval_named_assignee_required")]
    [InlineData("no-signature", "email_approval_signature_required")]
    [InlineData("no-reject", "email_approval_reject_required")]
    [InlineData("bad-hours", "email_approval_token_lifetime_invalid")]
    public async Task Publish_refuses_invalid_email_approval_step(string defect, string code)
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

    [Fact]
    public async Task Publish_accepts_a_valid_email_approval_step()
    {
        await db.ResetDataAsync();
        await SeedReleaseAsync();
        var applications = Applications();
        await applications.SaveDraftAsync(App, Actor, DefinitionKind.Workflow, "intake",
            Workflow("valid"), 0);
        var drafts = await applications.GetChangedDraftsAsync(App);
        var errors = await DefinitionValidator.ValidateAsync(App, drafts, Records(), applications);
        Assert.Empty(errors);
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
            VALUES ($1, 'email-approval-publish', 'Email Approval Publish', 1)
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
        var outcomes = defect == "no-reject" ? new[] { "Accept" } : new[] { "Accept", "Reject" };
        var inputs = new List<string>
        {
            Literal("taskName", "String", "Approve via email"),
            Literal("formKey", "String", "review"),
            Literal("allowedOutcomes", "String[]", outcomes),
            Literal("assignmentRule", "String", "user"),
            Literal("requireSignature", "Boolean", defect != "no-signature"),
            Literal("signatureField", "String", "document"),
            Literal("signatureMethods", "String[]", new[] { "draw", "saved-image" }),
            Literal("signaturePlacement", "String", "tap"),
            Literal("emailApproval", "Boolean", true),
        };
        if (defect == "role-queue")
        {
            inputs.Add(Literal("assignmentRole", "String", "clerk"));
            inputs.Add(Literal("assignmentRule", "String", "role"));
        }
        else
        {
            inputs.Add(Literal("assigneeId", "Guid", "15715715-0000-0000-0000-0000000000b1"));
        }
        inputs.Add(Literal("emailApprovalTokenHours", "Int32", defect == "bad-hours" ? 73 : 48));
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
