using Microsoft.Extensions.Logging;

namespace EgxGenesis.Api.Tests.Spikes;

// A single worker reads the platform outbox and lets Elsa advance the Workflow.
internal sealed class ResumeOutboxWorker(ElsaCompletionSpike spike)
{
    public async Task TryResumeBookmarkAsync(ResumeRequest request)
    {
        if (await spike.HasBookmarkAsync(request.Task))
            await spike.ResumeAsync(request.Task, request.Outcome);
    }

    public async Task ReconcileAsync()
    {
        foreach (var request in await spike.ReadPendingResumesAsync())
        {
            var task = request.Task;
            try
            {
                await TryResumeBookmarkAsync(request);
            }
            catch (Exception error) when (error is not OperationCanceledException and not OutOfMemoryException and not StackOverflowException)
            {
                spike.Resolve<ILogger<ResumeOutboxWorker>>().LogWarning(
                    "Elsa resume for Human Task {HumanTaskId} failed with {ErrorType}.", task.Id, error.GetType().Name);
            }

            // This spike Workflow ends immediately after its one Human Task. Its persisted
            // successful finish distinguishes a lost acknowledgement from a missing bookmark.
            if (await spike.HasFinishedWorkflowAsync(task) && !await spike.HasBookmarkAsync(task))
                await spike.AcknowledgeAsync(task);
            else
                await spike.RecordUnresolvedResumeAsync(task);
        }
    }
}
