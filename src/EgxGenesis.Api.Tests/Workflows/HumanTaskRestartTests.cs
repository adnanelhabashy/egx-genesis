using EgxGenesis.Modules.Workflows;

namespace EgxGenesis.Api.Tests.Workflows;

[Collection("Postgres")]
public sealed class HumanTaskRestartTests : IAsyncLifetime
{
    private readonly TwoHostElsaCluster cluster = new();

    public Task InitializeAsync() => cluster.StartAsync();
    public Task DisposeAsync() => cluster.DisposeAsync().AsTask();

    [Fact]
    public async Task An_unresolved_resume_becomes_an_incident_after_three_attempts()
    {
        var taskId = Guid.NewGuid();
        await cluster.SeedOrphanResumeAsync(taskId);

        await Eventually.WaitAsync(async () => await cluster.ResumeStateAsync(taskId) == "Incident",
            "the unresolved resume to become an Incident");

        Assert.Equal(3, await cluster.FailedResumeAttemptsAsync(taskId));
    }

    [Fact]
    public async Task Both_live_hosts_resume_a_completed_task_only_once()
    {
        await cluster.AddMembershipAsync(TwoHostElsaWorker.HumanTaskApplicationId,
            TwoHostElsaWorker.HumanTaskAssigneeId);
        var instance = (await cluster.HostA.RunAsync("start-human-task"))!;
        var task = await cluster.HumanTaskAsync(instance);

        var completion = await cluster.CompleteAsync(task.Id, task.Revision, "Accept");
        Assert.Equal(TaskCompletionStatus.Completed, completion.Status);

        await Eventually.WaitAsync(async () => await cluster.HostB.RunAsync("status", instance) == "Finished",
            "the completed Human Task's Workflow Instance to finish");
        await Eventually.WaitAsync(async () => await cluster.ResumeStateAsync(task.Id) == "Delivered",
            "the resume acknowledgement");
        Assert.Single(await cluster.ActivitiesAsync(instance));
    }

    [Fact]
    public async Task A_fresh_claim_is_not_stolen_and_a_dead_hosts_claim_is_reclaimed()
    {
        // A long poll interval keeps the background workers out of this deterministic test.
        await using var cluster = new TwoHostElsaCluster(resumePollInterval: "1.00:00:00");
        await cluster.StartAsync();
        var taskId = Guid.NewGuid();
        await cluster.SeedOrphanResumeAsync(taskId);

        await cluster.SetResumeClaimAsync(taskId, stale: false);
        await cluster.HostB.RunAsync("reconcile");
        Assert.Equal("Claimed", await cluster.ResumeStateAsync(taskId));
        Assert.Equal(0, await cluster.FailedResumeAttemptsAsync(taskId));

        await cluster.SetResumeClaimAsync(taskId, stale: true);
        await cluster.HostB.RunAsync("reconcile");
        Assert.Equal(1, await cluster.FailedResumeAttemptsAsync(taskId));
        Assert.Equal("Pending", await cluster.ResumeStateAsync(taskId));
    }

    [Fact]
    public async Task A_crash_between_the_task_row_and_the_bookmark_replays_without_a_duplicate()
    {
        await cluster.AddMembershipAsync(TwoHostElsaWorker.HumanTaskApplicationId,
            TwoHostElsaWorker.HumanTaskAssigneeId);
        var instance = (await cluster.HostA.RunAsync("start-replay-human-task"))!;
        await cluster.HostA.RunAsync("arm-crash");

        // The resumed execution commits the Human Task row, then the process dies before
        // Elsa commits the bookmark: the stimulus is still pending and can be replayed.
        await cluster.HostA.SendOnlyAsync("stimulus", instance);
        await Eventually.WaitAsync(async () => await cluster.HumanTaskCountAsync(instance) == 1,
            "the Human Task row from the crashing execution");
        await Eventually.WaitAsync(() => Task.FromResult(cluster.HostA.HasExited),
            "the worker to die after the Human Task row and before the bookmark");
        await cluster.ForgetDeadHostAAsync();

        Assert.Equal(1L, await cluster.HumanTaskCountAsync(instance));
        Assert.Empty(await cluster.ActivitiesAsync(instance));

        // The dead process's PostgreSQL session can still hold Elsa's instance lock for a
        // moment, so retry the stimulus until the replayed execution replaces the crashed
        // activity instance (rather than failing on the lock timeout).
        var crashed = await cluster.HumanTaskAsync(instance);
        await Eventually.WaitAsync(async () =>
        {
            await cluster.HostB.SendAsync("stimulus", instance);
            return (await cluster.HumanTaskAsync(instance)).ActivityInstanceId != crashed.ActivityInstanceId;
        }, "the replayed Human Task Activity to run");

        var task = await cluster.HumanTaskAsync(instance);
        Assert.Equal(1L, await cluster.HumanTaskCountAsync(instance));
        Assert.Equal("Pending", task.State);
        var completion = await cluster.CompleteAsync(task.Id, task.Revision, "Accept");
        Assert.Equal(TaskCompletionStatus.Completed, completion.Status);
        await Eventually.WaitAsync(async () => await cluster.HostB.RunAsync("status", instance) == "Finished",
            "the replayed Workflow Instance to finish");
        Assert.Single(await cluster.ActivitiesAsync(instance));
    }

    [Fact]
    public async Task A_completed_human_task_resumes_after_every_host_restarts_and_lost_ack_is_safe()
    {
        await cluster.AddMembershipAsync(TwoHostElsaWorker.HumanTaskApplicationId,
            TwoHostElsaWorker.HumanTaskAssigneeId);
        var instance = (await cluster.HostA.RunAsync("start-human-task"))!;
        var task = await cluster.HumanTaskAsync(instance);
        Assert.Equal("Pending", task.State);
        Assert.NotEqual("", task.ActivityInstanceId);
        Assert.False(await cluster.HasBookmarkIdColumnAsync());
        Assert.Equal(task.Id, Assert.Single(await cluster.InboxAsync(TwoHostElsaWorker.HumanTaskAssigneeId)).Id);
        var oldWorkers = new[] { cluster.HostA.ProcessId, cluster.HostB.ProcessId };

        await cluster.StopHostsAsync();
        var completion = await cluster.CompleteAsync(task.Id, 1, "Approve");
        Assert.Equal(TaskCompletionStatus.Completed, completion.Status);
        Assert.Equal("Pending", await cluster.ResumeStateAsync(task.Id));

        await cluster.StartHostsAsync();
        Assert.DoesNotContain(cluster.HostA.ProcessId, oldWorkers);
        Assert.DoesNotContain(cluster.HostB.ProcessId, oldWorkers);
        await Eventually.WaitAsync(async () => await cluster.HostB.RunAsync("status", instance) == "Finished",
            "the completed Human Task's Workflow Instance to finish");
        await Eventually.WaitAsync(async () => await cluster.ResumeStateAsync(task.Id) == "Delivered",
            "the resume acknowledgement");
        Assert.Single(await cluster.ActivitiesAsync(instance));

        await cluster.RequeueResumeAsync(task.Id);
        await cluster.HostB.RunAsync("reconcile");
        // Either this pass or a background pass on the other host claims and acknowledges it.
        await Eventually.WaitAsync(async () => await cluster.ResumeStateAsync(task.Id) == "Delivered",
            "the replayed request's acknowledgement");
        Assert.Single(await cluster.ActivitiesAsync(instance));
    }
}
