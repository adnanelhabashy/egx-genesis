using EgxGenesis.Persistence;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace EgxGenesis.Modules.Workflows;

// Assignment is stored resolved at creation (ADR-0016): a user id or an Application Role
// (Task Queue), plus the rule that produced it. Issue #166 adds the 'requesters-manager'
// rule through the same columns; no schema change is needed for it.
public sealed record HumanTaskInfo(Guid Id, Guid ApplicationId, string Name, int Revision, string State,
    string AssignmentRule, Guid? AssigneeId, string? AssignmentRole, Guid? ClaimedBy);
public enum TaskCompletionStatus { Completed, NotFound, Denied, StaleRevision }
public sealed record HumanTaskCompletion(TaskCompletionStatus Status, int Revision, string? Outcome = null);
public enum TaskActionStatus { Applied, NotFound, Denied, StaleRevision, Invalid }
public sealed record HumanTaskActionResult(TaskActionStatus Status, int Revision);

/// <summary>The outcomes a Human Task can be completed with (#67). They are the Activity's
/// Flowchart ports, so a Creator can wire Accept, Return and Reject to different steps.</summary>
public static class HumanTaskOutcomes
{
    public const string Accept = "Accept";
    public const string Return = "Return";
    public const string Reject = "Reject";
    public static readonly string[] All = [Accept, Return, Reject];
    public static bool IsValid(string outcome) => Array.IndexOf(All, outcome) >= 0;
}

// Indicative interface (ADR-0001); signatures are refined on the module's own ticket.
public interface IWorkflows
{
    Task<Guid> Start(string definitionId, Guid actorId);

    /// <summary>Stores the Human Task with its already-resolved Assignment and returns the
    /// stored id. Replaying the same Workflow Instance and Activity (a crash between this
    /// row and Elsa's bookmark) updates the activity instance instead of creating a second
    /// task — the duplicate in #66's finding.</summary>
    Task<Guid> OpenTask(Guid applicationId, Guid? assigneeId, string? assignmentRole, string assignmentRule,
        string name, string workflowInstanceId, string activityId, string activityInstanceId,
        CancellationToken cancellationToken = default);

    /// <summary>Queued task: one eligible holder of its Application Role wins the claim.
    /// The authorization and the state change are the same SQL statement (#67).</summary>
    Task<HumanTaskActionResult> ClaimTask(Guid applicationId, Guid taskId, Guid actorId,
        IReadOnlyCollection<string> groups, int revision, CancellationToken cancellationToken = default);

    /// <summary>Returns a claimed queue task to its queue; recorded in the task history.</summary>
    Task<HumanTaskActionResult> ReleaseTask(Guid applicationId, Guid taskId, Guid actorId,
        int revision, CancellationToken cancellationToken = default);

    /// <summary>Explicit reassignment (ADR-0016): stores the new resolved Assignment and
    /// keeps the previous one in the task history. The caller decides who may reassign.</summary>
    Task<HumanTaskActionResult> ReassignTask(Guid applicationId, Guid taskId, Guid actorId,
        Guid? assigneeId, string? assignmentRole, string assignmentRule, int revision,
        CancellationToken cancellationToken = default);

    Task<HumanTaskCompletion> CompleteTask(Guid applicationId, Guid taskId, Guid actorId,
        int revision, string outcome, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<HumanTaskInfo>> Inbox(Guid actorId, IReadOnlyCollection<string> groups,
        CancellationToken cancellationToken = default);
}

internal sealed class WorkflowsModule(Func<string> connectionString) : IWorkflows
{
    private string? resolved;

    public Task<Guid> Start(string definitionId, Guid actorId) => throw new NotImplementedException();

    public async Task<Guid> OpenTask(Guid applicationId, Guid? assigneeId, string? assignmentRole,
        string assignmentRule, string name, string workflowInstanceId, string activityId,
        string activityInstanceId, CancellationToken cancellationToken = default)
    {
        assignmentRole = string.IsNullOrWhiteSpace(assignmentRole) ? null : assignmentRole;
        if ((assigneeId is null) == (assignmentRole is null))
            throw new ArgumentException("Exactly one Assignment target (user or Application Role) is required.");
        if (string.IsNullOrWhiteSpace(assignmentRule) || string.IsNullOrWhiteSpace(name)
            || string.IsNullOrWhiteSpace(workflowInstanceId) || string.IsNullOrWhiteSpace(activityId))
            throw new ArgumentException("Assignment rule, name, Workflow Instance and Activity are required.");

        return await ApplicationScope.RunAsync(ConnectionString(), applicationId, null, async conn =>
        {
            await using var cmd = new NpgsqlCommand(
                """
                WITH upsert AS (
                    INSERT INTO workflows.human_tasks
                        (id, application_id, assignee_id, assignment_role, assignment_rule, name,
                         workflow_instance_id, activity_id, activity_instance_id, state)
                    VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9,
                            CASE WHEN $4::text IS NULL THEN 'Pending' ELSE 'Queued' END)
                    ON CONFLICT (application_id, workflow_instance_id, activity_id)
                        WHERE state IN ('Pending', 'Queued', 'Claimed')
                    DO UPDATE SET activity_instance_id = EXCLUDED.activity_instance_id
                    RETURNING application_id, id, (xmax = 0) AS inserted
                ), logged AS (
                    INSERT INTO workflows.human_task_events
                        (application_id, human_task_id, event, to_assignee_id, to_role, to_rule)
                    SELECT application_id, id, 'created', $3, $4, $5 FROM upsert WHERE inserted
                    RETURNING 1
                )
                SELECT id FROM upsert
                """, conn);
            cmd.Parameters.AddWithValue(Guid.NewGuid());
            cmd.Parameters.AddWithValue(applicationId);
            cmd.Parameters.AddWithValue(assigneeId is null ? DBNull.Value : assigneeId.Value);
            cmd.Parameters.AddWithValue(assignmentRole is null ? DBNull.Value : assignmentRole);
            cmd.Parameters.AddWithValue(assignmentRule);
            cmd.Parameters.AddWithValue(name);
            cmd.Parameters.AddWithValue(workflowInstanceId);
            cmd.Parameters.AddWithValue(activityId);
            cmd.Parameters.AddWithValue(activityInstanceId);
            return (Guid)(await cmd.ExecuteScalarAsync(cancellationToken))!;
        });
    }

    public async Task<HumanTaskActionResult> ClaimTask(Guid applicationId, Guid taskId, Guid actorId,
        IReadOnlyCollection<string> groups, int revision, CancellationToken cancellationToken = default)
    {
        groups ??= [];
        return await ApplicationScope.RunAsync(ConnectionString(), applicationId, null, async conn =>
        {
            await using (var claim = new NpgsqlCommand(
                """
                WITH claimed AS (
                    UPDATE workflows.human_tasks task
                    SET state = 'Claimed', claimed_by = $2, claimed_at = now(), revision = revision + 1
                    WHERE task.application_id = $1 AND task.id = $3 AND task.revision = $4
                      AND task.state = 'Queued' AND task.assignment_role IS NOT NULL
                      AND EXISTS (SELECT 1 FROM access.application_memberships m
                                  WHERE m.application_id = task.application_id AND m.user_id = $2)
                      AND EXISTS (SELECT 1 FROM access.role_grants g
                                  WHERE g.application_id = task.application_id
                                    AND g.role_name = task.assignment_role
                                    AND ((g.grantee_type = 'user' AND g.grantee = $2::text)
                                      OR (g.grantee_type = 'group' AND g.grantee = ANY($5))))
                    RETURNING task.application_id, task.id, task.revision
                ), logged AS (
                    INSERT INTO workflows.human_task_events
                        (application_id, human_task_id, event, actor_id)
                    SELECT application_id, id, 'claimed', $2 FROM claimed
                    RETURNING 1
                )
                SELECT revision FROM claimed
                """, conn))
            {
                claim.Parameters.AddWithValue(applicationId);
                claim.Parameters.AddWithValue(actorId);
                claim.Parameters.AddWithValue(taskId);
                claim.Parameters.AddWithValue(revision);
                claim.Parameters.AddWithValue(groups.ToArray());
                var claimedRevision = await claim.ExecuteScalarAsync(cancellationToken);
                if (claimedRevision is int newRevision)
                    return new HumanTaskActionResult(TaskActionStatus.Applied, newRevision);
            }

            return await ReadFailureAsync(conn, applicationId, taskId, actorId, revision,
                TaskActionKind.Claim, cancellationToken);
        });
    }

    public async Task<HumanTaskActionResult> ReleaseTask(Guid applicationId, Guid taskId, Guid actorId,
        int revision, CancellationToken cancellationToken = default) =>
        await ApplicationScope.RunAsync(ConnectionString(), applicationId, null, async conn =>
        {
            await using (var release = new NpgsqlCommand(
                """
                WITH released AS (
                    UPDATE workflows.human_tasks task
                    SET state = 'Queued', claimed_by = NULL, claimed_at = NULL, revision = revision + 1
                    WHERE task.application_id = $1 AND task.id = $2 AND task.claimed_by = $3
                      AND task.state = 'Claimed' AND task.revision = $4
                    RETURNING task.application_id, task.id, task.revision
                ), logged AS (
                    INSERT INTO workflows.human_task_events
                        (application_id, human_task_id, event, actor_id)
                    SELECT application_id, id, 'released', $3 FROM released
                    RETURNING 1
                )
                SELECT revision FROM released
                """, conn))
            {
                release.Parameters.AddWithValue(applicationId);
                release.Parameters.AddWithValue(taskId);
                release.Parameters.AddWithValue(actorId);
                release.Parameters.AddWithValue(revision);
                if (await release.ExecuteScalarAsync(cancellationToken) is int newRevision)
                    return new HumanTaskActionResult(TaskActionStatus.Applied, newRevision);
            }

            return await ReadFailureAsync(conn, applicationId, taskId, actorId, revision,
                TaskActionKind.Release, cancellationToken);
        });

    public async Task<HumanTaskActionResult> ReassignTask(Guid applicationId, Guid taskId, Guid actorId,
        Guid? assigneeId, string? assignmentRole, string assignmentRule, int revision,
        CancellationToken cancellationToken = default)
    {
        assignmentRole = string.IsNullOrWhiteSpace(assignmentRole) ? null : assignmentRole;
        if ((assigneeId is null) == (assignmentRole is null))
            throw new ArgumentException("Exactly one Assignment target (user or Application Role) is required.");
        if (string.IsNullOrWhiteSpace(assignmentRule))
            throw new ArgumentException("The Assignment rule is required.", nameof(assignmentRule));

        return await ApplicationScope.RunAsync(ConnectionString(), applicationId, null, async conn =>
        {
            Guid? fromAssignee = null;
            string? fromRoleName = null, fromRule;
            string state;
            int currentRevision;
            await using (var read = new NpgsqlCommand(
                """
                SELECT assignee_id, assignment_role, assignment_rule, state, revision
                FROM workflows.human_tasks
                WHERE application_id = $1 AND id = $2
                FOR UPDATE
                """, conn))
            {
                read.Parameters.AddWithValue(applicationId);
                read.Parameters.AddWithValue(taskId);
                await using var row = await read.ExecuteReaderAsync(cancellationToken);
                if (!await row.ReadAsync(cancellationToken))
                    return new HumanTaskActionResult(TaskActionStatus.NotFound, 0);
                fromAssignee = row.IsDBNull(0) ? null : row.GetGuid(0);
                fromRoleName = row.IsDBNull(1) ? null : row.GetString(1);
                fromRule = row.GetString(2);
                state = row.GetString(3);
                currentRevision = row.GetInt32(4);
            }

            if (currentRevision != revision || state == "Completed")
                return new HumanTaskActionResult(TaskActionStatus.StaleRevision, currentRevision);

            await using (var valid = new NpgsqlCommand(
                assigneeId is not null
                    ? "SELECT EXISTS (SELECT 1 FROM access.application_memberships WHERE application_id = $1 AND user_id = $2)"
                    : "SELECT EXISTS (SELECT 1 FROM access.application_roles WHERE application_id = $1 AND role_name = $2)",
                conn))
            {
                valid.Parameters.AddWithValue(applicationId);
                valid.Parameters.AddWithValue(assigneeId is null ? (object?)assignmentRole! : assigneeId.Value);
                if (await valid.ExecuteScalarAsync(cancellationToken) is not true)
                    return new HumanTaskActionResult(TaskActionStatus.Invalid, currentRevision);
            }

            var newRevision = currentRevision + 1;
            await using var update = new NpgsqlCommand(
                """
                WITH reassigned AS (
                    UPDATE workflows.human_tasks
                    SET assignee_id = $3, assignment_role = $4, assignment_rule = $5,
                        claimed_by = NULL, claimed_at = NULL, revision = revision + 1,
                        state = CASE WHEN $4::text IS NULL THEN 'Pending' ELSE 'Queued' END
                    WHERE application_id = $1 AND id = $2
                    RETURNING application_id, id
                ), logged AS (
                    INSERT INTO workflows.human_task_events
                        (application_id, human_task_id, event, actor_id,
                         from_assignee_id, to_assignee_id, from_role, to_role, from_rule, to_rule)
                    SELECT application_id, id, 'reassigned', $6, $7, $3, $8, $4, $9, $5 FROM reassigned
                    RETURNING 1
                )
                SELECT id FROM reassigned
                """, conn);
            update.Parameters.AddWithValue(applicationId);
            update.Parameters.AddWithValue(taskId);
            update.Parameters.AddWithValue(assigneeId is null ? DBNull.Value : assigneeId.Value);
            update.Parameters.AddWithValue(assignmentRole is null ? DBNull.Value : assignmentRole);
            update.Parameters.AddWithValue(assignmentRule);
            update.Parameters.AddWithValue(actorId);
            update.Parameters.AddWithValue(fromAssignee is null ? DBNull.Value : fromAssignee.Value);
            update.Parameters.AddWithValue(fromRoleName is null ? DBNull.Value : fromRoleName);
            update.Parameters.AddWithValue(fromRule);
            await update.ExecuteNonQueryAsync(cancellationToken);
            return new HumanTaskActionResult(TaskActionStatus.Applied, newRevision);
        });
    }

    public async Task<HumanTaskCompletion> CompleteTask(Guid applicationId, Guid taskId, Guid actorId,
        int revision, string outcome, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(outcome))
            throw new ArgumentException("A completion outcome is required.", nameof(outcome));
        if (!HumanTaskOutcomes.IsValid(outcome))
            throw new ArgumentException("The outcome must be Accept, Return or Reject.", nameof(outcome));

        return await ApplicationScope.RunAsync(ConnectionString(), applicationId, null, async conn =>
        {
            Guid? assignee, claimedBy, completedBy;
            string? assignmentRole;
            string? state;
            int currentRevision;
            string? committedOutcome;
            bool member;
            await using (var read = new NpgsqlCommand(
                """
                SELECT assignee_id, assignment_role, claimed_by, state, revision, outcome, completed_by,
                       EXISTS (SELECT 1 FROM access.application_memberships
                               WHERE application_id = $1 AND user_id = $2)
                FROM workflows.human_tasks
                WHERE application_id = $1 AND id = $3
                """, conn))
            {
                read.Parameters.AddWithValue(applicationId);
                read.Parameters.AddWithValue(actorId);
                read.Parameters.AddWithValue(taskId);
                await using var row = await read.ExecuteReaderAsync(cancellationToken);
                if (!await row.ReadAsync(cancellationToken))
                    return new HumanTaskCompletion(TaskCompletionStatus.NotFound, 0);
                assignee = row.IsDBNull(0) ? null : row.GetGuid(0);
                assignmentRole = row.IsDBNull(1) ? null : row.GetString(1);
                claimedBy = row.IsDBNull(2) ? null : row.GetGuid(2);
                state = row.GetString(3);
                currentRevision = row.GetInt32(4);
                committedOutcome = row.IsDBNull(5) ? null : row.GetString(5);
                completedBy = row.IsDBNull(6) ? null : row.GetGuid(6);
                member = row.GetBoolean(7);
            }

            if (!member)
                return new HumanTaskCompletion(TaskCompletionStatus.Denied, currentRevision);
            if (currentRevision != revision)
                return new HumanTaskCompletion(TaskCompletionStatus.StaleRevision, currentRevision);
            if (state == "Completed")
                return completedBy == actorId
                    ? new HumanTaskCompletion(TaskCompletionStatus.Completed, currentRevision, committedOutcome)
                    : new HumanTaskCompletion(TaskCompletionStatus.Denied, currentRevision);
            var eligible = assignmentRole is null
                ? assignee == actorId && state == "Pending"
                : claimedBy == actorId && state == "Claimed";
            if (!eligible)
                return new HumanTaskCompletion(TaskCompletionStatus.Denied, currentRevision);

            await using var complete = new NpgsqlCommand(
                """
                WITH completed AS (
                    UPDATE workflows.human_tasks task
                    SET state = 'Completed', revision = revision + 1, outcome = $4,
                        completed_by = $2, completed_at = now()
                    WHERE task.application_id = $1 AND task.id = $3 AND task.revision = $5
                      AND ((task.assignment_role IS NULL AND task.assignee_id = $2 AND task.state = 'Pending')
                        OR (task.assignment_role IS NOT NULL AND task.claimed_by = $2 AND task.state = 'Claimed'))
                      AND EXISTS (SELECT 1 FROM access.application_memberships
                                  WHERE application_id = $1 AND user_id = $2)
                    RETURNING task.application_id, task.id, task.outcome
                ), queued AS (
                    INSERT INTO workflows.resume_outbox (application_id, human_task_id, outcome)
                    SELECT application_id, id, outcome FROM completed
                    RETURNING human_task_id
                ), logged AS (
                    INSERT INTO workflows.human_task_events
                        (application_id, human_task_id, event, actor_id, outcome)
                    SELECT application_id, id,
                           CASE outcome WHEN 'Accept' THEN 'accepted'
                                        WHEN 'Return' THEN 'returned'
                                        WHEN 'Reject' THEN 'rejected'
                                        ELSE 'completed' END,
                           $2, outcome
                    FROM completed
                    RETURNING 1
                )
                SELECT outcome FROM completed
                """, conn);
            complete.Parameters.AddWithValue(applicationId);
            complete.Parameters.AddWithValue(actorId);
            complete.Parameters.AddWithValue(taskId);
            complete.Parameters.AddWithValue(outcome);
            complete.Parameters.AddWithValue(revision);
            var inserted = await complete.ExecuteScalarAsync(cancellationToken);
            return inserted is null
                ? new HumanTaskCompletion(TaskCompletionStatus.StaleRevision, currentRevision)
                : new HumanTaskCompletion(TaskCompletionStatus.Completed, revision + 1, outcome);
        });
    }

    // The cross-Application Task Inbox: the actor's Memberships are read through the
    // named own_memberships policy, then each Application is queried under its own scope so
    // RLS (not a forgotten filter) is what keeps another Application's tasks out.
    public async Task<IReadOnlyList<HumanTaskInfo>> Inbox(Guid actorId, IReadOnlyCollection<string> groups,
        CancellationToken cancellationToken = default)
    {
        groups ??= [];
        var membership = await ApplicationScope.RunAsync(ConnectionString(), null, actorId, async conn =>
        {
            await using var cmd = new NpgsqlCommand(
                "SELECT application_id FROM access.application_memberships WHERE user_id = $1 ORDER BY application_id",
                conn);
            cmd.Parameters.AddWithValue(actorId);
            var ids = new List<Guid>();
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                ids.Add(reader.GetGuid(0));
            return ids;
        });

        var tasks = new List<HumanTaskInfo>();
        foreach (var applicationId in membership)
        {
            tasks.AddRange(await ApplicationScope.RunAsync(ConnectionString(), applicationId, actorId,
                async conn =>
                {
                    await using var cmd = new NpgsqlCommand(
                        """
                        SELECT id, application_id, name, revision, state, assignment_rule,
                               assignee_id, assignment_role, claimed_by
                        FROM workflows.human_tasks task
                        WHERE (task.assignment_role IS NULL AND task.assignee_id = $1 AND task.state = 'Pending')
                           OR (task.assignment_role IS NOT NULL AND (
                                (task.state = 'Queued' AND EXISTS (
                                    SELECT 1 FROM access.role_grants g
                                    WHERE g.application_id = task.application_id
                                      AND g.role_name = task.assignment_role
                                      AND ((g.grantee_type = 'user' AND g.grantee = $1::text)
                                        OR (g.grantee_type = 'group' AND g.grantee = ANY($2)))))
                             OR (task.state = 'Claimed' AND task.claimed_by = $1)))
                        ORDER BY task.id
                        """, conn);
                    cmd.Parameters.AddWithValue(actorId);
                    cmd.Parameters.AddWithValue(groups.ToArray());
                    var rows = new List<HumanTaskInfo>();
                    await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
                    while (await reader.ReadAsync(cancellationToken))
                        rows.Add(new HumanTaskInfo(
                            reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2), reader.GetInt32(3),
                            reader.GetString(4), reader.GetString(5),
                            reader.IsDBNull(6) ? null : reader.GetGuid(6),
                            reader.IsDBNull(7) ? null : reader.GetString(7),
                            reader.IsDBNull(8) ? null : reader.GetGuid(8)));
                    return rows;
                }));
        }

        return tasks;
    }

    private enum TaskActionKind { Claim, Release }

    private static async Task<HumanTaskActionResult> ReadFailureAsync(NpgsqlConnection conn,
        Guid applicationId, Guid taskId, Guid actorId, int revision, TaskActionKind kind,
        CancellationToken cancellationToken)
    {
        await using var read = new NpgsqlCommand(
            """
            SELECT state, revision, claimed_by FROM workflows.human_tasks
            WHERE application_id = $1 AND id = $2
            """, conn);
        read.Parameters.AddWithValue(applicationId);
        read.Parameters.AddWithValue(taskId);
        await using var row = await read.ExecuteReaderAsync(cancellationToken);
        if (!await row.ReadAsync(cancellationToken))
            return new HumanTaskActionResult(TaskActionStatus.NotFound, 0);
        var state = row.GetString(0);
        var currentRevision = row.GetInt32(1);
        var claimedBy = row.IsDBNull(2) ? (Guid?)null : row.GetGuid(2);

        if (kind == TaskActionKind.Claim && state == "Claimed" && claimedBy == actorId)
            return new HumanTaskActionResult(TaskActionStatus.Applied, currentRevision);
        if (kind == TaskActionKind.Claim && state != "Queued")
            return new HumanTaskActionResult(TaskActionStatus.Denied, currentRevision);
        return currentRevision != revision
            ? new HumanTaskActionResult(TaskActionStatus.StaleRevision, currentRevision)
            : new HumanTaskActionResult(TaskActionStatus.Denied, currentRevision);
    }

    private string ConnectionString() => resolved ??= connectionString();
}

public static class WorkflowsModuleRegistration
{
    public static IServiceCollection AddWorkflowsModule(
        this IServiceCollection services, Func<IServiceProvider, string> connectionString)
        => services.AddSingleton<IWorkflows>(sp => new WorkflowsModule(() => connectionString(sp)));
}
