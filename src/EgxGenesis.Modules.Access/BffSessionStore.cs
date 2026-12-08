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
    Task StoreAsync(string key, byte[] ticket, DateTimeOffset expiresAtUtc, CancellationToken cancellationToken = default);

    Task<byte[]?> RetrieveAsync(string key, CancellationToken cancellationToken = default);

    Task RenewAsync(string key, byte[] ticket, DateTimeOffset expiresAtUtc, CancellationToken cancellationToken = default);

    Task RemoveAsync(string key, CancellationToken cancellationToken = default);
}

/// <summary>Reads and writes the session table provisioned by the migration role.</summary>
public sealed class PostgresBffSessionStore(NpgsqlDataSource source) : IBffSessionStore
{
    private long lastCleanupTicks;

    public async Task StoreAsync(string key, byte[] ticket, DateTimeOffset expiresAtUtc,
        CancellationToken cancellationToken = default)
    {
        await ExecuteForSessionAsync(key,
            "INSERT INTO access.bff_sessions (key, ticket, expires_at) VALUES ($1, $2, $3)",
            cmd => cmd.ExecuteNonQueryAsync(cancellationToken), cancellationToken, ticket, expiresAtUtc.UtcDateTime);
        await CleanupExpiredAsync(cancellationToken);
    }

    public async Task<byte[]?> RetrieveAsync(string key, CancellationToken cancellationToken = default) =>
        await ExecuteForSessionAsync(key,
            "SELECT ticket FROM access.bff_sessions WHERE key = $1 AND expires_at > now()",
            cmd => cmd.ExecuteScalarAsync(cancellationToken), cancellationToken) as byte[];

    public Task RenewAsync(string key, byte[] ticket, DateTimeOffset expiresAtUtc,
        CancellationToken cancellationToken = default) =>
        ExecuteForSessionAsync(key,
            "UPDATE access.bff_sessions SET ticket = $2, expires_at = $3 WHERE key = $1 AND expires_at > now()",
            cmd => cmd.ExecuteNonQueryAsync(cancellationToken), cancellationToken, ticket, expiresAtUtc.UtcDateTime);

    public Task RemoveAsync(string key, CancellationToken cancellationToken = default) =>
        ExecuteForSessionAsync(key, "DELETE FROM access.bff_sessions WHERE key = $1",
            cmd => cmd.ExecuteNonQueryAsync(cancellationToken), cancellationToken);

    private async Task<T> ExecuteForSessionAsync<T>(string key, string sql,
        Func<NpgsqlCommand, Task<T>> execute, CancellationToken cancellationToken, params object[] values)
    {
        await using var connection = await source.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using var declare = new NpgsqlCommand("SELECT set_config('app.bff_session_key', $1, true)",
            connection, transaction);
        declare.Parameters.AddWithValue(key);
        await declare.ExecuteNonQueryAsync(cancellationToken);

        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue(key);
        foreach (var value in values)
            command.Parameters.AddWithValue(value);
        var result = await execute(command);
        await transaction.CommitAsync(cancellationToken);
        return result;
    }

    private async Task CleanupExpiredAsync(CancellationToken cancellationToken)
    {
        var last = Volatile.Read(ref lastCleanupTicks);
        var now = DateTimeOffset.UtcNow.Ticks;
        if (now - last < TimeSpan.FromHours(1).Ticks
            || Interlocked.CompareExchange(ref lastCleanupTicks, now, last) != last)
            return;

        try
        {
            await using var cleanup = source.CreateCommand("SELECT access.prune_expired_bff_sessions()");
            await cleanup.ExecuteNonQueryAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is NpgsqlException or OperationCanceledException)
        {
            // Expired rows are filtered when read; a later login can retry cleanup.
            Interlocked.CompareExchange(ref lastCleanupTicks, last, now);
        }
    }
}

public static class AccessSessionRegistration
{
    public static IServiceCollection AddBffSessionStore(this IServiceCollection services, Func<IServiceProvider, string> connectionString) =>
        services.AddSingleton(sp => NpgsqlDataSource.Create(connectionString(sp)))
            .AddSingleton<IBffSessionStore, PostgresBffSessionStore>();

    public static string NewSessionKey() => Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
}
