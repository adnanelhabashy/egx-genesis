using System.Globalization;
using System.Text.Json;
using EgxGenesis.Forms;
using EgxGenesis.Modules.Applications;
using EgxGenesis.Modules.Audit;
using EgxGenesis.Modules.Records;
using EgxGenesis.Modules.Workflows;
using EgxGenesis.Persistence;
using Microsoft.AspNetCore.Http;

namespace EgxGenesis.Modules.Endpoints;

public enum StepStartStatus { Accepted, NotFound, Denied, Invalid, Replay }

public sealed record StepStartResult(StepStartStatus Status, string StartId, Guid? RecordId = null,
    IReadOnlyDictionary<string, string[]>? FieldErrors = null);

public enum StepActionStatus { Applied, NotFound, Denied, StaleRevision, Invalid, OutOfOrder, Excluded }

public sealed record StepActionResult(StepActionStatus Status, Guid TaskId, int Revision, string? Outcome = null,
    IReadOnlyDictionary<string, string[]>? FieldErrors = null);

public interface IStepActions
{
    Task<StepStartResult> StartAsync(Guid applicationId, Guid actorId,
        IReadOnlyCollection<string> groups, string endpointKey, string startId, JsonElement? data,
        CancellationToken cancellationToken = default);

    Task<StepActionResult> CompleteAsync(Guid applicationId, Guid actorId,
        IReadOnlyCollection<string> groups, string endpointKey, Guid recordId, int revision,
        string outcome, JsonElement? data, CancellationToken cancellationToken = default);
}

internal sealed class StepActions(
    IApplications applications,
    IWorkflows workflows,
    IEntryPointStarts entryPointStarts,
    IRecords records,
    IAudit? audit = null) : IStepActions
{
    private sealed record StepExecutionOutcome(
        StepActionResult Result,
        bool DisallowedOutcome = false,
        string[]? AllowedOutcomes = null);

    public async Task<StepStartResult> StartAsync(Guid applicationId, Guid actorId,
        IReadOnlyCollection<string> groups, string endpointKey, string startId, JsonElement? data,
        CancellationToken cancellationToken = default)
    {
        var route = await FindActiveEndpointAsync(applicationId, endpointKey, EndpointMode.Start, cancellationToken);
        if (route is null)
            return new StepStartResult(StepStartStatus.NotFound, startId);
        return await StartCoreAsync(applicationId, actorId, groups ?? [], route, startId, data,
            transaction: null, cancellationToken);
    }

    public async Task<StepActionResult> CompleteAsync(Guid applicationId, Guid actorId,
        IReadOnlyCollection<string> groups, string endpointKey, Guid recordId, int revision,
        string outcome, JsonElement? data, CancellationToken cancellationToken = default)
    {
        var route = await FindActiveEndpointAsync(applicationId, endpointKey, EndpointMode.Step, cancellationToken);
        if (route is null)
            return new StepActionResult(StepActionStatus.NotFound, Guid.Empty, 0);
        var executed = await CompleteCoreAsync(applicationId, actorId, groups ?? [], route, recordId, revision,
            outcome, data, transaction: null, cancellationToken);
        return executed.Result;
    }

    internal async Task<IResult> ExecuteHttpAsync(RouteEntry route, IReadOnlyDictionary<string, string> values,
        JsonElement body, RuntimeCaller caller, ApplicationTransaction transaction, CancellationToken ct)
    {
        if (caller.Kind == RuntimeCallerKind.Service)
            return ServiceRefusedResult();

        if (body.ValueKind != JsonValueKind.Object)
            return ValidationProblem(new Dictionary<string, string[]>
            {
                ["$"] = ["The request body must be a JSON object."],
            });

        return route.Mode == EndpointMode.Start
            ? await ExecuteStartHttpAsync(route, body, caller, transaction, ct)
            : await ExecuteStepHttpAsync(route, values, body, caller, transaction, ct);
    }

    private async Task<IResult> ExecuteStartHttpAsync(RouteEntry route, JsonElement body,
        RuntimeCaller caller, ApplicationTransaction transaction, CancellationToken ct)
    {
        var startId = body.TryGetProperty("startId", out var startEl) && startEl.ValueKind == JsonValueKind.String
            ? startEl.GetString() ?? ""
            : "";
        JsonElement? data = body.TryGetProperty("data", out var dataEl) && dataEl.ValueKind != JsonValueKind.Null
            ? dataEl
            : null;

        var result = await StartCoreAsync(caller.ApplicationId, caller.CallerId, caller.Groups, route,
            startId, data, transaction, ct);

        if (result.Status is StepStartStatus.Accepted or StepStartStatus.Replay)
        {
            if (audit is not null)
            {
                transaction.SetRole("egx_endpoints");
                var details = new Dictionary<string, string?>
                {
                    ["applicationId"] = caller.ApplicationId.ToString(),
                    ["entryPointKey"] = route.Target.GetValueOrDefault("entryPointKey"),
                    ["workflowKey"] = route.Target.GetValueOrDefault("workflowKey"),
                    ["startId"] = result.StartId,
                    ["recordId"] = result.RecordId?.ToString(),
                    ["action"] = "start",
                    ["username"] = caller.Username ?? caller.CallerId.ToString(),
                };
                if (!string.IsNullOrWhiteSpace(caller.TokenId))
                    details["tokenId"] = caller.TokenId;
                await audit.RecordAsync(transaction.Connection, transaction.Transaction,
                    new AuditEvent("entry_point.started", caller.CallerId.ToString(), details), ct);
            }
            return Results.Json(new { startId = result.StartId, recordId = result.RecordId },
                statusCode: StatusCodes.Status202Accepted);
        }

        return result.Status switch
        {
            StepStartStatus.NotFound => Results.Json(new { error = "task_not_found" }, statusCode: StatusCodes.Status404NotFound),
            StepStartStatus.Denied => Results.Json(new { error = "forbidden" }, statusCode: StatusCodes.Status403Forbidden),
            _ => ValidationProblem(result.FieldErrors),
        };
    }

    private async Task<IResult> ExecuteStepHttpAsync(RouteEntry route, IReadOnlyDictionary<string, string> values,
        JsonElement body, RuntimeCaller caller, ApplicationTransaction transaction, CancellationToken ct)
    {
        if (!values.TryGetValue("id", out var recordText) || !Guid.TryParse(recordText, out var recordId))
            return Results.Json(new { error = "task_not_found" }, statusCode: StatusCodes.Status404NotFound);

        if (!body.TryGetProperty("revision", out var revEl) || !revEl.TryGetInt32(out var revision))
            return ValidationProblem(new Dictionary<string, string[]> { ["revision"] = ["A numeric revision is required."] });

        var outcome = body.TryGetProperty("outcome", out var outEl) && outEl.ValueKind == JsonValueKind.String
            ? outEl.GetString() ?? ""
            : "";
        if (string.IsNullOrWhiteSpace(outcome))
            return ValidationProblem(new Dictionary<string, string[]> { ["outcome"] = ["An outcome is required."] });

        JsonElement? data = body.TryGetProperty("data", out var dataEl) && dataEl.ValueKind != JsonValueKind.Null
            ? dataEl
            : null;
        if (data is { ValueKind: not JsonValueKind.Object })
            return ValidationProblem(new Dictionary<string, string[]> { ["data"] = ["The step data must be a JSON object."] });

        var executed = await CompleteCoreAsync(caller.ApplicationId, caller.CallerId, caller.Groups, route,
            recordId, revision, outcome, data, transaction, ct);

        if (executed.DisallowedOutcome)
            return Results.Json(new { error = "disallowed_outcome", allowed = executed.AllowedOutcomes ?? [] },
                statusCode: StatusCodes.Status400BadRequest);

        var r = executed.Result;
        if (r.Status == StepActionStatus.Applied)
        {
            if (audit is not null)
            {
                transaction.SetRole("egx_endpoints");
                var details = new Dictionary<string, string?>
                {
                    ["applicationId"] = caller.ApplicationId.ToString(),
                    ["humanTaskId"] = r.TaskId.ToString(),
                    ["revision"] = r.Revision.ToString(CultureInfo.InvariantCulture),
                    ["outcome"] = r.Outcome,
                    ["action"] = r.Outcome,
                    ["username"] = caller.Username ?? caller.CallerId.ToString(),
                };
                if (!string.IsNullOrWhiteSpace(caller.TokenId))
                    details["tokenId"] = caller.TokenId;
                await audit.RecordAsync(transaction.Connection, transaction.Transaction,
                    new AuditEvent("human_task.completed", caller.CallerId.ToString(), details), ct);
            }
            return Results.Json(new { taskId = r.TaskId, revision = r.Revision, outcome = r.Outcome },
                statusCode: StatusCodes.Status200OK);
        }

        return r.Status switch
        {
            StepActionStatus.NotFound => Results.Json(new { error = "task_not_found" }, statusCode: StatusCodes.Status404NotFound),
            StepActionStatus.Denied => Results.Json(new { error = "forbidden" }, statusCode: StatusCodes.Status403Forbidden),
            StepActionStatus.Excluded => Results.Json(new { error = "distinct_actor_required" }, statusCode: StatusCodes.Status403Forbidden),
            StepActionStatus.OutOfOrder or StepActionStatus.StaleRevision =>
                Results.Json(new { error = "out_of_order", revision = r.Revision }, statusCode: StatusCodes.Status409Conflict),
            _ => ValidationProblem(r.FieldErrors),
        };
    }

    private async Task<StepStartResult> StartCoreAsync(Guid applicationId, Guid actorId,
        IReadOnlyCollection<string> groups, RouteEntry route, string startId, JsonElement? data,
        ApplicationTransaction? transaction, CancellationToken cancellationToken)
    {
        if (!Guid.TryParse(startId, out var startGuid))
            return new StepStartResult(StepStartStatus.Invalid, startId, null,
                new Dictionary<string, string[]> { ["startId"] = ["invalid_start_id"] });

        if (!route.Target.TryGetValue("entryPointKey", out var entryPointKey) || string.IsNullOrWhiteSpace(entryPointKey))
            return new StepStartResult(StepStartStatus.NotFound, startId);

        JsonElement payload;
        if (data is null)
        {
            using var emptyDoc = JsonDocument.Parse("{}");
            payload = emptyDoc.RootElement.Clone();
        }
        else if (data.Value.ValueKind != JsonValueKind.Object)
        {
            return new StepStartResult(StepStartStatus.Invalid, startId, null,
                new Dictionary<string, string[]> { ["data"] = ["The step data must be a JSON object."] });
        }
        else
        {
            payload = data.Value;
        }

        try
        {
            var outcome = transaction is null
                ? await entryPointStarts.ReserveAsync(applicationId, actorId, groups, entryPointKey, startGuid,
                    payload, cancellationToken)
                : await entryPointStarts.ReserveAsync(applicationId, actorId, groups, entryPointKey, startGuid,
                    payload, transaction, cancellationToken);
            return new StepStartResult(StepStartStatus.Accepted, outcome.StartId.ToString(), outcome.RecordId);
        }
        catch (EntryPointStartRefusedException refused)
        {
            return refused.Reason switch
            {
                StartRefusal.NotFound => new StepStartResult(StepStartStatus.NotFound, startId),
                StartRefusal.Denied => new StepStartResult(StepStartStatus.Denied, startId),
                _ => new StepStartResult(StepStartStatus.Invalid, startId, null,
                    refused.Errors
                        .GroupBy(e => e.Field)
                        .ToDictionary(g => g.Key, g => g.Select(e => e.Message).ToArray(), StringComparer.Ordinal)),
            };
        }
    }

    private async Task<StepExecutionOutcome> CompleteCoreAsync(Guid applicationId, Guid actorId,
        IReadOnlyCollection<string> groups, RouteEntry route, Guid recordId, int revision, string outcome,
        JsonElement? data, ApplicationTransaction? transaction, CancellationToken cancellationToken)
    {
        if (!route.Target.TryGetValue("activityId", out var activityId)
            || !route.Target.TryGetValue("action", out var targetAction))
            return new StepExecutionOutcome(new StepActionResult(StepActionStatus.NotFound, Guid.Empty, 0));

        var match = await workflows.FindStepTaskAsync(
            applicationId, actorId, groups, recordId, activityId, cancellationToken);
        if (match is null)
            return new StepExecutionOutcome(new StepActionResult(StepActionStatus.NotFound, Guid.Empty, 0));

        // Verify the Business Record is also visible in the caller's Partner scope via Records.
        if (route.Target.TryGetValue("formKey", out var formKey)
            && route.Target.TryGetValue("formVersion", out var formVerText)
            && int.TryParse(formVerText, NumberStyles.None, CultureInfo.InvariantCulture, out var formVersion))
        {
            var form = await applications.GetDefinitionVersionAsync(
                applicationId, DefinitionKind.Form, formKey, formVersion, cancellationToken);
            if (form is not null && FormioSchema.Binding(form.Content).Entity is { } entity)
            {
                var record = await records.GetAsync(applicationId, actorId, groups, entity, recordId, cancellationToken);
                if (record.Outcome == RecordOutcome.NotFound)
                    return new StepExecutionOutcome(new StepActionResult(StepActionStatus.NotFound, Guid.Empty, 0));
            }
        }

        if (!match.IsOpen || !match.MatchesActivity)
            return new StepExecutionOutcome(new StepActionResult(StepActionStatus.OutOfOrder, match.TaskId, match.Revision));

        if (!match.AllowedOutcomes.Contains(targetAction, StringComparer.Ordinal)
            || !string.Equals(outcome, targetAction, StringComparison.Ordinal)
            || !match.AllowedOutcomes.Contains(outcome, StringComparer.Ordinal))
        {
            return new StepExecutionOutcome(
                new StepActionResult(StepActionStatus.Invalid, match.TaskId, match.Revision, outcome,
                    new Dictionary<string, string[]> { ["outcome"] = ["disallowed_outcome"] }),
                DisallowedOutcome: true,
                AllowedOutcomes: match.AllowedOutcomes);
        }

        var completion = await workflows.CompleteTask(applicationId, match.TaskId, actorId, groups, revision, outcome,
            data, cancellationToken: cancellationToken, transaction: transaction);

        return completion.Status switch
        {
            TaskCompletionStatus.Completed => new StepExecutionOutcome(
                new StepActionResult(StepActionStatus.Applied, match.TaskId, completion.Revision, completion.Outcome)),
            TaskCompletionStatus.NotFound => new StepExecutionOutcome(
                new StepActionResult(StepActionStatus.NotFound, match.TaskId, 0)),
            TaskCompletionStatus.Denied => new StepExecutionOutcome(
                new StepActionResult(StepActionStatus.Denied, match.TaskId, completion.Revision)),
            TaskCompletionStatus.Excluded => new StepExecutionOutcome(
                new StepActionResult(StepActionStatus.Excluded, match.TaskId, completion.Revision)),
            TaskCompletionStatus.StaleRevision or TaskCompletionStatus.RecordConflict => new StepExecutionOutcome(
                new StepActionResult(StepActionStatus.StaleRevision, match.TaskId, completion.Revision)),
            TaskCompletionStatus.OutcomeNotAllowed => new StepExecutionOutcome(
                new StepActionResult(StepActionStatus.Invalid, match.TaskId, completion.Revision, outcome,
                    new Dictionary<string, string[]> { ["outcome"] = ["disallowed_outcome"] }),
                DisallowedOutcome: true,
                AllowedOutcomes: completion.AllowedOutcomes ?? match.AllowedOutcomes),
            TaskCompletionStatus.FieldNotWritable => new StepExecutionOutcome(
                new StepActionResult(StepActionStatus.Invalid, match.TaskId, completion.Revision, outcome,
                    new Dictionary<string, string[]> { [completion.Field!] = ["field_not_writable_on_step"] })),
            _ => new StepExecutionOutcome(
                new StepActionResult(StepActionStatus.Invalid, match.TaskId, completion.Revision, outcome,
                    completion.FieldErrors
                    ?? completion.Errors?.GroupBy(e => e.Field)
                        .ToDictionary(g => g.Key, g => g.Select(e => e.Message).ToArray(), StringComparer.Ordinal))),
        };
    }

    private async Task<RouteEntry?> FindActiveEndpointAsync(Guid applicationId, string endpointKey,
        EndpointMode expectedMode, CancellationToken cancellationToken)
    {
        var active = await applications.GetActiveDefinitionsAsync(applicationId, DefinitionKind.Endpoint, cancellationToken);
        var match = active.FirstOrDefault(d => string.Equals(d.Key, endpointKey, StringComparison.Ordinal));
        if (match is null)
            return null;
        try
        {
            using var doc = JsonDocument.Parse(match.Content);
            var def = EndpointDefinition.Parse(match.Key, doc.RootElement);
            return def.Mode == expectedMode
                ? new RouteEntry(applicationId, def.Key, def.Method, def.PathTemplate, def.Mode, def.Target,
                    def.Async, def.Idempotent)
                : null;
        }
        catch (Exception exception) when (exception is JsonException or EndpointDefinitionException)
        {
            return null;
        }
    }

    internal static IResult ServiceRefusedResult() =>
        Results.Json(new { error = "service_cannot_act_on_tasks" }, statusCode: StatusCodes.Status403Forbidden);

    private static IResult ValidationProblem(IReadOnlyDictionary<string, string[]>? errors) =>
        Results.Problem(
            type: "https://egx.example/problems/validation",
            title: "The step data is invalid",
            statusCode: StatusCodes.Status422UnprocessableEntity,
            extensions: new Dictionary<string, object?>
            {
                ["errors"] = errors ?? new Dictionary<string, string[]>(StringComparer.Ordinal),
            });
}
