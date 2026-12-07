using System.Transactions;
using Elsa.Workflows.Helpers;
using Elsa.Workflows.Runtime;
using Elsa.Workflows.Runtime.Filters;
using Elsa.Workflows.Runtime.Models;
using Elsa.Workflows.Runtime.Requests;
using Medallion.Threading;

namespace EgxGenesis.Api.Tests.Spikes;

public sealed class ElsaCompletionTests : IAsyncLifetime
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);
    private readonly ElsaCompletionSpike spike = new();

    public Task InitializeAsync() => spike.InitializeAsync();

    public Task DisposeAsync() => spike.DisposeAsync();

    [Fact]
    public async Task Inline_resume_commits_or_rolls_back_with_the_task_and_outbox_but_runs_the_next_activity_inline()
    {
        var task = await spike.StartHumanTaskAsync();

        using (var transaction = BeginCompletion())
        {
            await spike.CompleteHumanTaskAsync(task);
            await spike.ResumeAsync(task);

            Assert.Equal(("Completed", "Pending"), await spike.ReadHumanTaskAsync(task));
            Assert.False(await spike.HasBookmarkAsync(task));
            var activity = await spike.Activities.Reader.ReadAsync().AsTask().WaitAsync(Timeout);
            Assert.True(activity.HasAmbientTransaction);
            Assert.Equal("Pending", activity.HumanTaskState);
            Assert.Equal(Guid.Empty, Transaction.Current!.TransactionInformation.DistributedIdentifier);
            // Leaving the scope without Complete simulates failure after all three writes.
        }

        Assert.Equal(("Pending", null), await spike.ReadHumanTaskAsync(task));
        Assert.True(await spike.HasBookmarkAsync(task));

        using (var transaction = BeginCompletion())
        {
            await spike.CompleteHumanTaskAsync(task);
            await spike.ResumeAsync(task);
            Assert.Equal(Guid.Empty, Transaction.Current!.TransactionInformation.DistributedIdentifier);
            transaction.Complete();
        }

        Assert.Equal(("Completed", "Pending"), await spike.ReadHumanTaskAsync(task));
        Assert.False(await spike.HasBookmarkAsync(task));
    }

    [Fact]
    public async Task Dispatch_resume_returns_independently_and_can_run_the_next_activity_before_commit()
    {
        var task = await spike.StartHumanTaskAsync();
        var allowActivityToFinish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        spike.AllowActivityToFinish = allowActivityToFinish.Task;

        try
        {
            using var transaction = BeginCompletion();
            await spike.CompleteHumanTaskAsync(task);
            var dispatcher = spike.Resolve<IWorkflowDispatcher>();
            var request = new DispatchResumeWorkflowsRequest(
                ActivityTypeNameHelper.GenerateTypeName<WaitForHumanTask>(),
                task.Id.ToString(),
                WorkflowInstanceId: task.WorkflowInstanceId);
            var response = await dispatcher.DispatchAsync(request, options: null).WaitAsync(Timeout);
            Assert.True(response.Succeeded);

            var activity = await spike.Activities.Reader.ReadAsync().AsTask().WaitAsync(Timeout);
            Assert.False(activity.HasAmbientTransaction);
            Assert.Equal("Pending", activity.HumanTaskState);
            // Roll back the caller while the background Activity is still blocked.
        }
        finally
        {
            allowActivityToFinish.TrySetResult();
        }

        await spike.WaitForFinishedWorkflowAsync(task, Timeout);
        Assert.Equal(("Pending", null), await spike.ReadHumanTaskAsync(task));
        Assert.False(await spike.HasBookmarkAsync(task));
    }

    [Fact]
    public async Task Elsa_bookmark_queue_enlists_but_leaves_the_bookmark_for_the_worker()
    {
        var task = await spike.StartHumanTaskAsync();
        var queue = spike.Resolve<IBookmarkQueue>();
        var store = spike.Resolve<IBookmarkQueueStore>();
        var item = new NewBookmarkQueueItem { BookmarkId = task.BookmarkId, WorkflowInstanceId = task.WorkflowInstanceId };
        var filter = new BookmarkQueueFilter { BookmarkId = task.BookmarkId };

        using (BeginCompletion())
        {
            await spike.CompleteHumanTaskAsync(task);
            await queue.EnqueueAsync(item).WaitAsync(Timeout);
            Assert.NotNull(await store.FindAsync(filter));
            Assert.True(await spike.HasBookmarkAsync(task));
            Assert.False(spike.Activities.Reader.TryRead(out _));
        }

        Assert.Null(await store.FindAsync(filter));
        Assert.Equal(("Pending", null), await spike.ReadHumanTaskAsync(task));
        Assert.True(await spike.HasBookmarkAsync(task));

        var allowActivityToFinish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        spike.AllowActivityToFinish = allowActivityToFinish.Task;
        try
        {
            using (var transaction = BeginCompletion())
            {
                await spike.CompleteHumanTaskAsync(task);
                await queue.EnqueueAsync(item).WaitAsync(Timeout);
                Assert.True(await spike.HasBookmarkAsync(task));
                transaction.Complete();
            }

            // The enqueue signal can arrive before the row is visible. Wake the worker again.
            await spike.Resolve<IBookmarkQueueSignaler>().TriggerAsync();
            var activity = await spike.Activities.Reader.ReadAsync().AsTask().WaitAsync(Timeout);
            Assert.Equal("Completed", activity.HumanTaskState);
            Assert.False(activity.HasAmbientTransaction);
            Assert.NotNull(await store.FindAsync(filter));
            Assert.True(await spike.HasBookmarkAsync(task));
        }
        finally
        {
            allowActivityToFinish.TrySetResult();
        }

        await spike.WaitForFinishedWorkflowAsync(task, Timeout);
        Assert.False(await spike.HasBookmarkAsync(task));
    }

    [Fact]
    public async Task Outbox_worker_resumes_after_commit_and_reconciles_a_lost_acknowledgment_without_replaying()
    {
        var task = await spike.StartHumanTaskAsync();
        var worker = new ResumeOutboxWorker(spike);

        using (var transaction = BeginCompletion())
        {
            await spike.CompleteHumanTaskAsync(task);
            using var suppress = new TransactionScope(TransactionScopeOption.Suppress, TransactionScopeAsyncFlowOption.Enabled);
            Assert.Empty(await spike.ReadPendingResumesAsync());
            Assert.False(spike.Activities.Reader.TryRead(out _));
            suppress.Complete();
        }

        Assert.Equal(("Pending", null), await spike.ReadHumanTaskAsync(task));
        Assert.True(await spike.HasBookmarkAsync(task));

        using (var transaction = BeginCompletion())
        {
            await spike.CompleteHumanTaskAsync(task);
            await spike.CompleteHumanTaskAsync(task, "Return"); // A duplicate cannot replace the committed outcome.
            transaction.Complete();
        }

        var request = Assert.Single(await spike.ReadPendingResumesAsync());
        Assert.Equal(new ResumeRequest(task, "Approve"), request);
        Assert.True(await spike.HasBookmarkAsync(task));

        // Run the worker outside the completion call and lose it before it acknowledges the row.
        await Task.Run(() => worker.TryResumeBookmarkAsync(request));
        var activity = await spike.Activities.Reader.ReadAsync().AsTask().WaitAsync(Timeout);
        Assert.False(activity.HasAmbientTransaction);
        Assert.Equal("Completed", activity.HumanTaskState);
        Assert.Equal("Approve", activity.Outcome);
        Assert.False(await spike.HasBookmarkAsync(task));
        Assert.Equal(("Completed", "Pending"), await spike.ReadHumanTaskAsync(task));

        var undispatchedTask = await spike.StartHumanTaskAsync();
        using (var transaction = BeginCompletion())
        {
            await spike.CompleteHumanTaskAsync(undispatchedTask, "Return");
            transaction.Complete();
        }

        await Task.Run(() => new ResumeOutboxWorker(spike).ReconcileAsync());
        await worker.TryResumeBookmarkAsync(request); // Redelivery after acknowledgement.
        Assert.Equal(("Completed", "Delivered"), await spike.ReadHumanTaskAsync(task));
        Assert.Equal(("Completed", "Delivered"), await spike.ReadHumanTaskAsync(undispatchedTask));
        var recovered = await spike.Activities.Reader.ReadAsync().AsTask().WaitAsync(Timeout);
        Assert.Equal(undispatchedTask.Id, recovered.HumanTaskId);
        Assert.Equal("Return", recovered.Outcome);
        Assert.Empty(await spike.ReadPendingResumesAsync());
        Assert.False(spike.Activities.Reader.TryRead(out _));
    }

    [Fact]
    public async Task Reconciliation_records_an_incident_when_a_missing_bookmark_cannot_be_confirmed_as_resumed()
    {
        var task = await spike.StartHumanTaskAsync();
        using (var transaction = BeginCompletion())
        {
            await spike.CompleteHumanTaskAsync(task);
            transaction.Complete();
        }
        await spike.ReplaceBookmarkReferenceAsync(task, Guid.NewGuid().ToString());

        var worker = new ResumeOutboxWorker(spike);
        await worker.ReconcileAsync();
        Assert.Equal(("Completed", "Pending"), await spike.ReadHumanTaskAsync(task));
        await worker.ReconcileAsync();
        await worker.ReconcileAsync();

        Assert.Equal(("Completed", "Incident"), await spike.ReadHumanTaskAsync(task));
        Assert.True(await spike.HasBookmarkAsync(task));
        Assert.Empty(await spike.ReadPendingResumesAsync());
        Assert.False(spike.Activities.Reader.TryRead(out _));
    }

    [Fact]
    public async Task Reconciliation_counts_resume_exceptions_and_continues_processing_other_requests()
    {
        var firstTask = await spike.StartHumanTaskAsync();
        var secondTask = await spike.StartHumanTaskAsync();
        using (var transaction = BeginCompletion())
        {
            await spike.CompleteHumanTaskAsync(firstTask);
            await spike.CompleteHumanTaskAsync(secondTask);
            transaction.Complete();
        }

        var pending = await spike.ReadPendingResumesAsync();
        Assert.Equal(2, pending.Count);
        var blockedTask = pending[0].Task;
        var otherTask = pending[1].Task;

        // Hold the same lease that Elsa's resumer acquires for a bookmark lookup.
        var filter = new BookmarkFilter { BookmarkId = blockedTask.BookmarkId };
        var locks = spike.Resolve<IDistributedLockProvider>();
        await using var lease = await locks.AcquireLockAsync($"workflow-resumer:{filter.GetHashableString()}");
        var worker = new ResumeOutboxWorker(spike);
        await worker.ReconcileAsync();

        Assert.Equal(("Completed", "Pending"), await spike.ReadHumanTaskAsync(blockedTask));
        Assert.Equal(("Completed", "Delivered"), await spike.ReadHumanTaskAsync(otherTask));

        await worker.ReconcileAsync();
        await worker.ReconcileAsync();
        Assert.Equal(("Completed", "Incident"), await spike.ReadHumanTaskAsync(blockedTask));
        Assert.True(await spike.HasBookmarkAsync(blockedTask));
        Assert.Empty(await spike.ReadPendingResumesAsync());
    }

    private static TransactionScope BeginCompletion() => new(
        TransactionScopeOption.Required,
        new TransactionOptions { IsolationLevel = IsolationLevel.ReadCommitted },
        TransactionScopeAsyncFlowOption.Enabled);
}
