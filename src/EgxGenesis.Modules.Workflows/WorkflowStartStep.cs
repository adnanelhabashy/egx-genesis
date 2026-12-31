using Elsa.Extensions;
using Elsa.Workflows.Activities;
using Elsa.Workflows.Activities.Flowchart.Activities;
using Elsa.Workflows.Models;

namespace EgxGenesis.Modules.Workflows;

public sealed class WorkflowStartStepException(string workflow)
    : Exception($"{workflow}: no clear first step. Add a Start activity and connect it to the first step (#526).")
{
    public string Workflow { get; } = workflow;
}

/// <summary>Whether a flowchart says where it starts (#526). Without a Start activity, a step marked
/// "can start workflow" or exactly one step with no inbound arrow, Elsa runs the first step in the
/// stored list, and Elsa Studio reorders that list when a step is edited.</summary>
internal static class WorkflowStartStep
{
    public static bool IsClear(ActivityNode? node) =>
        node is null || (node.Activity is not Flowchart flowchart || IsClear(flowchart)) && node.Children.All(IsClear);

    public static bool IsClear(Flowchart flowchart)
    {
        if (flowchart.Activities.Count <= 1
            || flowchart.Activities.Any(activity => activity is Start || activity.GetCanStartWorkflow()))
            return true;
        var targets = flowchart.Connections.Select(connection => connection.Target.Activity).ToHashSet();
        return flowchart.Activities.Count(activity => !targets.Contains(activity)) == 1;
    }
}
