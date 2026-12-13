using System.Security.Cryptography;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace EgxGenesis.Modules.Access;

/// <summary>
/// Server-side storage for the BFF's session tickets (ADR-0025): the browser carries only an
/// opaque key, and the tokens the OIDC login exchanged stay on the server. Access owns this
/// store in its <c>access</c> schema (ADR-0001); Business Records are out of reach (schema grants).
/// </summary>
public interface IBffSessionStore
{
    Task StoreAsync(string key, byte[] ticket, DateTimeOffset expiresAtUtc,
        string sub, string? sid, CancellationToken cancellationToken = default);

    Task<BffSession?> GetAsync(string key, DateTimeOffset now, CancellationToken cancellationToken = default);

    Task MarkCheckedAsync(string key, DateTimeOffset now, CancellationToken cancellationToken = default);

    Task UpdateTicketAsync(string key, byte[] ticket, DateTimeOffset now, CancellationToken cancellationToken = default);

    Task TouchAsync(string key, DateTimeOffset now, CancellationToken cancellationToken = default);

    Task RemoveAsync(string key, CancellationToken cancellationToken = default);

    Task<int> EndBySidAsync(string sid, CancellationToken cancellationToken = default);

    Task<int> EndBySubjectAsync(string sub, CancellationToken cancellationToken = default);

    Task<int> MarkForRevalidationAsync(string sub, CancellationToken cancellationToken = default);

    Task<int> PruneExpiredAsync(DateTimeOffset now, CancellationToken cancellationToken = default);
}

public sealed record BffSession(byte[] Ticket, string Sub, string? Sid,
    DateTimeOffset ExpiresAtUtc, DateTimeOffset CheckedAt, DateTimeOffset LastSeenAt);

/// <summary>Reads and writes the session table provisioned by the migration role.</summary>
public sealed class PostgresBffSessionStore(NpgsqlDataSource source, TimeProvider time) : IBffSessionStore
{
    public Task StoreAsync(string key, byte[] ticket, DateTimeOffset expiresAtUtc,
        string sub, string? sid, CancellationToken cancellationToken = default) =>
        ExecuteForSessionAsync(key,
            """
            INSERT INTO access.bff_sessions (key, ticket, expires_at, sub, sid, checked_at, last_seen_at)
            VALUES ($1, $2, $3, $4, $5, $6, $6)
            """,
            cmd => cmd.ExecuteNonQueryAsync(cancellationToken), cancellationToken,
            ticket, expiresAtUtc.UtcDateTime, sub, sid ?? (object)DBNull.Value, time.GetUtcNow().UtcDateTime);

    public async Task<BffSession?> GetAsync(string key, DateTimeOffset now,
        CancellationToken cancellationToken = default) =>
        await ExecuteForSessionAsync(key,
            """
            SELECT ticket, sub, sid, expires_at, checked_at, last_seen_at
            FROM access.bff_sessions WHERE key = $1 AND expires_at > $2
            """,
            async cmd =>
            {
                await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
                if (!await reader.ReadAsync(cancellationToken))
                    return null;
                return new BffSession(
                    reader.GetFieldValue<byte[]>(0),
                    reader.GetString(1),
                    reader.IsDBNull(2) ? null : reader.GetString(2),
                    reader.GetFieldValue<DateTimeOffset>(3),
                    reader.GetFieldValue<DateTimeOffset>(4),
                    reader.GetFieldValue<DateTimeOffset>(5));
            },
            cancellationToken, now.UtcDateTime);

    public Task MarkCheckedAsync(string key, DateTimeOffset now, CancellationToken cancellationToken = default) =>
        ExecuteForSessionAsync(key,
            "UPDATE access.bff_sessions SET checked_at = $2, last_seen_at = $2 WHERE key = $1",
            cmd => cmd.ExecuteNonQueryAsync(cancellationToken), cancellationToken, now.UtcDateTime);

    public Task UpdateTicketAsync(string key, byte[] ticket, DateTimeOffset now,
        CancellationToken cancellationToken = default) =>
        ExecuteForSessionAsync(key,
            "UPDATE access.bff_sessions SET ticket = $2, checked_at = $3, last_seen_at = $3 WHERE key = $1",
            cmd => cmd.ExecuteNonQueryAsync(cancellationToken), cancellationToken, ticket, now.UtcDateTime);

    public Task TouchAsync(string key, DateTimeOffset now, CancellationToken cancellationToken = default) =>
        ExecuteForSessionAsync(key,
            "UPDATE access.bff_sessions SET last_seen_at = $2 WHERE key = $1",
            cmd => cmd.ExecuteNonQueryAsync(cancellationToken), cancellationToken, now.UtcDateTime);

    public Task RemoveAsync(string key, CancellationToken cancellationToken = default) =>
        ExecuteForSessionAsync(key, "DELETE FROM access.bff_sessions WHERE key = $1",
            cmd => cmd.ExecuteNonQueryAsync(cancellationToken), cancellationToken);

    public async Task<int> EndBySidAsync(string sid, CancellationToken cancellationToken = default) =>
        await ExecuteForSettingAsync("app.bff_session_sid", sid,
            "DELETE FROM access.bff_sessions WHERE sid = $1", cancellationToken, sid);

    public async Task<int> EndBySubjectAsync(string sub, CancellationToken cancellationToken = default) =>
        await ExecuteForSettingAsync("app.bff_session_sub", sub,
            "DELETE FROM access.bff_sessions WHERE sub = $1", cancellationToken, sub);

    public async Task<int> MarkForRevalidationAsync(string sub, CancellationToken cancellationToken = default) =>
        await ExecuteForSettingAsync("app.bff_session_sub", sub,
            "UPDATE access.bff_sessions SET checked_at = to_timestamp(0) WHERE sub = $1", cancellationToken, sub);

    public async Task<int> PruneExpiredAsync(DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        await using var cleanup = source.CreateCommand("SELECT access.prune_expired_bff_sessions($1)");
        cleanup.Parameters.AddWithValue(now.UtcDateTime);
        return (int)(await cleanup.ExecuteScalarAsync(cancellationToken))!;
    }

    private async Task<int> ExecuteForSettingAsync(string setting, string value, string sql,
        CancellationToken cancellationToken, params object[] values)
    {
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using (var declare = new NpgsqlCommand("SELECT set_config($1, $2, true)", connection, transaction))
        {
            declare.Parameters.AddWithValue(setting);
            declare.Parameters.AddWithValue(value);
            await declare.ExecuteNonQueryAsync(cancellationToken);
        }

        await using var command = new NpgsqlCommand(sql, connection, transaction);
        foreach (var arg in values)
            command.Parameters.AddWithValue(arg);
        var result = await command.ExecuteNonQueryAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return result;
    }

    private async Task<T> ExecuteForSessionAsync<T>(string key, string sql,
        Func<NpgsqlCommand, Task<T>> execute, CancellationToken cancellationToken, params object[] values)
    {
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using (var declare = new NpgsqlCommand("SELECT set_config('app.bff_session_key', $1, true)",
                         connection, transaction))
        {
            declare.Parameters.AddWithValue(key);
            await declare.ExecuteNonQueryAsync(cancellationToken);
        }

        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue(key);
        foreach (var value in values)
            command.Parameters.AddWithValue(value);
        var result = await execute(command);
        await transaction.CommitAsync(cancellationToken);
        return result;
    }
}

public static class AccessSessionRegistration
{
    public static IServiceCollection AddBffSessionStore(this IServiceCollection services, Func<IServiceProvider, string> connectionString) =>
        services.AddSingleton(sp => NpgsqlDataSource.Create(connectionString(sp)))
            .AddSingleton<IBffSessionStore, PostgresBffSessionStore>();

    public static string NewSessionKey() => Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
}
