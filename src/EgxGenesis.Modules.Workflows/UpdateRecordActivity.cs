using System.Text.Json;
using System.Text.Json.Nodes;
using EgxGenesis.Modules.Rules;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Attributes;
using Elsa.Workflows.Models;

namespace EgxGenesis.Modules.Workflows;

/// <summary>Writes fields of the Workflow's own Business Record through Records (#249,
/// ADR-0001): every value is a Rule expression evaluated against the record's tagged fields,
/// so a branch decides the new status. Records enforces the field permissions and the
/// revision check; the outcome is written once per (instance, activity).</summary>
[Activity(Category = "Records", DisplayName = "Update Record",
    Description = "Writes Rule-evaluated fields to the Workflow's own Business Record.")]
public sealed class UpdateRecordActivity : Activity<RecordWrite>
{
    /// <summary>The Business Record's Entity key.</summary>
    [Input(DisplayName = "Entity", Description = "The Entity key of the Business Record.")]
    public Input<string> Entity { get; set; } = default!;

    /// <summary>The Business Record; empty uses the instance's <c>RecordId</c> variable.</summary>
    [Input(DisplayName = "Record id", Description = "The Business Record; defaults to the instance's RecordId.")]
    public Input<Guid> RecordId { get; set; } = default!;

    /// <summary>The revision the write checks; empty uses the instance's
    /// <c>RecordRevision</c> variable, and a missing value re-reads the record once.</summary>
    [Input(DisplayName = "Revision", Description = "The revision to write against; defaults to RecordRevision.")]
    public Input<int> Revision { get; set; } = default!;

    /// <summary>Field name to a Rule expression (ADR-0007) evaluated against the record's
    /// tagged fields; the result is written in the Data Model field's stored form.</summary>
    [Input(DisplayName = "Data", Description = "Field name to a Rule expression over the record's fields.")]
    public Input<IDictionary<string, string>> Data { get; set; } = default!;

    protected override async ValueTask ExecuteAsync(ActivityExecutionContext context)
    {
        var applicationId = InstanceGuid(context, "ApplicationId");
        if (applicationId == Guid.Empty)
            throw new InvalidOperationException("The Workflow ApplicationId input is required.");
        var releaseNo = InstanceInt(context, "ReleaseNo")
            ?? throw new InvalidOperationException("The Workflow ReleaseNo input is required.");
        var entity = Entity is null ? null : context.Get(Entity);
        if (string.IsNullOrWhiteSpace(entity))
            throw new InvalidOperationException("The Update Record Entity input is required.");
        var recordId = RecordId is null ? Guid.Empty : context.Get(RecordId);
        if (recordId == Guid.Empty)
            recordId = InstanceGuid(context, "RecordId");
        if (recordId == Guid.Empty)
            throw new InvalidOperationException("The Update Record Business Record (RecordId) is required.");
        var revision = Revision is null ? 0 : context.Get(Revision);
        if (revision == 0)
            revision = InstanceInt(context, "RecordRevision") ?? 0;
        var data = Data is null ? null : context.Get(Data);
        if (data is null || data.Count == 0)
            throw new InvalidOperationException("The Update Record Data input needs at least one field.");

        // Each value is a Rule expression over the current variables' tagged values; the
        // Activity only evaluates, Records validates and enforces the Model.
        var ruleData = RuleData(context);
        var rules = context.GetRequiredService<IRules>();
        var tagged = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (name, expression) in data)
        {
            if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(expression))
                throw new InvalidOperationException("An Update Record Data entry needs a field and a Rule expression.");
            var evaluation = rules.Evaluate(expression, ruleData);
            if (!evaluation.Ok)
                throw new InvalidOperationException(
                    $"The Update Record Rule for \"{name}\" failed: {evaluation.Error ?? evaluation.Code}");
            tagged[name] = evaluation.Value!;
        }

        var write = await context.GetRequiredService<IRecordActivities>().WriteAsync(applicationId, releaseNo,
            DefinitionKey(context), context.WorkflowExecutionContext.Id, context.Id, entity.Trim(), recordId,
            revision, tagged, context.CancellationToken);
        context.SetVariable("RecordRevision", write.Revision);
        context.Set(Result, write);
        await context.CompleteActivityAsync();
    }

    // The tagged record a Get Record step left in the Record variable; an expression that
    // reads no field evaluates the same against {}.
    private static string RuleData(ActivityExecutionContext context) =>
        context.GetVariable<object>("Record") switch
        {
            string json when !string.IsNullOrWhiteSpace(json) => json,
            JsonObject tagged => tagged.ToJsonString(),
            JsonElement { ValueKind: JsonValueKind.Object } element => element.GetRawText(),
            _ => "{}",
        };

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
