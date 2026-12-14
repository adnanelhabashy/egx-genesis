using System.Text.Json;
using EgxGenesis.Modules.Access;
using EgxGenesis.Modules.Applications;
using EgxGenesis.Modules.Records;
using EgxGenesis.Modules.Workflows;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace EgxGenesis.Api.Tests.Workflows;

/// <summary>#249: a Workflow reads one Business Record into tagged variables and writes its
/// own record through Records, under its published principal.</summary>
[Collection("Postgres")]
public sealed class WorkflowRecordActivityTests : IAsyncLifetime
{
    private readonly TwoHostElsaCluster cluster = new();

    public Task InitializeAsync() => cluster.StartAsync();
    public Task DisposeAsync() => cluster.DisposeAsync().AsTask();

    [Fact]
    public async Task Status_is_written_through_Records()
    {
        await cluster.GrantWorkflowPrincipalAsync(nameof(P249RecordUpdateWorkflow));
        var recordId = await cluster.SeedRecordAsync("Disclosure", """{"status":"pending","amount":5}""");

        var instance = (await cluster.HostA.RunAsync("start-record-update", recordId.ToString()))!;
        var status = await cluster.TerminalStatusAsync(instance);
        Assert.True(status == "Finished", $"status={status}\n{cluster.HostA.Diagnostics}");

        Assert.Equal("accepted", await cluster.RecordFieldAsync(recordId, "status"));
        Assert.Equal(1L, await cluster.AuditEventCountAsync(recordId, "record.updated"));
    }

    [Fact]
    public async Task Rule_reads_record_fields()
    {
        await cluster.GrantWorkflowPrincipalAsync(nameof(P249RuleWorkflow));
        var above = await cluster.SeedRecordAsync("Disclosure", """{"status":"pending","amount":500}""");
        var below = await cluster.SeedRecordAsync("Disclosure", """{"status":"pending","amount":5}""");

        var accepted = (await cluster.HostA.RunAsync("start-rule", above.ToString()))!;
        var rejected = (await cluster.HostA.RunAsync("start-rule", below.ToString()))!;
        await Eventually.WaitAsync(async () => await cluster.HostB.RunAsync("status", accepted) == "Finished"
            && await cluster.HostB.RunAsync("status", rejected) == "Finished",
            "both Rule Workflow Instances");

        Assert.Equal("accepted", await cluster.RecordFieldAsync(above, "status"));
        Assert.Equal("rejected", await cluster.RecordFieldAsync(below, "status"));
    }

    [Fact]
    public async Task Workflow_sets_status()
    {
        await cluster.GrantWorkflowPrincipalAsync(nameof(P249RuleWorkflow));
        var recordId = await cluster.SeedRecordAsync("Disclosure", """{"status":"pending","amount":500}""");

        var instance = (await cluster.HostA.RunAsync("start-rule", recordId.ToString()))!;
        await Eventually.WaitAsync(async () => await cluster.HostB.RunAsync("status", instance) == "Finished",
            "the status Workflow Instance");

        Assert.Equal("accepted", await cluster.RecordFieldAsync(recordId, "status"));
        Assert.Equal(2, await cluster.RecordRevisionAsync(recordId));
    }

    [Fact]
    public async Task Workflow_without_permission_faults()
    {
        // No principal is granted for this Definition, so Records denies the write.
        var recordId = await cluster.SeedRecordAsync("Disclosure", """{"status":"pending","amount":5}""");

        var instance = (await cluster.HostA.RunAsync("start-denied", recordId.ToString()))!;
        await Eventually.WaitAsync(async () => await cluster.HostB.RunAsync("status", instance) == "Faulted",
            "the denied Workflow Instance to fault");

        Assert.Equal("pending", await cluster.RecordFieldAsync(recordId, "status"));
        Assert.Equal(1, await cluster.RecordRevisionAsync(recordId));
        Assert.Equal(0L, await cluster.AuditEventCountAsync(recordId, "record.updated"));
    }

    [Fact]
    public async Task Replay_updates_once()
    {
        await cluster.GrantWorkflowPrincipalAsync(nameof(P249RecordUpdateWorkflow));
        var recordId = await cluster.SeedRecordAsync("Disclosure", """{"status":"pending","amount":5}""");

        var revisions = (await cluster.HostA.RunAsync("replay-record", recordId.ToString()))!;

        // The second write returns the stored outcome: the record moved once, audited once.
        Assert.Equal("2/2", revisions);
        Assert.Equal(2, await cluster.RecordRevisionAsync(recordId));
        Assert.Equal("accepted", await cluster.RecordFieldAsync(recordId, "status"));
        Assert.Equal(1L, await cluster.AuditEventCountAsync(recordId, "record.updated"));
    }

    [Fact]
    public async Task Partner_owner_preserved()
    {
        await cluster.GrantWorkflowPrincipalAsync(nameof(P249RecordUpdateWorkflow));
        var owner = Guid.NewGuid();
        var recordId = await cluster.SeedRecordAsync("Disclosure",
            """{"status":"pending","amount":5}""", owner);

        await cluster.HostA.RunAsync("write-record", recordId.ToString());

        Assert.Equal("accepted", await cluster.RecordFieldAsync(recordId, "status"));
        Assert.Equal(owner, await cluster.RecordPartnerOwnerAsync(recordId));
    }

    [Fact]
    public async Task Workflow_can_update_its_own_record()
    {
        await cluster.GrantWorkflowPrincipalAsync(nameof(P249OwnRecordWorkflow));
        await cluster.AddMembershipAsync(TwoHostElsaWorker.HumanTaskApplicationId,
            TwoHostElsaWorker.HumanTaskAssigneeId);
        var recordId = await cluster.SeedRecordAsync("Disclosure", """{"status":"pending","amount":5}""");

        // The instance owns the record while it runs: its own write lands.
        var owner = (await cluster.HostA.RunAsync("start-own-record", recordId.ToString()))!;
        await cluster.SeedWorkflowOwnerAsync(owner, recordId, "Running");
        var task = await cluster.PendingHumanTaskAsync(owner);
        await cluster.CompleteAsync(task.Id, task.Revision, HumanTaskOutcomes.Accept);
        await Eventually.WaitAsync(async () => await cluster.HostB.RunAsync("status", owner) == "Finished",
            "the owning Workflow Instance");
        Assert.Equal("accepted", await cluster.RecordFieldAsync(recordId, "status"));
        Assert.Equal(2, await cluster.RecordRevisionAsync(recordId));

        // Another instance of the same record is refused and writes nothing.
        var other = (await cluster.HostA.RunAsync("start-own-record", recordId.ToString()))!;
        var otherTask = await cluster.PendingHumanTaskAsync(other);
        await cluster.CompleteAsync(otherTask.Id, otherTask.Revision, HumanTaskOutcomes.Accept);
        await Eventually.WaitAsync(async () => await cluster.HostB.RunAsync("status", other) == "Faulted",
            "the second Workflow Instance to fault");
        Assert.Equal(2, await cluster.RecordRevisionAsync(recordId));
        Assert.Equal(1L, await cluster.AuditEventCountAsync(recordId, "record.updated"));

        // A record whose owning instance already finished is refused too.
        var finishedRecord = await cluster.SeedRecordAsync("Disclosure", """{"status":"pending","amount":5}""");
        var finished = (await cluster.HostA.RunAsync("start-own-record", finishedRecord.ToString()))!;
        await cluster.SeedWorkflowOwnerAsync(finished, finishedRecord, "Finished");
        var finishedTask = await cluster.PendingHumanTaskAsync(finished);
        await cluster.CompleteAsync(finishedTask.Id, finishedTask.Revision, HumanTaskOutcomes.Accept);
        await Eventually.WaitAsync(async () => await cluster.HostB.RunAsync("status", finished) == "Faulted",
            "the finished-instance Workflow Instance to fault");
        Assert.Equal("pending", await cluster.RecordFieldAsync(finishedRecord, "status"));
        Assert.Equal(1, await cluster.RecordRevisionAsync(finishedRecord));
    }
}

/// <summary>#249 Publish validation: a Record Activity names only fields that exist in the
/// Entity's Data Model Version.</summary>
[Collection("Postgres")]
public sealed class RecordActivityPublishTests(SharedTablesFixture db) : IClassFixture<SharedTablesFixture>
{
    private static readonly Guid App = Guid.Parse("24924924-0000-0000-0000-000000000001");
    private static readonly Guid Actor = Guid.Parse("24924924-0000-0000-0000-0000000000a0");

    [Fact]
    public async Task Unknown_field_fails_publish()
    {
        await db.ResetDataAsync();
        await SeedAsync();
        var applications = Provider().GetRequiredService<IApplications>();
        await applications.SaveDraftAsync(App, Actor, DefinitionKind.Workflow, "intake", Workflow(), 0);

        var drafts = await applications.GetChangedDraftsAsync(App);
        var errors = await DefinitionValidator.ValidateAsync(App, drafts,
            Provider().GetRequiredService<IRecords>(), applications);
        var error = Assert.Throws<DefinitionValidationException>(
            () => DefinitionValidator.ThrowIfInvalid(errors));

        Assert.Equal(DefinitionKind.Workflow, error.Kind);
        Assert.Contains(error.Errors, message => message.Contains(
            """Update Record "update": "unknownField" is not a field of Entity "Disclosure".""",
            StringComparison.Ordinal));
        Assert.Contains(error.Errors, message => message.Contains(
            """Get Record "get": "missing" is not a field of Entity "Disclosure".""",
            StringComparison.Ordinal));
    }

    private static ServiceProvider Provider()
    {
        var services = new ServiceCollection();
        services.AddAccessModule(_ => SharedTablesFixture.ConnectionStringFor("access"));
        services.AddRecordsModule(_ => SharedTablesFixture.ConnectionStringFor("records"));
        services.AddApplicationsModule(_ => SharedTablesFixture.ConnectionStringFor("applications"),
            _ => SharedTablesFixture.ConnectionStringFor("app"));
        return services.BuildServiceProvider();
    }

    private static string Workflow() =>
        """
        {"root":{"type":"Elsa.Flowchart","activities":[
          {"type":"EgxGenesis.Modules.Workflows.UpdateRecordActivity","id":"update",
           "entity":{"typeName":"String","expression":{"type":"Literal","value":"Disclosure"}},
           "data":{"typeName":"Dictionary","expression":{"type":"Literal","value":{
             "status":"{\"lit\":{\"t\":\"string\",\"v\":\"accepted\"}}",
             "unknownField":"{\"lit\":{\"t\":\"string\",\"v\":\"x\"}}"}}}},
          {"type":"EgxGenesis.Modules.Workflows.GetRecordActivity","id":"get",
           "entity":{"typeName":"String","expression":{"type":"Literal","value":"Disclosure"}},
           "fields":{"typeName":"String[]","expression":{"type":"Literal","value":["status","missing"]}}}]}}
        """;

    private static async Task SeedAsync()
    {
        await using var admin = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await admin.OpenAsync();
        await ExecuteAsync(admin, """
            INSERT INTO applications.applications (id, slug, name, active_release)
            VALUES ($1, 'record-activity-publish', 'Record Activity Publish', 1)
            ON CONFLICT (id) DO UPDATE SET active_release = 1
            """, App);
        await ExecuteAsync(admin, """
            INSERT INTO records.data_model_versions (application_id, entity, version, definition, published_by)
            VALUES ($1, 'Disclosure', 1, '{"fields":[{"name":"status","type":"string"}]}'::jsonb, $2)
            """, App, Actor);
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, string sql, params object[] args)
    {
        await using var cmd = new NpgsqlCommand(sql, connection);
        foreach (var arg in args) cmd.Parameters.AddWithValue(arg);
        await cmd.ExecuteNonQueryAsync();
    }
}
