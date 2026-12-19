using System.Text;
using System.Text.Json;
using EgxGenesis.Modules.Access;
using EgxGenesis.Modules.Applications;
using EgxGenesis.Modules.Audit;
using EgxGenesis.Persistence;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace EgxGenesis.Modules.Endpoints;

public interface IExecutionProcessor
{
    Task ReconcileAsync(CancellationToken cancellationToken = default);
}

// Claims Accepted rows (and stale Claimed rows after the 60-second bound) with
// FOR UPDATE SKIP LOCKED, commits before running, then re-runs the Endpoint's sync target
// under the caller's Partner scope. A stale non-idempotent row ends Failed(unknown_outcome)
// and is never re-run. Every state change and its execution.finished audit row commit
// together.
internal sealed class ExecutionProcessor(string connection, IServiceProvider services)
    : IExecutionProcessor
{
    private const int BatchSize = 16;
    private const string WorkerSetting = "SELECT set_config('app.execution_worker', 'on', true)";
    private static readonly IReadOnlyDictionary<string, string> NoRouteValues =
        new Dictionary<string, string>(StringComparer.Ordinal);
    private static readonly JsonSerializerOptions ErrorJson = new(JsonSerializerDefaults.Web);

    public async Task ReconcileAsync(CancellationToken cancellationToken = default)
    {
        foreach (var execution in await ClaimPendingAsync(cancellationToken))
            await ExecuteAsync(execution, cancellationToken);
        await ApplyRetentionAsync(cancellationToken);
    }

    private async Task ExecuteAsync(ClaimedExecution execution, CancellationToken cancellationToken)
    {
        var applications = services.GetRequiredService<IApplications>();
        var route = await FindRouteAsync(execution, applications, cancellationToken);
        if (route is null)
        {
            await FailAsync(execution, new ExecutionError("about:blank", "Endpoint call failed",
                StatusCodes.Status404NotFound, "route_not_found"), cancellationToken);
            return;
        }
        if (execution.WasStale && !route.Idempotent)
        {
            await FailAsync(execution, UnknownOutcome(), cancellationToken);
            return;
        }

        RuntimeCaller? caller = null;
        PartnerScope? partner = null;
        Guid? actorId = null;
        if (execution.CallerKind == "user")
        {
            if (!Guid.TryParse(execution.CallerId, out var userId))
            {
                await FailAsync(execution, Forbidden(), cancellationToken);
                return;
            }
            var access = services.GetRequiredService<IAccess>();
            if (!await access.CanEndpointAsync(execution.ApplicationId, userId, execution.CallerGroups,
                    execution.EndpointKey, cancellationToken))
            {
                await FailAsync(execution, Forbidden(), cancellationToken);
                return;
            }
            partner = await services.GetRequiredService<IPartnerScope>().ResolveAsync(
                execution.ApplicationId, userId, execution.CallerGroups, cancellationToken);
            caller = new RuntimeCaller(execution.ApplicationId, RuntimeCallerKind.User, userId,
                execution.CallerGroups.ToArray(), partner.PartnerId, PartnerScope: partner);
            actorId = userId;
        }
        else if (execution.CallerKind == "service")
        {
            var identities = services.GetService<IServiceIdentities>();
            if (identities is null || !Guid.TryParse(execution.CallerId, out var serviceId))
            {
                await FailAsync(execution, Forbidden(), cancellationToken);
                return;
            }
            var identity = await identities.FindByIdAsync(serviceId, cancellationToken);
            if (identity is null || identity.Internal
                || !await identities.IsGrantedAsync(serviceId, execution.ApplicationId,
                    execution.EndpointKey, cancellationToken))
            {
                await FailAsync(execution, Forbidden(), cancellationToken);
                return;
            }
            var crossPartner = await identities.IsCrossPartnerAsync(serviceId, execution.ApplicationId,
                execution.EndpointKey, cancellationToken);
            partner = crossPartner
                ? PartnerScope.Internal
                : identity.PartnerId is { } partnerId
                    ? PartnerScope.ForPartner(partnerId)
                    : new PartnerScope("deny", null);
            caller = new RuntimeCaller(execution.ApplicationId, RuntimeCallerKind.Service, serviceId, [],
                identity.PartnerId, crossPartner, partner);
            actorId = serviceId;
        }
        else
        {
            await FailAsync(execution, Forbidden(), cancellationToken);
            return;
        }

        JsonElement body = default;
        var bodyText = execution.RequestBody ?? "null";
        try
        {
            using var document = JsonDocument.Parse(bodyText);
            body = document.RootElement.Clone();
        }
        catch (JsonException)
        {
            await FailAsync(execution, new ExecutionError("about:blank", "Endpoint call failed",
                StatusCodes.Status422UnprocessableEntity, "body_invalid"), cancellationToken);
            return;
        }

        ExecutionError? failure = null;
        try
        {
            var targets = services.GetRequiredService<IEndpointTargets>();
            await using var scope = await ApplicationScope.BeginAsync(connection, "egx_endpoints",
                execution.ApplicationId, actorId, partner, cancellationToken, execution.CallerGroups);
            var result = await targets.ExecuteAsync(route, NoRouteValues, body, caller, scope,
                cancellationToken);
            var captured = await CaptureAsync(result, cancellationToken);
            if (captured.Status >= 400)
            {
                await scope.Transaction.RollbackAsync(cancellationToken);
                failure = ErrorFromBody(captured.Status, captured.Body);
            }
            else
            {
                scope.SetRole("egx_endpoints");
                await using (var update = new NpgsqlCommand(
                    """
                    UPDATE endpoints.executions
                    SET state = 'Succeeded', result_status = @status, result_body = @body,
                        error = NULL, finished_at = now()
                    WHERE id = @id AND application_id = @application_id AND state = 'Claimed'
                    """, scope.Connection, scope.Transaction))
                {
                    update.Parameters.AddWithValue("id", execution.Id);
                    update.Parameters.AddWithValue("application_id", execution.ApplicationId);
                    update.Parameters.AddWithValue("status", captured.Status);
                    update.Parameters.AddWithValue("body", Encoding.UTF8.GetString(captured.Body));
                    if (await update.ExecuteNonQueryAsync(cancellationToken) != 1)
                        throw new InvalidOperationException("The claimed Execution could not be updated.");
                }
                if (services.GetService<IAudit>() is { } audit)
                {
                    await audit.RecordAsync(scope.Connection, scope.Transaction, new AuditEvent(
                        "execution.finished", execution.CallerId, new Dictionary<string, string?>
                        {
                            ["executionId"] = execution.Id.ToString(),
                            ["state"] = "Succeeded",
                        }), cancellationToken);
                }
                await scope.Transaction.CommitAsync(cancellationToken);
                return;
            }
        }
        catch (EndpointExecutionException exception)
        {
            failure = new ExecutionError("about:blank", "Endpoint call failed",
                exception.Error.Status, exception.Error.Code);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            services.GetService<ILogger<ExecutionProcessor>>()?.LogWarning(exception,
                "Execution {ExecutionId} failed with {ErrorType}.", execution.Id,
                exception.GetType().Name);
            failure = ExecutionJson.Generic();
        }

        if (failure is not null)
            await FailAsync(execution, failure, cancellationToken);
    }

    private async Task<RouteEntry?> FindRouteAsync(ClaimedExecution execution, IApplications applications,
        CancellationToken cancellationToken)
    {
        if (await applications.GetActiveReleaseAsync(execution.ApplicationId, cancellationToken)
            is not { } active)
            return null;
        var routes = services.GetRequiredService<ActiveRouteCache>();
        var table = await routes.GetOrRefreshAsync(execution.ApplicationId, active, cancellationToken);
        return table.Entries.FirstOrDefault(entry =>
            string.Equals(entry.EndpointKey, execution.EndpointKey, StringComparison.Ordinal));
    }

    private async Task FailAsync(ClaimedExecution execution, ExecutionError error,
        CancellationToken cancellationToken)
    {
        await using var scope = await ApplicationScope.BeginAsync(connection, "egx_endpoints",
            execution.ApplicationId, null, PartnerScope.Internal, cancellationToken);
        scope.SetRole("egx_endpoints");
        await using (var worker = new NpgsqlCommand(WorkerSetting, scope.Connection, scope.Transaction))
            await worker.ExecuteNonQueryAsync(cancellationToken);
        await using (var update = new NpgsqlCommand(
            """
            UPDATE endpoints.executions
            SET state = 'Failed', result_status = NULL, result_body = NULL,
                error = @error, finished_at = now()
            WHERE id = @id AND application_id = @application_id AND state = 'Claimed'
            """, scope.Connection, scope.Transaction))
        {
            update.Parameters.AddWithValue("id", execution.Id);
            update.Parameters.AddWithValue("application_id", execution.ApplicationId);
            update.Parameters.AddWithValue("error", JsonSerializer.Serialize(error, ErrorJson));
            if (await update.ExecuteNonQueryAsync(cancellationToken) == 1
                && services.GetService<IAudit>() is { } audit)
            {
                await audit.RecordAsync(scope.Connection, scope.Transaction, new AuditEvent(
                    "execution.finished", execution.CallerId, new Dictionary<string, string?>
                    {
                        ["executionId"] = execution.Id.ToString(),
                        ["state"] = "Failed",
                    }), cancellationToken);
            }
        }
        await scope.Transaction.CommitAsync(cancellationToken);
    }

    private async Task ApplyRetentionAsync(CancellationToken cancellationToken)
    {
        await using var scope = await ApplicationScope.BeginAsync(connection, "egx_endpoints",
            null, null, PartnerScope.Internal, cancellationToken);
        scope.SetRole("egx_endpoints");
        await using (var worker = new NpgsqlCommand(WorkerSetting, scope.Connection, scope.Transaction))
            await worker.ExecuteNonQueryAsync(cancellationToken);
        await using var delete = new NpgsqlCommand(
            "DELETE FROM endpoints.executions WHERE created_at < now() - interval '30 days'",
            scope.Connection, scope.Transaction);
        await delete.ExecuteNonQueryAsync(cancellationToken);
        await scope.Transaction.CommitAsync(cancellationToken);
    }

    private async Task<IReadOnlyList<ClaimedExecution>> ClaimPendingAsync(CancellationToken cancellationToken)
    {
        await using var connectionScope = await ApplicationScope.BeginAsync(connection, "egx_endpoints",
            null, null, PartnerScope.Internal, cancellationToken);
        await using (var worker = new NpgsqlCommand(WorkerSetting, connectionScope.Connection,
            connectionScope.Transaction))
            await worker.ExecuteNonQueryAsync(cancellationToken);

        var rows = new List<ClaimedExecution>();
        await using (var select = new NpgsqlCommand(
            """
            SELECT id, state, application_id, endpoint_key, caller_kind, caller_id, caller_groups,
                   request_body
            FROM endpoints.executions
            WHERE state = 'Accepted'
               OR (state = 'Claimed' AND started_at < now() - interval '60 seconds')
            ORDER BY CASE WHEN state = 'Accepted' THEN 0 ELSE 1 END, created_at, id
            LIMIT @limit
            FOR UPDATE SKIP LOCKED
            """, connectionScope.Connection, connectionScope.Transaction))
        {
            select.Parameters.AddWithValue("limit", BatchSize);
            await using var reader = await select.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                rows.Add(new ClaimedExecution(
                    reader.GetGuid(0),
                    reader.GetString(1),
                    reader.GetGuid(2),
                    reader.GetString(3),
                    reader.GetString(4),
                    reader.GetString(5),
                    reader.IsDBNull(6) ? [] : reader.GetFieldValue<string[]>(6),
                    reader.IsDBNull(7) ? null : reader.GetString(7)));
            }
        }
        if (rows.Count > 0)
        {
            await using var update = new NpgsqlCommand(
                """
                UPDATE endpoints.executions
                SET state = 'Claimed', started_at = now()
                WHERE id = ANY(@ids)
                """, connectionScope.Connection, connectionScope.Transaction);
            update.Parameters.AddWithValue("ids", rows.Select(row => row.Id).ToArray());
            await update.ExecuteNonQueryAsync(cancellationToken);
        }
        await connectionScope.Transaction.CommitAsync(cancellationToken);
        return rows;
    }

    private async Task<(int Status, string? ContentType, byte[] Body)> CaptureAsync(
        IResult result, CancellationToken cancellationToken)
    {
        var context = new DefaultHttpContext { RequestServices = services };
        context.Response.Body = new MemoryStream();
        await result.ExecuteAsync(context);
        cancellationToken.ThrowIfCancellationRequested();
        return (context.Response.StatusCode, context.Response.ContentType,
            ((MemoryStream)context.Response.Body).ToArray());
    }

    private static ExecutionError ErrorFromBody(int status, byte[] body)
    {
        var code = "failed";
        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind == JsonValueKind.Object)
            {
                if (document.RootElement.TryGetProperty("code", out var codeElement)
                    && codeElement.ValueKind == JsonValueKind.String
                    && codeElement.GetString() is { Length: > 0 } direct)
                    code = direct;
                else if (document.RootElement.TryGetProperty("error", out var errorElement)
                    && errorElement.ValueKind == JsonValueKind.String
                    && errorElement.GetString() is { Length: > 0 } errorCode)
                    code = errorCode;
            }
        }
        catch (JsonException)
        {
            // A non-JSON error body never reaches the stored Problem-Details shape.
        }
        return new ExecutionError("about:blank", "Endpoint call failed", status, code);
    }

    private static ExecutionError Forbidden() =>
        new("about:blank", "Endpoint call failed", StatusCodes.Status403Forbidden, "forbidden");

    private static ExecutionError UnknownOutcome() =>
        new("about:blank", "Endpoint call failed", StatusCodes.Status409Conflict, "unknown_outcome");

    private sealed record ClaimedExecution(
        Guid Id,
        string State,
        Guid ApplicationId,
        string EndpointKey,
        string CallerKind,
        string CallerId,
        string[] CallerGroups,
        string? RequestBody)
    {
        public bool WasStale => State == "Claimed";
    }
}
