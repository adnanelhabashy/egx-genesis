using System.Diagnostics;
using System.Net;
using System.Text.Json;

namespace EgxGenesis.Api.Tests.Workflows;

public sealed class TwoHostElsaClusterFixture : IAsyncLifetime
{
    internal TwoHostElsaCluster Cluster { get; } = new(lockAcquisitionTimeoutSeconds: 1);

    public Task InitializeAsync() => Cluster.StartAsync();
    public Task DisposeAsync() => Cluster.DisposeAsync().AsTask();
}

[Collection("Postgres")]
public sealed class TwoHostElsaClusterTests(TwoHostElsaClusterFixture fixture)
    : IClassFixture<TwoHostElsaClusterFixture>, IAsyncLifetime
{
    public Task InitializeAsync() => fixture.Cluster.ResetDataAsync();
    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task Both_workers_honor_the_PostgreSQL_instance_lock_and_execute_the_activity_once()
    {
        var cluster = fixture.Cluster;
        var instance = (await cluster.HostA.RunAsync("start", nameof(P3WaitingWorkflow)))!;
        var bookmark = (await cluster.HostA.RunAsync("bookmark", instance))!;

        // The controller holds the same PostgreSQL advisory lock the distributed client
        // acquires. Direct bookmark runs avoid the separate lock in Elsa's stimulus resumer.
        var stopwatch = Stopwatch.StartNew();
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
        // Elsa retries the 1-second acquisition three more times with jittered backoff
        // (0.5/1/2 s), so ~6-9.5 s here; the production 10-second timeout takes ~42 s.
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(15), $"Took {stopwatch.Elapsed}.");
        Assert.Equal(TwoHostElsaWorker.WaitActivity, Assert.Single(await cluster.ActivitiesAsync(instance)).Activity);
    }

    [Fact]
    public async Task Quartz_fires_the_trigger_once_with_both_workers_live()
    {
        await using var cluster = new TwoHostElsaCluster(lockAcquisitionTimeoutSeconds: 1);
        await cluster.StartAsync();
        await RunQuartzTriggerAsync(cluster, crashSchedulingWorker: false);
    }

    [Fact]
    [Trait("Suite", "All")]
    public async Task Quartz_fires_the_trigger_once_after_a_crash()
    {
        await using var cluster = new TwoHostElsaCluster(lockAcquisitionTimeoutSeconds: 1);
        await cluster.StartAsync();
        await RunQuartzTriggerAsync(cluster, crashSchedulingWorker: true);
    }

    private async Task RunQuartzTriggerAsync(TwoHostElsaCluster cluster, bool crashSchedulingWorker)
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
        foreach (var worker in new[] { fixture.Cluster.HostA, fixture.Cluster.HostB })
        {
            var activities = JsonSerializer.Deserialize<string[]>((await worker.RunAsync("activities"))!)!;
            Assert.Contains("Elsa.Delay", activities);
            Assert.DoesNotContain(activities, name => name.Contains("UserTask", StringComparison.OrdinalIgnoreCase));
        }
    }

    [Fact]
    public async Task A_paused_Workflow_Instance_resumes_after_both_processes_restart()
    {
        await using var cluster = new TwoHostElsaCluster(lockAcquisitionTimeoutSeconds: 1);
        await cluster.StartAsync();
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

    // #83: both hosts run the timer worker, so a due reminder must be claimed by exactly one.
    [Fact]
    [Trait("Suite", "All")]
    public async Task Fires_once_two_hosts()
    {
        var cluster = fixture.Cluster;
        var taskId = Guid.NewGuid();
        var fireAt = new DateTimeOffset(2026, 1, 15, 9, 0, 0, TimeSpan.Zero);
        await cluster.SeedTimedTaskAsync(taskId, fireAt);
        var now = fireAt.AddMinutes(1).ToString("O");

        var replies = await Task.WhenAll(
            cluster.HostA.RunAsync("tick-timers", now),
            cluster.HostB.RunAsync("tick-timers", now));

        Assert.Equal(1, replies.Sum(reply => int.Parse(reply!)));
        Assert.Equal(1L, await cluster.SentRemindersAsync(taskId));
        // A later tick at the same instant sends nothing.
        Assert.Equal(0, int.Parse((await cluster.HostA.RunAsync("tick-timers", now))!));
        Assert.Equal(0, int.Parse((await cluster.HostB.RunAsync("tick-timers", now))!));
        Assert.Equal(1L, await cluster.SentRemindersAsync(taskId));
    }
}

[Collection("Postgres")]
public sealed class WorkerRefreshAuthorizationTests
{
    [Fact]
    public async Task Worker_host_rejects_unauthenticated_refresh()
    {
        await using var cluster = new TwoHostElsaCluster();
        await cluster.StartAsync();
        const string definition = nameof(P3WaitingWorkflow);
        foreach (var worker in new[] { cluster.HostA, cluster.HostB })
            Assert.Equal("P3 waiting", await worker.RunAsync("store-name", definition));
        await cluster.PublishNewVersionAsync(definition);

        Assert.Equal(HttpStatusCode.Unauthorized, await cluster.HostA.RefreshAsync(null));
        Assert.Equal(HttpStatusCode.Unauthorized, await cluster.HostA.RefreshAsync("wrong-token"));
        Assert.Equal(HttpStatusCode.Unauthorized, await cluster.HostB.RefreshAsync(null));
        Assert.Equal(HttpStatusCode.Unauthorized, await cluster.HostB.RefreshAsync("wrong-token"));
        foreach (var worker in new[] { cluster.HostA, cluster.HostB })
            Assert.Equal("P3 waiting", await worker.RunAsync("store-name", definition));
        Assert.Equal(HttpStatusCode.NoContent,
            await cluster.HostA.RefreshAsync(await cluster.InternalTokenAsync()));
    }
}
