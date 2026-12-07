using EgxGenesis.Api.Tests.Spikes.TwoHosts;
using static EgxGenesis.Api.Tests.Spikes.TwoHosts.TwoHostElsaCluster;

namespace EgxGenesis.Api.Tests.Spikes;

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
        var instance = (await cluster.HostA.RunAsync("start", nameof(P3DelayWorkflow)))!;
        await WaitUntilAsync(async () => (await cluster.PendingTriggersAsync()).Count == 1, "the persisted Quartz trigger");
        var trigger = Assert.Single(await cluster.PendingTriggersAsync());

        if (crashSchedulingWorker)
        {
            await cluster.KillHostAAsync();
            Assert.True(await cluster.IsTriggerStillDueInFutureAsync(trigger), "The worker must be gone before the timer is due.");
            Assert.Empty(await cluster.FiringsAsync(trigger));
        }

        await WaitUntilAsync(async () => await cluster.HostB.RunAsync("status", instance) == "Finished",
            "the timer's Workflow Instance to finish");
        await WaitUntilAsync(() => cluster.IsTriggerDrainedAsync(trigger), "Quartz to finish processing the trigger");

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
        await WaitUntilAsync(async () => await cluster.HostB.RunAsync("status", instance) == "Finished",
            "the resumed Workflow Instance to finish");
        Assert.Equal(TwoHostElsaWorker.WaitActivity, Assert.Single(await cluster.ActivitiesAsync(instance)).Activity);
    }

    [Fact]
    public async Task The_refresh_hook_reloads_both_caches_on_each_worker_for_new_Workflow_Instances()
    {
        const string definition = nameof(P3WaitingWorkflow);
        var hosts = new[] { cluster.HostA, cluster.HostB };
        var warmA = (await cluster.HostA.RunAsync("start", definition))!;
        var originalVersion = await cluster.InstanceVersionAsync(warmA);

        foreach (var host in hosts)
        {
            Assert.Equal("P3 waiting", await host.RunAsync("store-name", definition));
            await AssertNewInstanceVersionAsync(host, originalVersion);
        }

        var releasedVersion = await cluster.PublishNewVersionAsync(definition);
        foreach (var host in hosts)
            await AssertNewInstanceVersionAsync(host, originalVersion);

        // Check each eviction in isolation before applying the actual combined hook.
        await cluster.HostA.RunAsync("refresh", definition, "store");
        await cluster.HostB.RunAsync("refresh", definition, "service");
        await AssertNewInstanceVersionAsync(cluster.HostA, originalVersion);
        await AssertNewInstanceVersionAsync(cluster.HostB, originalVersion);

        foreach (var host in hosts)
        {
            await host.RunAsync("refresh", definition, "both");
            await AssertNewInstanceVersionAsync(host, releasedVersion);
            Assert.Equal("P3 released v2", await host.RunAsync("store-name", definition));
        }

        // A Version that was already running remains pinned after refresh.
        var bookmark = (await cluster.HostB.RunAsync("bookmark", warmA))!;
        await cluster.HostB.RunAsync("resume", warmA, bookmark);
        Assert.Equal(TwoHostElsaWorker.WaitActivity, Assert.Single(await cluster.ActivitiesAsync(warmA)).Activity);
        Assert.Equal(originalVersion, await cluster.InstanceVersionAsync(warmA));

        async Task AssertNewInstanceVersionAsync(ClusterHost host, string expected)
        {
            var instance = (await host.RunAsync("start", definition))!;
            Assert.Equal(expected, await cluster.InstanceVersionAsync(instance));
        }
    }
}
