using System.Net;
using System.Text.Json;

namespace EgxGenesis.Api.Tests.Workflows;

[Collection("Postgres")]
public sealed class TwoHostElsaClusterTests : IAsyncLifetime
{
    private readonly TwoHostElsaCluster cluster = new();

    public Task InitializeAsync() => cluster.StartAsync();
    public Task DisposeAsync() => cluster.DisposeAsync().AsTask();

    [Fact]
    public async Task Both_workers_honor_the_PostgreSQL_instance_lock_and_execute_the_activity_once()
    {
        var instance = (await cluster.HostA.RunAsync("start", nameof(P3WaitingWorkflow)))!;
        var bookmark = (await cluster.HostA.RunAsync("bookmark", instance))!;

        // The controller holds the same PostgreSQL advisory lock the distributed client
        // acquires. Direct bookmark runs avoid the separate lock in Elsa's stimulus resumer.
        await using (await cluster.HoldInstanceLockAsync(instance))
        {
            var replies = await Task.WhenAll(
                cluster.HostA.SendAsync("resume", instance, bookmark),
                cluster.HostB.SendAsync("resume", instance, bookmark));
            Assert.All(replies, reply => Assert.True(reply.Error == "TimeoutException",
                $"Expected a held instance lock. Worker returned {reply.Error ?? "success"}: {reply.Message}"));
            Assert.Empty(await cluster.ActivitiesAsync(instance));
        }

        // Both calls return before we count the Activity executions.
        await Task.WhenAll(
            cluster.HostA.RunAsync("resume", instance, bookmark),
            cluster.HostB.RunAsync("resume", instance, bookmark));
        Assert.Equal(TwoHostElsaWorker.WaitActivity, Assert.Single(await cluster.ActivitiesAsync(instance)).Activity);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Quartz_fires_the_trigger_once_with_both_workers_live_or_after_a_crash(bool crashSchedulingWorker)
    {
        var definition = crashSchedulingWorker ? nameof(P3CrashDelayWorkflow) : nameof(P3DelayWorkflow);
        var instance = (await cluster.HostA.RunAsync("start", definition))!;
        await Eventually.WaitAsync(async () => (await cluster.PendingTriggersAsync()).Count == 1, "the persisted Quartz trigger");
        var trigger = Assert.Single(await cluster.PendingTriggersAsync());

        if (crashSchedulingWorker)
        {
            await cluster.KillHostAAsync();
            Assert.True(await cluster.IsTriggerStillDueInFutureAsync(trigger), "The worker must be gone before the timer is due.");
            Assert.Empty(await cluster.FiringsAsync(trigger));
        }

        await Eventually.WaitAsync(async () => await cluster.HostB.RunAsync("status", instance) == "Finished",
            "the timer's Workflow Instance to finish");
        await Eventually.WaitAsync(() => cluster.IsTriggerDrainedAsync(trigger), "Quartz to finish processing the trigger");

        var firedOn = Assert.Single(await cluster.FiringsAsync(trigger));
        var activity = Assert.Single(await cluster.ActivitiesAsync(instance));
        Assert.Equal(TwoHostElsaWorker.DelayActivity, activity.Activity);
        if (crashSchedulingWorker)
        {
            Assert.Equal("host-b", firedOn);
            Assert.Equal("host-b", activity.Host);
        }
    }

    [Fact]
    public async Task Both_workers_offer_timers_with_Elsa_User_Tasks_disabled()
    {
        foreach (var worker in new[] { cluster.HostA, cluster.HostB })
        {
            var activities = JsonSerializer.Deserialize<string[]>((await worker.RunAsync("activities"))!)!;
            Assert.Contains("Elsa.Delay", activities);
            Assert.DoesNotContain(activities, name => name.Contains("UserTask", StringComparison.OrdinalIgnoreCase));
        }
    }

    [Fact]
    public async Task A_paused_Workflow_Instance_resumes_after_both_processes_restart()
    {
        var instance = (await cluster.HostA.RunAsync("start", nameof(P3WaitingWorkflow)))!;
        var bookmark = await cluster.HostA.RunAsync("bookmark", instance);
        var oldWorkers = new[] { cluster.HostA.ProcessId, cluster.HostB.ProcessId };

        await cluster.StopHostsAsync();
        await cluster.StartHostsAsync();
        Assert.DoesNotContain(cluster.HostA.ProcessId, oldWorkers);
        Assert.DoesNotContain(cluster.HostB.ProcessId, oldWorkers);

        Assert.Equal(bookmark, await cluster.HostB.RunAsync("bookmark", instance));
        await cluster.HostB.RunAsync("stimulus", instance);
        await Eventually.WaitAsync(async () => await cluster.HostB.RunAsync("status", instance) == "Finished",
            "the resumed Workflow Instance to finish");
        Assert.Equal(TwoHostElsaWorker.WaitActivity, Assert.Single(await cluster.ActivitiesAsync(instance)).Activity);
    }
}

[Collection("Postgres")]
public sealed class WorkerRefreshAuthorizationTests
{
    [Fact]
    public async Task Invalid_credentials_and_an_empty_configured_token_cannot_refresh_a_worker()
    {
        await using var cluster = new TwoHostElsaCluster(emptyPeerToken: true);
        await cluster.StartAsync();
        const string definition = nameof(P3WaitingWorkflow);
        foreach (var worker in new[] { cluster.HostA, cluster.HostB })
            Assert.Equal("P3 waiting", await worker.RunAsync("store-name", definition));
        await cluster.PublishNewVersionAsync(definition);

        Assert.Equal(HttpStatusCode.Unauthorized, await cluster.HostA.RefreshAsync(null));
        Assert.Equal(HttpStatusCode.Unauthorized, await cluster.HostA.RefreshAsync("wrong-token"));
        Assert.Equal(HttpStatusCode.Unauthorized, await cluster.HostB.RefreshAsync(null));
        Assert.Equal(HttpStatusCode.Unauthorized, await cluster.HostB.RefreshAsync(cluster.InternalToken));
        foreach (var worker in new[] { cluster.HostA, cluster.HostB })
            Assert.Equal("P3 waiting", await worker.RunAsync("store-name", definition));
    }
}
