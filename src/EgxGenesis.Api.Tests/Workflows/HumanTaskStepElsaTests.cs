using System.Text.Json;
using EgxGenesis.Modules.Workflows;

namespace EgxGenesis.Api.Tests.Workflows;

/// <summary>#176 with Elsa: a step opens its own pinned Form on the Workflow's record, the
/// allowed outcomes drive the Flowchart ports, a Return can land on the earlier actor, and
/// a resume with no outcome faults instead of completing as Accept.</summary>
[Collection("Postgres")]
public sealed class HumanTaskStepElsaTests : IAsyncLifetime
{
    private readonly TwoHostElsaCluster cluster = new();

    public Task InitializeAsync() => cluster.StartAsync();
    public Task DisposeAsync() => cluster.DisposeAsync().AsTask();

    [Fact]
    public async Task Two_steps_use_two_forms()
    {
        var instance = (await cluster.HostA.RunAsync("start-two-forms"))!;
        var first = await cluster.PendingHumanTaskAsync(instance);
        var firstStep = await cluster.TaskStepAsync(first.Id, TwoHostElsaWorker.HumanTaskAssigneeId);
        Assert.NotNull(firstStep);
        Assert.Equal("review", firstStep!.Task.FormKey);
        Assert.Equal(1, firstStep.Task.FormVersion);
        Assert.Equal(TwoHostElsaWorker.HumanTaskRecordId, firstStep.Task.RecordId);
        Assert.Contains("review-v1", firstStep.FormSchema);
        Assert.Equal("Filed", firstStep.Record.Data["note"]!.GetValue<string>());
        Assert.Contains("note", firstStep.WritableFields);

        Assert.Equal(TaskCompletionStatus.Completed,
            (await cluster.CompleteAsync(first.Id, first.Revision, HumanTaskOutcomes.Accept)).Status);
        await Eventually.WaitAsync(async () => await cluster.PendingTaskCountAsync(instance) == 1,
            "the second step");
        var second = await cluster.PendingHumanTaskAsync(instance);
        var secondStep = await cluster.TaskStepAsync(second.Id, TwoHostElsaWorker.HumanTaskAssigneeId);
        Assert.NotNull(secondStep);
        Assert.Equal("approval", secondStep!.Task.FormKey);
        Assert.Contains("approval-v1", secondStep.FormSchema);
        Assert.Equal(TwoHostElsaWorker.HumanTaskRecordId, secondStep.Task.RecordId);
    }

    // #177: the Approver's step shows a field they may read but not write, and completes
    // with the field they may write. The cluster's 'step-clerk' has read on amount and
    // write on note only.
    [Fact]
    public async Task Readable_unwritable_field_is_shown_and_completion_succeeds()
    {
        var instance = (await cluster.HostA.RunAsync("start-human-task"))!;
        var task = await cluster.HumanTaskAsync(instance);
        var step = await cluster.TaskStepAsync(task.Id, TwoHostElsaWorker.HumanTaskAssigneeId);
        Assert.NotNull(step);
        Assert.Equal(1200, step!.Record.Data["amount"]!.GetValue<int>());
        Assert.DoesNotContain("amount", step.WritableFields);
        Assert.Contains("note", step.WritableFields);

        var completed = await cluster.CompleteAsync(task.Id, task.Revision, HumanTaskOutcomes.Accept,
            data: JsonSerializer.SerializeToElement(new { note = "Filed" }));
        Assert.Equal(TaskCompletionStatus.Completed, completed.Status);
        Assert.Equal(1200, (await cluster.RecordDataAsync())["amount"]!.GetValue<int>());
    }

    [Fact]
    public async Task Return_assigns_previous_actor()
    {
        var instance = (await cluster.HostA.RunAsync("start-return"))!;
        var preparer = await cluster.PendingHumanTaskAsync(instance);
        Assert.Equal("Prepare disclosure", preparer.Name);
        Assert.Equal(TaskCompletionStatus.Completed,
            (await cluster.CompleteAsync(preparer.Id, preparer.Revision, HumanTaskOutcomes.Accept)).Status);

        await Eventually.WaitAsync(async () => await cluster.PendingTaskCountAsync(instance) == 1,
            "the Approver step");
        var approver = await cluster.PendingHumanTaskAsync(instance);
        Assert.Equal("Approve disclosure", approver.Name);
        Assert.Equal(TaskCompletionStatus.Completed,
            (await cluster.CompleteAsync(approver.Id, approver.Revision, HumanTaskOutcomes.Return,
                TwoHostElsaWorker.HumanTaskApproverId)).Status);

        await Eventually.WaitAsync(async () =>
        {
            var pending = await cluster.PendingTaskCountAsync(instance);
            return pending == 1 && await cluster.PendingNameAsync(instance) == "Correct disclosure";
        }, "the Corrector step assigned to the Preparer's actor");
        var corrector = await cluster.PendingHumanTaskAsync(instance);
        Assert.Equal(TwoHostElsaWorker.HumanTaskAssigneeId, await cluster.TaskAssigneeAsync(corrector.Id));
        Assert.Equal(TaskCompletionStatus.Completed,
            (await cluster.CompleteAsync(corrector.Id, corrector.Revision, HumanTaskOutcomes.Accept)).Status);
    }

    [Fact]
    public async Task Missing_outcome_faults()
    {
        var instance = (await cluster.HostA.RunAsync("start-human-task"))!;
        var task = await cluster.HumanTaskAsync(instance);

        await cluster.QueueResumeAsync(task.Id, outcome: "");

        await Eventually.WaitAsync(async () => await cluster.ResumeStateAsync(task.Id) == "Incident",
            "the failed resume to become an Incident");
        Assert.Equal(3, await cluster.FailedResumeAttemptsAsync(task.Id));
    }
}
