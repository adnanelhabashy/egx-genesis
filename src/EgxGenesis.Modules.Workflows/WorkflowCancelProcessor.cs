using Elsa.Common.Multitenancy;
using Elsa.Workflows.Runtime;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace EgxGenesis.Modules.Workflows;

public interface IWorkflowCancelProcessor
{
    Task ReconcileAsync(CancellationToken cancellationToken = default);
}

// Delivers the Admin's cancel requests (#74, ADR-0054). A pass claims a batch with
// FOR UPDATE SKIP LOCKED and COMMITS before cancelling in Elsa, so a second host skips rows
// another host holds and the cancelled instance never waits on this row. A host that dies
// after claiming leaves Claimed rows, which any live host reclaims after the staleness bound.
internal sealed class WorkflowCancelProcessor(string connection, IServiceProvider services)
    : IWorkflowCancelProcessor
{
    private const int BatchSize = 16;

    public async Task ReconcileAsync(CancellationToken cancellationToken = default)
    {
        await ReclaimStaleAsync(cancellationToken);
        foreach (var request in await ClaimPendingAsync(cancellationToken))
        {
            ITenantScope? tenant = null;
            try
            {
                // An Entry Point start lives in the Application's Elsa tenant (#178).
                tenant = services.GetRequiredService<ITenantScopeFactory>().CreateScope(new Tenant
                {
                    Id = request.ApplicationId.ToString(),
                    Name = request.ApplicationId.ToString(),
                });
                await tenant.ServiceProvider.GetRequiredService<IWorkflowCancellationService>()
                    .CancelWorkflowAsync(request.InstanceId, cancellationToken);
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                // The database is authoritative: the instance is cancelled here even when
                // Elsa no longer knows it (already gone, or another host finished it).
                services.GetRequiredService<ILogger<WorkflowCancelProcessor>>().LogWarning(
                    "Elsa cancel for Workflow Instance {InstanceId} failed with {ErrorType}.",
                    request.InstanceId, error.GetType().Name);
            }
            finally
            {
                if (tenant is IAsyncDisposable disposable)
                    await disposable.DisposeAsync();
                else
                    tenant?.ServiceScope.Dispose();
            }

            // Closes the instance, its open Human Tasks and the request in that order; a crash
            // between them leaves the request Claimed and the next pass repeats the cascade.
            await services.GetRequiredService<IWorkflows>().MarkInstanceAsync(request.ApplicationId,
                request.InstanceId, state: "Cancelled", cancelledBy: request.RequestedBy,
                cancellationToken: cancellationToken);
            await CompleteAsync(request, cancellationToken);
        }
    }

    private async Task<IReadOnlyList<CancelRequest>> ClaimPendingAsync(CancellationToken cancellationToken)
    {
        await using var database = new NpgsqlConnection(connection);
        await database.OpenAsync(cancellationToken);
        await using var transaction = await database.BeginTransactionAsync(cancellationToken);
        await DeclareWorkerAsync(database, transaction, cancellationToken);
        await using var command = new NpgsqlCommand(
            """
            WITH candidate AS (
                SELECT application_id, instance_id
                FROM workflows.instance_cancel_requests
                WHERE state = 'Pending'
                ORDER BY application_id, instance_id
                LIMIT $1
                FOR UPDATE SKIP LOCKED
            )
            UPDATE workflows.instance_cancel_requests request
            SET state = 'Claimed', claimed_at = now()
            FROM candidate
            WHERE request.application_id = candidate.application_id
              AND request.instance_id = candidate.instance_id
              AND request.state = 'Pending'
            RETURNING request.application_id, request.instance_id, request.requested_by
            """, database, transaction);
        command.Parameters.AddWithValue(BatchSize);
        var requests = new List<CancelRequest>();
        await using (var rows = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await rows.ReadAsync(cancellationToken))
                requests.Add(new(rows.GetGuid(0), rows.GetString(1), rows.GetGuid(2)));
        }
        await transaction.CommitAsync(cancellationToken);
        return requests;
    }

    // A host that died after claiming would otherwise hold the request forever.
    private async Task ReclaimStaleAsync(CancellationToken cancellationToken)
    {
        await using var database = new NpgsqlConnection(connection);
        await database.OpenAsync(cancellationToken);
        await using var transaction = await database.BeginTransactionAsync(cancellationToken);
        await DeclareWorkerAsync(database, transaction, cancellationToken);
        await using var command = new NpgsqlCommand(
            """
            UPDATE workflows.instance_cancel_requests SET state = 'Pending', claimed_at = NULL
            WHERE state = 'Claimed' AND claimed_at < now() - interval '60 seconds'
            """, database, transaction);
        await command.ExecuteNonQueryAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    private async Task CompleteAsync(CancelRequest request, CancellationToken cancellationToken)
    {
        await using var database = new NpgsqlConnection(connection);
        await database.OpenAsync(cancellationToken);
        await using var transaction = await database.BeginTransactionAsync(cancellationToken);
        await DeclareWorkerAsync(database, transaction, cancellationToken);
        await using var command = new NpgsqlCommand(
            """
            UPDATE workflows.instance_cancel_requests SET state = 'Done'
            WHERE application_id = $1 AND instance_id = $2 AND state = 'Claimed'
            """, database, transaction);
        command.Parameters.AddWithValue(request.ApplicationId);
        command.Parameters.AddWithValue(request.InstanceId);
        await command.ExecuteNonQueryAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    private static async Task DeclareWorkerAsync(
        NpgsqlConnection database, NpgsqlTransaction transaction, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            "SELECT set_config('app.resume_worker', 'on', true), set_config('app.partner_mode', 'internal', true)",
            database, transaction);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private sealed record CancelRequest(Guid ApplicationId, string InstanceId, Guid RequestedBy);
}
