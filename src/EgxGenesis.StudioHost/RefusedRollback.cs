using Elsa.Api.Client.Resources.WorkflowDefinitions.Models;
using Elsa.Studio.Contracts;
using Elsa.Studio.Models;
using Elsa.Studio.Workflows.Domain.Contracts;
using Elsa.Studio.Workflows.Domain.Models;
using MudBlazor;

namespace EgxGenesis.StudioHost;

/// <summary>Version history → "Rollback to this version" would change a Workflow outside a Release, so
/// the platform refuses it, and Elsa Studio's page crashes on the refusal (#527). Elsa has no setting
/// that hides the item, so say where Rollback is instead of sending the call.</summary>
internal sealed class RefusedRollback(IWorkflowDefinitionHistoryService inner, IUserMessageService messages)
    : IWorkflowDefinitionHistoryService
{
    public const string Message = "Rollback is not available here. To go back to an earlier Release, "
        + "use Rollback on the Releases screen of EGX Genesis.";

    public Task<Result<WorkflowDefinition, ValidationErrors>> RetractAsync(WorkflowDefinition workflowDefinition,
        Func<WorkflowDefinition, Task>? workflowRetractedCallback = null,
        CancellationToken cancellationToken = default) =>
        inner.RetractAsync(workflowDefinition, workflowRetractedCallback, cancellationToken);

    public Task<WorkflowDefinitionSummary> RevertAsync(WorkflowDefinitionVersion workflowDefinitionVersion,
        CancellationToken cancellationToken = default)
    {
        messages.ShowSnackbarTextMessage(Message, Severity.Warning);
        // Blazor ends a click handler quietly when its task is cancelled, which leaves the page as it was.
        return Task.FromCanceled<WorkflowDefinitionSummary>(new CancellationToken(canceled: true));
    }
}
