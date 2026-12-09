using EgxGenesis.Persistence;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace EgxGenesis.Modules.Workflows;

public sealed record HumanTaskInfo(Guid Id, Guid ApplicationId, string Name, int Revision);
public enum TaskCompletionStatus { Completed, NotFound, Denied, StaleRevision }
public sealed record HumanTaskCompletion(TaskCompletionStatus Status, int Revision, string? Outcome = null);

// Indicative interface (ADR-0001); signatures are refined on the module's own ticket.
public interface IWorkflows
{
    Task<Guid> Start(string definitionId, Guid actorId);
    Task OpenTask(Guid applicationId, Guid taskId, Guid assigneeId, string name,
        string workflowInstanceId, string activityInstanceId, CancellationToken cancellationToken = default);
    Task<HumanTaskCompletion> CompleteTask(Guid applicationId, Guid taskId, Guid actorId,
        int revision, string outcome, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<HumanTaskInfo>> Inbox(Guid actorId, CancellationToken cancellationToken = default);
}

internal sealed class WorkflowsModule(Func<string> connectionString) : IWorkflows
{
    private string? resolved;

    public Task<Guid> Start(string definitionId, Guid actorId) => throw new NotImplementedException();

    public async Task OpenTask(Guid applicationId, Guid taskId, Guid assigneeId, string name,
        string workflowInstanceId, string activityInstanceId, CancellationToken cancellationToken = default) =>
        await ApplicationScope.RunAsync(ConnectionString(), applicationId, null, async conn =>
        {
            await using var cmd = new NpgsqlCommand(
                """
                INSERT INTO workflows.human_tasks
                    (id, application_id, assignee_id, name, workflow_instance_id, activity_instance_id)
                VALUES ($1, $2, $3, $4, $5, $6)
                """, conn);
            cmd.Parameters.AddWithValue(taskId);
            cmd.Parameters.AddWithValue(applicationId);
            cmd.Parameters.AddWithValue(assigneeId);
            cmd.Parameters.AddWithValue(name);
            cmd.Parameters.AddWithValue(workflowInstanceId);
            cmd.Parameters.AddWithValue(activityInstanceId);
            await cmd.ExecuteNonQueryAsync(cancellationToken);
            return 0;
        });

    public async Task<HumanTaskCompletion> CompleteTask(Guid applicationId, Guid taskId, Guid actorId,
        int revision, string outcome, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(outcome))
            throw new ArgumentException("A completion outcome is required.", nameof(outcome));

        return await ApplicationScope.RunAsync(ConnectionString(), applicationId, null, async conn =>
        {
            Guid? assignee;
            string state;
            int currentRevision;
            string? committedOutcome;
            bool member;
            await using (var read = new NpgsqlCommand(
                """
                SELECT assignee_id, state, revision, outcome,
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
                state = row.GetString(1);
                currentRevision = row.GetInt32(2);
                committedOutcome = row.IsDBNull(3) ? null : row.GetString(3);
                member = row.GetBoolean(4);
            }

            if (assignee != actorId || !member)
                return new HumanTaskCompletion(TaskCompletionStatus.Denied, currentRevision);
            if (currentRevision != revision)
                return new HumanTaskCompletion(TaskCompletionStatus.StaleRevision, currentRevision);
            if (state == "Completed")
                return new HumanTaskCompletion(TaskCompletionStatus.Completed, currentRevision, committedOutcome);
            if (state != "Pending")
                return new HumanTaskCompletion(TaskCompletionStatus.StaleRevision, currentRevision);

            await using var complete = new NpgsqlCommand(
                """
                WITH completed AS (
                    UPDATE workflows.human_tasks
                    SET state = 'Completed', revision = revision + 1, outcome = $4,
                        completed_by = $2, completed_at = now()
                    WHERE application_id = $1 AND id = $3 AND assignee_id = $2
                      AND state = 'Pending' AND revision = $5
                      AND EXISTS (SELECT 1 FROM access.application_memberships
                                  WHERE application_id = $1 AND user_id = $2)
                    RETURNING application_id, id
                )
                INSERT INTO workflows.resume_outbox (application_id, human_task_id, outcome)
                SELECT application_id, id, $4 FROM completed
                RETURNING human_task_id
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

    public async Task<IReadOnlyList<HumanTaskInfo>> Inbox(
        Guid actorId, CancellationToken cancellationToken = default) =>
        await ApplicationScope.RunAsync(ConnectionString(), null, actorId, async conn =>
        {
            await using var cmd = new NpgsqlCommand(
                """
                SELECT id, application_id, name, revision
                FROM workflows.human_tasks
                WHERE state = 'Pending'
                ORDER BY application_id, id
                """, conn);
            var tasks = new List<HumanTaskInfo>();
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                tasks.Add(new(reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2), reader.GetInt32(3)));
            return (IReadOnlyList<HumanTaskInfo>)tasks;
        });

    private string ConnectionString() => resolved ??= connectionString();
}

public static class WorkflowsModuleRegistration
{
    public static IServiceCollection AddWorkflowsModule(
        this IServiceCollection services, Func<IServiceProvider, string> connectionString)
        => services.AddSingleton<IWorkflows>(sp => new WorkflowsModule(() => connectionString(sp)));
}
