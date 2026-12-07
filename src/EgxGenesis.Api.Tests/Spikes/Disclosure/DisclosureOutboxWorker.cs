using Elsa.Workflows.Management;
using Elsa.Workflows.Management.Filters;
using Elsa.Workflows.Runtime;
using Elsa.Workflows.Runtime.Filters;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace EgxGenesis.Api.Tests.Spikes.Disclosure;

// Each host polls the shared outbox and lets Elsa advance the Workflow after a committed
// completion (ADR-0013 outbox fallback, proven in gate P1). A batch is claimed with
// FOR UPDATE SKIP LOCKED and released before resuming, so the Workflow's own writes never
// wait on the claim; a crash leaves 'Claimed' rows that any live host reclaims after a
// short staleness bound. Elsa's PostgreSQL instance lock keeps a double resume from
// executing twice (gate P3); an unconfirmed resume is retried, then recorded as an Incident.
internal sealed class DisclosureOutboxWorker(IServiceProvider services, ILogger<DisclosureOutboxWorker> logger) : BackgroundService
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(100);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await ResumePendingAsync();
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                logger.LogWarning(exception, "The Disclosure outbox pass failed.");
            }

            await Task.Delay(PollInterval, stoppingToken);
        }
    }

    private async Task ResumePendingAsync()
    {
        var store = services.GetRequiredService<DisclosureStore>();
        await store.ReclaimStaleClaimsAsync();
        var batch = await store.ClaimOutboxBatchAsync();
        foreach (var row in batch)
        {
            try
            {
                await ResumeAsync(row);
                await store.AcknowledgeOutboxAsync(row.DisclosureId, row.Step);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                logger.LogWarning(exception, "Elsa resume for Disclosure step {Step} failed.", row.Step);
                if (await HasAdvancedAsync(row))
                    await store.AcknowledgeOutboxAsync(row.DisclosureId, row.Step);
                else
                    await store.RecordOutboxFailureAsync(row.DisclosureId, row.Step);
            }
        }
    }

    private async Task ResumeAsync(OutboxRow row)
    {
        var store = services.GetRequiredService<DisclosureStore>();
        await using var scope = services.CreateAsyncScope();
        var bookmarks = scope.ServiceProvider.GetRequiredService<IBookmarkStore>();
        var resumer = scope.ServiceProvider.GetRequiredService<IWorkflowResumer>();
        var disclosure = await store.ReadDisclosureAsync(row.DisclosureId);
        var bookmark = (await bookmarks.FindManyAsync(new BookmarkFilter { WorkflowInstanceId = disclosure.WorkflowInstanceId })).SingleOrDefault()
            ?? throw new InvalidOperationException("No active bookmark for the Disclosure instance.");
        // IWorkflowResumer runs the Workflow inline on this thread (gate P1), so the next
        // step's task row appears before this call returns.
        await resumer.ResumeAsync(bookmark.Id, new Dictionary<string, object> { ["Outcome"] = row.Outcome });
    }

    // The workflow finished and consumed its bookmarks: the resume was delivered even if the
    // acknowledgement was lost (gate P1's reconcile rule).
    private async Task<bool> HasAdvancedAsync(OutboxRow row)
    {
        var store = services.GetRequiredService<DisclosureStore>();
        await using var scope = services.CreateAsyncScope();
        var bookmarks = scope.ServiceProvider.GetRequiredService<IBookmarkStore>();
        var instances = scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
        var disclosure = await store.ReadDisclosureAsync(row.DisclosureId);
        if (disclosure.WorkflowInstanceId is not { } instanceId)
            return false;
        var instance = await instances.FindAsync(new WorkflowInstanceFilter { Id = instanceId });
        var hasBookmark = (await bookmarks.FindManyAsync(new BookmarkFilter { WorkflowInstanceId = instanceId })).Any();
        return instance?.SubStatus == Elsa.Workflows.WorkflowSubStatus.Finished && !hasBookmark;
    }
}
