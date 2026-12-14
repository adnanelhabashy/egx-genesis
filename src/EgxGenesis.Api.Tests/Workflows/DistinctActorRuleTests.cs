using EgxGenesis.Modules.Access;
using EgxGenesis.Modules.Workflows;
using EgxGenesis.Persistence;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace EgxGenesis.Api.Tests.Workflows;

// The Distinct-Actor Rule (ADR-0049, issue #68): a Human Task step may exclude the people
// who acted on named earlier steps of the same Workflow Instance. The rule is resolved and
// snapshotted at creation; the Task Queue hides the task from an excluded actor, claim and
// completion refuse and record the attempt, and a rule that strands the task escalates it
// to its configured Application Role so it can be reassigned.
[Collection("Postgres")]
public sealed class DistinctActorRuleTests(SharedTablesFixture db) : IClassFixture<SharedTablesFixture>
{
    private static readonly Guid App = Guid.Parse("68686868-0000-0000-0000-000000000001");
    private static readonly Guid ExaminerL1 = Guid.Parse("68686868-0000-0000-0000-0000000000a1");
    private static readonly Guid ExaminerL2 = Guid.Parse("68686868-0000-0000-0000-0000000000a2");
    private static readonly Guid Manager = Guid.Parse("68686868-0000-0000-0000-0000000000a3");
    private const string L1 = "examiner-l1";
    private const string L2 = "examiner-l2";
    private const string Compliance = "compliance";

    [Fact]
    public async Task A_role_holder_excluded_from_an_earlier_step_is_hidden_and_cannot_claim()
    {
        await db.ResetDataAsync();
        await AddMemberAsync(ExaminerL1);
        await AddMemberAsync(ExaminerL2);
        await DefineRoleAsync("examiner-l1");
        await GrantRoleAsync("examiner-l1", "user", ExaminerL1);
        await DefineRoleAsync(L2);
        await GrantRoleAsync(L2, "user", ExaminerL1);
        await GrantRoleAsync(L2, "user", ExaminerL2);
        await DefineRoleAsync(Compliance);
        await GrantRoleAsync(Compliance, "user", Manager);

        var l1 = await OpenAsync(null, "examiner-l1", "role", L1, "instance-1", "exec-1");
        await ClaimAsync(l1, ExaminerL1, 1);
        await CompleteAsync(l1, ExaminerL1, [], 2, HumanTaskOutcomes.Accept);

        var l2 = await OpenAsync(null, L2, "role", L2, "instance-1", "exec-2",
            [L1], Compliance);

        // Another holder of Examiner L2 is eligible, so the task stays in the queue.
        Assert.Equal("Queued", await StateAsync(l2));
        Assert.DoesNotContain(await Workflows().Inbox(ExaminerL1, []), task => task.Id == l2);
        Assert.Contains(await Workflows().Inbox(ExaminerL2, []), task => task.Id == l2);

        var refused = await Workflows().ClaimTask(App, l2, ExaminerL1, [], 1);
        Assert.Equal(TaskActionStatus.Excluded, refused.Status);
        Assert.Equal("Queued:1", await db.AdminQuerySingleAsync<string>(
            $"SELECT state || ':' || revision FROM workflows.human_tasks WHERE id = '{l2}'"));
        Assert.Equal(1L, await db.AdminQuerySingleAsync<long>(
            $"""
             SELECT count(*) FROM workflows.human_task_events
             WHERE human_task_id = '{l2}' AND event = 'refused' AND actor_id = '{ExaminerL1}'
             """));

        Assert.Equal(TaskActionStatus.Applied,
            (await Workflows().ClaimTask(App, l2, ExaminerL2, [], 1)).Status);
        Assert.Equal(TaskCompletionStatus.Completed,
            (await Workflows().CompleteTask(App, l2, ExaminerL2, [], 2, HumanTaskOutcomes.Accept)).Status);
    }

    [Fact]
    public async Task A_named_assignee_excluded_from_an_earlier_step_cannot_complete_and_the_attempt_is_kept()
    {
        await db.ResetDataAsync();
        await AddMemberAsync(ExaminerL1);
        await AddMemberAsync(Manager);
        await DefineRoleAsync(Compliance);
        await GrantRoleAsync(Compliance, "user", Manager);

        var l1 = await OpenAsync(ExaminerL1, null, "user", L1, "instance-2", "exec-1");
        await CompleteAsync(l1, ExaminerL1, [], 1, HumanTaskOutcomes.Accept);
        var l2 = await OpenAsync(ExaminerL1, null, "user", L2, "instance-2", "exec-2",
            [L1], Compliance);

        // The only named assignee is excluded, so nobody can act: it escalates instead.
        Assert.Equal("Escalated:1:" + Compliance, await db.AdminQuerySingleAsync<string>(
            $"SELECT state || ':' || revision || ':' || escalation_role FROM workflows.human_tasks WHERE id = '{l2}'"));
        Assert.DoesNotContain(await Workflows().Inbox(ExaminerL1, []), task => task.Id == l2);
        Assert.Contains(await Workflows().Inbox(Manager, []), task => task.Id == l2 && task.State == "Escalated");

        var refused = await Workflows().CompleteTask(App, l2, ExaminerL1, [], 1, HumanTaskOutcomes.Accept);
        Assert.Equal(TaskCompletionStatus.Excluded, refused.Status);
        Assert.Equal("Escalated", await StateAsync(l2));
        Assert.Equal(1L, await db.AdminQuerySingleAsync<long>(
            $"""
             SELECT count(*) FROM workflows.human_task_events
             WHERE human_task_id = '{l2}' AND event = 'refused' AND actor_id = '{ExaminerL1}'
             """));
        Assert.Equal(0L, await db.AdminQuerySingleAsync<long>(
            $"SELECT count(*) FROM workflows.resume_outbox WHERE human_task_id = '{l2}'"));
    }

    [Fact]
    public async Task When_the_rule_leaves_nobody_eligible_the_task_escalates_and_its_role_reassigns_it()
    {
        await db.ResetDataAsync();
        await AddMemberAsync(ExaminerL1);
        await AddMemberAsync(ExaminerL2);
        await AddMemberAsync(Manager);
        await DefineRoleAsync("examiner-l1");
        await GrantRoleAsync("examiner-l1", "user", ExaminerL1);
        await DefineRoleAsync(L2);
        await GrantRoleAsync(L2, "user", ExaminerL1);
        await DefineRoleAsync(Compliance);
        await GrantRoleAsync(Compliance, "user", Manager);

        var l1 = await OpenAsync(null, "examiner-l1", "role", L1, "instance-3", "exec-1");
        await ClaimAsync(l1, ExaminerL1, 1);
        await CompleteAsync(l1, ExaminerL1, [], 2, HumanTaskOutcomes.Accept);
        var l2 = await OpenAsync(null, L2, "role", L2, "instance-3", "exec-2", [L1], Compliance);

        // The rule strands the task: no state the queue hides in silence.
        Assert.Equal("Escalated:1:" + Compliance, await db.AdminQuerySingleAsync<string>(
            $"SELECT state || ':' || revision || ':' || escalation_role FROM workflows.human_tasks WHERE id = '{l2}'"));
        Assert.Equal(1L, await db.AdminQuerySingleAsync<long>(
            $"""
             SELECT count(*) FROM workflows.human_task_events
             WHERE human_task_id = '{l2}' AND event = 'escalated' AND to_role = '{Compliance}'
             """));
        Assert.DoesNotContain(await Workflows().Inbox(ExaminerL1, []), task => task.Id == l2);
        Assert.Contains(await Workflows().Inbox(Manager, []), task => task.Id == l2 && task.State == "Escalated");

        // A crash replay must not duplicate the task or its escalated event.
        await OpenAsync(null, L2, "role", L2, "instance-3", "exec-2", [L1], Compliance);
        Assert.Equal(1L, await db.AdminQuerySingleAsync<long>(
            $"SELECT count(*) FROM workflows.human_task_events WHERE human_task_id = '{l2}' AND event = 'escalated'"));

        // The excluded Examiner L2 holder is refused; the escalation role reassigns, it does
        // not act on the task itself.
        Assert.Equal(TaskActionStatus.Excluded,
            (await Workflows().ClaimTask(App, l2, ExaminerL1, [], 1)).Status);
        Assert.Equal(TaskActionStatus.Denied,
            (await Workflows().ClaimTask(App, l2, Manager, [], 1)).Status);
        Assert.Equal(TaskActionStatus.Invalid,
            (await Workflows().ReassignTask(App, l2, Manager, ExaminerL1, null, "user", 1)).Status);

        var reassigned = await Workflows().ReassignTask(App, l2, Manager, ExaminerL2, null, "user", 1);
        Assert.Equal(TaskActionStatus.Applied, reassigned.Status);
        Assert.Equal("Pending", await StateAsync(l2));
        Assert.Equal(TaskCompletionStatus.Completed,
            (await Workflows().CompleteTask(App, l2, ExaminerL2, [], 2, HumanTaskOutcomes.Accept)).Status);
    }

    [Fact]
    public async Task A_claim_that_finds_no_other_eligible_holder_escalates_the_task()
    {
        await db.ResetDataAsync();
        await AddMemberAsync(ExaminerL1);
        await AddMemberAsync(ExaminerL2);
        await AddMemberAsync(Manager);
        await DefineRoleAsync("examiner-l1");
        await GrantRoleAsync("examiner-l1", "user", ExaminerL1);
        await DefineRoleAsync(L2);
        await GrantRoleAsync(L2, "user", ExaminerL1);
        await GrantRoleAsync(L2, "user", ExaminerL2);
        await DefineRoleAsync(Compliance);
        await GrantRoleAsync(Compliance, "user", Manager);

        var l1 = await OpenAsync(null, "examiner-l1", "role", L1, "instance-5", "exec-1");
        await ClaimAsync(l1, ExaminerL1, 1);
        await CompleteAsync(l1, ExaminerL1, [], 2, HumanTaskOutcomes.Accept);
        var l2 = await OpenAsync(null, L2, "role", L2, "instance-5", "exec-2", [L1], Compliance);
        Assert.Equal("Queued", await StateAsync(l2));

        // The only other holder loses the role after creation; the excluded holder's
        // attempt is where the platform notices that nobody eligible remains.
        await ExecuteAccessAsync(
            "DELETE FROM access.role_grants WHERE application_id = $1 AND role_name = $2 AND grantee = $3",
            App, L2, ExaminerL2.ToString());

        var refused = await Workflows().ClaimTask(App, l2, ExaminerL1, [], 1);
        Assert.Equal(TaskActionStatus.Excluded, refused.Status);
        Assert.Equal(2, refused.Revision);
        Assert.Equal("Escalated", await StateAsync(l2));
        Assert.Equal(1L, await db.AdminQuerySingleAsync<long>(
            $"""
             SELECT count(*) FROM workflows.human_task_events
             WHERE human_task_id = '{l2}' AND event = 'escalated' AND to_role = '{Compliance}'
             """));
        Assert.Contains(await Workflows().Inbox(Manager, []), task => task.Id == l2 && task.State == "Escalated");
    }

    [Fact]
    public async Task A_distinct_actor_rule_requires_an_escalation_role()
    {
        await db.ResetDataAsync();
        await AddMemberAsync(ExaminerL1);

        await Assert.ThrowsAsync<ArgumentException>(() =>
            OpenAsync(ExaminerL1, null, "user", L2, "instance-4", "exec-1", [L1], escalationRole: null));

        // Without the rule the same step needs no escalation target.
        var id = await OpenAsync(ExaminerL1, null, "user", L2, "instance-4", "exec-2");
        Assert.Equal("Pending", await StateAsync(id));
    }

    private static readonly Guid RecordId = Guid.Parse("17617617-0000-0000-0000-0000000000b0");

    private IWorkflows Workflows() => new ServiceCollection()
        .AddAccessModule(_ => SharedTablesFixture.ConnectionStringFor("access"))
        .AddWorkflowsModule(_ => SharedTablesFixture.ConnectionStringFor("workflows"))
        .BuildServiceProvider().GetRequiredService<IWorkflows>();

    private Task<Guid> OpenAsync(Guid? assigneeId, string? role, string rule, string activity,
        string instance, string execution, IReadOnlyCollection<string>? distinctFrom = null,
        string? escalationRole = null) =>
        Workflows().OpenTask(App, assigneeId, role, rule, activity, instance, activity, execution,
            "review", 1, RecordId, HumanTaskOutcomes.All,
            distinctFromActivityIds: distinctFrom, escalationRole: escalationRole);

    private Task<HumanTaskActionResult> ClaimAsync(Guid id, Guid actor, int revision) =>
        Workflows().ClaimTask(App, id, actor, [], revision);

    private Task<HumanTaskCompletion> CompleteAsync(Guid id, Guid actor, IReadOnlyCollection<string> groups,
        int revision, string outcome) =>
        Workflows().CompleteTask(App, id, actor, groups, revision, outcome);

    private Task<string> StateAsync(Guid id) => db.AdminQuerySingleAsync<string>(
        $"SELECT state FROM workflows.human_tasks WHERE id = '{id}'");

    private async Task AddMemberAsync(Guid userId) =>
        await ApplicationScope.RunAsync(SharedTablesFixture.ConnectionStringFor("access"), App, null, PartnerScope.Internal,
            conn => ExecuteAsync(conn,
                "INSERT INTO access.application_memberships (application_id, user_id) VALUES ($1, $2)",
                App, userId));

    private Task DefineRoleAsync(string role) =>
        ExecuteAccessAsync("INSERT INTO access.application_roles (application_id, role_name) VALUES ($1, $2)",
            App, role);

    private Task GrantRoleAsync(string role, string granteeType, Guid grantee) =>
        ExecuteAccessAsync(
            """
            INSERT INTO access.role_grants (application_id, role_name, grantee_type, grantee)
            VALUES ($1, $2, $3, $4)
            """, App, role, granteeType, grantee.ToString());

    private Task ExecuteAccessAsync(string sql, params object[] args) =>
        ApplicationScope.RunAsync(SharedTablesFixture.ConnectionStringFor("access"), App, null, PartnerScope.Internal,
            conn => ExecuteAsync(conn, sql, args));

    private static async Task<int> ExecuteAsync(NpgsqlConnection conn, string sql, params object[] args)
    {
        await using var cmd = new NpgsqlCommand(sql, conn);
        foreach (var arg in args) cmd.Parameters.AddWithValue(arg);
        return await cmd.ExecuteNonQueryAsync();
    }
}
