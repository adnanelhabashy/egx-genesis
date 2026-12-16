using EgxGenesis.Modules.Access;
using EgxGenesis.Persistence;
using Npgsql;

namespace EgxGenesis.Modules.Workflows;

/// <summary>One completed step of a Business Record's life (#239): only completion events are
/// steps — claim, release, reassignment, refusal and escalation are not.</summary>
public sealed record RecordStep(DateTimeOffset At, string Step, Guid? ActorId, string? Outcome,
    string? Comment = null);

public interface IWorkflowHistory
{
    /// <summary>The Record's completed steps in order. The caller's Partner scope is resolved
    /// server-side (#77), so another Partner's steps are never read.</summary>
    Task<IReadOnlyList<RecordStep>> RecordStepsAsync(Guid applicationId, Guid recordId, Guid actorId,
        IReadOnlyCollection<string> groups, CancellationToken cancellationToken = default);
}

internal sealed class WorkflowHistory(Func<string> connectionString, IPartnerScope partnerScope) : IWorkflowHistory
{
    private string? resolved;

    private string ConnectionString() => resolved ??= connectionString();

    public async Task<IReadOnlyList<RecordStep>> RecordStepsAsync(Guid applicationId, Guid recordId,
        Guid actorId, IReadOnlyCollection<string> groups, CancellationToken cancellationToken = default)
    {
        groups ??= [];
        // ADR-0022 / #77: the Partner is resolved from access.partner_users on every request;
        // the RESTRICTIVE partner_scope policy on human_tasks then hides another Partner's steps.
        var partner = await partnerScope.ResolveAsync(applicationId, actorId, groups, cancellationToken);
        return await ApplicationScope.RunAsync(ConnectionString(), applicationId, actorId, partner, async conn =>
        {
            await using var cmd = new NpgsqlCommand(
                """
                SELECT e.occurred_at, t.name, e.actor_id, e.outcome, e.comment
                FROM workflows.human_task_events e
                JOIN workflows.human_tasks t
                  ON t.application_id = e.application_id AND t.id = e.human_task_id
                WHERE e.application_id = $1
                  AND t.record_id = $2
                  AND e.outcome IS NOT NULL
                ORDER BY e.occurred_at, e.seq
                """, conn);
            cmd.Parameters.AddWithValue(applicationId);
            cmd.Parameters.AddWithValue(recordId);
            var steps = new List<RecordStep>();
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                steps.Add(new RecordStep(reader.GetFieldValue<DateTimeOffset>(0), reader.GetString(1),
                    reader.IsDBNull(2) ? null : reader.GetGuid(2),
                    reader.IsDBNull(3) ? null : reader.GetString(3),
                    reader.IsDBNull(4) ? null : reader.GetString(4)));
            return (IReadOnlyList<RecordStep>)steps;
        }, groups);
    }
}
