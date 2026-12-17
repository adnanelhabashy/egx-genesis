using EgxGenesis.Modules.Access;
using EgxGenesis.Modules.Workflows;
using EgxGenesis.Persistence;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace EgxGenesis.Api.Tests.Workflows;

[Collection("Postgres")]
public sealed class HumanTaskTests(SharedTablesFixture db) : IClassFixture<SharedTablesFixture>
{
    private static readonly Guid AppA = Guid.Parse("66666666-0000-0000-0000-00000000000a");
    private static readonly Guid AppB = Guid.Parse("66666666-0000-0000-0000-00000000000b");
    private static readonly Guid Actor = Guid.Parse("66666666-0000-0000-0000-0000000000a0");
    private static readonly Guid Other = Guid.Parse("66666666-0000-0000-0000-0000000000a1");
    private static readonly Guid Admin = Guid.Parse("66666666-0000-0000-0000-0000000000a2");
    private static readonly string[] ExaminerGroups = ["egx-examiners"];

    [Fact]
    public async Task Inbox_returns_only_pending_tasks_for_a_member_assignee_without_engine_ids()
    {
        await db.ResetDataAsync();
        var visible = Guid.NewGuid();
        await AddMemberAsync(AppA, Actor);
        await AddMemberAsync(AppB, Actor);
        await AddTaskAsync(AppA, visible, Actor, "Review disclosure");
        await AddTaskAsync(AppB, Guid.NewGuid(), Actor, "Other application");
        await AddTaskAsync(AppA, Guid.NewGuid(), Guid.NewGuid(), "Someone else");
        var completed = Guid.NewGuid();
        await AddTaskAsync(AppA, completed, Actor, "Already done");
        await ExecuteAsync(AppA, "UPDATE workflows.human_tasks SET state = 'Completed' WHERE id = $1", completed);
        await ApplicationScope.RunAsync(SharedTablesFixture.ConnectionStringFor("access"), AppB, null, PartnerScope.Internal,
            conn => ExecuteAsync(conn,
                "DELETE FROM access.application_memberships WHERE application_id = $1 AND user_id = $2", AppB, Actor));

        var inbox = await Workflows().Inbox(Actor, []);

        var task = Assert.Single(inbox);
        Assert.Equal(new HumanTaskInfo(visible, AppA, "Review disclosure", 1, "Pending", "user", Actor, null, null, null), task);
        Assert.DoesNotContain(typeof(HumanTaskInfo).GetProperties(), property =>
            property.Name.Contains("Bookmark", StringComparison.OrdinalIgnoreCase)
            || property.Name.Contains("WorkflowInstance", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Completion_is_atomic_idempotent_and_revision_checked()
    {
        await db.ResetDataAsync();
        var id = Guid.NewGuid();
        await AddMemberAsync(AppA, Actor);
        await AddTaskAsync(AppA, id, Actor, "Review disclosure");

        var completed = await Workflows().CompleteTask(AppA, id, Actor, [], 1, "Accept");

        Assert.Equal(TaskCompletionStatus.Completed, completed.Status);
        Assert.Equal(2, completed.Revision);
        Assert.Equal("Accept", completed.Outcome);
        Assert.Equal("Completed:2:Accept:Pending", await db.AdminQuerySingleAsync<string>(
            $"""
            SELECT task.state || ':' || task.revision || ':' || outbox.outcome || ':' || outbox.state
            FROM workflows.human_tasks task
            JOIN workflows.resume_outbox outbox ON outbox.human_task_id = task.id
            WHERE task.id = '{id}'
            """));

        var stale = await Workflows().CompleteTask(AppA, id, Actor, [], 1, "Return");
        Assert.Equal(TaskCompletionStatus.StaleRevision, stale.Status);

        var retry = await Workflows().CompleteTask(AppA, id, Actor, [], 2, "Return");
        Assert.Equal(TaskCompletionStatus.Completed, retry.Status);
        Assert.Equal("Accept", retry.Outcome);
        Assert.Equal(1, await db.AdminQuerySingleAsync<long>(
            $"SELECT count(*) FROM workflows.resume_outbox WHERE human_task_id = '{id}' AND outcome = 'Accept'"));
    }

    [Fact]
    public async Task Completion_denies_other_assignees_revoked_members_and_wrong_applications()
    {
        await db.ResetDataAsync();
        var id = Guid.NewGuid();
        await AddMemberAsync(AppA, Actor);
        await AddTaskAsync(AppA, id, Actor, "Review disclosure");

        Assert.Equal(TaskCompletionStatus.Denied,
            (await Workflows().CompleteTask(AppA, id, Guid.NewGuid(), [], 1, "Accept")).Status);
        Assert.Equal(TaskCompletionStatus.NotFound,
            (await Workflows().CompleteTask(AppB, id, Actor, [], 1, "Accept")).Status);

        await ApplicationScope.RunAsync(SharedTablesFixture.ConnectionStringFor("access"), AppA, null, PartnerScope.Internal,
            conn => ExecuteAsync(conn,
                "DELETE FROM access.application_memberships WHERE application_id = $1 AND user_id = $2", AppA, Actor));
        Assert.Equal(TaskCompletionStatus.Denied,
            (await Workflows().CompleteTask(AppA, id, Actor, [], 1, "Accept")).Status);
        Assert.Equal("Pending:1", await db.AdminQuerySingleAsync<string>(
            $"SELECT state || ':' || revision FROM workflows.human_tasks WHERE id = '{id}'"));
        Assert.Equal(0L, await db.AdminQuerySingleAsync<long>("SELECT count(*) FROM workflows.resume_outbox"));
    }

    [Fact]
    public async Task Unknown_outcomes_are_refused_at_completion()
    {
        await db.ResetDataAsync();
        var id = Guid.NewGuid();
        await AddMemberAsync(AppA, Actor);
        await AddTaskAsync(AppA, id, Actor, "Review disclosure");

        var refused = await Workflows().CompleteTask(AppA, id, Actor, [], 1, "Approve");
        Assert.Equal(TaskCompletionStatus.OutcomeNotAllowed, refused.Status);

        Assert.Equal("Pending:1", await db.AdminQuerySingleAsync<string>(
            $"SELECT state || ':' || revision FROM workflows.human_tasks WHERE id = '{id}'"));
        Assert.Equal(0L, await db.AdminQuerySingleAsync<long>("SELECT count(*) FROM workflows.resume_outbox"));
    }

    [Fact]
    public async Task An_outbox_failure_rolls_back_the_task_completion()
    {
        await db.ResetDataAsync();
        var id = Guid.NewGuid();
        await AddMemberAsync(AppA, Actor);
        await AddTaskAsync(AppA, id, Actor, "Review disclosure");
        await using var admin = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await admin.OpenAsync();
        await using (var reject = new NpgsqlCommand(
            "ALTER TABLE workflows.resume_outbox ADD CONSTRAINT reject_resume_for_test CHECK (false)", admin))
            await reject.ExecuteNonQueryAsync();

        try
        {
            await Assert.ThrowsAsync<PostgresException>(() =>
                Workflows().CompleteTask(AppA, id, Actor, [], 1, "Accept"));
        }
        finally
        {
            await using var allow = new NpgsqlCommand(
                "ALTER TABLE workflows.resume_outbox DROP CONSTRAINT reject_resume_for_test", admin);
            await allow.ExecuteNonQueryAsync();
        }

        Assert.Equal("Pending:1", await db.AdminQuerySingleAsync<string>(
            $"SELECT state || ':' || revision FROM workflows.human_tasks WHERE id = '{id}'"));
    }

    [Fact]
    public async Task Assignment_is_stored_and_creation_is_idempotent_per_instance_and_activity()
    {
        await db.ResetDataAsync();
        var first = await OpenTask(AppA, Actor, null, "user", "Review disclosure",
            "instance-1", "activity-1", "execution-1");
        var replay = await OpenTask(AppA, Actor, null, "user", "Review disclosure",
            "instance-1", "activity-1", "execution-2");

        Assert.Equal(first, replay);
        Assert.Equal(1L, await db.AdminQuerySingleAsync<long>(
            $"SELECT count(*) FROM workflows.human_tasks WHERE workflow_instance_id = 'instance-1'"));
        Assert.Equal("execution-2", await db.AdminQuerySingleAsync<string>(
            $"SELECT activity_instance_id FROM workflows.human_tasks WHERE id = '{first}'"));
        Assert.Equal("user:Pending:1", await db.AdminQuerySingleAsync<string>(
            $"SELECT assignment_rule || ':' || state || ':' || revision FROM workflows.human_tasks WHERE id = '{first}'"));
        Assert.Equal(1L, await db.AdminQuerySingleAsync<long>(
            $"SELECT count(*) FROM workflows.human_task_events WHERE human_task_id = '{first}' AND event = 'created'"));

        var nextActivity = await OpenTask(AppA, Actor, null, "user", "Review disclosure",
            "instance-1", "activity-2", "execution-3");
        Assert.NotEqual(first, nextActivity);

        var queue = await OpenTask(AppA, null, "examiner", "role", "Approve disclosure",
            "instance-2", "activity-1", "execution-1");
        Assert.Equal("role:Queued", await db.AdminQuerySingleAsync<string>(
            $"SELECT assignment_rule || ':' || state FROM workflows.human_tasks WHERE id = '{queue}'"));
    }

    [Fact]
    public async Task Role_holders_race_for_a_queued_task_and_exactly_one_wins()
    {
        await db.ResetDataAsync();
        await AddMemberAsync(AppA, Actor);
        await AddMemberAsync(AppA, Other);
        await DefineRoleAsync(AppA, "examiner");
        await GrantRoleAsync(AppA, "examiner", "user", Actor.ToString());
        await GrantRoleAsync(AppA, "examiner", "group", ExaminerGroups[0]);
        var id = await OpenTask(AppA, null, "examiner", "role", "Review disclosure",
            "instance-race", "activity-1", "execution-1");

        var results = await Task.WhenAll(
            Workflows().ClaimTask(AppA, id, Actor, [], 1),
            Workflows().ClaimTask(AppA, id, Other, ExaminerGroups, 1));

        var winner = Assert.Single(results, result => result.Status == TaskActionStatus.Applied);
        Assert.Equal(2, winner.Revision);
        // #177: the loser read revision 1 and lost the queue state, so the Runtime can
        // refresh (409) instead of a 403 that hides the cause.
        var loser = Assert.Single(results, result => result.Status == TaskActionStatus.StaleRevision);
        Assert.Equal(2, loser.Revision);
        Assert.Equal(1L, await db.AdminQuerySingleAsync<long>(
            $"SELECT count(*) FROM workflows.human_task_events WHERE human_task_id = '{id}' AND event = 'claimed'"));
        Assert.Equal("Claimed:2", await db.AdminQuerySingleAsync<string>(
            $"SELECT state || ':' || revision FROM workflows.human_tasks WHERE id = '{id}'"));
    }

    [Fact]
    public async Task Claim_requires_the_application_role_and_membership()
    {
        await db.ResetDataAsync();
        await AddMemberAsync(AppA, Actor);
        await DefineRoleAsync(AppA, "examiner");
        await GrantRoleAsync(AppA, "examiner", "user", Other.ToString());
        var id = await OpenTask(AppA, null, "examiner", "role", "Review disclosure",
            "instance-1", "activity-1", "execution-1");

        // A member without the Application Role, and a role holder without Membership.
        Assert.Equal(TaskActionStatus.Denied,
            (await Workflows().ClaimTask(AppA, id, Actor, [], 1)).Status);
        Assert.Equal(TaskActionStatus.Denied,
            (await Workflows().ClaimTask(AppA, id, Other, [], 1)).Status);
        Assert.Equal("Queued:1", await db.AdminQuerySingleAsync<string>(
            $"SELECT state || ':' || revision FROM workflows.human_tasks WHERE id = '{id}'"));

        // A member of Application B, scoped to B, can neither see nor claim Application A's task.
        await AddMemberAsync(AppB, Actor);
        Assert.Equal(TaskActionStatus.NotFound,
            (await Workflows().ClaimTask(AppB, id, Actor, [], 1)).Status);
    }

    [Fact]
    public async Task A_member_of_A_cannot_see_a_queued_task_of_B()
    {
        await db.ResetDataAsync();
        await AddMemberAsync(AppA, Actor);
        await DefineRoleAsync(AppB, "examiner");
        await GrantRoleAsync(AppB, "examiner", "group", ExaminerGroups[0]);
        var other = await OpenTask(AppB, null, "examiner", "role", "Hidden",
            "instance-b", "activity-1", "execution-1");

        Assert.Empty(await Workflows().Inbox(Actor, ExaminerGroups));
        Assert.Equal(TaskActionStatus.NotFound,
            (await Workflows().ClaimTask(AppA, other, Actor, ExaminerGroups, 1)).Status);
    }

    [Fact]
    public async Task Only_the_claimer_completes_a_queued_task_and_return_and_reject_are_kept_in_history()
    {
        await db.ResetDataAsync();
        await AddMemberAsync(AppA, Actor);
        await AddMemberAsync(AppA, Other);
        await DefineRoleAsync(AppA, "examiner");
        await GrantRoleAsync(AppA, "examiner", "user", Actor.ToString());
        await GrantRoleAsync(AppA, "examiner", "user", Other.ToString());
        var id = await OpenTask(AppA, null, "examiner", "role", "Review disclosure",
            "instance-1", "activity-1", "execution-1");
        Assert.Equal(TaskActionStatus.Applied, (await Workflows().ClaimTask(AppA, id, Actor, [], 1)).Status);

        Assert.Equal(TaskCompletionStatus.Denied,
            (await Workflows().CompleteTask(AppA, id, Other, [], 2, "Accept")).Status);
        var returned = await Workflows().CompleteTask(AppA, id, Actor, [], 2, "Return");
        Assert.Equal(TaskCompletionStatus.Completed, returned.Status);
        Assert.Equal(3, returned.Revision);
        Assert.Equal("Return", await db.AdminQuerySingleAsync<string>(
            $"SELECT outcome FROM workflows.resume_outbox WHERE human_task_id = '{id}'"));
        Assert.Equal("returned", await db.AdminQuerySingleAsync<string>(
            $"SELECT event FROM workflows.human_task_events WHERE human_task_id = '{id}' AND event = 'returned'"));

        var second = await OpenTask(AppA, null, "examiner", "role", "Review again",
            "instance-2", "activity-1", "execution-1");
        await Workflows().ClaimTask(AppA, second, Actor, [], 1);
        Assert.Equal(TaskCompletionStatus.Completed,
            (await Workflows().CompleteTask(AppA, second, Actor, [], 2, "Reject")).Status);
        Assert.Equal("Reject", await db.AdminQuerySingleAsync<string>(
            $"SELECT outcome FROM workflows.resume_outbox WHERE human_task_id = '{second}'"));
        Assert.Equal("rejected", await db.AdminQuerySingleAsync<string>(
            $"SELECT event FROM workflows.human_task_events WHERE human_task_id = '{second}' AND event = 'rejected'"));
    }

    [Fact]
    public async Task Releasing_a_claim_returns_the_task_to_its_queue_and_is_kept_in_history()
    {
        await db.ResetDataAsync();
        await AddMemberAsync(AppA, Actor);
        await AddMemberAsync(AppA, Other);
        await DefineRoleAsync(AppA, "examiner");
        await GrantRoleAsync(AppA, "examiner", "user", Actor.ToString());
        await GrantRoleAsync(AppA, "examiner", "user", Other.ToString());
        var id = await OpenTask(AppA, null, "examiner", "role", "Review disclosure",
            "instance-1", "activity-1", "execution-1");
        await Workflows().ClaimTask(AppA, id, Actor, [], 1);

        Assert.Equal(TaskActionStatus.Denied, (await Workflows().ReleaseTask(AppA, id, Other, 2)).Status);
        var released = await Workflows().ReleaseTask(AppA, id, Actor, 2);
        Assert.Equal(TaskActionStatus.Applied, released.Status);
        Assert.Equal(3, released.Revision);
        Assert.Equal("Queued:3:", await db.AdminQuerySingleAsync<string>(
            $"SELECT state || ':' || revision || ':' || coalesce(claimed_by::text, '') FROM workflows.human_tasks WHERE id = '{id}'"));
        Assert.Equal("released", await db.AdminQuerySingleAsync<string>(
            $"SELECT event FROM workflows.human_task_events WHERE human_task_id = '{id}' AND event = 'released'"));

        Assert.Equal(TaskActionStatus.Applied, (await Workflows().ClaimTask(AppA, id, Other, [], 3)).Status);
    }

    [Fact]
    public async Task Reassignment_stores_the_new_target_keeps_the_old_one_and_validates_it()
    {
        await db.ResetDataAsync();
        await AddMemberAsync(AppA, Actor);
        await DefineRoleAsync(AppA, "examiner");
        var id = await OpenTask(AppA, Actor, null, "user", "Review disclosure",
            "instance-1", "activity-1", "execution-1");

        var reassigned = await Workflows().ReassignTask(AppA, id, Admin, null, "examiner", "role", 1);
        Assert.Equal(TaskActionStatus.Applied, reassigned.Status);
        Assert.Equal(2, reassigned.Revision);
        Assert.Equal("Queued:null:examiner:role", await db.AdminQuerySingleAsync<string>(
            $"SELECT state || ':' || coalesce(assignee_id::text, 'null') || ':' || assignment_role || ':' || assignment_rule FROM workflows.human_tasks WHERE id = '{id}'"));
        Assert.Equal("reassigned:user:role", await db.AdminQuerySingleAsync<string>(
            $"""
            SELECT event || ':' || from_rule || ':' || to_rule FROM workflows.human_task_events
            WHERE human_task_id = '{id}' AND event = 'reassigned'
            """));

        Assert.Equal(TaskActionStatus.Invalid,
            (await Workflows().ReassignTask(AppA, id, Admin, Guid.NewGuid(), null, "user", 2)).Status);
        Assert.Equal(TaskActionStatus.Invalid,
            (await Workflows().ReassignTask(AppA, id, Admin, null, "undefined-role", "role", 2)).Status);
        Assert.Equal(TaskActionStatus.StaleRevision,
            (await Workflows().ReassignTask(AppA, id, Admin, Actor, null, "user", 1)).Status);
    }

    [Fact]
    public async Task Human_task_history_is_append_only_for_the_runtime_role()
    {
        await db.ResetDataAsync();
        var id = await OpenTask(AppA, Actor, null, "user", "Review disclosure",
            "instance-1", "activity-1", "execution-1");

        var update = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(AppA,
            $"UPDATE workflows.human_task_events SET event = 'tampered' WHERE human_task_id = '{id}'"));
        Assert.Equal("42501", update.SqlState);
        var delete = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(AppA,
            $"DELETE FROM workflows.human_task_events WHERE human_task_id = '{id}'"));
        Assert.Equal("42501", delete.SqlState);
    }

    [Fact]
    public async Task Field_access_is_stored_on_the_task()
    {
        await db.ResetDataAsync();
        var taskId = await Workflows().OpenTask(AppA, Actor, null, "user", "Review disclosure",
            "instance-sfa", "activity-1", "execution-1", "review", 1, RecordId, ["Accept"],
            fieldAccess: new Dictionary<string, string>
            {
                ["amount"] = "read",
                ["note"] = "write",
                ["salary"] = "hidden",
            });

        var stored = await db.AdminQuerySingleAsync<string>(
            $"SELECT field_access::text FROM workflows.human_tasks WHERE id = '{taskId}'");
        using var doc = System.Text.Json.JsonDocument.Parse(stored);
        Assert.Equal("read", doc.RootElement.GetProperty("amount").GetString());
        Assert.Equal("write", doc.RootElement.GetProperty("note").GetString());
        Assert.Equal("hidden", doc.RootElement.GetProperty("salary").GetString());

        var plain = await OpenTask(AppA, Actor, null, "user", "Plain step", "instance-plain", "activity-1", "execution-1");
        Assert.Equal("{}", await db.AdminQuerySingleAsync<string>(
            $"SELECT field_access::text FROM workflows.human_tasks WHERE id = '{plain}'"));
    }

    [Fact]
    public async Task Pinned_task_keeps_its_field_access()
    {
        await db.ResetDataAsync();
        var first = await Workflows().OpenTask(AppA, Actor, null, "user", "Step one",
            "instance-pinned", "activity-1", "execution-1", "review", 1, RecordId, ["Accept"],
            fieldAccess: new Dictionary<string, string> { ["note"] = "read" });
        var next = await Workflows().OpenTask(AppA, Actor, null, "user", "Step two",
            "instance-pinned", "activity-2", "execution-1", "review", 2, RecordId, ["Accept"],
            fieldAccess: new Dictionary<string, string> { ["note"] = "write" });

        Assert.Equal("read", await db.AdminQuerySingleAsync<string>(
            $"SELECT field_access->>'note' FROM workflows.human_tasks WHERE id = '{first}'"));
        Assert.Equal("write", await db.AdminQuerySingleAsync<string>(
            $"SELECT field_access->>'note' FROM workflows.human_tasks WHERE id = '{next}'"));
    }

    private IWorkflows Workflows()
    {
        var services = new ServiceCollection();
        services.AddAccessModule(_ => SharedTablesFixture.ConnectionStringFor("access"));
        services.AddWorkflowsModule(_ => SharedTablesFixture.ConnectionStringFor("workflows"));
        return services.BuildServiceProvider().GetRequiredService<IWorkflows>();
    }

    // #176: every task names its Form Version, its record and its outcomes.
    private static readonly Guid RecordId = Guid.Parse("17617617-0000-0000-0000-0000000000a0");

    private Task<Guid> OpenTask(Guid applicationId, Guid? assigneeId, string? assignmentRole,
        string assignmentRule, string name, string workflowInstanceId, string activityId,
        string activityInstanceId, IReadOnlyCollection<string>? distinctFromActivityIds = null,
        string? escalationRole = null) =>
        Workflows().OpenTask(applicationId, assigneeId, assignmentRole, assignmentRule, name,
            workflowInstanceId, activityId, activityInstanceId, "review", 1, RecordId,
            [HumanTaskOutcomes.Accept, HumanTaskOutcomes.Return, HumanTaskOutcomes.Reject],
            distinctFromActivityIds: distinctFromActivityIds, escalationRole: escalationRole);

    private async Task AddMemberAsync(Guid applicationId, Guid userId) =>
        await ApplicationScope.RunAsync(SharedTablesFixture.ConnectionStringFor("access"), applicationId, null, PartnerScope.Internal,
            conn => ExecuteAsync(conn,
                "INSERT INTO access.application_memberships (application_id, user_id) VALUES ($1, $2)",
                applicationId, userId));

    private Task DefineRoleAsync(Guid applicationId, string role) => ExecuteAccessAsync(applicationId,
        "INSERT INTO access.application_roles (application_id, role_name) VALUES ($1, $2)",
        applicationId, role);

    private Task GrantRoleAsync(Guid applicationId, string role, string granteeType, string grantee) =>
        ExecuteAccessAsync(applicationId,
            """
            INSERT INTO access.role_grants (application_id, role_name, grantee_type, grantee)
            VALUES ($1, $2, $3, $4)
            """, applicationId, role, granteeType, grantee);

    private async Task AddTaskAsync(Guid applicationId, Guid id, Guid assigneeId, string name) =>
        await ExecuteAsync(applicationId,
            """
            INSERT INTO workflows.human_tasks
                (id, application_id, assignee_id, name, workflow_instance_id, activity_id, allowed_outcomes)
            VALUES ($1, $2, $3, $4, $5, 'activity-1', '{Accept,Return,Reject}')
            """, id, applicationId, assigneeId, name, $"instance-{id:N}");

    private Task ExecuteAsync(Guid applicationId, string sql, params object[] args) =>
        ApplicationScope.RunAsync(SharedTablesFixture.ConnectionStringFor("workflows"), applicationId, null, PartnerScope.Internal,
            conn => ExecuteAsync(conn, sql, args));

    private Task ExecuteAccessAsync(Guid applicationId, string sql, params object[] args) =>
        ApplicationScope.RunAsync(SharedTablesFixture.ConnectionStringFor("access"), applicationId, null, PartnerScope.Internal,
            conn => ExecuteAsync(conn, sql, args));

    private static async Task<int> ExecuteAsync(NpgsqlConnection conn, string sql, params object[] args)
    {
        await using var cmd = new NpgsqlCommand(sql, conn);
        foreach (var arg in args) cmd.Parameters.AddWithValue(arg);
        return await cmd.ExecuteNonQueryAsync();
    }
}
