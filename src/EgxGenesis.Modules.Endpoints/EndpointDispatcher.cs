using System.Globalization;
using System.Text;
using System.Text.Json;
using EgxGenesis.Forms;
using EgxGenesis.Modules.Access;
using EgxGenesis.Modules.Applications;
using EgxGenesis.Modules.Audit;
using EgxGenesis.Modules.Records;
using EgxGenesis.Modules.Workflows;
using EgxGenesis.Observability;
using EgxGenesis.Persistence;
using Microsoft.AspNetCore.Http;

namespace EgxGenesis.Modules.Endpoints;

public enum RuntimeCallerKind { User, Service }

public sealed record RuntimeCaller(Guid ApplicationId, RuntimeCallerKind Kind, Guid CallerId,
    string[] Groups, Guid? PartnerId = null, bool CrossPartner = false, PartnerScope? PartnerScope = null,
    string? Username = null, string? TokenId = null);

public interface IEndpointTargets
{
    Task<IResult> ExecuteAsync(RouteEntry route, IReadOnlyDictionary<string, string> values,
        JsonElement body, RuntimeCaller caller, ApplicationTransaction transaction,
        CancellationToken ct);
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
            ["error"] = code,
            ["correlationId"] = context.TraceIdentifier,
        };
        if (errors is not null)
            payload["errors"] = errors;
        return Results.Json(payload, statusCode: status, contentType: "application/problem+json");
    }
}

public sealed class EndpointDispatcher(
    IAccess access,
    IPartnerScope partnerScope,
    IEndpointIdempotency idempotency,
    IEndpointTargets targets,
    Func<string> connectionString,
    IServiceIdentities? identityServices = null,
    IAudit? identityAudit = null,
    IExecutions? executions = null) : IEndpointDispatcher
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

        // #483: a Personal API Token is refused before the body is read, before the grant
        // check and before any Idempotency-Key or Execution work. A Service Identity JWT also
        // carries a scope claim and must keep today's behaviour.
        if (PersonalTokenScopes.IsPersonalToken(context.User)
            && !PersonalTokenScopes.Allows(match.Entry, context.User))
        {
            var needed = PersonalTokenScopes.NeededFor(match.Entry);
            context.Response.Headers.WWWAuthenticate =
                $"Bearer error=\"insufficient_scope\", scope=\"{needed}\"";
            return EndpointProblems.Write(context, StatusCodes.Status403Forbidden,
                "insufficient_scope", "Forbidden",
                $"The Personal API Token lacks the {needed} scope required by this Endpoint.");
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

        var values = match.Values.ToDictionary(pair => pair.Key,
            pair => Convert.ToString(pair.Value, CultureInfo.InvariantCulture) ?? "",
            StringComparer.Ordinal);

        if (ServiceIdentityAuthentication.IdentityOf(context.User) is { } service)
            return await DispatchServiceAsync(context, table, match.Entry, values, body, service, ct);

        if (DesignTimeAuthorization.ActorId(context.User) is not { } actorId)
            return EndpointProblems.Write(context, StatusCodes.Status401Unauthorized,
                "unauthorized", "Unauthorized", "A valid bearer token is required.");
        var groups = context.User.FindAll("groups").Select(claim => claim.Value).ToArray();
        if (!await access.CanEndpointAsync(table.ApplicationId, actorId, groups, match.Entry.EndpointKey, ct))
            return EndpointProblems.Write(context, StatusCodes.Status403Forbidden,
                "forbidden", "Forbidden", "The caller holds no invoke grant on this Endpoint.");

        var partner = await partnerScope.ResolveAsync(table.ApplicationId, actorId, groups, ct);
        var caller = new RuntimeCaller(table.ApplicationId, RuntimeCallerKind.User, actorId, groups, partner.PartnerId,
            Username: context.User.FindFirst("preferred_username")?.Value,
            TokenId: context.User.FindFirst("token_id")?.Value);

        string? idempotencyKey = null;
        if (match.Entry.Idempotent || match.Entry.Async || match.Entry.Mode is EndpointMode.Start or EndpointMode.Step)
        {
            idempotencyKey = context.Request.Headers["Idempotency-Key"].ToString();
            if (string.IsNullOrEmpty(idempotencyKey))
                return EndpointProblems.Write(context, StatusCodes.Status400BadRequest,
                    "missing_idempotency_key", "Bad request",
                    "An Idempotency-Key header is required for this Endpoint.");
        }

        try
        {
            await using var transaction = await ApplicationScope.BeginAsync(connectionString(), "egx_endpoints",
                table.ApplicationId, actorId, partner, ct, groups);

            var bodyText = body.ValueKind == JsonValueKind.Undefined ? "null" : body.GetRawText();
            IdempotencyRequest? request = null;
            if (idempotencyKey is not null)
            {
                // Scope the hash to the concrete method, route and matched values as well as
                // the Definition key, so a Release that moves the route cannot replay an old row.
                var fingerprintValues = new Dictionary<string, string>(values, StringComparer.Ordinal)
                {
                    ["\u0000method"] = match.Entry.Method.Method,
                    ["\u0000route"] = match.Entry.PathTemplate,
                };
                var endpointKey = match.Entry.Mode == EndpointMode.Step && values.TryGetValue("id", out var stepRecordId)
                    ? $"{match.Entry.EndpointKey}:{stepRecordId}"
                    : match.Entry.EndpointKey;
                request = new IdempotencyRequest(table.ApplicationId, "user", actorId.ToString(),
                    endpointKey, idempotencyKey, bodyText, partner.PartnerId, fingerprintValues);
                if (await ClaimAsync(context, transaction, request, ct, match.Entry.Async) is { } claimed)
                    return claimed;
            }

            if (match.Entry.Async)
            {
                var accepted = await (executions ?? throw new InvalidOperationException(
                    "Execution support is not registered (#91).")).AcceptAsync(transaction,
                    table.ApplicationId, match.Entry.EndpointKey, "user", actorId.ToString(), groups,
                    partner.PartnerId, bodyText, ct);
                var payload = JsonSerializer.Serialize(new { id = accepted.Id, statusUrl = accepted.StatusUrl });
                if (request is not null)
                    await idempotency.CompleteAsync(transaction, request, StatusCodes.Status202Accepted, payload,
                        "application/json", ct);
                await transaction.Transaction.CommitAsync(ct);
                return new CapturedResult(StatusCodes.Status202Accepted, "application/json",
                    Encoding.UTF8.GetBytes(payload), accepted.StatusUrl);
            }

            var result = await targets.ExecuteAsync(match.Entry, values, body, caller, transaction, ct);
            if (request is null)
            {
                await transaction.Transaction.CommitAsync(ct);
                return result;
            }

            var captured = await CaptureAsync(context, result, ct);
            if (captured.Status >= 400)
            {
                await transaction.Transaction.RollbackAsync(ct);
                return new CapturedResult(captured.Status, captured.ContentType, captured.Body);
            }

            await idempotency.CompleteAsync(transaction, request, captured.Status,
                Encoding.UTF8.GetString(captured.Body), captured.ContentType ?? "", ct);
            await transaction.Transaction.CommitAsync(ct);
            return new CapturedResult(captured.Status, captured.ContentType, captured.Body);
        }
        catch (EndpointExecutionException exception)
        {
            return EndpointProblems.Write(context, exception.Error.Status, exception.Error.Code,
                exception.Error.Title, exception.Error.Detail, exception.Error.Errors);
        }
    }

    // ADR-0032 / #89: a Service caller is authorized from access.service_grants, never
    // IAccess.CanAsync; every granted call runs in one transaction with its audit row.
    private async Task<IResult> DispatchServiceAsync(HttpContext context, RouteTable table,
        RouteEntry route, IReadOnlyDictionary<string, string> values, JsonElement body,
        ServiceIdentity service, CancellationToken ct)
    {
        if (route.Mode is EndpointMode.Start or EndpointMode.Step)
            return StepActions.ServiceRefusedResult();

        var services = identityServices
            ?? throw new InvalidOperationException("Service Identity support is not registered (#89).");
        if (!await services.IsGrantedAsync(service.Id, table.ApplicationId, route.EndpointKey, ct))
            return EndpointProblems.Write(context, StatusCodes.Status403Forbidden,
                "endpoint_not_granted", "Forbidden", "The Service Identity holds no grant on this Endpoint.");

        var crossPartner = await services.IsCrossPartnerAsync(service.Id, table.ApplicationId,
            route.EndpointKey, ct);
        var partner = crossPartner
            ? PartnerScope.Internal
            : service.PartnerId is { } partnerId
                ? PartnerScope.ForPartner(partnerId)
                : new PartnerScope("deny", null);
        var caller = new RuntimeCaller(table.ApplicationId, RuntimeCallerKind.Service, service.Id, [],
            service.PartnerId, crossPartner, partner);

        string? idempotencyKey = null;
        if (route.Idempotent || route.Async)
        {
            idempotencyKey = context.Request.Headers["Idempotency-Key"].ToString();
            if (string.IsNullOrEmpty(idempotencyKey))
                return EndpointProblems.Write(context, StatusCodes.Status400BadRequest,
                    "missing_idempotency_key", "Bad request",
                    "An Idempotency-Key header is required for this Endpoint.");
        }

        await using var transaction = await ApplicationScope.BeginAsync(connectionString(), "egx_endpoints",
            table.ApplicationId, service.Id, partner, ct, groups: []);
        var bodyText = body.ValueKind == JsonValueKind.Undefined ? "null" : body.GetRawText();
        IdempotencyRequest? request = null;
        if (idempotencyKey is not null)
        {
            var fingerprintValues = new Dictionary<string, string>(values, StringComparer.Ordinal)
            {
                ["\u0000method"] = route.Method.Method,
                ["\u0000route"] = route.PathTemplate,
            };
            request = new IdempotencyRequest(table.ApplicationId, "service", service.Id.ToString(),
                route.EndpointKey, idempotencyKey, bodyText, service.PartnerId, fingerprintValues);
            if (await ClaimAsync(context, transaction, request, ct, route.Async) is { } claimed)
                return claimed;
        }

        if (route.Async)
        {
            var accepted = await (executions ?? throw new InvalidOperationException(
                "Execution support is not registered (#91).")).AcceptAsync(transaction,
                table.ApplicationId, route.EndpointKey, "service", service.Id.ToString(), [], service.PartnerId,
                bodyText, ct);
            var payload = JsonSerializer.Serialize(new { id = accepted.Id, statusUrl = accepted.StatusUrl });
            if (request is not null)
                await idempotency.CompleteAsync(transaction, request, StatusCodes.Status202Accepted, payload,
                    "application/json", ct);
            await AuditServiceCallAsync(transaction, table.ApplicationId, route, service, crossPartner,
                StatusCodes.Status202Accepted, ct);
            await transaction.Transaction.CommitAsync(ct);
            return new CapturedResult(StatusCodes.Status202Accepted, "application/json",
                Encoding.UTF8.GetBytes(payload), accepted.StatusUrl);
        }

        IResult result;
        try
        {
            result = await targets.ExecuteAsync(route, values, body, caller, transaction, ct);
        }
        catch (EndpointExecutionException exception)
        {
            result = EndpointProblems.Write(context, exception.Error.Status, exception.Error.Code,
                exception.Error.Title, exception.Error.Detail, exception.Error.Errors);
        }

        (int Status, string? ContentType, byte[] Body)? captured = null;
        if (request is not null)
        {
            captured = await CaptureAsync(context, result, ct);
            result = new CapturedResult(captured.Value.Status, captured.Value.ContentType, captured.Value.Body);
        }
        var statusCode = captured?.Status
            ?? (result is IStatusCodeHttpResult { StatusCode: { } status } ? status : 200);

        await AuditServiceCallAsync(transaction, table.ApplicationId, route, service, crossPartner,
            statusCode, ct);

        if (request is not null && captured is { } saved)
        {
            if (saved.Status >= 400)
            {
                await transaction.Transaction.RollbackAsync(ct);
                return result;
            }
            await idempotency.CompleteAsync(transaction, request, saved.Status,
                Encoding.UTF8.GetString(saved.Body), saved.ContentType ?? "", ct);
        }
        await transaction.Transaction.CommitAsync(ct);
        return result;
    }

    private async Task AuditServiceCallAsync(ApplicationTransaction transaction, Guid applicationId,
        RouteEntry route, ServiceIdentity service, bool crossPartner, int statusCode, CancellationToken ct)
    {
        transaction.SetRole("egx_endpoints");
        var audit = identityAudit
            ?? throw new InvalidOperationException("Audit support is not registered (#89).");
        if (crossPartner)
            await audit.RecordAsync(transaction.Connection, transaction.Transaction, new AuditEvent(
                "partner.cross_access", service.Id.ToString(),
                new Dictionary<string, string?>
                {
                    ["application"] = applicationId.ToString(),
                    ["endpointKey"] = route.EndpointKey,
                    ["partner"] = service.PartnerId?.ToString() ?? "",
                }), ct);
        await audit.RecordAsync(transaction.Connection, transaction.Transaction, new AuditEvent(
            "service.endpoint_called", service.Id.ToString(),
            new Dictionary<string, string?>
            {
                ["applicationId"] = applicationId.ToString(),
                ["endpointKey"] = route.EndpointKey,
                ["statusCode"] = statusCode.ToString(CultureInfo.InvariantCulture),
                ["crossPartner"] = crossPartner.ToString().ToLowerInvariant(),
            }), ct);
    }

    // Returns a response for a refused/replayed claim, or null when this request owns the key.
    private async Task<IResult?> ClaimAsync(HttpContext context, ApplicationTransaction transaction,
        IdempotencyRequest request, CancellationToken ct, bool asyncRoute = false)
    {
        var claim = await idempotency.ClaimAsync(transaction, request, ct);
        return claim.Outcome switch
        {
            IdempotencyOutcome.Claimed => null,
            IdempotencyOutcome.Replayed => new CapturedResult(claim.StatusCode!.Value, claim.ContentType,
                Encoding.UTF8.GetBytes(claim.Body!), asyncRoute ? StatusUrlFromBody(claim.Body) : null),
            IdempotencyOutcome.KeyReused => Conflict(
                EndpointProblems.Write(context, StatusCodes.Status422UnprocessableEntity,
                    "idempotency_key_reused", "Unprocessable Content",
                    "The Idempotency-Key was reused with a different payload.")),
            IdempotencyOutcome.InProgress => Conflict(
                EndpointProblems.Write(context, StatusCodes.Status409Conflict,
                    "request_in_progress", "Conflict",
                    "A request with this Idempotency-Key is still in progress.")),
            IdempotencyOutcome.InvalidKey => EndpointProblems.Write(context, StatusCodes.Status400BadRequest,
                "invalid_idempotency_key", "Bad request",
                "Idempotency-Key must be 1 to 128 letters, digits, underscores or hyphens."),
            IdempotencyOutcome.BodyTooLarge => EndpointProblems.Write(context, StatusCodes.Status413PayloadTooLarge,
                "body_too_large", "Payload too large",
                "The request body exceeds 1 MiB of UTF-8."),
            IdempotencyOutcome.InvalidPayload => EndpointProblems.Write(context, StatusCodes.Status400BadRequest,
                "body_invalid", "Invalid JSON",
                "The request body is not a valid idempotency payload."),
            IdempotencyOutcome.Denied => EndpointProblems.Write(context, StatusCodes.Status403Forbidden,
                "forbidden", "Forbidden", "The caller is not permitted."),
            _ => throw new InvalidOperationException($"Unknown idempotency outcome {claim.Outcome}."),
        };
    }

    private static IResult Conflict(IResult result)
    {
        PlatformMetrics.IdempotencyConflicts.Add(1);
        return result;
    }

    private static async Task<(int Status, string? ContentType, byte[] Body)> CaptureAsync(
        HttpContext context, IResult result, CancellationToken ct)
    {
        var capture = new DefaultHttpContext
        {
            RequestServices = context.RequestServices,
            User = context.User,
            TraceIdentifier = context.TraceIdentifier,
        };
        capture.Request.Method = context.Request.Method;
        capture.Request.Path = context.Request.Path;
        capture.Request.Scheme = context.Request.Scheme;
        capture.Request.Host = context.Request.Host;
        using var stream = new MemoryStream();
        capture.Response.Body = stream;
        await result.ExecuteAsync(capture);
        return (capture.Response.StatusCode, capture.Response.ContentType, stream.ToArray());
    }

    private static string? StatusUrlFromBody(string? body)
    {
        if (string.IsNullOrWhiteSpace(body))
            return null;
        try
        {
            using var document = JsonDocument.Parse(body);
            return document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("statusUrl", out var element)
                && element.ValueKind == JsonValueKind.String
                ? element.GetString()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private sealed class CapturedResult(int statusCode, string? contentType, byte[] body,
        string? location = null) : IResult
    {
        public async Task ExecuteAsync(HttpContext httpContext)
        {
            httpContext.Response.StatusCode = statusCode;
            if (!string.IsNullOrEmpty(location))
                httpContext.Response.Headers.Location = location;
            if (!string.IsNullOrEmpty(contentType))
                httpContext.Response.ContentType = contentType;
            httpContext.Response.ContentLength = body.Length;
            await httpContext.Response.Body.WriteAsync(body, httpContext.RequestAborted);
        }
    }
}

public sealed class WorkflowEndpointTarget(IEntryPointStarts starts) : IEndpointTargets
{
    public async Task<IResult> ExecuteAsync(RouteEntry route, IReadOnlyDictionary<string, string> values,
        JsonElement body, RuntimeCaller caller, ApplicationTransaction transaction, CancellationToken ct)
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
                route.Target["workflow"], startId, data, transaction, ct, caller.PartnerScope);
            return Results.Json(new { startId = outcome.StartId, recordId = outcome.RecordId },
                statusCode: StatusCodes.Status202Accepted);
        }
        catch (EntryPointStartRefusedException refused)
        {
            throw new EndpointExecutionException(refused.ErrorFor());
        }
    }
}

internal static class EntryPointStartRefusalExtensions
{
    public static EndpointError ErrorFor(this EntryPointStartRefusedException refused) => refused.Reason switch
    {
        StartRefusal.Denied => new EndpointError(StatusCodes.Status403Forbidden, "forbidden", "Forbidden", refused.Message),
        StartRefusal.NotFound => new EndpointError(StatusCodes.Status404NotFound, "route_not_found", "Not found", refused.Message),
        _ => new EndpointError(StatusCodes.Status422UnprocessableEntity, "body_invalid", "Invalid body", refused.Message, refused.Errors),
    };
}

public sealed class RecordsEndpointTarget(IApplications applications, IRecords records, IWorkflows workflows) : IEndpointTargets
{
    public async Task<IResult> ExecuteAsync(RouteEntry route, IReadOnlyDictionary<string, string> values,
        JsonElement body, RuntimeCaller caller, ApplicationTransaction transaction, CancellationToken ct)
    {
        var entity = route.Target["entity"];
        switch (route.Target["operation"])
        {
            case "get":
            {
                var id = RecordId(route, values);
                var result = await records.GetAsync(route.ApplicationId, caller.CallerId, caller.Groups, entity, id, ct, transaction);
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
                var all = new List<BusinessRecord>();
                while (true)
                {
                    var result = await records.QueryAsync(route.ApplicationId, caller.CallerId, caller.Groups, entity,
                        model.Version, new RecordQuery(Take: RecordQueryBuilder.MaxTake, Skip: all.Count), ct, transaction);
                    if (result.Outcome != RecordOutcome.Ok)
                        throw Forbidden();
                    all.AddRange(result.Records!);
                    if (result.Records!.Count == 0 || all.Count >= result.Total)
                        break;
                }
                return Results.Ok(all.Select(record => new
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
                    entity, model.Version, body.GetRawText(), cancellationToken: ct, tx: transaction,
                    partnerOverride: caller.PartnerScope);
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
                    cancellationToken: ct, auditPath: "endpoint", tx: transaction);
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

internal sealed class CompositeEndpointTargets(
    WorkflowEndpointTarget workflows,
    RecordsEndpointTarget records,
    StepActions steps) : IEndpointTargets
{
    public Task<IResult> ExecuteAsync(RouteEntry route, IReadOnlyDictionary<string, string> values,
        JsonElement body, RuntimeCaller caller, ApplicationTransaction transaction, CancellationToken ct) =>
        route.Mode switch
        {
            EndpointMode.Workflow => workflows.ExecuteAsync(route, values, body, caller, transaction, ct),
            EndpointMode.Start or EndpointMode.Step => steps.ExecuteHttpAsync(route, values, body, caller, transaction, ct),
            _ => records.ExecuteAsync(route, values, body, caller, transaction, ct),
        };
}
