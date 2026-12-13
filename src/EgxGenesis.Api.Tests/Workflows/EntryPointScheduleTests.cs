using System.Globalization;
using System.Text.Json;
using EgxGenesis.Modules.Workflows;

namespace EgxGenesis.Api.Tests.Workflows;

/// <summary>#178: two worker hosts share the Application's Entry Point cron. Firing the same
/// minute on both hosts inserts one start row (the startId is a UUIDv5 of the fire time), and
/// the cluster starts one Workflow Instance from it.</summary>
[Collection("Postgres")]
public sealed class EntryPointScheduleTests
{
    // A leap day at 04:05: the seeded cron's only matching minute, so a real fire during the
    // test never competes with the one the test fires.
    private static readonly DateTimeOffset FireTime = new(2032, 2, 29, 4, 5, 0, TimeSpan.Zero);

    [Fact]
    [Trait("Suite", "All")]
    public async Task Schedule_fires_once()
    {
        await using var cluster = new TwoHostElsaCluster(applicationsRole: "applications");
        await cluster.StartAsync();
        var pin = JsonSerializer.Deserialize<WorkflowPin>(
            (await cluster.HostA.RunAsync("publish-entry-point-workflow",
                TwoHostElsaWorker.HumanTaskApplicationId.ToString()))!,
            new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        await cluster.SeedScheduledEntryPointAsync(pin.DefinitionId, pin.Version, pin.VersionId);

        var fire = FireTime.ToString("O", CultureInfo.InvariantCulture);
        await Task.WhenAll(cluster.HostA.RunAsync("fire-schedule", fire),
            cluster.HostB.RunAsync("fire-schedule", fire));

        // Both hosts computed the same UUIDv5 startId; the second insert was a no-op.
        var start = Assert.Single(await cluster.WorkflowStartsAsync());
        Assert.Equal(Guid.Empty, start.RequesterId);
        Assert.Equal("scheduled", start.EntryPoint);
        Assert.Equal(2, start.ReleaseNo);

        await Eventually.WaitAsync(async () =>
                (await cluster.WorkflowStartsAsync()) is [{ State: "Started", InstanceId: not null }],
            "the scheduled start to be claimed and started");
        start = Assert.Single(await cluster.WorkflowStartsAsync());

        // A scheduled Workflow has no Business Record; its attempt alone is the CorrelationId.
        var instances = await cluster.InstanceIdsForCorrelationAsync(start.StartId.ToString());
        Assert.Single(instances);
        Assert.Equal(start.InstanceId, instances[0]);
        Assert.Equal(1L, await cluster.WorkflowInstanceCountAsync());
    }
}

internal sealed record WorkflowPin(string DefinitionId, int Version, string VersionId);
