using System.Security.Cryptography;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace EgxGenesis.Modules.Access;

/// <summary>A stored BFF session: the protected ticket bytes and when they expire.</summary>
public sealed record BffSession(byte[] Ticket, DateTimeOffset ExpiresAtUtc);

/// <summary>
/// Server-side storage for the BFF's session tickets (ADR-0025): the browser carries only an
/// opaque key, and the tokens the OIDC login exchanged stay on the server. Access owns this
/// store in its <c>access</c> schema (ADR-0001); Business Records are out of reach (schema grants).
/// </summary>
public interface IBffSessionStore
{
    Task StoreAsync(string key, byte[] ticket, DateTimeOffset expiresAtUtc, CancellationToken cancellationToken = default);

    Task<BffSession?> RetrieveAsync(string key, CancellationToken cancellationToken = default);

    Task RenewAsync(string key, byte[] ticket, DateTimeOffset expiresAtUtc, CancellationToken cancellationToken = default);

    Task RemoveAsync(string key, CancellationToken cancellationToken = default);
}

/// <summary>
/// PostgreSQL-backed session store in the Access module's own schema. Creates its table on first
/// use (the module role owns the schema, docker/postgres/module-schemas.sql) and opportunistically
/// drops expired sessions so the table cannot grow unbounded.
/// </summary>
public sealed partial class PostgresBffSessionStore(string connectionString) : IBffSessionStore
{
    // One data source per store, built once no matter how many logins race on first use.
    private readonly Lazy<NpgsqlDataSource> dataSource =
        new(() => NpgsqlDataSource.Create(connectionString), LazyThreadSafetyMode.ExecutionAndPublication);
    private readonly SemaphoreSlim schemaLock = new(1, 1);
    private long schemaReadyTicks;
    private long lastCleanupTicks;

    public async Task StoreAsync(string key, byte[] ticket, DateTimeOffset expiresAtUtc,
        CancellationToken cancellationToken = default)
    {
        await using var cmd = await CommandAsync("""
            INSERT INTO access.bff_sessions (key, ticket, expires_at)
            VALUES ($1, $2, $3)
            ON CONFLICT (key) DO UPDATE SET ticket = EXCLUDED.ticket, expires_at = EXCLUDED.expires_at
            """, cancellationToken);
        cmd.Parameters.Add(new() { Value = key });
        cmd.Parameters.Add(new() { Value = ticket });
        cmd.Parameters.Add(new() { Value = expiresAtUtc.UtcDateTime });
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<BffSession?> RetrieveAsync(string key, CancellationToken cancellationToken = default)
    {
        await using var cmd = await CommandAsync(
            "SELECT ticket, expires_at FROM access.bff_sessions WHERE key = $1", cancellationToken);
        cmd.Parameters.Add(new() { Value = key });
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
            return null;
        return new(reader.GetFieldValue<byte[]>(0), new DateTimeOffset(reader.GetDateTime(1), TimeSpan.Zero));
    }

    public async Task RenewAsync(string key, byte[] ticket, DateTimeOffset expiresAtUtc,
        CancellationToken cancellationToken = default)
    {
        await using var cmd = await CommandAsync(
            "UPDATE access.bff_sessions SET ticket = $2, expires_at = $3 WHERE key = $1", cancellationToken);
        cmd.Parameters.Add(new() { Value = key });
        cmd.Parameters.Add(new() { Value = ticket });
        cmd.Parameters.Add(new() { Value = expiresAtUtc.UtcDateTime });
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task RemoveAsync(string key, CancellationToken cancellationToken = default)
    {
        await using var cmd = await CommandAsync(
            "DELETE FROM access.bff_sessions WHERE key = $1", cancellationToken);
        cmd.Parameters.Add(new() { Value = key });
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    private async Task<NpgsqlCommand> CommandAsync(string sql, CancellationToken cancellationToken)
    {
        var source = dataSource.Value;

        // First use: create the table (the module role owns the schema). Concurrent logins wait
        // on the lock; a second run is a no-op because of IF NOT EXISTS.
        if (Volatile.Read(ref schemaReadyTicks) == 0)
        {
            await schemaLock.WaitAsync(cancellationToken);
            try
            {
                if (Volatile.Read(ref schemaReadyTicks) == 0)
                {
                    await using var create = source.CreateCommand(
                        "CREATE TABLE IF NOT EXISTS access.bff_sessions (" +
                        "key text PRIMARY KEY, ticket bytea NOT NULL, expires_at timestamptz NOT NULL)");
                    await create.ExecuteNonQueryAsync(cancellationToken);
                    Volatile.Write(ref schemaReadyTicks, DateTimeOffset.UtcNow.Ticks);
                }
            }
            finally
            {
                schemaLock.Release();
            }
        }

        CleanupExpired(source, cancellationToken);
        var command = source.CreateCommand(sql);
        return command;
    }

    // Opportunistic, at most once an hour; a failed cleanup never breaks a login.
    private void CleanupExpired(NpgsqlDataSource source, CancellationToken cancellationToken)
    {
        var last = Volatile.Read(ref lastCleanupTicks);
        if (last != 0 && DateTimeOffset.UtcNow.Ticks - last < TimeSpan.FromHours(1).Ticks)
            return;
        if (Interlocked.CompareExchange(ref lastCleanupTicks, DateTimeOffset.UtcNow.Ticks, last) != last)
            return;
        _ = Task.Run(async () =>
        {
            try
            {
                await using var cleanup = source.CreateCommand("DELETE FROM access.bff_sessions WHERE expires_at < now()");
                await cleanup.ExecuteNonQueryAsync(CancellationToken.None);
            }
            catch (Exception exception) when (exception is NpgsqlException or InvalidOperationException)
            {
                // Next login retries; expired rows are only garbage, never correctness.
            }
        }, cancellationToken);
    }
}

public static class AccessSessionRegistration
{
    /// <summary>Registers the PostgreSQL session store for the BFF (ADR-0025) in the Access module.</summary>
    public static IServiceCollection AddBffSessionStore(this IServiceCollection services, string connectionString)
        => services.AddSingleton<IBffSessionStore>(_ => new PostgresBffSessionStore(connectionString));

    /// <summary>Keys the cookie handler hands out: unguessable, url-safe, short (the cookie stays tiny).</summary>
    public static string NewSessionKey() => Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
}
