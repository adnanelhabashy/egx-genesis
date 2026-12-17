using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using EgxGenesis.Observability;
using EgxGenesis.Persistence;
using Npgsql;

namespace EgxGenesis.Modules.Integrations;

/// <summary>One Incident source (#95, ADR-0040): the kind and source key make the Incident
/// idempotent per source. Detail holds only <see cref="Outcome"/> and <see cref="ErrorCode"/>.</summary>
public sealed record IncidentSource(string Kind, string SourceKey, Guid? WorkflowInstanceId,
    string? ActivityId, string? DataOperationKey, int Attempt,
    string Outcome, string ErrorCode)
{
    /// <summary>Elsa's string Workflow Instance id when it is not a Guid (for example a
    /// 16-hex id); used in the source key and to find the instance's bookmark.</summary>
    public string? WorkflowInstanceRef { get; init; }
}

public sealed record Incident(Guid Id, string Kind, string State, int Attempt,
    Guid? WorkflowInstanceId, string? DataOperationKey, DateTimeOffset OpenedAt,
    DateTimeOffset? ClosedAt, JsonDocument Detail)
{
    public string? SourceKey { get; init; }
    public string? ActivityId { get; init; }
}

public enum IncidentAction { Retry, Cancel, Resolve }

public sealed class IncidentReasonRequiredException() : Exception("A reason is required.");
public sealed class IncidentNotFoundException() : Exception("The Incident was not found.");
public sealed class IncidentClosedException() : Exception("The Incident is closed.");

public interface IIncidents
{
    Task<Guid> OpenAsync(Guid applicationId, IncidentSource source, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<Incident>> ListAsync(Guid applicationId, int take, Guid? after,
        CancellationToken cancellationToken = default);
    Task<Incident> ActAsync(Guid applicationId, Guid incidentId, IncidentAction action, string reason,
        Guid actorId, CancellationToken cancellationToken = default);
}

/// <summary>The worker's claim seam for data_operation Incidents whose Retry or Resolve
/// requested the suspended Activity's bookmark to be resumed (#95).</summary>
public interface IIncidentResumes
{
    Task<IReadOnlyList<IncidentResumeRequest>> ClaimResumesAsync(int take,
        CancellationToken cancellationToken = default);
}

public sealed record IncidentResumeRequest(Guid ApplicationId, Guid IncidentId,
    Guid? WorkflowInstanceId, string? ActivityId, string? DataOperationKey,
    string SourceKey, string Action);

/// <summary>Maps an Elsa string Workflow Instance id to the Incident's uuid column. Elsa
/// 3.7's short ids are not Guids; a stable hash keeps the same source identified, while the
/// raw id in the source key finds the live instance and bookmark.</summary>
public static class IncidentIdentity
{
    public static Guid ToGuid(string? value)
    {
        if (string.IsNullOrEmpty(value)) return Guid.Empty;
        if (Guid.TryParse(value, out var parsed)) return parsed;
        return new Guid(SHA256.HashData(Encoding.UTF8.GetBytes(value)).AsSpan(0, 16));
    }
}

internal sealed class Incidents(Func<string> connectionString, TimeProvider? time = null) : IIncidents, IIncidentResumes
{
    private const string Columns =
        "id, kind, state, attempt, workflow_instance_id, data_operation_key, opened_at, closed_at, " +
        "detail::text, source_key, activity_id";

    private readonly TimeProvider clock = time ?? TimeProvider.System;

    public async Task<Guid> OpenAsync(Guid applicationId, IncidentSource source,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(source.Kind) || string.IsNullOrWhiteSpace(source.SourceKey))
            throw new ArgumentException("An Incident needs a kind and source key.", nameof(source));
        var detail = JsonSerializer.Serialize(new Dictionary<string, string?>
        {
            ["outcome"] = source.Outcome,
            ["errorCode"] = source.ErrorCode,
        });
        Guid id;
        long open;
        DateTimeOffset? oldest;
        await using (var scope = await ApplicationScope.BeginAsync(connectionString(), "egx_integrations",
            applicationId, null, PartnerScope.Internal, cancellationToken))
        {
            await using (var insert = new NpgsqlCommand(
                """
                INSERT INTO integrations.incidents
                    (application_id, workflow_instance_id, activity_id, data_operation_key,
                     kind, source_key, attempt, detail)
                VALUES ($1, $2, $3, $4, $5, $6, $7, $8::jsonb)
                ON CONFLICT (application_id, source_key) DO UPDATE
                    SET attempt = EXCLUDED.attempt, detail = EXCLUDED.detail
                    WHERE integrations.incidents.state = 'open'
                RETURNING id
                """, scope.Connection, scope.Transaction))
            {
                insert.Parameters.AddWithValue(applicationId);
                insert.Parameters.AddWithValue((object?)source.WorkflowInstanceId ?? DBNull.Value);
                insert.Parameters.AddWithValue((object?)source.ActivityId ?? DBNull.Value);
                insert.Parameters.AddWithValue((object?)source.DataOperationKey ?? DBNull.Value);
                insert.Parameters.AddWithValue(source.Kind);
                insert.Parameters.AddWithValue(source.SourceKey);
                insert.Parameters.AddWithValue(source.Attempt);
                insert.Parameters.AddWithValue(detail);
                id = await insert.ExecuteScalarAsync(cancellationToken) is Guid inserted
                    ? inserted
                    : Guid.Empty;
            }
            if (id == Guid.Empty)
            {
                await using var existing = new NpgsqlCommand(
                    "SELECT id FROM integrations.incidents WHERE application_id = $1 AND source_key = $2",
                    scope.Connection, scope.Transaction);
                existing.Parameters.AddWithValue(applicationId);
                existing.Parameters.AddWithValue(source.SourceKey);
                id = (Guid)(await existing.ExecuteScalarAsync(cancellationToken))!;
            }
            (open, oldest) = await SnapshotAsync(scope.Connection, scope.Transaction, applicationId, cancellationToken);
            await scope.Transaction.CommitAsync(cancellationToken);
        }
        IncidentMetrics.Record(applicationId, open, oldest, clock.GetUtcNow());
        return id;
    }

    public async Task<IReadOnlyList<Incident>> ListAsync(Guid applicationId, int take, Guid? after,
        CancellationToken cancellationToken = default)
    {
        if (take is < 1 or > 100)
            throw new ArgumentOutOfRangeException(nameof(take), "take is between 1 and 100.");
        return await ApplicationScope.RunAsync<IReadOnlyList<Incident>>(connectionString(), applicationId, null,
            PartnerScope.Internal, async conn =>
            {
                await using var cmd = new NpgsqlCommand(
                    $"""
                    SELECT {Columns}
                    FROM integrations.incidents
                    WHERE application_id = $1
                      AND ($3::uuid IS NULL OR (opened_at, id) >
                          (SELECT opened_at, id FROM integrations.incidents
                           WHERE application_id = $1 AND id = $3))
                    ORDER BY opened_at, id
                    LIMIT $2
                    """, conn);
                cmd.Parameters.AddWithValue(applicationId);
                cmd.Parameters.AddWithValue(take);
                cmd.Parameters.AddWithValue(after is null ? DBNull.Value : after.Value);
                var rows = new List<Incident>();
                await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken)) rows.Add(Read(reader));
                return rows;
            });
    }

    public async Task<Incident> ActAsync(Guid applicationId, Guid incidentId, IncidentAction action, string reason,
        Guid actorId, CancellationToken cancellationToken = default)
    {
        var trimmed = (reason ?? "").Trim();
        if (trimmed.Length is < 1 or > 2000) throw new IncidentReasonRequiredException();
        var actionName = action switch
        {
            IncidentAction.Retry => "retry",
            IncidentAction.Cancel => "cancel",
            IncidentAction.Resolve => "resolve",
            _ => throw new ArgumentOutOfRangeException(nameof(action)),
        };

        var ambient = ApplicationScope.Current;
        if (ambient is not null && ambient.ApplicationId == applicationId)
        {
            ambient.SetRole("egx_integrations");
            return await ActCoreAsync(ambient, applicationId, incidentId, action, actionName, trimmed, actorId,
                cancellationToken);
        }

        await using var scope = await ApplicationScope.BeginAsync(connectionString(), "egx_integrations",
            applicationId, null, PartnerScope.Internal, cancellationToken);
        var result = await ActCoreAsync(scope, applicationId, incidentId, action, actionName, trimmed, actorId,
            cancellationToken);
        await scope.Transaction.CommitAsync(cancellationToken);
        return result;
    }

    private async Task<Incident> ActCoreAsync(ApplicationTransaction scope, Guid applicationId, Guid incidentId,
        IncidentAction action, string actionName, string reason, Guid actorId,
        CancellationToken cancellationToken)
    {
        var existing = await FindAsync(scope.Connection, scope.Transaction, applicationId, incidentId,
            forUpdate: true, cancellationToken)
            ?? throw new IncidentNotFoundException();
        if (existing.State == "closed") throw new IncidentClosedException();

        var close = action is IncidentAction.Resolve or IncidentAction.Cancel
            || action == IncidentAction.Retry && existing.Kind == "activity_faulted";
        // Retry and Resolve of a suspended Data Operation resume its bookmark; the worker reads
        // the latest incident_actions row to know whether to re-run or continue.
        var requestResume = action is IncidentAction.Retry or IncidentAction.Resolve
            && existing.Kind == "data_operation";

        await using (var update = new NpgsqlCommand(
            """
            UPDATE integrations.incidents
            SET state = CASE WHEN $3 THEN 'closed' ELSE state END,
                closed_at = CASE WHEN $3 AND closed_at IS NULL THEN now() ELSE closed_at END,
                closed_by = CASE WHEN $3 THEN $4::text ELSE closed_by END,
                resume_requested_at = CASE WHEN $5 THEN now() ELSE resume_requested_at END,
                resume_claimed_at = CASE WHEN $5 THEN NULL ELSE resume_claimed_at END
            WHERE application_id = $1 AND id = $2
            """, scope.Connection, scope.Transaction))
        {
            update.Parameters.AddWithValue(applicationId);
            update.Parameters.AddWithValue(incidentId);
            update.Parameters.AddWithValue(close);
            update.Parameters.AddWithValue(actorId);
            update.Parameters.AddWithValue(requestResume);
            await update.ExecuteNonQueryAsync(cancellationToken);
        }
        await using (var insert = new NpgsqlCommand(
            """
            INSERT INTO integrations.incident_actions
                (application_id, incident_id, action, reason, actor_id)
            VALUES ($1, $2, $3, $4, $5)
            """, scope.Connection, scope.Transaction))
        {
            insert.Parameters.AddWithValue(applicationId);
            insert.Parameters.AddWithValue(incidentId);
            insert.Parameters.AddWithValue(actionName);
            insert.Parameters.AddWithValue(reason);
            insert.Parameters.AddWithValue(actorId);
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }
        await using (var audit = new NpgsqlCommand(
            "SELECT audit.append($1, $2, $3::jsonb)", scope.Connection, scope.Transaction))
        {
            audit.Parameters.AddWithValue("incident." + actionName);
            audit.Parameters.AddWithValue(actorId.ToString());
            audit.Parameters.AddWithValue(JsonSerializer.Serialize(new Dictionary<string, string?>
            {
                ["application"] = applicationId.ToString(),
                ["incidentId"] = incidentId.ToString(),
                ["kind"] = existing.Kind,
                ["reason"] = reason,
            }));
            await audit.ExecuteScalarAsync(cancellationToken);
        }

        var updated = (await FindAsync(scope.Connection, scope.Transaction, applicationId, incidentId,
            forUpdate: false, cancellationToken))!;
        var (open, oldest) = await SnapshotAsync(scope.Connection, scope.Transaction, applicationId,
            cancellationToken);
        IncidentMetrics.Record(applicationId, open, oldest, clock.GetUtcNow());
        return updated;
    }

    public async Task<IReadOnlyList<IncidentResumeRequest>> ClaimResumesAsync(int take,
        CancellationToken cancellationToken = default)
    {
        return await ApplicationScope.RunAsync<IReadOnlyList<IncidentResumeRequest>>(connectionString(),
            null, null, PartnerScope.Internal, async conn =>
            {
                await using (var worker = new NpgsqlCommand(
                    "SELECT set_config('app.resume_worker', 'on', true)", conn))
                    await worker.ExecuteNonQueryAsync(cancellationToken);
                await using var cmd = new NpgsqlCommand(
                    """
                    WITH candidate AS (
                        SELECT application_id, id
                        FROM integrations.incidents
                        WHERE kind = 'data_operation'
                          AND resume_requested_at IS NOT NULL
                          AND resume_claimed_at IS NULL
                        ORDER BY resume_requested_at, application_id, id
                        LIMIT $1
                        FOR UPDATE SKIP LOCKED
                    )
                    UPDATE integrations.incidents incident
                    SET resume_claimed_at = now()
                    FROM candidate
                    WHERE incident.application_id = candidate.application_id
                      AND incident.id = candidate.id
                    RETURNING incident.application_id, incident.id, incident.workflow_instance_id,
                              incident.activity_id, incident.data_operation_key, incident.source_key,
                              (SELECT a.action FROM integrations.incident_actions a
                               WHERE a.application_id = incident.application_id
                                 AND a.incident_id = incident.id
                               ORDER BY a.seq DESC LIMIT 1)
                    """, conn);
                cmd.Parameters.AddWithValue(take);
                var requests = new List<IncidentResumeRequest>();
                await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                    requests.Add(new IncidentResumeRequest(
                        reader.GetGuid(0), reader.GetGuid(1),
                        reader.IsDBNull(2) ? null : reader.GetGuid(2),
                        reader.IsDBNull(3) ? null : reader.GetString(3),
                        reader.IsDBNull(4) ? null : reader.GetString(4),
                        reader.GetString(5),
                        reader.IsDBNull(6) ? "retry" : reader.GetString(6)));
                return requests;
            });
    }

    private static async Task<(long Open, DateTimeOffset? Oldest)> SnapshotAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, Guid applicationId, CancellationToken cancellationToken)
    {
        await using var cmd = new NpgsqlCommand(
            """
            SELECT count(*) FILTER (WHERE state = 'open'),
                   min(opened_at) FILTER (WHERE state = 'open')
            FROM integrations.incidents
            WHERE application_id = $1
            """, connection, transaction);
        cmd.Parameters.AddWithValue(applicationId);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        return (reader.GetInt64(0), reader.IsDBNull(1) ? null : reader.GetFieldValue<DateTimeOffset>(1));
    }

    private static async Task<Incident?> FindAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid applicationId, Guid incidentId, bool forUpdate, CancellationToken cancellationToken)
    {
        await using var cmd = new NpgsqlCommand(
            $"SELECT {Columns} FROM integrations.incidents WHERE application_id = $1 AND id = $2" +
            (forUpdate ? " FOR UPDATE" : ""), connection, transaction);
        cmd.Parameters.AddWithValue(applicationId);
        cmd.Parameters.AddWithValue(incidentId);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? Read(reader) : null;
    }

    private static Incident Read(NpgsqlDataReader reader) => new(
        reader.GetGuid(0),
        reader.GetString(1),
        reader.GetString(2),
        reader.GetInt32(3),
        reader.IsDBNull(4) ? null : reader.GetGuid(4),
        reader.IsDBNull(5) ? null : reader.GetString(5),
        reader.GetFieldValue<DateTimeOffset>(6),
        reader.IsDBNull(7) ? null : reader.GetFieldValue<DateTimeOffset>(7),
        JsonDocument.Parse(reader.GetString(8)))
    {
        SourceKey = reader.GetString(9),
        ActivityId = reader.IsDBNull(10) ? null : reader.GetString(10),
    };
}
