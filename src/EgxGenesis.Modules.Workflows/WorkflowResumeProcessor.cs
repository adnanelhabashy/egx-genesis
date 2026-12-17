using System.Diagnostics;
using ActivityKind = System.Diagnostics.ActivityKind;
using EgxGenesis.Modules.Integrations;
using EgxGenesis.Observability;
using Elsa.Common.Multitenancy;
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

// Delivers committed resume requests (#67). A pass claims a batch with FOR UPDATE SKIP
// LOCKED and COMMITS before resuming, so the resumed Workflow's own writes never wait on
// the outbox row (the cross-connection self-deadlock the P53 spike found). A host that dies
// mid-resume leaves Claimed rows, which any live host reclaims after the staleness bound;
// Elsa's instance lock and bookmark consumption keep the resume itself single.
internal sealed class WorkflowResumeProcessor(string connection, IServiceProvider services) : IWorkflowResumeProcessor
{
    private const int BatchSize = 16;
    private static readonly ActivitySource ActivitySource = new("EgxGenesis.Workflows");

    public async Task ReconcileAsync(CancellationToken cancellationToken = default)
    {
        await ReclaimStaleAsync(cancellationToken);
        foreach (var request in await ClaimPendingAsync(cancellationToken))
        {
            ActivityContext parent = default;
            var hasParent = request.TraceParent is { Length: > 0 } traceparent
                && ActivityContext.TryParse(traceparent, traceState: null, isRemote: true, out parent);
            using var activity = hasParent
                ? ActivitySource.StartActivity("workflow.resume", ActivityKind.Consumer, parent)
                : ActivitySource.StartActivity("workflow.resume", ActivityKind.Consumer);
            ITenantScope? tenant = null;
            try
            {
                // A Workflow an Entry Point started lives in the Application's Elsa tenant
                // (#178), so its bookmark and instance are invisible from the host tenant.
                // The bookmark names the owning tenant; find it tenant-agnostically and
                // resume inside that tenant. A Workflow outside any tenant (the two-host
                // cluster tests) resumes in the host.
                var bookmark = await services.GetRequiredService<IBookmarkStore>().FindAsync(
                    new BookmarkFilter
                    {
                        WorkflowInstanceId = request.WorkflowInstanceId,
                        ActivityInstanceId = request.ActivityInstanceId,
                        TenantAgnostic = true,
                    }, cancellationToken);
                // The bookmark is consumed before the host writes Delivered; if that write is
                // lost, the instance row is the only remaining record of its tenant.
                var tenantId = bookmark?.TenantId;
                if (string.IsNullOrEmpty(tenantId))
                    tenantId = await InstanceTenantAsync(request.WorkflowInstanceId, cancellationToken);
                if (tenantId is { Length: > 0 })
                    tenant = services.GetRequiredService<ITenantScopeFactory>().CreateScope(
                        new Tenant { Id = tenantId, Name = tenantId });
                var scoped = tenant?.ServiceProvider ?? services;
                if (bookmark is not null)
                {
                    // The step's outputs (#176): who completed it, with which outcome, when.
                    var input = new Dictionary<string, object> { ["Outcome"] = request.Outcome };
                    if (request.CompletedBy is { } completedBy)
                        input["CompletedBy"] = completedBy;
                    if (request.CompletedAt is { } completedAt)
                        input["CompletedAt"] = completedAt;
                    await scoped.GetRequiredService<IWorkflowResumer>().ResumeAsync(
                        bookmark.Id, input);
                    // A resume that faults the Activity (a missing or unknown outcome, #176)
                    // is a failed delivery, not an acknowledgement (#95, ADR-0040).
                    if (await IsFaultedAsync(scoped, request, cancellationToken))
                        throw new InvalidOperationException("The resumed Workflow Instance faulted.");
                }

                if (bookmark is not null || await HasFinishedAsync(scoped, request, cancellationToken))
                {
                    // The last resume finished the instance; the Admin list shows when (#74).
                    if (bookmark is null)
                        await services.GetRequiredService<IWorkflows>().MarkInstanceAsync(
                            request.ApplicationId, request.WorkflowInstanceId, state: "Finished",
                            finishedAt: DateTimeOffset.UtcNow, cancellationToken: cancellationToken);
                    await UpdateAsync(request, "Delivered", cancellationToken);
                }
                else
                {
                    var state = await UpdateAsync(request, null, cancellationToken);
                    if (state == "Incident") await OpenResumeIncidentAsync(request, cancellationToken);
                }
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                PlatformMetrics.ResumeFailures.Add(1);
                services.GetRequiredService<ILogger<WorkflowResumeProcessor>>().LogWarning(
                    "Elsa resume for Human Task {HumanTaskId} failed with {ErrorType}.",
                    request.HumanTaskId, error.GetType().Name);
                if (await HasFinishedAsync(tenant?.ServiceProvider ?? services, request, cancellationToken))
                    await UpdateAsync(request, "Delivered", cancellationToken);
                else
                {
                    var state = await UpdateAsync(request, null, cancellationToken);
                    if (state == "Incident") await OpenResumeIncidentAsync(request, cancellationToken);
                }
            }
            finally
            {
                // TenantScope restores the previous tenant only through its async dispose.
                if (tenant is IAsyncDisposable disposable)
                    await disposable.DisposeAsync();
                else
                    tenant?.ServiceScope.Dispose();
            }
        }
        await ProcessIncidentResumesAsync(cancellationToken);
    }

    private async Task OpenResumeIncidentAsync(ResumeRequest request, CancellationToken cancellationToken)
    {
        if (Incidents() is not { } incidents) return;
        try
        {
            await incidents.OpenAsync(request.ApplicationId, new IncidentSource(
                "resume_failed", $"resume:{request.HumanTaskId}",
                IncidentIdentity.ToGuid(request.WorkflowInstanceId), null, null, 3,
                "resume_failed", "resume_failed")
            {
                WorkflowInstanceRef = request.WorkflowInstanceId,
            }, cancellationToken);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            services.GetRequiredService<ILogger<WorkflowResumeProcessor>>().LogWarning(
                "Could not open the resume_failed Incident for Human Task {HumanTaskId}: {ErrorType}.",
                request.HumanTaskId, error.GetType().Name);
        }
    }

    // #95: Retry and Resolve of a data_operation Incident resume the suspended Activity's
    // bookmark. The latest action row decides whether the Activity re-runs or continues.
    private async Task ProcessIncidentResumesAsync(CancellationToken cancellationToken)
    {
        if (IncidentResumes() is not { } resumes) return;
        IReadOnlyList<IncidentResumeRequest> claimed;
        try { claimed = await resumes.ClaimResumesAsync(BatchSize, cancellationToken); }
        catch (InvalidOperationException) { return; }
        foreach (var request in claimed)
        {
            ITenantScope? tenant = null;
            try
            {
                var instanceId = await ResolveIncidentInstanceAsync(request, cancellationToken);
                if (instanceId is null) continue;
                var activityId = request.ActivityId ?? SourceSegment(request.SourceKey, "data_operation", 1);
                var bookmark = await services.GetRequiredService<IBookmarkStore>().FindAsync(
                    new BookmarkFilter
                    {
                        WorkflowInstanceId = instanceId,
                        Name = $"data-operation:{activityId}",
                        TenantAgnostic = true,
                    }, cancellationToken);
                if (bookmark is null) continue;
                var tenantId = bookmark.TenantId;
                if (string.IsNullOrEmpty(tenantId))
                    tenantId = await InstanceTenantAsync(instanceId, cancellationToken);
                if (tenantId is { Length: > 0 })
                    tenant = services.GetRequiredService<ITenantScopeFactory>().CreateScope(
                        new Tenant { Id = tenantId, Name = tenantId });
                var scoped = tenant?.ServiceProvider ?? services;
                await scoped.GetRequiredService<IWorkflowResumer>().ResumeAsync(bookmark.Id,
                    new Dictionary<string, object> { ["Action"] = request.Action });
                var instance = await scoped.GetRequiredService<IWorkflowInstanceStore>().FindAsync(
                    new WorkflowInstanceFilter { Id = instanceId }, cancellationToken);
                if (instance?.SubStatus == WorkflowSubStatus.Finished)
                    await services.GetRequiredService<IWorkflows>().MarkInstanceAsync(
                        request.ApplicationId, instanceId, state: "Finished",
                        finishedAt: DateTimeOffset.UtcNow, cancellationToken: cancellationToken);
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                services.GetRequiredService<ILogger<WorkflowResumeProcessor>>().LogWarning(
                    "Incident resume for {IncidentId} failed with {ErrorType}.",
                    request.IncidentId, error.GetType().Name);
            }
            finally
            {
                if (tenant is IAsyncDisposable disposable)
                    await disposable.DisposeAsync();
                else
                    tenant?.ServiceScope.Dispose();
            }
        }
    }

    private async Task<string?> ResolveIncidentInstanceAsync(IncidentResumeRequest request,
        CancellationToken cancellationToken)
    {
        var raw = SourceSegment(request.SourceKey, "data_operation", 0)
            ?? request.WorkflowInstanceId?.ToString();
        if (string.IsNullOrWhiteSpace(raw)) return null;
        await using var database = new NpgsqlConnection(connection);
        await database.OpenAsync(cancellationToken);
        foreach (var candidate in new[]
                 {
                     raw,
                     request.WorkflowInstanceId?.ToString("N"),
                 }.Where(value => !string.IsNullOrWhiteSpace(value)).Distinct(StringComparer.Ordinal))
        {
            await using var command = new NpgsqlCommand(
                """
                SELECT "Id" FROM "Elsa"."WorkflowInstances"
                WHERE "Id" = $1 OR replace("Id", '-', '') = replace($1, '-', '')
                LIMIT 1
                """, database);
            command.Parameters.AddWithValue(candidate!);
            if (await command.ExecuteScalarAsync(cancellationToken) is string found) return found;
        }
        return raw;
    }

    // Hosts built without the Integrations connection (tests that run only Workflows) have
    // no Incident sink; the resume loop still works without claiming Incident resumes.
    private IIncidents? Incidents()
    {
        try { return services.GetService<IIncidents>(); }
        catch (InvalidOperationException) { return null; }
    }

    private IIncidentResumes? IncidentResumes()
    {
        try { return services.GetService<IIncidentResumes>(); }
        catch (InvalidOperationException) { return null; }
    }

    private static string? SourceSegment(string sourceKey, string kind, int index)
    {
        var prefix = kind + ":";
        if (!sourceKey.StartsWith(prefix, StringComparison.Ordinal)) return null;
        var parts = sourceKey[prefix.Length..].Split(':', 3);
        return index < parts.Length && parts[index].Length > 0 ? parts[index] : null;
    }

    // Elsa 3.7.1's WorkflowInstanceFilter has no TenantAgnostic switch (checked against the
    // pinned package), so this one column is the tenant-agnostic instance read. The runtime
    // role SELECTs the Elsa tables; the outbox queries already use the same connection.
    private async Task<string?> InstanceTenantAsync(string workflowInstanceId,
        CancellationToken cancellationToken)
    {
        await using var database = new NpgsqlConnection(connection);
        await database.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "SELECT \"TenantId\" FROM \"Elsa\".\"WorkflowInstances\" WHERE \"Id\" = $1", database);
        command.Parameters.AddWithValue(workflowInstanceId);
        return await command.ExecuteScalarAsync(cancellationToken) as string;
    }

    private static async Task<bool> IsFaultedAsync(IServiceProvider scoped, ResumeRequest request,
        CancellationToken cancellationToken)
    {
        var instance = await scoped.GetRequiredService<IWorkflowInstanceStore>().FindAsync(
            new WorkflowInstanceFilter { Id = request.WorkflowInstanceId }, cancellationToken);
        return instance?.SubStatus == WorkflowSubStatus.Faulted;
    }

    private static async Task<bool> HasFinishedAsync(IServiceProvider scoped, ResumeRequest request,
        CancellationToken cancellationToken)
    {
        var instance = await scoped.GetRequiredService<IWorkflowInstanceStore>().FindAsync(
            new WorkflowInstanceFilter { Id = request.WorkflowInstanceId }, cancellationToken);
        if (instance?.SubStatus != WorkflowSubStatus.Finished)
            return false;
        return await scoped.GetRequiredService<IBookmarkStore>().FindAsync(
            new BookmarkFilter
            {
                WorkflowInstanceId = request.WorkflowInstanceId,
                ActivityInstanceId = request.ActivityInstanceId,
            }, cancellationToken) is null;
    }

    // Claimed and committed before any Elsa call: a second host skips rows another host holds.
    private async Task<IReadOnlyList<ResumeRequest>> ClaimPendingAsync(CancellationToken cancellationToken)
    {
        await using var database = new NpgsqlConnection(connection);
        await database.OpenAsync(cancellationToken);
        await using var transaction = await database.BeginTransactionAsync(cancellationToken);
        await DeclareWorkerAsync(database, transaction, cancellationToken);
        await using var command = new NpgsqlCommand(
            """
            WITH candidate AS (
                SELECT outbox.application_id, outbox.human_task_id
                FROM workflows.resume_outbox outbox
                WHERE outbox.state = 'Pending'
                ORDER BY outbox.application_id, outbox.human_task_id
                LIMIT $1
                FOR UPDATE SKIP LOCKED
            )
            UPDATE workflows.resume_outbox outbox
            SET state = 'Claimed', claimed_at = now()
            FROM candidate, workflows.human_tasks task
            WHERE outbox.application_id = candidate.application_id
              AND outbox.human_task_id = candidate.human_task_id
              AND task.application_id = outbox.application_id
              AND task.id = outbox.human_task_id
              AND outbox.state = 'Pending'
            RETURNING outbox.application_id, outbox.human_task_id, task.workflow_instance_id,
                      task.activity_instance_id, outbox.outcome, task.completed_by, task.completed_at,
                      outbox.traceparent
            """, database, transaction);
        command.Parameters.AddWithValue(BatchSize);
        var requests = new List<ResumeRequest>();
        await using (var rows = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await rows.ReadAsync(cancellationToken))
                requests.Add(new(rows.GetGuid(0), rows.GetGuid(1), rows.GetString(2), rows.GetString(3),
                    rows.GetString(4), rows.IsDBNull(5) ? null : rows.GetGuid(5),
                    rows.IsDBNull(6) ? null : rows.GetFieldValue<DateTimeOffset>(6),
                    rows.IsDBNull(7) ? null : rows.GetString(7)));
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
            UPDATE workflows.resume_outbox SET state = 'Pending', claimed_at = NULL
            WHERE state = 'Claimed' AND claimed_at < now() - interval '60 seconds'
            """, database, transaction);
        await command.ExecuteNonQueryAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    private async Task<string?> UpdateAsync(ResumeRequest request, string? delivered,
        CancellationToken cancellationToken)
    {
        await using var database = new NpgsqlConnection(connection);
        await database.OpenAsync(cancellationToken);
        await using var transaction = await database.BeginTransactionAsync(cancellationToken);
        await DeclareWorkerAsync(database, transaction, cancellationToken);
        await using var command = new NpgsqlCommand(
            delivered is null
                ? """
                  UPDATE workflows.resume_outbox
                  SET failed_attempts = failed_attempts + 1, claimed_at = NULL,
                      state = CASE WHEN failed_attempts + 1 >= 3 THEN 'Incident' ELSE 'Pending' END
                  WHERE application_id = $1 AND human_task_id = $2 AND state = 'Claimed'
                  RETURNING state
                  """
                : """
                  UPDATE workflows.resume_outbox SET state = 'Delivered'
                  WHERE application_id = $1 AND human_task_id = $2 AND state = 'Claimed'
                  RETURNING state
                  """, database, transaction);
        command.Parameters.AddWithValue(request.ApplicationId);
        command.Parameters.AddWithValue(request.HumanTaskId);
        var state = await command.ExecuteScalarAsync(cancellationToken) as string;
        await transaction.CommitAsync(cancellationToken);
        return state;
    }

    private static async Task DeclareWorkerAsync(
        NpgsqlConnection database, NpgsqlTransaction transaction, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            "SELECT set_config('app.resume_worker', 'on', true), set_config('app.partner_mode', 'internal', true)",
            database, transaction);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private sealed record ResumeRequest(Guid ApplicationId, Guid HumanTaskId,
        string WorkflowInstanceId, string ActivityInstanceId, string Outcome,
        Guid? CompletedBy = null, DateTimeOffset? CompletedAt = null, string? TraceParent = null);
}
