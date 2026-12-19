using System.Text.Json;
using EgxGenesis.Modules.Audit;
using EgxGenesis.Persistence;
using Npgsql;

namespace EgxGenesis.Modules.Endpoints;

public sealed record ExecutionAccepted(Guid Id, string StatusUrl);

public sealed record ExecutionStatus(Guid Id, string State, int? ResultStatus, string? ResultBody,
    ExecutionError? Error);

public sealed record ExecutionError(string Type, string Title, int Status, string Code);

public interface IExecutions
{
    // Joins #87's idempotency transaction; the caller owns commit and CompleteAsync.
    Task<ExecutionAccepted> AcceptAsync(ApplicationTransaction transaction, Guid applicationId,
        string endpointKey, string callerKind, string callerId,
        IReadOnlyCollection<string> callerGroups, Guid? partnerOwnerId, string requestBody,
        CancellationToken cancellationToken = default);

    Task<ExecutionStatus?> GetAsync(Guid applicationId, string callerKind, string callerId,
        Guid executionId, bool canAdminister, CancellationToken cancellationToken = default);
}

internal static class ExecutionJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);

    public static ExecutionError ParseError(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return Generic();
        try
        {
            return JsonSerializer.Deserialize<ExecutionError>(json, Options) ?? Generic();
        }
        catch (JsonException)
        {
            return Generic();
        }
    }

    public static ExecutionError Generic() =>
        new("about:blank", "Endpoint call failed", 500, "internal_error");
}

internal sealed class Executions(Func<string> connectionString, IAudit? audit = null) : IExecutions
{
    public async Task<ExecutionAccepted> AcceptAsync(ApplicationTransaction transaction, Guid applicationId,
        string endpointKey, string callerKind, string callerId,
        IReadOnlyCollection<string> callerGroups, Guid? partnerOwnerId, string requestBody,
        CancellationToken cancellationToken = default)
    {
        var id = Guid.NewGuid();
        var statusUrl = $"/api/runtime/executions/{id}";
        transaction.SetRole("egx_endpoints");
        await using (var insert = new NpgsqlCommand(
            """
            INSERT INTO endpoints.executions
                (id, application_id, endpoint_key, caller_kind, caller_id, caller_groups,
                 partner_owner_id, request_body, state, status_url)
            VALUES (@id, @application_id, @endpoint_key, @caller_kind, @caller_id, @caller_groups,
                    @partner_owner_id, @request_body, 'Accepted', @status_url)
            """, transaction.Connection, transaction.Transaction))
        {
            insert.Parameters.AddWithValue("id", id);
            insert.Parameters.AddWithValue("application_id", applicationId);
            insert.Parameters.AddWithValue("endpoint_key", endpointKey);
            insert.Parameters.AddWithValue("caller_kind", callerKind);
            insert.Parameters.AddWithValue("caller_id", callerId);
            insert.Parameters.AddWithValue("caller_groups", (callerGroups ?? []).ToArray());
            insert.Parameters.AddWithValue("partner_owner_id",
                partnerOwnerId is { } partner ? partner : DBNull.Value);
            insert.Parameters.AddWithValue("request_body", requestBody);
            insert.Parameters.AddWithValue("status_url", statusUrl);
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }
        if (audit is not null)
        {
            await audit.RecordAsync(transaction.Connection, transaction.Transaction, new AuditEvent(
                "execution.accepted", callerId,
                new Dictionary<string, string?> { ["executionId"] = id.ToString() }),
                cancellationToken);
        }
        return new ExecutionAccepted(id, statusUrl);
    }

    public async Task<ExecutionStatus?> GetAsync(Guid applicationId, string callerKind, string callerId,
        Guid executionId, bool canAdminister, CancellationToken cancellationToken = default)
    {
        await using var scope = await ApplicationScope.BeginAsync(connectionString(), "egx_endpoints",
            applicationId, null, PartnerScope.Internal, cancellationToken);
        ExecutionStatus? status = null;
        await using (var select = new NpgsqlCommand(
            """
            SELECT id, state, result_status, result_body, error
            FROM endpoints.executions
            WHERE id = @id AND application_id = @application_id
              AND (@can_administer OR (caller_kind = @caller_kind AND caller_id = @caller_id))
            """, scope.Connection, scope.Transaction))
        {
            select.Parameters.AddWithValue("id", executionId);
            select.Parameters.AddWithValue("application_id", applicationId);
            select.Parameters.AddWithValue("can_administer", canAdminister);
            select.Parameters.AddWithValue("caller_kind", callerKind);
            select.Parameters.AddWithValue("caller_id", callerId);
            await using var reader = await select.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
            {
                status = new ExecutionStatus(
                    reader.GetGuid(0),
                    reader.GetString(1),
                    reader.IsDBNull(2) ? null : reader.GetInt32(2),
                    reader.IsDBNull(3) ? null : reader.GetString(3),
                    reader.IsDBNull(4) ? null : ExecutionJson.ParseError(reader.GetString(4)));
            }
        }
        if (status is not null && audit is not null)
        {
            await audit.RecordAsync(scope.Connection, scope.Transaction, new AuditEvent(
                "execution.read", callerId,
                new Dictionary<string, string?> { ["executionId"] = executionId.ToString() }),
                cancellationToken);
        }
        await scope.Transaction.CommitAsync(cancellationToken);
        return status;
    }
}
