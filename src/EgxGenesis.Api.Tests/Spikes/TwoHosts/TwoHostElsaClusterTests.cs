using EgxGenesis.Api.Tests.Spikes.TwoHosts;

namespace EgxGenesis.Api.Tests.Spikes;

/// <summary>
/// Phase 0 gate P3 (issue #45): Elsa on two identical hosts (ADR-0033, ADR-0044, ADR-0045).
/// A shared PostgreSQL database provides the coordination — advisory locks for the
/// distributed runtime, a clustered Quartz job store for timers — with no broker.
/// </summary>
public sealed class TwoHostElsaClusterTests(TwoHostElsaCluster cluster) : IClassFixture<TwoHostElsaCluster>, IAsyncLifetime
{
    public Task InitializeAsync() => cluster.EnsureHostsRunningAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task Both_hosts_join_one_quartz_cluster()
    {
        // One shared job store, two live scheduler instances: the prerequisite for
        // every other P3 test to mean anything.
        // Stale rows of stopped nodes linger until the cluster reaps them; what matters
        // is that both live hosts registered in the shared job store.
        await cluster.WaitUntilAsync(async () => await cluster.QuartzSchedulerCountAsync() >= 2);
    }

    [Fact]
    public async Task The_same_stimulus_on_both_hosts_executes_the_step_once()
    {
        var instanceId = await cluster.StartWorkflowOnAsync(cluster.HostA, nameof(P3WaitingWorkflow));

        // The workflow is paused at its bookmark. Now deliver the same external event
        // to both hosts at the same time — twice each — the way a duplicated delivery
        // or a load-balanced retry would.
        // A delivery race may legitimately fail some senders (the bookmark is gone);
        // the proof is the step count, not each sender's exit code.
        var sends = new[]
        {
            (cluster.HostA, instanceId), (cluster.HostA, instanceId),
            (cluster.HostB, instanceId), (cluster.HostB, instanceId),
        };
        await Task.WhenAll(sends.Select(async send =>
        {
            try { await TwoHostElsaCluster.SendStimulusAsync(send.Item1, send.Item2, "P3Event"); }
            catch { /* observed below through the step log */ }
        }));

        await cluster.WaitUntilAsync(async () => await cluster.CountStepsAsync(instanceId, "after-wait") > 0);

        // Exactly one execution, on exactly one host.
        var steps = await cluster.StepsAsync(instanceId);
        var step = Assert.Single(steps);
        Assert.Equal("after-wait", step.Step);
    }

    [Fact]
    public async Task A_timer_fires_once_across_the_cluster_even_if_its_host_dies()
    {
        var instanceId = await cluster.StartWorkflowOnAsync(cluster.HostA, nameof(P3DelayWorkflow));

        // The delay's Quartz trigger is durable, in the shared job store — not in
        // host A's memory.
        await cluster.WaitUntilAsync(async () => await cluster.QuartzPendingTriggerCountAsync() >= 1);

        // Host A — the host that started the instance — goes down entirely.
        await cluster.StopHostAAsync();

        // The cluster still fires the timer exactly once, and host B finishes the instance.
        await cluster.WaitUntilAsync(async () => await cluster.CountStepsAsync(instanceId, "after-delay") > 0);
        var steps = await cluster.StepsAsync(instanceId);
        var step = Assert.Single(steps);
        Assert.Equal(("after-delay", "host-b"), (step.Step, step.Host));
    }

    [Fact]
    public async Task A_paused_workflow_resumes_after_both_hosts_restart()
    {
        var instanceId = await cluster.StartWorkflowOnAsync(cluster.HostA, nameof(P3WaitingWorkflow));

        // Both hosts go down while the workflow is paused at its bookmark.
        await cluster.RestartHostsAsync();

        // The stimulus arrives at the restarted cluster and the workflow resumes.
        await TwoHostElsaCluster.SendStimulusAsync(cluster.HostB, instanceId, "P3Event");
        await cluster.WaitUntilAsync(async () => await cluster.CountStepsAsync(instanceId, "after-wait") > 0);

        var step = Assert.Single(await cluster.StepsAsync(instanceId));
        Assert.Equal("after-wait", step.Step);
    }

    [Fact]
    public async Task The_refresh_hook_reloads_a_released_definition_on_each_host()
    {
        // ADR-0045: a Release import writes new definition truth to the database; each
        // host must clear its cache when the refresh Endpoint calls it.
        const string definitionId = nameof(P3DelayWorkflow);

        // Warm both hosts' definition caches with the current published version.
        var originalA = await cluster.DefinitionNameOnHostAsync(cluster.HostA, definitionId);
        var originalB = await cluster.DefinitionNameOnHostAsync(cluster.HostB, definitionId);
        Assert.Equal(originalA, originalB);

        // The Release import happens behind every host's back.
        await cluster.RenameDefinitionInDatabaseAsync(definitionId, "P3 refreshed");

        // Without the hook, host A serves its cached copy.
        Assert.Equal(originalA, await cluster.DefinitionNameOnHostAsync(cluster.HostA, definitionId));

        // The refresh Endpoint calls the hook on each host (ADR-0045)...
        await cluster.EvictDefinitionCacheOnHostAsync(cluster.HostA, definitionId);
        await cluster.EvictDefinitionCacheOnHostAsync(cluster.HostB, definitionId);

        // ...and both hosts reload the released definition.
        Assert.Equal("P3 refreshed", await cluster.DefinitionNameOnHostAsync(cluster.HostA, definitionId));
        Assert.Equal("P3 refreshed", await cluster.DefinitionNameOnHostAsync(cluster.HostB, definitionId));
    }
}
