using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using EgxGenesis.Persistence;
using Microsoft.AspNetCore.Http;
using Npgsql;

namespace EgxGenesis.Modules.Endpoints;

public static class IdempotencyFingerprint
{
    public const int MaxBodyBytes = 1024 * 1024;

    // SHA-256 of Jcs.Canonicalize(body).
    public static byte[] Compute(string body)
    {
        ArgumentNullException.ThrowIfNull(body);
        if (Encoding.UTF8.GetByteCount(body) > MaxBodyBytes)
            throw new ArgumentException("The request body exceeds 1 MiB of UTF-8.", nameof(body));
        return SHA256.HashData(Encoding.UTF8.GetBytes(Jcs.Canonicalize(body)));
    }

    // The matched route values are part of the request target: the same key on two records
    // must not replay one record's response for the other.
    public static byte[] Compute(string body, IReadOnlyDictionary<string, string>? routeValues)
    {
        if (routeValues is null || routeValues.Count == 0)
            return Compute(body);
        ArgumentNullException.ThrowIfNull(body);
        if (Encoding.UTF8.GetByteCount(body) > MaxBodyBytes)
            throw new ArgumentException("The request body exceeds 1 MiB of UTF-8.", nameof(body));
        var canonicalBody = Jcs.Canonicalize(body);
        var routeJson = JsonSerializer.Serialize(
            routeValues.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal),
            new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        return SHA256.HashData(Encoding.UTF8.GetBytes(canonicalBody + "\n" + Jcs.Canonicalize(routeJson)));
    }
}

public sealed record IdempotencyRequest(
    Guid ApplicationId,
    string CallerKind,
    string CallerId,
    string EndpointKey,
    string Key,
    string Body,
    Guid? PartnerId = null,
    IReadOnlyDictionary<string, string>? RouteValues = null);

public enum IdempotencyOutcome
{
    Claimed,
    Replayed,
    KeyReused,
    InProgress,
    InvalidKey,
    BodyTooLarge,
    InvalidPayload,
    Denied,
}

public sealed record IdempotencyClaim(
    IdempotencyOutcome Outcome,
    int? StatusCode = null,
    string? Body = null,
    string? ContentType = null);

public interface IEndpointIdempotency
{
    // ApplicationTransaction is #220's contract. The caller owns the transaction and its commit.
    Task<IdempotencyClaim> ClaimAsync(
        ApplicationTransaction transaction,
        IdempotencyRequest request,
        CancellationToken cancellationToken = default);

    Task CompleteAsync(
        ApplicationTransaction transaction,
        IdempotencyRequest request,
        int statusCode,
        string body,
        string contentType,
        CancellationToken cancellationToken = default);
}

public interface IIdempotencyRetention
{
    Task<int> DeleteExpiredAsync(CancellationToken cancellationToken = default);
}

public sealed class EndpointIdempotency : IEndpointIdempotency
{
    private static readonly Regex KeyPattern = new("^[A-Za-z0-9_-]{1,128}$", RegexOptions.CultureInvariant);

    public async Task<IdempotencyClaim> ClaimAsync(ApplicationTransaction transaction,
        IdempotencyRequest request, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(request.Key) || !KeyPattern.IsMatch(request.Key))
            return new IdempotencyClaim(IdempotencyOutcome.InvalidKey);
        if (Encoding.UTF8.GetByteCount(request.Body) > IdempotencyFingerprint.MaxBodyBytes)
            return new IdempotencyClaim(IdempotencyOutcome.BodyTooLarge);

        byte[] payloadHash;
        try
        {
            payloadHash = IdempotencyFingerprint.Compute(request.Body, request.RouteValues);
        }
        catch (JsonException)
        {
            return new IdempotencyClaim(IdempotencyOutcome.InvalidPayload);
        }

        transaction.SetRole("egx_endpoints");
        await using (var lockTimeout = new NpgsqlCommand(
            "SET LOCAL lock_timeout = '5s'", transaction.Connection, transaction.Transaction))
            await lockTimeout.ExecuteNonQueryAsync(cancellationToken);

        await using (var savepoint = new NpgsqlCommand(
            "SAVEPOINT idempotency_claim", transaction.Connection, transaction.Transaction))
            await savepoint.ExecuteNonQueryAsync(cancellationToken);

        byte[]? inserted;
        try
        {
            await using var insert = new NpgsqlCommand(
                """
                INSERT INTO endpoints.idempotency
                    (application_id, caller_kind, caller_id, endpoint_key, idempotency_key,
                     payload_hash, partner_id)
                VALUES (@application_id, @caller_kind, @caller_id, @endpoint_key, @idempotency_key,
                        @payload_hash, @partner_id)
                ON CONFLICT (application_id, caller_kind, caller_id, endpoint_key, idempotency_key)
                DO NOTHING
                RETURNING payload_hash
                """, transaction.Connection, transaction.Transaction);
            insert.Parameters.AddWithValue("application_id", request.ApplicationId);
            insert.Parameters.AddWithValue("caller_kind", request.CallerKind);
            insert.Parameters.AddWithValue("caller_id", request.CallerId);
            insert.Parameters.AddWithValue("endpoint_key", request.EndpointKey);
            insert.Parameters.AddWithValue("idempotency_key", request.Key);
            insert.Parameters.AddWithValue("payload_hash", payloadHash);
            insert.Parameters.AddWithValue("partner_id", request.PartnerId is { } partner ? partner : DBNull.Value);
            inserted = (byte[]?)await insert.ExecuteScalarAsync(cancellationToken);
        }
        catch (PostgresException exception) when (exception.SqlState == "55P03")
        {
            await using var rollback = new NpgsqlCommand(
                "ROLLBACK TO SAVEPOINT idempotency_claim", transaction.Connection, transaction.Transaction);
            await rollback.ExecuteNonQueryAsync(cancellationToken);
            return new IdempotencyClaim(IdempotencyOutcome.InProgress);
        }

        await using (var release = new NpgsqlCommand(
            "RELEASE SAVEPOINT idempotency_claim", transaction.Connection, transaction.Transaction))
            await release.ExecuteNonQueryAsync(cancellationToken);
        await using (var resetLock = new NpgsqlCommand(
            "SET LOCAL lock_timeout = 0", transaction.Connection, transaction.Transaction))
            await resetLock.ExecuteNonQueryAsync(cancellationToken);

        if (inserted is not null)
            return new IdempotencyClaim(IdempotencyOutcome.Claimed);

        Guid? storedPartner = null;
        byte[]? storedHash = null;
        int? statusCode = null;
        string? responseBody = null;
        string? responseType = null;
        var found = false;
        await using (var select = new NpgsqlCommand(
            """
            SELECT payload_hash, status_code, response_body, response_type, partner_id
            FROM endpoints.idempotency
            WHERE application_id = @application_id AND caller_kind = @caller_kind
              AND caller_id = @caller_id AND endpoint_key = @endpoint_key
              AND idempotency_key = @idempotency_key
            """, transaction.Connection, transaction.Transaction))
        {
            select.Parameters.AddWithValue("application_id", request.ApplicationId);
            select.Parameters.AddWithValue("caller_kind", request.CallerKind);
            select.Parameters.AddWithValue("caller_id", request.CallerId);
            select.Parameters.AddWithValue("endpoint_key", request.EndpointKey);
            select.Parameters.AddWithValue("idempotency_key", request.Key);
            await using var reader = await select.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
            {
                found = true;
                storedHash = reader.IsDBNull(0) ? null : reader.GetFieldValue<byte[]>(0);
                statusCode = reader.IsDBNull(1) ? null : reader.GetInt32(1);
                responseBody = reader.IsDBNull(2) ? null : reader.GetString(2);
                responseType = reader.IsDBNull(3) ? null : reader.GetString(3);
                storedPartner = reader.IsDBNull(4) ? null : reader.GetGuid(4);
            }
        }

        if (!found)
            return new IdempotencyClaim(IdempotencyOutcome.InProgress);
        if (storedPartner != request.PartnerId)
            return new IdempotencyClaim(IdempotencyOutcome.Denied);
        if (storedHash is null || !storedHash.AsSpan().SequenceEqual(payloadHash))
            return new IdempotencyClaim(IdempotencyOutcome.KeyReused);
        if (statusCode is null || responseBody is null)
            return new IdempotencyClaim(IdempotencyOutcome.InProgress);
        return new IdempotencyClaim(IdempotencyOutcome.Replayed, statusCode, responseBody, responseType);
    }

    public async Task CompleteAsync(ApplicationTransaction transaction, IdempotencyRequest request,
        int statusCode, string body, string contentType, CancellationToken cancellationToken = default)
    {
        if (Encoding.UTF8.GetByteCount(body) > IdempotencyFingerprint.MaxBodyBytes)
            throw new EndpointExecutionException(new EndpointError(StatusCodes.Status500InternalServerError,
                "response_too_large", "Response too large", "The response body exceeds 1 MiB and was not stored."));

        transaction.SetRole("egx_endpoints");
        await using var update = new NpgsqlCommand(
            """
            UPDATE endpoints.idempotency
            SET status_code = @status_code, response_body = @response_body,
                response_type = @response_type
            WHERE application_id = @application_id AND caller_kind = @caller_kind
              AND caller_id = @caller_id AND endpoint_key = @endpoint_key
              AND idempotency_key = @idempotency_key
            """, transaction.Connection, transaction.Transaction);
        update.Parameters.AddWithValue("status_code", statusCode);
        update.Parameters.AddWithValue("response_body", body);
        update.Parameters.AddWithValue("response_type", contentType);
        update.Parameters.AddWithValue("application_id", request.ApplicationId);
        update.Parameters.AddWithValue("caller_kind", request.CallerKind);
        update.Parameters.AddWithValue("caller_id", request.CallerId);
        update.Parameters.AddWithValue("endpoint_key", request.EndpointKey);
        update.Parameters.AddWithValue("idempotency_key", request.Key);
        await update.ExecuteNonQueryAsync(cancellationToken);
    }
}

public sealed class IdempotencyRetention(string connectionString) : IIdempotencyRetention
{
    // shortcut: 30-day fixed retention, make it configurable if an Application needs another window.
    private const int BatchSize = 1000;

    public async Task<int> DeleteExpiredAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        var deletedTotal = 0;
        while (true)
        {
            await using var batch = new NpgsqlCommand(
                """
                -- egx_retention holds only SELECT and DELETE, so no FOR UPDATE; concurrent
                -- sweeps are safe because deleting an already-deleted row is a no-op.
                WITH batch AS (
                    SELECT ctid FROM endpoints.idempotency
                    WHERE created_at < now() - interval '30 days'
                    ORDER BY created_at
                    LIMIT $1
                )
                DELETE FROM endpoints.idempotency AS i USING batch WHERE i.ctid = batch.ctid
                """, connection);
            batch.Parameters.AddWithValue(BatchSize);
            var deleted = await batch.ExecuteNonQueryAsync(cancellationToken);
            deletedTotal += deleted;
            if (deleted == 0)
                return deletedTotal;
        }
    }
}
