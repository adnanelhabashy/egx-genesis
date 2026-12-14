using EgxGenesis.Modules.Access;
using EgxGenesis.Modules.Applications;
using EgxGenesis.Modules.Audit;
using EgxGenesis.Modules.Records;
using EgxGenesis.Modules.Workflows;
using EgxGenesis.Persistence;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace EgxGenesis.Api.Tests;

/// <summary>
/// Issue #74 (ADR-0006, ADR-0054): the Admin lists running instances by Release and step,
/// cancels and restarts them in bulk with a reason, and the audit carries each action.
/// Cancelling a finished instance does not stop the batch; a retried restart starts nothing
/// twice; a running instance keeps the Release it pinned.
/// </summary>
[Collection("Postgres")]
public sealed class InstanceAdminTests(SharedTablesFixture db) : IClassFixture<SharedTablesFixture>
{
    private static readonly Guid AppA = Guid.Parse("74747474-0000-0000-0000-00000000000a");
    private static readonly Guid AppB = Guid.Parse("74747474-0000-0000-0000-00000000000b");
    private static readonly Guid Admin = Guid.Parse("74747474-0000-0000-0000-0000000000a0");
    private static readonly Guid Other = Guid.Parse("74747474-0000-0000-0000-0000000000a1");

    [Fact]
    public async Task List_filters_by_release_and_step()
    {
        await db.ResetDataAsync();
        await SeedInstancesAsync((AppA, 5, "review"), (AppA, 5, "approve"), (AppA, 5, "review"),
            (AppA, 6, "review"), (AppA, 6, "approve"));
        await SeedInstanceAsync(AppA, "finished", 5, "approve", "Finished");

        var byRelease = await Workflows().ListInstancesAsync(AppA, 5, null, null, 50, 0);
        var byStep = await Workflows().ListInstancesAsync(AppA, 5, "review", null, 50, 0);
        var byState = await Workflows().ListInstancesAsync(AppA, 5, null, "Finished", 50, 0);

        Assert.Equal(4, byRelease.Count);
        Assert.Equal(2, byStep.Count);
        Assert.Equal("finished", Assert.Single(byState).InstanceId);
        Assert.All(byRelease, row => Assert.Equal(5, row.ReleaseNo));
    }

    [Fact]
    public async Task Cancel_batch_outcomes()
    {
        await db.ResetDataAsync();
        await SeedInstanceAsync(AppA, "running", 5, "review", "Running");
        await SeedInstanceAsync(AppA, "finished", 5, "approve", "Finished");
        await SeedInstanceAsync(AppB, "foreign", 5, "review", "Running");

        var results = await Workflows().CancelInstancesAsync(AppA, Admin,
            ["running", "finished", "foreign", "missing"], "Release 5 defect");

        Assert.Equal(new[]
        {
            ("running", InstanceActionOutcome.Cancelled),
            ("finished", InstanceActionOutcome.AlreadyFinished),
            ("foreign", InstanceActionOutcome.NotFound),
            ("missing", InstanceActionOutcome.NotFound),
        }, results.Select(result => (result.InstanceId, result.Outcome)));

        // Only the running instance of this Application gets a request for the worker.
        var requested = await db.AdminQueryAsync(
            "SELECT application_id, instance_id, requested_by, reason, state FROM workflows.instance_cancel_requests",
            reader => (ApplicationId: reader.GetGuid(0), InstanceId: reader.GetString(1),
                RequestedBy: reader.GetGuid(2), Reason: reader.GetString(3), State: reader.GetString(4)));
        var request = Assert.Single(requested);
        Assert.Equal(AppA, request.ApplicationId);
        Assert.Equal("running", request.InstanceId);
        Assert.Equal(Admin, request.RequestedBy);
        Assert.Equal("Release 5 defect", request.Reason);
        Assert.Equal("Pending", request.State);

        // A restarted instance can be cancelled again: the finished request goes back to
        // Pending with the new reason (#74).
        await db.AdminExecuteAsync(
            "UPDATE workflows.instance_cancel_requests SET state = 'Done' WHERE instance_id = 'running'");
        await db.AdminExecuteAsync(
            "UPDATE workflows.workflow_instances SET state = 'Running' WHERE instance_id = 'running'");
        await Workflows().CancelInstancesAsync(AppA, Admin, ["running"], "Second defect");
        Assert.Equal("Pending:Second defect", await db.AdminQuerySingleAsync<string>(
            "SELECT state || ':' || reason FROM workflows.instance_cancel_requests WHERE instance_id = 'running'"));
    }

    [Fact]
    public async Task Cancel_audits()
    {
        await db.ResetDataAsync();
        var instanceId = Guid.NewGuid().ToString("N");
        await SeedInstanceAsync(AppA, instanceId, 5, "review", "Running");

        await Workflows().CancelInstancesAsync(AppA, Admin, [instanceId, "missing"], "Release 5 defect");

        var audit = await db.AdminQueryAsync(
            $"""
            SELECT actor, details->>'instanceId' FROM audit.audit_records
            WHERE event_type = 'workflow.instance.cancelled' AND details->>'instanceId' = '{instanceId}'
            """,
            reader => (Actor: reader.GetString(0), InstanceId: reader.GetString(1)));
        var row = Assert.Single(audit);
        Assert.Equal(Admin.ToString(), row.Actor);
        Assert.Equal(instanceId, row.InstanceId);
    }

    [Fact]
    public async Task Restart_creates_once()
    {
        await db.ResetDataAsync();
        await SeedApplicationAsync(AppA, "restarts", activeRelease: 3);
        await SeedRestartSourceAsync(AppA, "source-1", releaseNo: 1, recordId: Guid.NewGuid());
        await SeedRestartSourceAsync(AppA, "source-2", releaseNo: 1, recordId: Guid.NewGuid());

        // The retried request returns the same start ids and writes no second start.
        var first = await Workflows().RestartInstancesAsync(AppA, Admin, ["source-1", "source-2"],
            "Rerun after fix", "ops-2026-12-11-01");
        var retry = await Workflows().RestartInstancesAsync(AppA, Admin, ["source-1", "source-2"],
            "Rerun after fix", "ops-2026-12-11-01");

        Assert.All(first, result => Assert.Equal(InstanceActionOutcome.Started, result.Outcome));
        Assert.Equal(2, first.Select(result => result.StartId).Distinct().Count());
        Assert.All(first, result => Assert.NotEqual(Guid.Empty, result.StartId!.Value));
        Assert.Equal(first.Select(result => result.StartId), retry.Select(result => result.StartId));
        Assert.Equal(2, await db.AdminQuerySingleAsync<long>(
            "SELECT count(*) FROM workflows.instance_restarts"));
        Assert.Equal(2, await db.AdminQuerySingleAsync<long>(
            "SELECT count(*) FROM workflows.workflow_starts WHERE state = 'Reserved' AND release_no = 3"));
        // An id from another Application is not restartable.
        var foreign = await Workflows().RestartInstancesAsync(AppB, Admin, ["source-1"],
            "Rerun after fix", "ops-2026-12-11-01");
        Assert.Equal(InstanceActionOutcome.NotFound, Assert.Single(foreign).Outcome);
    }

    [Fact]
    public async Task Restart_audits()
    {
        await db.ResetDataAsync();
        await SeedApplicationAsync(AppA, "restarts", activeRelease: 1);
        var source = Guid.NewGuid().ToString("N");
        await SeedRestartSourceAsync(AppA, source, releaseNo: 1, recordId: Guid.NewGuid());

        var started = Assert.Single(await Workflows().RestartInstancesAsync(AppA, Admin, [source],
            "Rerun after fix", "ops-audit"));

        var audit = await db.AdminQueryAsync(
            $"""
            SELECT actor, details->>'startId' FROM audit.audit_records
            WHERE event_type = 'workflow.instance.restarted' AND details->>'instanceId' = '{source}'
            """,
            reader => (Actor: reader.GetString(0), StartId: reader.GetString(1)));
        var row = Assert.Single(audit);
        Assert.Equal(Admin.ToString(), row.Actor);
        Assert.Equal(started.StartId.ToString(), row.StartId);
    }

    [Fact]
    public async Task Instance_step_is_recorded()
    {
        await db.ResetDataAsync();
        await SeedInstanceAsync(AppA, "instance-1", 5, null, "Running");

        await Workflows().MarkInstanceAsync(AppA, "instance-1", currentStep: "review");

        Assert.Equal("review", await db.AdminQuerySingleAsync<string>(
            $"SELECT current_step FROM workflows.workflow_instances WHERE instance_id = 'instance-1' AND application_id = '{AppA}'"));
    }

    [Fact]
    public async Task Running_instance_keeps_pinned_version()
    {
        await db.ResetDataAsync();
        await SeedApplicationAsync(AppA, "pinned", activeRelease: 1);
        await SeedFormVersionsAsync(AppA, first: """{"title":"v1"}""", second: """{"title":"v2"}""");
        await SeedInstanceAsync(AppA, "running", 1, "review", "Running");

        // A new Release publishes Form Version 2 and becomes active (#210).
        await db.AdminExecuteAsync($$"""
            INSERT INTO applications.releases (application_id, release_no, manifest, published_by)
            VALUES ('{{AppA}}', 2,
                '{"schemaVersion":"2","definitions":[{"kind":"Form","key":"main","version":2}],"workflows":[]}',
                '{{Admin}}')
            """);
        await db.AdminExecuteAsync(
            $"UPDATE applications.applications SET active_release = 2 WHERE id = '{AppA}'");

        var applications = Applications();
        Assert.Equal(2, (await applications.GetActiveDefinitionAsync(AppA, DefinitionKind.Form, "main"))!.Version);
        // The running instance still names Release 1, whose Version 1 is unchanged.
        Assert.Equal(1, await db.AdminQuerySingleAsync<int>(
            $"SELECT release_no FROM workflows.workflow_instances WHERE instance_id = 'running'"));
        var pinned = await applications.GetReleaseDefinitionAsync(AppA, 1, DefinitionKind.Form, "main");
        Assert.Equal(1, pinned!.Version);
        Assert.Contains("v1", pinned.Content);
    }

    [Fact]
    public async Task Pinned_version_after_rollback()
    {
        await db.ResetDataAsync();
        await SeedApplicationAsync(AppA, "rollback", activeRelease: 2);
        await SeedFormVersionsAsync(AppA, first: """{"title":"v1"}""", second: """{"title":"v2"}""");
        await SeedReleaseAsync(AppA, 2);
        await SeedInstanceAsync(AppA, "running", 1, "review", "Running");

        Assert.True(await Applications().RollbackAsync(AppA, 1));

        // Version 1 is still the row the earlier Release pins, though Version 2 is the newest.
        var pinned = await Applications().GetReleaseDefinitionAsync(AppA, 1, DefinitionKind.Form, "main");
        Assert.Equal(1, pinned!.Version);
        Assert.Contains("v1", pinned.Content);
        Assert.Equal(2, await db.AdminQuerySingleAsync<long>(
            "SELECT count(*) FROM applications.definition_versions WHERE kind = 'Form' AND key = 'main'"));
    }

    [Fact]
    public async Task Cancel_worker_cascades_and_closes_the_request()
    {
        await db.ResetDataAsync();
        var instanceId = Guid.NewGuid().ToString("N");
        var taskId = Guid.NewGuid();
        await SeedInstanceAsync(AppA, instanceId, 5, "review", "Running");
        await ExecuteAsync(AppA,
            """
            INSERT INTO workflows.human_tasks
                (id, application_id, assignee_id, name, workflow_instance_id, activity_id, allowed_outcomes)
            VALUES ($1, $2, $3, 'Review the disclosure', $4, 'activity-1', '{Accept,Return}')
            """, taskId, AppA, Other, instanceId);
        await ExecuteAsync(AppA,
            "INSERT INTO workflows.resume_outbox (application_id, human_task_id, outcome) VALUES ($1, $2, 'Accept')",
            AppA, taskId);
        await Workflows().CancelInstancesAsync(AppA, Admin, [instanceId], "Release 5 defect");

        // No Elsa engine here: the processor still closes the instance, its open tasks and
        // the request in PostgreSQL, which is the database-authoritative half of ADR-0054.
        await WorkflowServices().GetRequiredService<IWorkflowCancelProcessor>().ReconcileAsync();

        var instance = await db.AdminQueryAsync(
            $"SELECT state, cancelled_by FROM workflows.workflow_instances WHERE instance_id = '{instanceId}'",
            reader => (State: reader.GetString(0), CancelledBy: reader.GetFieldValue<Guid>(1)));
        Assert.Equal("Cancelled", Assert.Single(instance).State);
        Assert.Equal(Admin, instance[0].CancelledBy);
        Assert.Equal("Cancelled", await db.AdminQuerySingleAsync<string>(
            $"SELECT state FROM workflows.human_tasks WHERE id = '{taskId}'"));
        Assert.Equal(1L, await db.AdminQuerySingleAsync<long>(
            $"SELECT count(*) FROM workflows.human_task_events WHERE human_task_id = '{taskId}' AND event = 'cancelled'"));
        Assert.Equal("Done", await db.AdminQuerySingleAsync<string>(
            $"SELECT state FROM workflows.instance_cancel_requests WHERE instance_id = '{instanceId}'"));
        Assert.Equal("Delivered", await db.AdminQuerySingleAsync<string>(
            $"SELECT state FROM workflows.resume_outbox WHERE human_task_id = '{taskId}'"));
    }

    private IServiceProvider WorkflowServices()
    {
        var services = new ServiceCollection();
        services.AddAccessModule(_ => SharedTablesFixture.ConnectionStringFor("access"));
        services.AddRecordsModule(_ => SharedTablesFixture.ConnectionStringFor("records"));
        services.AddApplicationsModule(_ => SharedTablesFixture.ConnectionStringFor("applications"),
            _ => SharedTablesFixture.ConnectionStringFor("app"));
        services.AddAuditModule(_ => SharedTablesFixture.ConnectionStringFor("audit"));
        services.AddWorkflowsModule(_ => SharedTablesFixture.ConnectionStringFor("workflows"));
        services.AddLogging();
        return services.BuildServiceProvider();
    }

    private IWorkflows Workflows() => WorkflowServices().GetRequiredService<IWorkflows>();

    private IApplications Applications()
    {
        var services = new ServiceCollection();
        services.AddAccessModule(_ => SharedTablesFixture.ConnectionStringFor("access"));
        services.AddRecordsModule(_ => SharedTablesFixture.ConnectionStringFor("records"));
        services.AddApplicationsModule(_ => SharedTablesFixture.ConnectionStringFor("applications"),
            _ => SharedTablesFixture.ConnectionStringFor("app"));
        return services.BuildServiceProvider().GetRequiredService<IApplications>();
    }

    private async Task SeedInstancesAsync(params (Guid ApplicationId, int ReleaseNo, string Step)[] rows)
    {
        foreach (var (applicationId, releaseNo, step) in rows)
            await SeedInstanceAsync(applicationId, Guid.NewGuid().ToString("N"), releaseNo, step, "Running");
    }

    private Task SeedInstanceAsync(Guid applicationId, string instanceId, int releaseNo, string? step,
        string state) => ExecuteAsync(applicationId,
        """
        INSERT INTO workflows.workflow_instances
            (application_id, instance_id, definition_key, release_no, started_by, state, record_id, current_step)
        VALUES ($1, $2, 'flow', $3, $4, $5, $6, $7::text)
        """, applicationId, instanceId, releaseNo, Other.ToString(), state, Guid.NewGuid(),
        step is null ? DBNull.Value : step);

    private async Task SeedRestartSourceAsync(Guid applicationId, string instanceId, int releaseNo,
        Guid recordId)
    {
        await SeedInstanceAsync(applicationId, instanceId, releaseNo, "review", "Finished");
        await ExecuteAsync(applicationId,
            """
            INSERT INTO workflows.workflow_starts
                (application_id, requester_id, start_id, entry_point, record_id, release_no, state, instance_id)
            VALUES ($1, $2, $3, 'disclosure', $4, $5, 'Started', $6)
            """, applicationId, Other, Guid.NewGuid(), recordId, releaseNo, instanceId);
    }

    private Task SeedApplicationAsync(Guid applicationId, string slug, int activeRelease) =>
        db.AdminExecuteAsync($"""
            INSERT INTO applications.applications (id, slug, name, active_release, activation_seq)
            VALUES ('{applicationId}', '{slug}', '{slug}', {activeRelease}, 0)
            ON CONFLICT (id) DO UPDATE SET active_release = EXCLUDED.active_release
            """);

    private async Task SeedFormVersionsAsync(Guid applicationId, string first, string second)
    {
        await db.AdminExecuteAsync($"""
            INSERT INTO applications.definition_versions
                (application_id, kind, key, version, content, published_by)
            VALUES ('{applicationId}', 'Form', 'main', 1, '{first}', '{Admin}'),
                   ('{applicationId}', 'Form', 'main', 2, '{second}', '{Admin}')
            ON CONFLICT DO NOTHING
            """);
        await SeedReleaseAsync(applicationId, 1);
    }

    private Task SeedReleaseAsync(Guid applicationId, int releaseNo) =>
        db.AdminExecuteAsync($$"""
            INSERT INTO applications.releases (application_id, release_no, manifest, published_by)
            VALUES ('{{applicationId}}', {{releaseNo}},
                '{"schemaVersion":"2","definitions":[{"kind":"Form","key":"main","version":{{releaseNo}}}],"workflows":[]}',
                '{{Admin}}')
            ON CONFLICT DO NOTHING
            """);

    private Task ExecuteAsync(Guid applicationId, string sql, params object[] args) =>
        ApplicationScope.RunAsync(SharedTablesFixture.ConnectionStringFor("workflows"), applicationId,
            null, PartnerScope.Internal, async conn =>
            {
                await using var cmd = new NpgsqlCommand(sql, conn);
                foreach (var arg in args) cmd.Parameters.AddWithValue(arg);
                return await cmd.ExecuteNonQueryAsync();
            });
}
