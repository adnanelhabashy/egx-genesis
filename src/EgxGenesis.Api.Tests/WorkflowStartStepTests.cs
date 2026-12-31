using EgxGenesis.Modules.Workflows;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Activities;
using Elsa.Workflows.Activities.Flowchart.Activities;
using Elsa.Workflows.Activities.Flowchart.Extensions;
using Elsa.Workflows.Activities.Flowchart.Models;

namespace EgxGenesis.Api.Tests;

public class WorkflowStartStepTests
{
    private static readonly WriteLine Review = new("review") { Id = "review" };
    private static readonly WriteLine Rework = new("rework") { Id = "rework" };
    private static readonly Connection[] Loop = [new(Review, Rework), new(Rework, Review)];

    [Fact]
    public void A_loop_starts_at_whatever_step_is_stored_first_so_it_is_unclear()
    {
        // The reason for the rule: only the stored order differs, and Elsa starts elsewhere.
        var before = Chart([Review, Rework], Loop);
        var after = Chart([Rework, Review], Loop);
        Assert.Same(Review, before.GetStartActivity(null));
        Assert.Same(Rework, after.GetStartActivity(null));

        Assert.False(WorkflowStartStep.IsClear(before));
        Assert.False(WorkflowStartStep.IsClear(after));
    }

    [Fact]
    public void A_start_activity_makes_a_loop_clear_in_any_order()
    {
        var start = new Start { Id = "start" };
        var chart = Chart([Rework, Review, start], [.. Loop, new(start, Review)]);
        Assert.Same(start, chart.GetStartActivity(null));
        Assert.True(WorkflowStartStep.IsClear(chart));
    }

    [Fact]
    public void One_step_without_an_inbound_arrow_is_clear_and_two_are_not()
    {
        Assert.True(WorkflowStartStep.IsClear(Chart([Rework, Review], [new(Review, Rework)])));
        Assert.False(WorkflowStartStep.IsClear(Chart([Rework, Review], [])));
        Assert.True(WorkflowStartStep.IsClear(Chart([Review], [])));
        Assert.True(WorkflowStartStep.IsClear(Chart([], [])));
    }

    [Fact]
    public void A_step_marked_as_can_start_workflow_is_clear()
    {
        var trigger = new WriteLine("trigger") { Id = "trigger" };
        trigger.SetCanStartWorkflow(true);
        Assert.True(WorkflowStartStep.IsClear(Chart([Review, trigger], [new(Review, trigger), new(trigger, Review)])));
    }

    private static Flowchart Chart(IActivity[] activities, Connection[] connections) => new()
    {
        Activities = activities.ToList(),
        Connections = connections.ToList(),
    };
}
