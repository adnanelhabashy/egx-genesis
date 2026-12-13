using System.Text.Json;
using EgxGenesis.Persistence;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace EgxGenesis.Modules.Audit;

/// <summary>One audited event (ADR-0023). <paramref name="Actor"/> is the user's stable
/// subject id; <paramref name="Details"/> carries event-specific facts (never secrets).</summary>
public sealed record AuditEvent(
    string EventType,
    string Actor,
    IReadOnlyDictionary<string, string?> Details);

/// <summary>An audit append failed inside the caller's transaction; the action rolls back (#181).</summary>
public sealed class AuditUnavailableException(Exception innerException)
    : Exception("The audit trail is unavailable.", innerException);

// Audit & Outbox module.
public interface IAudit
{
    // Standalone login/logout path: opens its own egx_audit transaction and inserts directly
    // (egx_audit holds INSERT but never EXECUTE on audit.append).
    Task Record(AuditEvent auditEvent);
    // Shared-transaction path: appends through audit.append inside the caller's module-role
    // transaction (ADR-0053). Actor is the authenticated principal, never request data.
    Task<long> RecordAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        AuditEvent auditEvent,
        CancellationToken cancellationToken = default);
}

/// <summary>The only write path into <c>audit.outbox_messages</c> (ADR-0037, #82): inserts in
/// the caller's transaction, so the action and its notification commit or roll back together
/// (ADR-0053). The Application id comes from the ambient setting, never from a caller; the
/// row-level policy refuses another Application. A repeated <paramref name="dedupKey"/> for
/// one Application and kind inserts nothing.</summary>
public interface IOutbox
{
    Task Enqueue(string kind, object payload, string? dedupKey);
}

public sealed class Outbox : IOutbox
{
    public async Task Enqueue(string kind, object payload, string? dedupKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(kind);
        ArgumentNullException.ThrowIfNull(payload);
        var scope = ApplicationScope.Current ?? throw new InvalidOperationException(
            "IOutbox.Enqueue needs an active ApplicationScope transaction (ADR-0053).");
        await using var cmd = new NpgsqlCommand(
            """
            INSERT INTO audit.outbox_messages (application_id, kind, dedup_key, payload)
            VALUES ((SELECT NULLIF(current_setting('app.application_id', true), ''))::uuid,
                    $1, $2, $3::jsonb)
            ON CONFLICT DO NOTHING
            """, scope.Connection, scope.Transaction);
        cmd.Parameters.AddWithValue(kind);
        cmd.Parameters.AddWithValue(dedupKey is null ? DBNull.Value : dedupKey);
        cmd.Parameters.AddWithValue(JsonSerializer.Serialize(payload, payload.GetType()));
        await cmd.ExecuteNonQueryAsync();
    }
}

// Appends to the hash-chained audit.audit_records as the insert-only egx_audit role
// (docker/postgres/migrations/003_audit.sql). The connection string is read lazily so composing the
// host never requires database configuration.
internal sealed class AuditModule(Func<string> connectionString) : IAudit
{
    private string? resolved;

    public async Task Record(AuditEvent auditEvent)
    {
        resolved ??= connectionString();
        await ApplicationScope.RunAsync(resolved, null, null, PartnerScope.Internal, async conn =>
        {
            await using var cmd = new NpgsqlCommand(
                "INSERT INTO audit.audit_records (event_type, actor, details) VALUES ($1, $2, $3::jsonb)",
                conn);
            cmd.Parameters.AddWithValue(auditEvent.EventType);
            cmd.Parameters.AddWithValue(auditEvent.Actor);
            cmd.Parameters.AddWithValue(JsonSerializer.Serialize(auditEvent.Details));
            await cmd.ExecuteNonQueryAsync();
            return 0;
        });
    }

    public async Task<long> RecordAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        AuditEvent auditEvent,
        CancellationToken cancellationToken = default)
    {
        try
        {
            // chain_insert holds the hash-chain advisory lock to COMMIT; bound the wait (#220).
            await using var timeout = new NpgsqlCommand(
                "SET LOCAL lock_timeout = '2s'", connection, transaction);
            await timeout.ExecuteNonQueryAsync(cancellationToken);
            await using var cmd = new NpgsqlCommand(
                "SELECT audit.append($1, $2, $3::jsonb)", connection, transaction);
            cmd.Parameters.AddWithValue(auditEvent.EventType);
            cmd.Parameters.AddWithValue(auditEvent.Actor);
            cmd.Parameters.AddWithValue(JsonSerializer.Serialize(auditEvent.Details));
            return (long)(await cmd.ExecuteScalarAsync(cancellationToken))!;
        }
        catch (NpgsqlException exception)
        {
            throw new AuditUnavailableException(exception);
        }
    }

}

public static class AuditModuleRegistration
{
    public static IServiceCollection AddAuditModule(
        this IServiceCollection services, Func<IServiceProvider, string> connectionString)
    {
        services.AddSingleton<IAudit>(sp => new AuditModule(() => connectionString(sp)));
        services.AddSingleton<IOutbox, Outbox>();
        services.AddSingleton<INotifications>(sp => new Notifications(() => connectionString(sp)));
        return services;
    }
}
