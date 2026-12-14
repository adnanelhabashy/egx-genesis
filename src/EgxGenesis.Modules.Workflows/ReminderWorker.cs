using EgxGenesis.Modules.Audit;
using EgxGenesis.Persistence;
using Npgsql;

namespace EgxGenesis.Modules.Workflows;

/// <summary>Fires the configured Human Task timers (ADR-0034, #83): one notification per
/// reminder, and an escalation to the step's Escalation Application Role when overdue.</summary>
public interface IReminderWorker
{
    /// <summary>Returns the number of timers sent.</summary>
    Task<int> TickAsync(DateTimeOffset now, CancellationToken cancellationToken = default);
}

// Claims one due timer at a time with FOR UPDATE SKIP LOCKED and commits its notification in
// the same transaction that marks it sent, so a second tick at the same instant, a second
// host, and a replay all send nothing twice. The worker declares app.timer_worker = 'on' to
// see every Application's timers, then switches app.application_id to the claimed task's
// Application so the outbox and history policies see their normal scope. Partner Owner
// scoping stays in force through the RESTRICTIVE partner_scope policy (issue #77).
public sealed class ReminderWorker(Func<string> connectionString, IOutbox outbox) : IReminderWorker
{
    public async Task<int> TickAsync(DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        var sent = 0;
        while (await SendOneAsync(now, cancellationToken))
            sent++;
        return sent;
    }

    private async Task<bool> SendOneAsync(DateTimeOffset now, CancellationToken cancellationToken) =>
        await ApplicationScope.RunAsync(connectionString(), null, null, PartnerScope.Internal,
            async conn =>
            {
                await SetLocalAsync(conn, "app.timer_worker", "on", cancellationToken);
                var timer = await ClaimAsync(conn, now, cancellationToken);
                if (timer is null)
                    return false;
                // IOutbox and human_task_events read the Application from the ambient setting.
                await SetLocalAsync(conn, "app.application_id", timer.ApplicationId.ToString(),
                    cancellationToken);
                var task = await ReadTaskAsync(conn, timer, cancellationToken);
                if (task is not null)
                {
                    var escalation = timer.Kind == "escalation";
                    if (escalation)
                        await EscalateAsync(conn, task, cancellationToken);
                    var recipients = await RecipientsAsync(conn, task, escalation, cancellationToken);
                    foreach (var recipient in recipients)
                        await outbox.Enqueue(NotificationTemplates.TaskReminder,
                            new
                            {
                                userId = recipient,
                                humanTaskId = task.Id,
                                link = $"/tasks/{task.Id}",
                                language = "en",
                                escalated = escalation,
                            },
                            $"{timer.Id}:{recipient}");
                }
                return true;
            });

    private static async Task<ClaimedTimer?> ClaimAsync(NpgsqlConnection conn, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        await using var cmd = new NpgsqlCommand(
            """
            UPDATE workflows.human_task_timers timer
            SET sent_at = $1
            WHERE timer.id = (
                SELECT id FROM workflows.human_task_timers candidate
                WHERE candidate.sent_at IS NULL AND candidate.fire_at <= $1
                  AND EXISTS (SELECT 1 FROM workflows.human_tasks task
                              WHERE task.application_id = candidate.application_id
                                AND task.id = candidate.human_task_id
                                AND task.state IN ('Pending', 'Queued', 'Claimed', 'Escalated'))
                ORDER BY candidate.fire_at
                LIMIT 1
                FOR UPDATE SKIP LOCKED)
            RETURNING timer.id, timer.application_id, timer.human_task_id, timer.kind
            """, conn);
        cmd.Parameters.AddWithValue(now);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken)
            ? new ClaimedTimer(reader.GetGuid(0), reader.GetGuid(1), reader.GetGuid(2), reader.GetString(3))
            : null;
    }

    // The task row is locked so a completion or cancellation that races the timer is
    // ordered, never interleaved: whichever commits second sees the other's state.
    private static async Task<TimerTask?> ReadTaskAsync(NpgsqlConnection conn, ClaimedTimer timer,
        CancellationToken cancellationToken)
    {
        await using var cmd = new NpgsqlCommand(
            """
            SELECT state, assignee_id, assignment_role, escalation_role, excluded_actor_ids
            FROM workflows.human_tasks
            WHERE application_id = $1 AND id = $2
            FOR UPDATE
            """, conn);
        cmd.Parameters.AddWithValue(timer.ApplicationId);
        cmd.Parameters.AddWithValue(timer.HumanTaskId);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
            return null;
        return new TimerTask(timer.ApplicationId, timer.HumanTaskId, reader.GetString(0),
            reader.IsDBNull(1) ? null : reader.GetGuid(1),
            reader.IsDBNull(2) ? null : reader.GetString(2),
            reader.IsDBNull(3) ? null : reader.GetString(3), (Guid[])reader.GetValue(4));
    }

    // An overdue task that is still open escalates; one already Escalated keeps its state and
    // history. The task keeps its assignee, so a role holder reassigns it through #67.
    private static async Task EscalateAsync(NpgsqlConnection conn, TimerTask task,
        CancellationToken cancellationToken)
    {
        if (task.EscalationRole is null)
            return;
        await using var cmd = new NpgsqlCommand(
            """
            WITH escalated AS (
                UPDATE workflows.human_tasks
                SET state = 'Escalated', revision = revision + 1
                WHERE application_id = $1 AND id = $2 AND state IN ('Pending', 'Queued', 'Claimed')
                RETURNING application_id, id
            ), logged AS (
                INSERT INTO workflows.human_task_events (application_id, human_task_id, event, to_role)
                SELECT application_id, id, 'escalated', $3 FROM escalated
                RETURNING 1
            )
            SELECT id FROM escalated
            """, conn);
        cmd.Parameters.AddWithValue(task.ApplicationId);
        cmd.Parameters.AddWithValue(task.Id);
        cmd.Parameters.AddWithValue(task.EscalationRole);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    // The named assignee, or the known holders of the role that can act on the task: its
    // Assignment Role, or its Escalation Role once escalated. Every holder is notified once.
    private static async Task<IReadOnlyList<Guid>> RecipientsAsync(NpgsqlConnection conn, TimerTask task,
        bool escalation, CancellationToken cancellationToken)
    {
        if (escalation)
            return task.EscalationRole is null
                ? []
                : await WorkflowsModule.RoleHolderIdsAsync(conn, task.ApplicationId, task.EscalationRole,
                    task.Excluded, cancellationToken);
        if (task.State == "Escalated")
            return task.EscalationRole is null
                ? []
                : await WorkflowsModule.RoleHolderIdsAsync(conn, task.ApplicationId, task.EscalationRole,
                    task.Excluded, cancellationToken);
        if (task.AssignmentRole is not null)
            return await WorkflowsModule.RoleHolderIdsAsync(conn, task.ApplicationId, task.AssignmentRole,
                task.Excluded, cancellationToken);
        return task.AssigneeId is { } assignee ? [assignee] : [];
    }

    private static async Task SetLocalAsync(NpgsqlConnection conn, string setting, string value,
        CancellationToken cancellationToken)
    {
        await using var cmd = new NpgsqlCommand("SELECT set_config($1, $2, true)", conn);
        cmd.Parameters.AddWithValue(setting);
        cmd.Parameters.AddWithValue(value);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    private sealed record ClaimedTimer(Guid Id, Guid ApplicationId, Guid HumanTaskId, string Kind);

    private sealed record TimerTask(Guid ApplicationId, Guid Id, string State, Guid? AssigneeId,
        string? AssignmentRole, string? EscalationRole, Guid[] Excluded);
}
