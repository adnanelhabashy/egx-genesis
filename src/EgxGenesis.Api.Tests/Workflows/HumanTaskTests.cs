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
        await ApplicationScope.RunAsync(SharedTablesFixture.ConnectionStringFor("access"), AppB, null,
            conn => ExecuteAsync(conn,
                "DELETE FROM access.application_memberships WHERE application_id = $1 AND user_id = $2", AppB, Actor));

        var inbox = await Workflows().Inbox(Actor);

        var task = Assert.Single(inbox);
        Assert.Equal(new HumanTaskInfo(visible, AppA, "Review disclosure", 1), task);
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

        var completed = await Workflows().CompleteTask(AppA, id, Actor, 1, "Approve");

        Assert.Equal(TaskCompletionStatus.Completed, completed.Status);
        Assert.Equal(2, completed.Revision);
        Assert.Equal("Approve", completed.Outcome);
        Assert.Equal("Completed:2:Approve:Pending", await db.AdminQuerySingleAsync<string>(
            $"""
            SELECT task.state || ':' || task.revision || ':' || outbox.outcome || ':' || outbox.state
            FROM workflows.human_tasks task
            JOIN workflows.resume_outbox outbox ON outbox.human_task_id = task.id
            WHERE task.id = '{id}'
            """));

        var stale = await Workflows().CompleteTask(AppA, id, Actor, 1, "Return");
        Assert.Equal(TaskCompletionStatus.StaleRevision, stale.Status);

        var retry = await Workflows().CompleteTask(AppA, id, Actor, 2, "Return");
        Assert.Equal(TaskCompletionStatus.Completed, retry.Status);
        Assert.Equal("Approve", retry.Outcome);
        Assert.Equal(1, await db.AdminQuerySingleAsync<long>(
            $"SELECT count(*) FROM workflows.resume_outbox WHERE human_task_id = '{id}' AND outcome = 'Approve'"));
    }

    [Fact]
    public async Task Completion_denies_other_assignees_revoked_members_and_wrong_applications()
    {
        await db.ResetDataAsync();
        var id = Guid.NewGuid();
        await AddMemberAsync(AppA, Actor);
        await AddTaskAsync(AppA, id, Actor, "Review disclosure");

        Assert.Equal(TaskCompletionStatus.Denied,
            (await Workflows().CompleteTask(AppA, id, Guid.NewGuid(), 1, "Approve")).Status);
        Assert.Equal(TaskCompletionStatus.NotFound,
            (await Workflows().CompleteTask(AppB, id, Actor, 1, "Approve")).Status);

        await ApplicationScope.RunAsync(SharedTablesFixture.ConnectionStringFor("access"), AppA, null,
            conn => ExecuteAsync(conn,
                "DELETE FROM access.application_memberships WHERE application_id = $1 AND user_id = $2", AppA, Actor));
        Assert.Equal(TaskCompletionStatus.Denied,
            (await Workflows().CompleteTask(AppA, id, Actor, 1, "Approve")).Status);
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
                Workflows().CompleteTask(AppA, id, Actor, 1, "Approve"));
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

    private IWorkflows Workflows() => new ServiceCollection()
        .AddWorkflowsModule(_ => SharedTablesFixture.ConnectionStringFor("workflows"))
        .BuildServiceProvider().GetRequiredService<IWorkflows>();

    private async Task AddMemberAsync(Guid applicationId, Guid userId) =>
        await ApplicationScope.RunAsync(SharedTablesFixture.ConnectionStringFor("access"), applicationId, null,
            conn => ExecuteAsync(conn,
                "INSERT INTO access.application_memberships (application_id, user_id) VALUES ($1, $2)",
                applicationId, userId));

    private async Task AddTaskAsync(Guid applicationId, Guid id, Guid assigneeId, string name) =>
        await ExecuteAsync(applicationId,
            "INSERT INTO workflows.human_tasks (id, application_id, assignee_id, name) VALUES ($1, $2, $3, $4)",
            id, applicationId, assigneeId, name);

    private Task ExecuteAsync(Guid applicationId, string sql, params object[] args) =>
        ApplicationScope.RunAsync(SharedTablesFixture.ConnectionStringFor("workflows"), applicationId, null,
            conn => ExecuteAsync(conn, sql, args));

    private static async Task<int> ExecuteAsync(NpgsqlConnection conn, string sql, params object[] args)
    {
        await using var cmd = new NpgsqlCommand(sql, conn);
        foreach (var arg in args) cmd.Parameters.AddWithValue(arg);
        return await cmd.ExecuteNonQueryAsync();
    }
}
