using System.Text.RegularExpressions;
using EgxGenesis.Modules.Audit;
using EgxGenesis.Persistence;
using Npgsql;

namespace EgxGenesis.Modules.Workflows;

// The Admin's view of running Workflow Instances (#74, ADR-0006, ADR-0054): list by Release
// and step, write a cancel request the worker claims, and restart through an idempotency
// ledger. Every action appends its audit row in the action's own transaction (#220).
internal sealed partial class WorkflowsModule
{
    private const string InstanceRow =
        """
        SELECT instance_id, release_no, current_step, state, record_id, started_at,
               finished_at, cancelled_at, cancelled_by
        FROM workflows.workflow_instances
        WHERE application_id = $1
          AND ($2::int IS NULL OR release_no = $2)
          AND ($3::text IS NULL OR current_step = $3)
          AND ($4::text IS NULL OR state = $4)
        ORDER BY started_at DESC, instance_id
        LIMIT $5 OFFSET $6
        """;

    public async Task<IReadOnlyList<WorkflowInstanceRow>> ListInstancesAsync(Guid applicationId,
        int? release, string? step, string? state, int take, int skip,
        CancellationToken cancellationToken = default)
    {
        if (take is < 1 or > 100)
            throw new ArgumentOutOfRangeException(nameof(take), "take is between 1 and 100.");
        return await ApplicationScope.RunAsync(ConnectionString(), applicationId, null, PartnerScope.Internal,
            async conn =>
            {
                await using var cmd = new NpgsqlCommand(InstanceRow, conn);
                cmd.Parameters.AddWithValue(applicationId);
                cmd.Parameters.AddWithValue(release is null ? DBNull.Value : release.Value);
                cmd.Parameters.AddWithValue(string.IsNullOrWhiteSpace(step) ? DBNull.Value : step.Trim());
                cmd.Parameters.AddWithValue(string.IsNullOrWhiteSpace(state) ? DBNull.Value : state.Trim());
                cmd.Parameters.AddWithValue(take);
                cmd.Parameters.AddWithValue(skip);
                var rows = new List<WorkflowInstanceRow>();
                await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                    rows.Add(new WorkflowInstanceRow(
                        reader.GetString(0), reader.GetInt32(1),
                        reader.IsDBNull(2) ? null : reader.GetString(2), reader.GetString(3),
                        reader.GetGuid(4), reader.GetFieldValue<DateTimeOffset>(5),
                        reader.IsDBNull(6) ? null : reader.GetFieldValue<DateTimeOffset>(6),
                        reader.IsDBNull(7) ? null : reader.GetFieldValue<DateTimeOffset>(7),
                        reader.IsDBNull(8) ? null : reader.GetGuid(8)));
                return (IReadOnlyList<WorkflowInstanceRow>)rows;
            });
    }

    public async Task MarkInstanceAsync(Guid applicationId, string instanceId, string? currentStep = null,
        string? state = null, Guid? cancelledBy = null, DateTimeOffset? finishedAt = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(instanceId);
        if (state == "Cancelled" && cancelledBy is null)
            throw new ArgumentException("A cancelled instance names the actor who cancelled it.");
        await ApplicationScope.RunAsync(ConnectionString(), applicationId, null, PartnerScope.Internal,
            async conn =>
            {
                await using var cmd = new NpgsqlCommand(
                    """
                    UPDATE workflows.workflow_instances
                    SET current_step = coalesce($3::text, current_step),
                        state = coalesce($4::text, state),
                        finished_at = coalesce($5::timestamptz, finished_at),
                        cancelled_at = CASE WHEN $4::text = 'Cancelled'
                                            THEN coalesce(cancelled_at, now()) ELSE cancelled_at END,
                        cancelled_by = coalesce($6::uuid, cancelled_by)
                    WHERE application_id = $1 AND instance_id = $2
                    """, conn);
                cmd.Parameters.AddWithValue(applicationId);
                cmd.Parameters.AddWithValue(instanceId);
                cmd.Parameters.AddWithValue(currentStep is null ? DBNull.Value : currentStep);
                cmd.Parameters.AddWithValue(state is null ? DBNull.Value : state);
                cmd.Parameters.AddWithValue(finishedAt is null ? DBNull.Value : finishedAt.Value);
                cmd.Parameters.AddWithValue(cancelledBy is null ? DBNull.Value : cancelledBy.Value);
                await cmd.ExecuteNonQueryAsync(cancellationToken);

                if (state != "Cancelled")
                    return true;
                // ADR-0054: every open task of the instance closes with one history event.
                await using var tasks = new NpgsqlCommand(
                    """
                    WITH cancelled AS (
                        UPDATE workflows.human_tasks
                        SET state = 'Cancelled', revision = revision + 1
                        WHERE application_id = $1 AND workflow_instance_id = $2
                          AND state IN ('Pending', 'Queued', 'Claimed', 'Escalated')
                        RETURNING id
                    )
                    INSERT INTO workflows.human_task_events (application_id, human_task_id, event, actor_id)
                    SELECT $1, id, 'cancelled', $3 FROM cancelled
                    """, conn);
                tasks.Parameters.AddWithValue(applicationId);
                tasks.Parameters.AddWithValue(instanceId);
                tasks.Parameters.AddWithValue(cancelledBy!.Value);
                await tasks.ExecuteNonQueryAsync(cancellationToken);
                // #83: a cancelled task never fires its remaining reminders or escalation.
                await using var silenced = new NpgsqlCommand(
                    """
                    UPDATE workflows.human_task_timers timer SET sent_at = now()
                    FROM workflows.human_tasks task
                    WHERE timer.application_id = $1 AND task.application_id = $1
                      AND task.id = timer.human_task_id
                      AND task.workflow_instance_id = $2 AND timer.sent_at IS NULL
                    """, conn);
                silenced.Parameters.AddWithValue(applicationId);
                silenced.Parameters.AddWithValue(instanceId);
                await silenced.ExecuteNonQueryAsync(cancellationToken);
                // A resume already queued for one of those tasks is acknowledged and dropped;
                // Elsa never advances a cancelled instance (ADR-0054).
                await using var dropped = new NpgsqlCommand(
                    """
                    UPDATE workflows.resume_outbox outbox SET state = 'Delivered'
                    FROM workflows.human_tasks task
                    WHERE outbox.application_id = $1 AND outbox.human_task_id = task.id
                      AND task.application_id = $1 AND task.workflow_instance_id = $2
                      AND task.state = 'Cancelled' AND outbox.state IN ('Pending', 'Incident')
                    """, conn);
                dropped.Parameters.AddWithValue(applicationId);
                dropped.Parameters.AddWithValue(instanceId);
                await dropped.ExecuteNonQueryAsync(cancellationToken);
                // T9/ADR-0061: cancellation invalidates outstanding Email Approval tokens/tickets.
                await using (var tokens = new NpgsqlCommand(
                    """
                    UPDATE email.approval_tokens tok
                    SET invalidated_at = now(), invalidation_reason = 'cancelled'
                    FROM workflows.human_tasks task
                    WHERE tok.application_id = $1 AND tok.human_task_id = task.id
                      AND task.application_id = $1 AND task.workflow_instance_id = $2
                      AND task.state = 'Cancelled' AND tok.consumed_at IS NULL
                      AND tok.invalidated_at IS NULL
                    """, conn))
                {
                    tokens.Parameters.AddWithValue(applicationId);
                    tokens.Parameters.AddWithValue(instanceId);
                    await tokens.ExecuteNonQueryAsync(cancellationToken);
                }
                await using (var tickets = new NpgsqlCommand(
                    """
                    UPDATE email.approval_tickets ticket
                    SET invalidated_at = coalesce(ticket.invalidated_at, now()),
                        invalidation_reason = coalesce(ticket.invalidation_reason, 'cancelled')
                    FROM workflows.human_tasks task
                    WHERE ticket.application_id = $1 AND ticket.human_task_id = task.id
                      AND task.application_id = $1 AND task.workflow_instance_id = $2
                      AND task.state = 'Cancelled' AND ticket.invalidated_at IS NULL
                    """, conn))
                {
                    tickets.Parameters.AddWithValue(applicationId);
                    tickets.Parameters.AddWithValue(instanceId);
                    await tickets.ExecuteNonQueryAsync(cancellationToken);
                }
                await using (var deliveries = new NpgsqlCommand(
                    """
                    UPDATE email.email_deliveries delivery
                    SET state = 'Failed', html_cipher = NULL, text_cipher = NULL, url_cipher = NULL,
                        images_cipher = NULL
                    FROM email.approval_tokens tok
                    JOIN workflows.human_tasks task
                      ON task.application_id = tok.application_id AND task.id = tok.human_task_id
                    WHERE delivery.token_id = tok.id AND delivery.state = 'Pending'
                      AND tok.application_id = $1 AND task.application_id = $1
                      AND task.workflow_instance_id = $2 AND task.state = 'Cancelled'
                    """, conn))
                {
                    deliveries.Parameters.AddWithValue(applicationId);
                    deliveries.Parameters.AddWithValue(instanceId);
                    await deliveries.ExecuteNonQueryAsync(cancellationToken);
                }
                return true;
            });
    }

    public async Task<IReadOnlyList<InstanceActionResult>> CancelInstancesAsync(Guid applicationId,
        Guid actorId, IReadOnlyList<string> instanceIds, string reason,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        var results = new List<InstanceActionResult>();
        if (instanceIds.Count == 0)
            return results;
        await using var scope = await ApplicationScope.BeginAsync(ConnectionString(), "egx_workflows",
            applicationId, actorId, PartnerScope.Internal, cancellationToken);
        try
        {
            foreach (var instanceId in instanceIds)
            {
                var state = await StateAsync(scope.Connection, applicationId, instanceId, cancellationToken);
                if (state is null)
                {
                    results.Add(new(instanceId, InstanceActionOutcome.NotFound));
                    continue;
                }
                if (state is "Finished" or "Cancelled")
                {
                    results.Add(new(instanceId, InstanceActionOutcome.AlreadyFinished));
                    continue;
                }
                // A finished previous request is put back to Pending with the new reason, so a
                // restarted instance can be cancelled again (#74).
                await using (var cmd = new NpgsqlCommand(
                    """
                    INSERT INTO workflows.instance_cancel_requests
                        (application_id, instance_id, requested_by, reason)
                    VALUES ($1, $2, $3, $4)
                    ON CONFLICT (application_id, instance_id) DO UPDATE
                    SET requested_by = EXCLUDED.requested_by, reason = EXCLUDED.reason,
                        requested_at = now(), state = 'Pending', claimed_at = NULL
                    WHERE workflows.instance_cancel_requests.state <> 'Pending'
                    """, scope.Connection, scope.Transaction))
                {
                    cmd.Parameters.AddWithValue(applicationId);
                    cmd.Parameters.AddWithValue(instanceId);
                    cmd.Parameters.AddWithValue(actorId);
                    cmd.Parameters.AddWithValue(reason.Trim());
                    await cmd.ExecuteNonQueryAsync(cancellationToken);
                }
                await AppendAuditAsync(scope, "workflow.instance.cancelled", actorId,
                    new() { ["instanceId"] = instanceId, ["reason"] = reason.Trim() }, cancellationToken);
                results.Add(new(instanceId, InstanceActionOutcome.Cancelled));
            }
            await scope.Transaction.CommitAsync(cancellationToken);
            return results;
        }
        finally
        {
            await scope.DisposeAsync();
        }
    }

    public async Task<IReadOnlyList<InstanceActionResult>> RestartInstancesAsync(Guid applicationId,
        Guid actorId, IReadOnlyList<string> instanceIds, string reason, string idempotencyKey,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        if (!Regex.IsMatch(idempotencyKey, "^[A-Za-z0-9_-]{1,128}$"))
            throw new ArgumentException("The idempotency key is 1-128 letters, digits, '_' or '-'.",
                nameof(idempotencyKey));
        var results = new List<InstanceActionResult>();
        if (instanceIds.Count == 0)
            return results;
        var activeRelease = applications is null
            ? null
            : await applications.GetActiveReleaseNoAsync(applicationId, cancellationToken);
        await using var scope = await ApplicationScope.BeginAsync(ConnectionString(), "egx_workflows",
            applicationId, actorId, PartnerScope.Internal, cancellationToken);
        try
        {
            foreach (var instanceId in instanceIds)
            {
                var source = await SourceAsync(scope.Connection, applicationId, instanceId, cancellationToken);
                if (source is null)
                {
                    results.Add(new(instanceId, InstanceActionOutcome.NotFound));
                    continue;
                }
                var existing = await ExistingStartAsync(scope.Connection, applicationId, idempotencyKey,
                    instanceId, cancellationToken);
                if (existing is { } alreadyStarted)
                {
                    results.Add(new(instanceId, InstanceActionOutcome.Started, alreadyStarted));
                    continue;
                }
                var startId = Guid.NewGuid();
                await using (var ledger = new NpgsqlCommand(
                    """
                    INSERT INTO workflows.instance_restarts
                        (application_id, idempotency_key, source_instance_id, start_id, requested_by, reason)
                    VALUES ($1, $2, $3, $4, $5, $6)
                    ON CONFLICT (application_id, idempotency_key, source_instance_id) DO NOTHING
                    RETURNING start_id
                    """, scope.Connection, scope.Transaction))
                {
                    ledger.Parameters.AddWithValue(applicationId);
                    ledger.Parameters.AddWithValue(idempotencyKey);
                    ledger.Parameters.AddWithValue(instanceId);
                    ledger.Parameters.AddWithValue(startId);
                    ledger.Parameters.AddWithValue(actorId);
                    ledger.Parameters.AddWithValue(reason.Trim());
                    // A concurrent retry lost the insert: answer its winner's start id.
                    if (await ledger.ExecuteScalarAsync(cancellationToken) is not Guid written)
                    {
                        var winner = await ExistingStartAsync(scope.Connection, applicationId, idempotencyKey,
                            instanceId, cancellationToken);
                        if (winner is { } won)
                        {
                            results.Add(new(instanceId, InstanceActionOutcome.Started, won));
                            continue;
                        }
                        throw new InvalidOperationException("The restart ledger lost its row.");
                    }
                    startId = written;
                }
                // The same start path the Entry Point uses: a Reserved row the worker claims.
                await using (var start = new NpgsqlCommand(
                    """
                    INSERT INTO workflows.workflow_starts
                        (application_id, requester_id, start_id, entry_point, record_id, release_no)
                    VALUES ($1, $2, $3, $4, $5, $6)
                    """, scope.Connection, scope.Transaction))
                {
                    start.Parameters.AddWithValue(applicationId);
                    start.Parameters.AddWithValue(actorId);
                    start.Parameters.AddWithValue(startId);
                    start.Parameters.AddWithValue(source.Value.EntryPoint);
                    start.Parameters.AddWithValue(source.Value.RecordId is { } record ? record : DBNull.Value);
                    start.Parameters.AddWithValue(activeRelease ?? source.Value.ReleaseNo);
                    await start.ExecuteNonQueryAsync(cancellationToken);
                }
                await AppendAuditAsync(scope, "workflow.instance.restarted", actorId,
                    new()
                    {
                        ["instanceId"] = instanceId,
                        ["startId"] = startId.ToString(),
                        ["reason"] = reason.Trim(),
                    }, cancellationToken);
                results.Add(new(instanceId, InstanceActionOutcome.Started, startId));
            }
            await scope.Transaction.CommitAsync(cancellationToken);
            return results;
        }
        finally
        {
            await scope.DisposeAsync();
        }
    }

    public async Task<InstanceActionOutcome> WithdrawAsync(Guid applicationId, Guid actorId,
        string entity, Guid recordId, string reason, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(entity);
        var result = await ApplicationScope.RunAsync(ConnectionString(), applicationId, actorId,
            PartnerScope.Internal, async conn =>
            {
                await using var cmd = new NpgsqlCommand(
                    """
                    SELECT started_by FROM workflows.workflow_instances
                    WHERE application_id = $1 AND record_id = $2
                    ORDER BY started_at DESC LIMIT 1
                    """, conn);
                cmd.Parameters.AddWithValue(applicationId);
                cmd.Parameters.AddWithValue(recordId);
                return await cmd.ExecuteScalarAsync(cancellationToken) as string;
            });
        if (result is null)
            return InstanceActionOutcome.NotFound;
        if (!Guid.TryParse(result, out var requester) || requester != actorId)
            return InstanceActionOutcome.NotFound;
        await using var scope = await ApplicationScope.BeginAsync(ConnectionString(), "egx_workflows",
            applicationId, actorId, PartnerScope.Internal, cancellationToken);
        try
        {
            await AppendAuditAsync(scope, "workflow.instance.withdrawn", actorId,
                new()
                {
                    ["entity"] = entity,
                    ["recordId"] = recordId.ToString(),
                    ["reason"] = reason,
                }, cancellationToken);
            await scope.Transaction.CommitAsync(cancellationToken);
        }
        finally
        {
            await scope.DisposeAsync();
        }
        return InstanceActionOutcome.Withdrawn;
    }

    private static async Task<string?> StateAsync(NpgsqlConnection conn, Guid applicationId,
        string instanceId, CancellationToken cancellationToken)
    {
        await using var cmd = new NpgsqlCommand(
            "SELECT state FROM workflows.workflow_instances WHERE application_id = $1 AND instance_id = $2",
            conn);
        cmd.Parameters.AddWithValue(applicationId);
        cmd.Parameters.AddWithValue(instanceId);
        return await cmd.ExecuteScalarAsync(cancellationToken) as string;
    }

    // The start that produced the source instance carries the Entry Point, record and
    // Release the restart runs again. An instance with no start row cannot be restarted.
    private static async Task<(string EntryPoint, Guid? RecordId, int ReleaseNo)?> SourceAsync(
        NpgsqlConnection conn, Guid applicationId, string instanceId, CancellationToken cancellationToken)
    {
        await using var cmd = new NpgsqlCommand(
            """
            SELECT s.entry_point, s.record_id, s.release_no
            FROM workflows.workflow_instances i
            JOIN LATERAL (
                SELECT entry_point, record_id, release_no FROM workflows.workflow_starts
                WHERE application_id = i.application_id AND instance_id = i.instance_id
                ORDER BY created_at DESC LIMIT 1
            ) s ON true
            WHERE i.application_id = $1 AND i.instance_id = $2
            """, conn);
        cmd.Parameters.AddWithValue(applicationId);
        cmd.Parameters.AddWithValue(instanceId);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
            return null;
        return (reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetGuid(1), reader.GetInt32(2));
    }

    private static async Task<Guid?> ExistingStartAsync(NpgsqlConnection conn, Guid applicationId,
        string idempotencyKey, string instanceId, CancellationToken cancellationToken)
    {
        await using var cmd = new NpgsqlCommand(
            """
            SELECT start_id FROM workflows.instance_restarts
            WHERE application_id = $1 AND idempotency_key = $2 AND source_instance_id = $3
            """, conn);
        cmd.Parameters.AddWithValue(applicationId);
        cmd.Parameters.AddWithValue(idempotencyKey);
        cmd.Parameters.AddWithValue(instanceId);
        return await cmd.ExecuteScalarAsync(cancellationToken) is Guid startId ? startId : null;
    }

    private async Task AppendAuditAsync(ApplicationTransaction scope, string eventType, Guid actorId,
        Dictionary<string, string?> details, CancellationToken cancellationToken)
    {
        _ = audit ?? throw new InvalidOperationException(
            "The Audit module is required to audit an Admin action (ADR-0023).");
        await audit.RecordAsync(scope.Connection, scope.Transaction,
            new AuditEvent(eventType, actorId.ToString(), details), cancellationToken);
    }
}
