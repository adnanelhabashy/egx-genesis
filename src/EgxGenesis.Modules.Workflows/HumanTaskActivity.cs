using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Activities.Flowchart.Attributes;
using Elsa.Workflows.Attributes;
using Elsa.Workflows.Models;
using Elsa.Workflows.UIHints;

namespace EgxGenesis.Modules.Workflows;

/// <summary>Waits for a platform-owned Human Task (ADR-0013) and completes with the
/// outcome the person chose. The three outcomes are Flowchart ports (#67), so a Creator
/// can route Return back to an earlier step and Reject to the end.</summary>
[Activity(Category = "EGX Genesis", DisplayName = "Human Task",
    Description = "Waits for a person to accept, return, or reject.")]
[FlowNode(new[] { HumanTaskOutcomes.Accept, HumanTaskOutcomes.Return, HumanTaskOutcomes.Reject })]
public sealed class HumanTaskActivity : Activity
{
    [Input(DisplayName = "Task name", Description = "Shown in the Task Inbox.")]
    public Input<string> TaskName { get; set; } = default!;

    /// <summary>A named Assignment: the user id resolved at creation (ADR-0016).</summary>
    [Input(DisplayName = "Assignee id", Description = "A named Assignment: the user id.")]
    public Input<Guid> AssigneeId { get; set; } = default!;

    /// <summary>A Task Queue Assignment: the Application Role any holder may claim from.</summary>
    [Input(DisplayName = "Assignment role",
        Description = "A Task Queue Assignment: the Application Role any holder may claim.",
        UIHint = InputUIHints.DropDown, UIHandler = typeof(RoleOptionsProvider))]
    public Input<string> AssignmentRole { get; set; } = default!;

    /// <summary>The rule that produced the resolved Assignment: 'user', 'role', or a later
    /// resolver such as 'requesters-manager' (#166). Defaults from the target's kind.</summary>
    [Input(DisplayName = "Assignment rule",
        Description = "'user', 'role', or a resolver such as 'requesters-manager'.")]
    public Input<string> AssignmentRule { get; set; } = default!;

    /// <summary>The Distinct-Actor Rule (ADR-0049): comma- or semicolon-separated ids of
    /// earlier Human Task steps in this Workflow whose actors must not act on this one.
    /// The Creator picks the steps in Elsa Studio; the server resolves who acted on them
    /// and snapshots the result at creation.</summary>
    [Input(DisplayName = "Distinct from",
        Description = "Comma- or semicolon-separated ids of earlier Human Task steps.")]
    public Input<string> DistinctFrom { get; set; } = default!;

    /// <summary>The Application Role that receives the task when the Distinct-Actor Rule
    /// leaves nobody eligible (ADR-0034, ADR-0049). Required when DistinctFrom is set, so
    /// a stranded task is never hidden in silence.</summary>
    [Input(DisplayName = "Escalation role",
        Description = "The Application Role that receives the task when nobody is eligible.",
        UIHint = InputUIHints.DropDown, UIHandler = typeof(RoleOptionsProvider))]
    public Input<string> EscalationRole { get; set; } = default!;

    protected override async ValueTask ExecuteAsync(ActivityExecutionContext context)
    {
        // The Application is a Workflow input on the first execution, but Elsa does not carry
        // the execution input across a resume from an earlier bookmark; the same value is
        // kept as a Workflow variable so a Human Task after any suspend still finds it.
        Guid applicationId;
        if (context.WorkflowInput.TryGetValue("ApplicationId", out var value) && value is Guid inputId)
        {
            applicationId = inputId;
        }
        else
        {
            // Elsa persists the variable as JSON, so it comes back as a string.
            applicationId = context.GetVariable<object>("ApplicationId") switch
            {
                Guid stored => stored,
                string stored when Guid.TryParse(stored, out var parsed) => parsed,
                _ => Guid.Empty,
            };
        }
        if (applicationId == Guid.Empty)
            throw new InvalidOperationException("The Workflow ApplicationId input is required.");
        var name = context.Get(TaskName) ?? throw new InvalidOperationException("The Human Task name is required.");
        var role = AssignmentRole is null ? null : context.Get(AssignmentRole);
        var assignee = AssigneeId is null ? Guid.Empty : context.Get(AssigneeId);
        Guid? resolvedAssignee = assignee == Guid.Empty ? null : assignee;
        role = string.IsNullOrWhiteSpace(role) ? null : role;
        if ((resolvedAssignee is null) == (role is null))
            throw new InvalidOperationException("A Human Task needs exactly one Assignment: a user or an Application Role.");
        var rule = AssignmentRule is null ? null : context.Get(AssignmentRule);
        if (string.IsNullOrWhiteSpace(rule))
            rule = role is null ? "user" : "role";
        var distinctFrom = ParseActivityIds(DistinctFrom is null ? null : context.Get(DistinctFrom));
        var escalationRole = EscalationRole is null ? null : context.Get(EscalationRole);
        escalationRole = string.IsNullOrWhiteSpace(escalationRole) ? null : escalationRole.Trim();
        if (distinctFrom.Length > 0 && escalationRole is null)
            throw new InvalidOperationException(
                "A Human Task with the Distinct-Actor Rule needs an EscalationRole.");

        var taskId = await context.GetRequiredService<IWorkflows>().OpenTask(applicationId, resolvedAssignee,
            role, rule, name, context.WorkflowExecutionContext.Id, context.NodeId, context.Id,
            distinctFrom, escalationRole, context.CancellationToken);
        context.CreateBookmark(new CreateBookmarkArgs
        {
            BookmarkName = taskId.ToString(),
            Callback = ResumeAsync,
            IncludeActivityInstanceId = false,
            AutoBurn = true,
        });
    }

    // The Studio property is a single text input, so the Creator lists the earlier
    // Activity ids separated by commas or semicolons.
    private static string[] ParseActivityIds(string? value) =>
        string.IsNullOrWhiteSpace(value)
            ? []
            : value.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Distinct(StringComparer.Ordinal)
                .ToArray();

    // The worker resumes the bookmark with ["Outcome"] = Accept | Return | Reject; completing
    // the Activity with it is what lets the Flowchart follow the matching port.
    private static async ValueTask ResumeAsync(ActivityExecutionContext context)
    {
        var outcome = context.WorkflowInput.TryGetValue("Outcome", out var value) ? value?.ToString() : null;
        await context.CompleteActivityWithOutcomesAsync(
            string.IsNullOrWhiteSpace(outcome) ? HumanTaskOutcomes.Accept : outcome);
    }
}
