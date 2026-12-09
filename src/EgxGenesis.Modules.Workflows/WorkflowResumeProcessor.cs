using Elsa.Workflows;
using Elsa.Workflows.Management;
using Elsa.Workflows.Management.Filters;
using Elsa.Workflows.Runtime;
using Elsa.Workflows.Runtime.Filters;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace EgxGenesis.Modules.Workflows;

public interface IWorkflowResumeProcessor
{
    Task ReconcileAsync(CancellationToken cancellationToken = default);
}

internal sealed class WorkflowResumeProcessor(string connection, IServiceProvider services) : IWorkflowResumeProcessor
{
    public async Task ReconcileAsync(CancellationToken cancellationToken = default)
    {
        foreach (var request in await PendingAsync(cancellationToken))
        {
            try
            {
                await using var scope = services.CreateAsyncScope();
                var filter = new BookmarkFilter
                {
                    WorkflowInstanceId = request.WorkflowInstanceId,
                    ActivityInstanceId = request.ActivityInstanceId,
                };
                var bookmark = await scope.ServiceProvider.GetRequiredService<IBookmarkStore>()
                    .FindAsync(filter, cancellationToken);
                if (bookmark is not null)
                {
                    await scope.ServiceProvider.GetRequiredService<IWorkflowResumer>().ResumeAsync(bookmark.Id,
                        new Dictionary<string, object> { ["Outcome"] = request.Outcome });
                }

                if (bookmark is not null || await HasFinishedAsync(request, cancellationToken))
                    await UpdateAsync(request, "Delivered", cancellationToken);
                else
                    await UpdateAsync(request, null, cancellationToken);
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                services.GetRequiredService<ILogger<WorkflowResumeProcessor>>().LogWarning(
                    "Elsa resume for Human Task {HumanTaskId} failed with {ErrorType}.",
                    request.HumanTaskId, error.GetType().Name);
                if (await HasFinishedAsync(request, cancellationToken))
                    await UpdateAsync(request, "Delivered", cancellationToken);
                else
                    await UpdateAsync(request, null, cancellationToken);
            }
        }
    }

    private async Task<bool> HasFinishedAsync(ResumeRequest request, CancellationToken cancellationToken)
    {
        await using var scope = services.CreateAsyncScope();
        var instance = await scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>().FindAsync(
            new WorkflowInstanceFilter { Id = request.WorkflowInstanceId }, cancellationToken);
        if (instance?.SubStatus != WorkflowSubStatus.Finished)
            return false;
        return await scope.ServiceProvider.GetRequiredService<IBookmarkStore>().FindAsync(
            new BookmarkFilter
            {
                WorkflowInstanceId = request.WorkflowInstanceId,
                ActivityInstanceId = request.ActivityInstanceId,
            }, cancellationToken) is null;
    }

    private async Task<IReadOnlyList<ResumeRequest>> PendingAsync(CancellationToken cancellationToken)
    {
        await using var database = new NpgsqlConnection(connection);
        await database.OpenAsync(cancellationToken);
        await using var transaction = await database.BeginTransactionAsync(cancellationToken);
        await DeclareWorkerAsync(database, transaction, cancellationToken);
        await using var command = new NpgsqlCommand(
            """
            SELECT outbox.application_id, outbox.human_task_id, task.workflow_instance_id,
                   task.activity_instance_id, outbox.outcome
            FROM workflows.resume_outbox outbox
            JOIN workflows.human_tasks task
              ON task.application_id = outbox.application_id AND task.id = outbox.human_task_id
            WHERE outbox.state = 'Pending'
            ORDER BY outbox.application_id, outbox.human_task_id
            """, database, transaction);
        var requests = new List<ResumeRequest>();
        await using (var rows = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await rows.ReadAsync(cancellationToken))
                requests.Add(new(rows.GetGuid(0), rows.GetGuid(1), rows.GetString(2), rows.GetString(3), rows.GetString(4)));
        }
        await transaction.CommitAsync(cancellationToken);
        return requests;
    }

    private async Task UpdateAsync(ResumeRequest request, string? delivered, CancellationToken cancellationToken)
    {
        await using var database = new NpgsqlConnection(connection);
        await database.OpenAsync(cancellationToken);
        await using var transaction = await database.BeginTransactionAsync(cancellationToken);
        await DeclareWorkerAsync(database, transaction, cancellationToken);
        await using var command = new NpgsqlCommand(
            delivered is null
                ? """
                  UPDATE workflows.resume_outbox
                  SET failed_attempts = failed_attempts + 1,
                      state = CASE WHEN failed_attempts + 1 >= 3 THEN 'Incident' ELSE 'Pending' END
                  WHERE application_id = $1 AND human_task_id = $2 AND state = 'Pending'
                  """
                : """
                  UPDATE workflows.resume_outbox SET state = 'Delivered'
                  WHERE application_id = $1 AND human_task_id = $2 AND state = 'Pending'
                  """, database, transaction);
        command.Parameters.AddWithValue(request.ApplicationId);
        command.Parameters.AddWithValue(request.HumanTaskId);
        await command.ExecuteNonQueryAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    private static async Task DeclareWorkerAsync(
        NpgsqlConnection database, NpgsqlTransaction transaction, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            "SELECT set_config('app.resume_worker', 'on', true)", database, transaction);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private sealed record ResumeRequest(Guid ApplicationId, Guid HumanTaskId,
        string WorkflowInstanceId, string ActivityInstanceId, string Outcome);
}
