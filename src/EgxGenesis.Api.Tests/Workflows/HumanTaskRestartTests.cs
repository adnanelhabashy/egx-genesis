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
        Assert.Equal("Delivered", await cluster.ResumeStateAsync(task.Id));
        Assert.Single(await cluster.ActivitiesAsync(instance));
    }
}
