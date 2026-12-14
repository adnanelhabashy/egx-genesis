using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Attributes;
using Elsa.Workflows.Models;

namespace EgxGenesis.Modules.Workflows;

/// <summary>Reads one Business Record through Records (#249, ADR-0001) and exposes its
/// fields as tagged Rule values (ADR-0007), so a Workflow branches on record data without
/// touching the record tables. The read is under the Workflow's own principal, so Records
/// strips every field the published RolePermissions do not grant.</summary>
[Activity(Category = "Records", DisplayName = "Get Record",
    Description = "Reads one Business Record's fields as tagged Rule values.")]
public sealed class GetRecordActivity : Activity<RecordRead>
{
    /// <summary>The Business Record's Entity key.</summary>
    [Input(DisplayName = "Entity", Description = "The Entity key of the Business Record.")]
    public Input<string> Entity { get; set; } = default!;

    /// <summary>The Business Record; empty uses the instance's <c>RecordId</c> variable.</summary>
    [Input(DisplayName = "Record id", Description = "The Business Record; defaults to the instance's RecordId.")]
    public Input<Guid> RecordId { get; set; } = default!;

    /// <summary>The fields to read; empty reads every field the principal may see.</summary>
    [Input(DisplayName = "Fields", Description = "The fields to read; empty reads every readable field.")]
    public Input<string[]> Fields { get; set; } = default!;

    protected override async ValueTask ExecuteAsync(ActivityExecutionContext context)
    {
        var applicationId = InstanceGuid(context, "ApplicationId");
        if (applicationId == Guid.Empty)
            throw new InvalidOperationException("The Workflow ApplicationId input is required.");
        var releaseNo = InstanceInt(context, "ReleaseNo")
            ?? throw new InvalidOperationException("The Workflow ReleaseNo input is required.");
        var entity = Entity is null ? null : context.Get(Entity);
        if (string.IsNullOrWhiteSpace(entity))
            throw new InvalidOperationException("The Get Record Entity input is required.");
        var recordId = RecordId is null ? Guid.Empty : context.Get(RecordId);
        if (recordId == Guid.Empty)
            recordId = InstanceGuid(context, "RecordId");
        if (recordId == Guid.Empty)
            throw new InvalidOperationException("The Get Record Business Record (RecordId) is required.");
        var fields = (Fields is null ? null : context.Get(Fields) ?? [])
            .Where(field => !string.IsNullOrWhiteSpace(field))
            .Select(field => field.Trim())
            .ToArray();

        var read = await context.GetRequiredService<IRecordActivities>().ReadAsync(applicationId, releaseNo,
            DefinitionKey(context), entity.Trim(), recordId, fields, context.CancellationToken);
        // The next Update Record step writes against this revision, and its Data
        // expressions read the tagged fields from the Record variable.
        context.SetVariable("RecordRevision", read.Revision);
        context.SetVariable("Record", read.Fields.ToJsonString());
        context.Set(Result, read);
        await context.CompleteActivityAsync();
    }

    private static string DefinitionKey(ActivityExecutionContext context) =>
        context.WorkflowExecutionContext.Workflow.Identity.DefinitionId;

    // Workflow variables are persisted as JSON, so an id comes back as a string; the first
    // execution may carry it as the Workflow input instead (as HumanTaskActivity reads it).
    private static Guid InstanceGuid(ActivityExecutionContext context, string name)
    {
        if (context.WorkflowInput.TryGetValue(name, out var input))
        {
            if (input is Guid inputId)
                return inputId;
            if (input is string text && Guid.TryParse(text, out var parsedInput))
                return parsedInput;
        }
        return context.GetVariable<object>(name) switch
        {
            Guid stored => stored,
            string stored when Guid.TryParse(stored, out var parsed) => parsed,
            _ => Guid.Empty,
        };
    }

    private static int? InstanceInt(ActivityExecutionContext context, string name)
    {
        if (context.WorkflowInput.TryGetValue(name, out var input))
        {
            if (input is int number)
                return number;
            if (input is string text && int.TryParse(text, out var parsedInput))
                return parsedInput;
        }
        return context.GetVariable<object>(name) switch
        {
            int stored => stored,
            long stored => (int)stored,
            string stored when int.TryParse(stored, out var parsed) => parsed,
            _ => null,
        };
    }
}
