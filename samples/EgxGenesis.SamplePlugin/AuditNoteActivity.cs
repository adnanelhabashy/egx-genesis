using EgxGenesis.Modules.Audit;
using Elsa.Workflows;
using Elsa.Workflows.Models;

namespace EgxGenesis.SamplePlugin;

public sealed class AuditNoteActivity : Activity // resolve IAudit inside ExecuteAsync — the Studio host does not register IAudit
{
    public Input<string> Note { get; set; } = default!;

    protected override async ValueTask ExecuteAsync(ActivityExecutionContext context)
    {
        // There is no ambient ApplicationTransaction in #220 (it is a returned handle, not a DI
        // service); record through IAudit.Record, which opens its own audit transaction. The
        // engine-proven completion pattern (GetRecordActivity, RunDataOperationActivity): an
        // Activity that never completes itself leaves the instance Suspended forever.
        await context.GetRequiredService<IAudit>().Record(
            new AuditEvent("workflow.audit_note", context.WorkflowExecutionContext.CorrelationId!,
                new Dictionary<string, string?> { ["note"] = context.Get(Note) }));
        await context.CompleteActivityAsync();
    }
}
