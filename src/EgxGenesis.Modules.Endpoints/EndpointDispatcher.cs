using System.Text.Json;
using EgxGenesis.Forms;
using EgxGenesis.Modules.Access;
using EgxGenesis.Modules.Applications;
using EgxGenesis.Modules.Records;
using EgxGenesis.Modules.Workflows;
using Microsoft.AspNetCore.Http;

namespace EgxGenesis.Modules.Endpoints;

public enum RuntimeCallerKind { User, Service }

public sealed record RuntimeCaller(Guid ApplicationId, RuntimeCallerKind Kind, Guid CallerId,
    string[] Groups, Guid? PartnerId = null);

public interface IEndpointTargets
{
    Task<IResult> ExecuteAsync(RouteEntry route, IReadOnlyDictionary<string, string> values,
        JsonElement body, RuntimeCaller caller, CancellationToken ct);
}

public interface IEndpointDispatcher
{
    Task<IResult> DispatchAsync(HttpContext context, RouteTable table, CancellationToken ct);
}

public sealed record EndpointError(int Status, string Code, string Title, string Detail, object? Errors = null);

public sealed class EndpointExecutionException(EndpointError error) : Exception(error.Detail)
{
    public EndpointError Error { get; } = error;
}

public static class EndpointProblems
{
    public static IResult Write(HttpContext context, int status, string code, string title, string detail, object? errors = null)
    {
        var payload = new Dictionary<string, object?>
        {
            ["type"] = $"https://egx.example/problems/{code}",
            ["title"] = title,
            ["status"] = status,
            ["detail"] = detail,
            ["code"] = code,
            ["correlationId"] = context.TraceIdentifier,
        };
        if (errors is not null)
            payload["errors"] = errors;
        return Results.Json(payload, statusCode: status, contentType: "application/problem+json");
    }
}

public sealed class EndpointDispatcher(IAccess access, IEndpointTargets targets) : IEndpointDispatcher
{
    public async Task<IResult> DispatchAsync(HttpContext context, RouteTable table, CancellationToken ct)
    {
        var path = new PathString("/" + ((string?)context.Request.RouteValues["path"] ?? "").TrimStart('/'));
        var method = new HttpMethod(context.Request.Method);
        if (table.Match(method, path) is not { } match)
        {
            if (table.MatchesPath(path))
            {
                context.Response.Headers.Allow = string.Join(", ", table.MethodsFor(path).Select(candidate => candidate.Method));
                return EndpointProblems.Write(context, StatusCodes.Status405MethodNotAllowed,
                    "method_not_allowed", "Method not allowed", $"No Endpoint allows {method.Method} {path}.");
            }
            return EndpointProblems.Write(context, StatusCodes.Status404NotFound,
                "route_not_found", "Not found", $"No Endpoint matches {method.Method} {context.Request.Path}.");
        }

        JsonElement body = default;
        if (method != HttpMethod.Get && method != HttpMethod.Head && context.Request.ContentLength != 0)
        {
            try
            {
                using var document = await JsonDocument.ParseAsync(context.Request.Body, cancellationToken: ct);
                body = document.RootElement.Clone();
            }
            catch (JsonException)
            {
                return EndpointProblems.Write(context, StatusCodes.Status400BadRequest,
                    "body_invalid", "Invalid JSON", "The request body is not valid JSON.");
            }
        }

        if (DesignTimeAuthorization.ActorId(context.User) is not { } actorId)
            return EndpointProblems.Write(context, StatusCodes.Status401Unauthorized,
                "unauthorized", "Unauthorized", "A valid bearer token is required.");
        var groups = context.User.FindAll("groups").Select(claim => claim.Value).ToArray();
        if (!await access.CanEndpointAsync(table.ApplicationId, actorId, groups, match.Entry.EndpointKey, ct))
            return EndpointProblems.Write(context, StatusCodes.Status403Forbidden,
                "forbidden", "Forbidden", "The caller holds no invoke grant on this Endpoint.");

        var caller = new RuntimeCaller(table.ApplicationId, RuntimeCallerKind.User, actorId, groups);
        try
        {
            var values = match.Values.ToDictionary(pair => pair.Key,
                pair => Convert.ToString(pair.Value, System.Globalization.CultureInfo.InvariantCulture) ?? "",
                StringComparer.Ordinal);
            return await targets.ExecuteAsync(match.Entry, values, body, caller, ct);
        }
        catch (EndpointExecutionException exception)
        {
            return EndpointProblems.Write(context, exception.Error.Status, exception.Error.Code,
                exception.Error.Title, exception.Error.Detail, exception.Error.Errors);
        }
    }
}

public sealed class WorkflowEndpointTarget(IEntryPointStarts starts) : IEndpointTargets
{
    public async Task<IResult> ExecuteAsync(RouteEntry route, IReadOnlyDictionary<string, string> values,
        JsonElement body, RuntimeCaller caller, CancellationToken ct)
    {
        if (body.ValueKind != JsonValueKind.Object
            || !body.TryGetProperty("startId", out var startElement)
            || startElement.ValueKind != JsonValueKind.String
            || !Guid.TryParse(startElement.GetString(), out var startId)
            || startId == Guid.Empty)
            throw new EndpointExecutionException(new EndpointError(StatusCodes.Status422UnprocessableEntity,
                "body_invalid", "Invalid body", "startId must be a non-empty UUID."));

        var data = body.TryGetProperty("data", out var dataElement) ? dataElement : default;
        try
        {
            var outcome = await starts.ReserveAsync(route.ApplicationId, caller.CallerId, caller.Groups,
                route.Target["workflow"], startId, data, ct);
            return Results.Json(new { startId = outcome.StartId, recordId = outcome.RecordId },
                statusCode: StatusCodes.Status202Accepted);
        }
        catch (EntryPointStartRefusedException refused)
        {
            throw new EndpointExecutionException(refused.Reason switch
            {
                StartRefusal.Denied => new EndpointError(StatusCodes.Status403Forbidden, "forbidden", "Forbidden", refused.Message),
                StartRefusal.NotFound => new EndpointError(StatusCodes.Status404NotFound, "route_not_found", "Not found", refused.Message),
                _ => new EndpointError(StatusCodes.Status422UnprocessableEntity, "body_invalid", "Invalid body", refused.Message, refused.Errors),
            });
        }
    }
}

public sealed class RecordsEndpointTarget(IApplications applications, IRecords records, IWorkflows workflows) : IEndpointTargets
{
    public async Task<IResult> ExecuteAsync(RouteEntry route, IReadOnlyDictionary<string, string> values,
        JsonElement body, RuntimeCaller caller, CancellationToken ct)
    {
        var entity = route.Target["entity"];
        switch (route.Target["operation"])
        {
            case "get":
            {
                var id = RecordId(route, values);
                var result = await records.GetAsync(route.ApplicationId, caller.CallerId, caller.Groups, entity, id, ct);
                return result.Outcome switch
                {
                    RecordOutcome.Ok when result.Record is { } record => Results.Ok(new
                    {
                        id = record.Id, entity, data = record.Data, revision = record.Revision, dataModelVersion = record.DataModelVersion,
                    }),
                    RecordOutcome.Denied => throw Forbidden(),
                    _ => throw NotFound(entity, id),
                };
            }
            case "query":
            case "list":
            {
                var model = await ModelAsync(route.ApplicationId, entity, ct);
                var result = await records.QueryAsync(route.ApplicationId, caller.CallerId, caller.Groups, entity, model.Version, ct);
                if (result.Outcome != RecordOutcome.Ok)
                    throw Forbidden();
                return Results.Ok(result.Records!.Select(record => new
                {
                    id = record.Id, data = record.Data, revision = record.Revision, dataModelVersion = record.DataModelVersion,
                }));
            }
            case "create":
            {
                if (body.ValueKind != JsonValueKind.Object)
                    throw InvalidBody("The request body must be a JSON object.");
                var model = await ModelAsync(route.ApplicationId, entity, ct);
                var written = await records.CreateAsync(route.ApplicationId, caller.CallerId, caller.Groups,
                    entity, model.Version, body.GetRawText(), cancellationToken: ct);
                return WriteResult(entity, written, StatusCodes.Status201Created);
            }
            case "update":
            {
                var id = RecordId(route, values);
                if (await workflows.HasOpenTaskForRecordAsync(route.ApplicationId, id, caller.CallerId, ct))
                    throw new EndpointExecutionException(new EndpointError(StatusCodes.Status409Conflict,
                        "record_in_workflow", "Conflict", "The record is owned by a Workflow."));
                if (body.ValueKind != JsonValueKind.Object
                    || !body.TryGetProperty("revision", out var revisionElement)
                    || !revisionElement.TryGetInt32(out var revision)
                    || !body.TryGetProperty("data", out var data)
                    || data.ValueKind != JsonValueKind.Object)
                    throw InvalidBody("An update needs an integer \"revision\" and an object \"data\".");
                var model = await ModelAsync(route.ApplicationId, entity, ct);
                var written = await records.UpdateAsync(route.ApplicationId, caller.CallerId, caller.Groups,
                    entity, id, revision, data.GetRawText(), model.Version,
                    cancellationToken: ct, auditPath: "endpoint");
                return WriteResult(entity, written, StatusCodes.Status200OK);
            }
            default:
                throw new EndpointExecutionException(new EndpointError(StatusCodes.Status404NotFound,
                    "route_not_found", "Not found", $"Unknown Records operation \"{route.Target["operation"]}\"."));
        }
    }

    private async Task<ActiveDefinition> ModelAsync(Guid applicationId, string entity, CancellationToken ct) =>
        await applications.GetActiveDefinitionAsync(applicationId, DefinitionKind.DataModel, entity, ct)
        ?? throw new EndpointExecutionException(new EndpointError(StatusCodes.Status404NotFound,
            "record_not_found", "Record not found", $"No published Data Model exists for \"{entity}\"."));

    private static Guid RecordId(RouteEntry route, IReadOnlyDictionary<string, string> values)
    {
        if (!values.TryGetValue("id", out var raw) || !Guid.TryParse(raw, out var id))
            throw new EndpointExecutionException(new EndpointError(StatusCodes.Status404NotFound,
                "record_not_found", "Record not found", $"No record exists for {route.Target["entity"]}/{raw}."));
        return id;
    }

    private static IResult WriteResult(string entity, RecordWriteResult written, int successStatus)
    {
        switch (written.Outcome)
        {
            case RecordOutcome.Ok when written.Record is { } record:
                return Results.Json(new { id = record.Id, entity, data = record.Data, revision = record.Revision, dataModelVersion = record.DataModelVersion },
                    statusCode: successStatus);
            case RecordOutcome.Ok:
                return Results.Json(new { id = written.Id, dataModelVersion = written.DataModelVersion },
                    statusCode: successStatus);
            case RecordOutcome.StaleRevision:
                throw new EndpointExecutionException(new EndpointError(StatusCodes.Status409Conflict,
                    "stale_revision", "Conflict", "The record changed since it was read."));
            case RecordOutcome.Denied:
                throw Forbidden();
            case RecordOutcome.NotFound:
                throw NotFound(entity, Guid.Empty);
            case RecordOutcome.PartnerOwnerNotSettable:
                throw InvalidBody("partner_owner_id is managed by the platform.");
            default:
                throw new EndpointExecutionException(new EndpointError(StatusCodes.Status422UnprocessableEntity,
                    "body_invalid", "Invalid body", "The record data violates the Data Model constraints.",
                    written.Errors?.ToDictionary(error => error.Field, error => new[] { error.Message })));
        }
    }

    private static EndpointExecutionException Forbidden() => new(new EndpointError(
        StatusCodes.Status403Forbidden, "forbidden", "Forbidden", "The caller holds no permission on this Entity."));

    private static EndpointExecutionException NotFound(string entity, Guid id) => new(new EndpointError(
        StatusCodes.Status404NotFound, "record_not_found", "Record not found", $"No record exists for {entity}/{id}."));

    private static EndpointExecutionException InvalidBody(string detail) => new(new EndpointError(
        StatusCodes.Status422UnprocessableEntity, "body_invalid", "Invalid body", detail));
}

public sealed class CompositeEndpointTargets(WorkflowEndpointTarget workflows, RecordsEndpointTarget records) : IEndpointTargets
{
    public Task<IResult> ExecuteAsync(RouteEntry route, IReadOnlyDictionary<string, string> values,
        JsonElement body, RuntimeCaller caller, CancellationToken ct) =>
        route.Mode == EndpointMode.Workflow
            ? workflows.ExecuteAsync(route, values, body, caller, ct)
            : records.ExecuteAsync(route, values, body, caller, ct);
}
