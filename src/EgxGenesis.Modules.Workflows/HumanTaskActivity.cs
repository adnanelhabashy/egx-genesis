using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Models;

namespace EgxGenesis.Modules.Workflows;

public sealed class HumanTaskActivity : Activity
{
    public Input<string> TaskName { get; set; } = default!;
    public Input<Guid> AssigneeId { get; set; } = default!;

    protected override async ValueTask ExecuteAsync(ActivityExecutionContext context)
    {
        if (!context.WorkflowInput.TryGetValue("ApplicationId", out var value)
            || value is not Guid applicationId)
            throw new InvalidOperationException("The Workflow ApplicationId input is required.");
        var name = context.Get(TaskName) ?? throw new InvalidOperationException("The Human Task name is required.");
        var assigneeId = context.Get(AssigneeId);
        var taskId = Guid.NewGuid();
        await context.GetRequiredService<IWorkflows>().OpenTask(applicationId, taskId, assigneeId, name,
            context.WorkflowExecutionContext.Id, context.Id, context.CancellationToken);
        context.CreateBookmark(taskId.ToString(), includeActivityInstanceId: false);
    }
}
