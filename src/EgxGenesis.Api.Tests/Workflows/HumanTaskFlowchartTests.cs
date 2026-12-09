using EgxGenesis.Modules.Workflows;

namespace EgxGenesis.Api.Tests.Workflows;

/// <summary>#67 criterion 2: the Human Task outcomes are real Flowchart ports. A Creator can
/// send Return back to an earlier step, Reject to the end, and Accept onwards.</summary>
[Collection("Postgres")]
public sealed class HumanTaskFlowchartTests : IAsyncLifetime
{
    private readonly TwoHostElsaCluster cluster = new();

    public Task InitializeAsync() => cluster.StartAsync();
    public Task DisposeAsync() => cluster.DisposeAsync().AsTask();

    [Fact]
    public async Task Accept_continues_Reject_ends_and_Return_reopens_the_preparer_task()
    {
        await cluster.AddMembershipAsync(TwoHostElsaWorker.HumanTaskApplicationId,
            TwoHostElsaWorker.HumanTaskAssigneeId);
        await cluster.AddMembershipAsync(TwoHostElsaWorker.HumanTaskApplicationId,
            TwoHostElsaWorker.HumanTaskApproverId);

        // Accept: Preparer -> Approver -> the recorded step; the instance finishes.
        var accepted = (await cluster.HostA.RunAsync("start-flowchart"))!;
        var preparer = await cluster.PendingHumanTaskAsync(accepted);
        Assert.Equal("Prepare disclosure", preparer.Name);
        Assert.Equal(TaskCompletionStatus.Completed,
            (await cluster.CompleteAsync(preparer.Id, preparer.Revision, HumanTaskOutcomes.Accept)).Status);
        await Eventually.WaitAsync(async () => await cluster.PendingTaskCountAsync(accepted) == 1,
            "the Approver Human Task");
        var approver = await cluster.PendingHumanTaskAsync(accepted);
        Assert.Equal("Approve disclosure", approver.Name);
        Assert.Equal(TaskCompletionStatus.Completed,
            (await cluster.CompleteAsync(approver.Id, approver.Revision, HumanTaskOutcomes.Accept,
                TwoHostElsaWorker.HumanTaskApproverId)).Status);
        await Eventually.WaitAsync(async () => await cluster.HostB.RunAsync("status", accepted) == "Finished",
            "the accepted Workflow Instance to finish");
        Assert.Equal(TwoHostElsaWorker.ApprovedActivity,
            Assert.Single(await cluster.ActivitiesAsync(accepted)).Activity);

        // Reject: the path ends; the next step never runs and no task reopens.
        var rejected = (await cluster.HostA.RunAsync("start-flowchart"))!;
        var rejectedPreparer = await cluster.PendingHumanTaskAsync(rejected);
        await cluster.CompleteAsync(rejectedPreparer.Id, rejectedPreparer.Revision, HumanTaskOutcomes.Accept);
        await Eventually.WaitAsync(async () => await cluster.PendingTaskCountAsync(rejected) == 1,
            "the Approver Human Task of the rejected instance");
        var rejectedApprover = await cluster.PendingHumanTaskAsync(rejected);
        await cluster.CompleteAsync(rejectedApprover.Id, rejectedApprover.Revision, HumanTaskOutcomes.Reject,
            TwoHostElsaWorker.HumanTaskApproverId);
        await Eventually.WaitAsync(async () => await cluster.HostB.RunAsync("status", rejected) == "Finished",
            "the rejected Workflow Instance to finish");
        Assert.Empty(await cluster.ActivitiesAsync(rejected));
        Assert.Equal(2L, await cluster.HumanTaskCountAsync(rejected));
        Assert.Equal(0L, await cluster.PendingTaskCountAsync(rejected));

        // Return: the Approver sends the work back; a new Preparer Human Task appears.
        var returned = (await cluster.HostA.RunAsync("start-flowchart"))!;
        var returnedPreparer = await cluster.PendingHumanTaskAsync(returned);
        await cluster.CompleteAsync(returnedPreparer.Id, returnedPreparer.Revision, HumanTaskOutcomes.Accept);
        await Eventually.WaitAsync(async () => await cluster.PendingTaskCountAsync(returned) == 1,
            "the Approver Human Task of the returned instance");
        var returnedApprover = await cluster.PendingHumanTaskAsync(returned);
        Assert.Equal("Approve disclosure", returnedApprover.Name);
        await cluster.CompleteAsync(returnedApprover.Id, returnedApprover.Revision, HumanTaskOutcomes.Return,
            TwoHostElsaWorker.HumanTaskApproverId);
        await Eventually.WaitAsync(async () => await cluster.PendingTaskCountAsync(returned) == 1,
            "the reopened Preparer Human Task");
        var reopened = await cluster.PendingHumanTaskAsync(returned);
        Assert.Equal("Prepare disclosure", reopened.Name);
        Assert.NotEqual(returnedPreparer.Id, reopened.Id);
        Assert.Equal(3L, await cluster.HumanTaskCountAsync(returned));
    }
}
