using System.Text.Json;
using System.Text.Json.Nodes;
using EgxGenesis.Modules.Integrations;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Attributes;
using Elsa.Workflows.Models;

namespace EgxGenesis.Modules.Workflows;

/// <summary>Runs a published Data Operation (#93, ADR-0024) through the Integrations module and
/// stores each declared output as a Workflow variable named after the output. #95 wraps the
/// connector with RetryPolicy; a non-Ok result suspends on a bookmark instead of faulting so
/// an operator can Retry or Resolve the data_operation Incident (ADR-0040).</summary>
[Activity(Category = "Genesis", DisplayName = "Run Data Operation",
    Description = "Runs a published Data Operation and stores its outputs as Workflow variables.")]
public sealed class RunDataOperationActivity : Activity
{
    [Input(DisplayName = "Data operation", Description = "The key of the Data Operation Definition.")]
    public Input<string> DataOperationKey { get; set; } = default!;

    /// <summary>Maps each Data Operation input name to the Workflow variable whose value it
    /// receives. Elsa Studio renders the dictionary values as Workflow variable pickers.</summary>
    [Input(DisplayName = "Inputs",
        Description = "Data Operation input name to Workflow variable name.")]
    public Input<IDictionary<string, string>> Inputs { get; set; } = default!;

    /// <summary>The declared output values from the first result row, keyed by output name.</summary>
    public Output<IDictionary<string, object?>> Outputs { get; set; } = new();

    protected override async ValueTask ExecuteAsync(ActivityExecutionContext context)
    {
        var (key, result) = await RunAsync(context, this);
        if (result.Outcome == OperationOutcome.Ok)
        {
            StoreOutputs(context, this, result);
            await context.CompleteActivityAsync();
            return;
        }
        await HandleFailureAsync(context, key, result);
    }

    // The incident worker resumes the bookmark with Action = retry or resolve (#95). A
    // resolve continues without running the Operation again; a retry runs it once more and
    // suspends again if it fails.
    private static async ValueTask ResumeAsync(ActivityExecutionContext context)
    {
        var activity = (RunDataOperationActivity)context.Activity;
        var action = context.WorkflowInput.TryGetValue("Action", out var value) ? value?.ToString() : null;
        if (string.Equals(action, "resolve", StringComparison.OrdinalIgnoreCase))
        {
            context.Set(activity.Outputs, new Dictionary<string, object?>());
            await context.CompleteActivityAsync();
            return;
        }
        var (key, result) = await RunAsync(context, activity);
        if (result.Outcome == OperationOutcome.Ok)
        {
            StoreOutputs(context, activity, result);
            await context.CompleteActivityAsync();
            return;
        }
        await HandleFailureAsync(context, key, result);
    }

    // A connector failure has an Incident the operator can act on, so it suspends; a
    // pre-connector failure (unknown operation, invalid definition, refused validation)
    // never opened one, so it faults and opens activity_faulted instead of stranding silently.
    private static async ValueTask HandleFailureAsync(ActivityExecutionContext context, string key,
        OperationResult result)
    {
        if (result.IncidentOpened)
        {
            Suspend(context);
            return;
        }
        await IncidentFeeds.OpenActivityFaultAsync(context);
        throw new InvalidOperationException(
            $"Data Operation \"{key}\" failed: {result.ErrorCode ?? result.Message ?? result.Outcome.ToString()}.");
    }

    private static void Suspend(ActivityExecutionContext context) =>
        context.CreateBookmark(new CreateBookmarkArgs
        {
            BookmarkName = $"data-operation:{context.Activity.Id}",
            Callback = ResumeAsync,
            IncludeActivityInstanceId = false,
            AutoBurn = true,
        });

    private static async Task<(string Key, OperationResult Result)> RunAsync(ActivityExecutionContext context,
        RunDataOperationActivity activity)
    {
        var applicationId = InstanceGuid(context, "ApplicationId");
        if (applicationId == Guid.Empty)
            throw new InvalidOperationException("The Workflow ApplicationId input is required.");
        var key = activity.DataOperationKey is null ? null : context.Get(activity.DataOperationKey);
        if (string.IsNullOrWhiteSpace(key))
            throw new InvalidOperationException("The Run Data Operation DataOperationKey input is required.");

        var mapping = activity.Inputs is null ? null : context.Get(activity.Inputs);
        var values = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (mapping is not null)
        {
            foreach (var (inputName, variableName) in mapping)
            {
                if (string.IsNullOrWhiteSpace(inputName)) continue;
                if (string.IsNullOrWhiteSpace(variableName))
                    throw new InvalidOperationException(
                        $"Data Operation input \"{inputName}\" has no Workflow variable mapped.");
                values[inputName] = ReadVariable(context, variableName.Trim());
            }
        }

        var actorId = InstanceGuid(context, "RequesterId");
        if (actorId == Guid.Empty) actorId = InstanceGuid(context, "ActorId");
        var groups = InstanceGroups(context);
        // The instance runs the exact Definition Version its Release pins (ADR-0006): the
        // same releaseNo that resolved the Workflow's own definitions.
        var releaseNo = InstanceInt(context, "ReleaseNo");
        var rawInstanceId = context.WorkflowExecutionContext.Id;
        var operationKey = key.Trim();
        var incident = new OperationIncidentContext(applicationId, operationKey,
            IncidentIdentity.ToGuid(rawInstanceId), context.Activity.Id)
        {
            WorkflowInstanceRef = rawInstanceId,
        };
        var result = await context.GetRequiredService<IIntegrations>().RunAsync(
            applicationId, operationKey, values, actorId, groups, context.CancellationToken, releaseNo, incident);
        return (operationKey, result);
    }

    private static void StoreOutputs(ActivityExecutionContext context, RunDataOperationActivity activity,
        OperationResult result)
    {
        var outputs = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (result.Rows.Count > 0)
        {
            var first = result.Rows[0];
            // RunAsync resolved the pinned Definition and returns its declared outputs;
            // without any, the first row's columns become the outputs.
            foreach (var output in result.DeclaredOutputs ?? [])
            {
                if (first.TryGetValue(output.Column, out var value)
                    || first.TryGetValue(output.Name, out value))
                    outputs[output.Name] = Plain(value);
            }
            if (outputs.Count == 0)
            {
                foreach (var (name, value) in first) outputs[name] = Plain(value);
            }
        }
        foreach (var (name, value) in outputs) context.SetVariable(name, value);
        context.Set(activity.Outputs, outputs);
    }

    private static object? ReadVariable(ActivityExecutionContext context, string name)
    {
        var value = context.GetVariable<object>(name);
        if (value is not null) return Plain(value);
        return context.WorkflowInput.TryGetValue(name, out var input) ? Plain(input) : null;
    }

    private static object? Plain(object? value) => value switch
    {
        null => null,
        JsonElement element => element.ValueKind switch
        {
            JsonValueKind.Null or JsonValueKind.Undefined => null,
            JsonValueKind.String => element.GetString(),
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Number when element.TryGetInt64(out var integer) => integer,
            JsonValueKind.Number when element.TryGetDecimal(out var number) => number,
            _ => element.GetRawText(),
        },
        JsonValue node when node.TryGetValue<object>(out var inner) => Plain(inner),
        JsonNode node => Plain(JsonSerializer.SerializeToElement(node)),
        _ => value,
    };

    private static IReadOnlyCollection<string> InstanceGroups(ActivityExecutionContext context)
    {
        var value = context.GetVariable<object>("Groups");
        if (value is null && context.WorkflowInput.TryGetValue("Groups", out var input)) value = input;
        return value switch
        {
            IEnumerable<string> groups => groups.Where(group => !string.IsNullOrWhiteSpace(group)).ToArray(),
            JsonElement { ValueKind: JsonValueKind.Array } array => array.EnumerateArray()
                .Where(item => item.ValueKind == JsonValueKind.String)
                .Select(item => item.GetString()!)
                .ToArray(),
            string text when !string.IsNullOrWhiteSpace(text) => text.Split(',',
                StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
            _ => [],
        };
    }

    // Workflow variables are persisted as JSON, so an id comes back as a string; the first
    // execution may carry it as the Workflow input instead (as HumanTaskActivity reads it).
    private static Guid InstanceGuid(ActivityExecutionContext context, string name)
    {
        if (context.WorkflowInput.TryGetValue(name, out var input))
        {
            if (input is Guid inputId) return inputId;
            if (input is string text && Guid.TryParse(text, out var parsedInput)) return parsedInput;
        }
        var stored = Plain(context.GetVariable<object>(name));
        return stored switch
        {
            Guid id => id,
            string text when Guid.TryParse(text, out var parsed) => parsed,
            _ => Guid.Empty,
        };
    }

    private static int? InstanceInt(ActivityExecutionContext context, string name)
    {
        if (context.WorkflowInput.TryGetValue(name, out var input))
        {
            if (input is int number) return number;
            if (input is string text && int.TryParse(text, out var parsedInput)) return parsedInput;
        }
        return Plain(context.GetVariable<object>(name)) switch
        {
            int stored => stored,
            long stored => (int)stored,
            string stored when int.TryParse(stored, out var parsed) => parsed,
            _ => null,
        };
    }
}
