using EgxGenesis.Modules.Applications;
using EgxGenesis.Modules.Rules;
using EgxGenesis.Rules;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Attributes;
using Elsa.Workflows.Models;

namespace EgxGenesis.Modules.Workflows;

/// <summary>Evaluates a published Rule at the Release the Workflow Instance pinned (ADR-0007)
/// and stores the tagged result in a Workflow variable. The Activity only evaluates; Elsa
/// advances the Workflow.</summary>
[Activity(Category = "Rules", DisplayName = "Evaluate Rule",
    Description = "Evaluates a published Rule and stores the tagged result in a Workflow variable.")]
public sealed class EvaluateRuleActivity : Activity
{
    [Input(DisplayName = "Rule key",
        Description = "The key of a Rule Definition in this Application's Release.")]
    public Input<string> RuleKey { get; set; } = default!;

    [Input(DisplayName = "Data (JSON)",
        Description = "Tagged Rule data as JSON; empty means {}.")]
    public Input<string> DataJson { get; set; } = default!;

    [Input(DisplayName = "Result variable",
        Description = "The Workflow variable that receives the tagged result.")]
    public Input<string> ResultVariable { get; set; } = default!;

    public Output<string> Result { get; set; } = new();

    public Output<string> ErrorCode { get; set; } = new();

    protected override async ValueTask ExecuteAsync(ActivityExecutionContext context)
    {
        try
        {
            await ExecuteCoreAsync(context);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            await IncidentFeeds.OpenActivityFaultAsync(context);
            throw;
        }
    }

    private async ValueTask ExecuteCoreAsync(ActivityExecutionContext context)
    {
        // Application and Release are Workflow inputs on the first execution and variables
        // after a resume (#178), exactly as HumanTaskActivity resolves ApplicationId.
        var applicationId = InstanceGuid(context, "ApplicationId");
        if (applicationId == Guid.Empty)
            throw new InvalidOperationException("The Workflow ApplicationId input is required.");
        var releaseNo = InstanceInt(context, "ReleaseNo")
            ?? throw new InvalidOperationException("The Workflow ReleaseNo input is required.");
        var ruleKey = RuleKey is null ? null : context.Get(RuleKey);
        if (string.IsNullOrWhiteSpace(ruleKey))
            throw new InvalidOperationException("The Evaluate Rule Activity RuleKey input is required.");
        var resultVariable = ResultVariable is null ? null : context.Get(ResultVariable);
        if (string.IsNullOrWhiteSpace(resultVariable))
            throw new InvalidOperationException("The Evaluate Rule Activity ResultVariable input is required.");
        var dataJson = DataJson is null ? null : context.Get(DataJson);
        if (string.IsNullOrWhiteSpace(dataJson))
            dataJson = "{}";

        // Only the pinned Release: never the Draft, the active Release, or a newer Version.
        var definition = await context.GetRequiredService<IApplications>().GetReleaseDefinitionAsync(
            applicationId, releaseNo, DefinitionKind.Rule, ruleKey, context.CancellationToken)
            ?? throw new InvalidOperationException(
                $"Release {releaseNo} has no Rule Definition \"{ruleKey}\".");
        var evaluation = context.GetRequiredService<IRules>().Evaluate(definition.Content, dataJson);
        if (!evaluation.Ok)
        {
            context.Set(ErrorCode, evaluation.Code ?? RuleErrorCodes.InvalidDefinition);
            throw new InvalidOperationException(evaluation.Error ?? "The Rule evaluation failed.");
        }

        context.SetVariable(resultVariable, evaluation.Value!);
        context.Set(Result, evaluation.Value!);
    }

    // Workflow variables are persisted as JSON, so an id comes back as a string; the first
    // execution may carry it as the Workflow input instead (as HumanTaskActivity reads it).
    private static Guid InstanceGuid(ActivityExecutionContext context, string name)
    {
        if (context.WorkflowInput.TryGetValue(name, out var input) && input is Guid inputId)
            return inputId;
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
            string stored when int.TryParse(stored, out var parsed) => parsed,
            _ => null,
        };
    }
}
