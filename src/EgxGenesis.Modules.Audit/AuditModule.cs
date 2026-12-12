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

// Audit & Outbox module. The outbox half (Enqueue) is refined on its own ticket.
public interface IAudit
{
    Task Record(AuditEvent auditEvent);
    Task Enqueue(string message);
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
        await ApplicationScope.RunAsync(resolved, null, null, async conn =>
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

    public Task Enqueue(string message) => throw new NotImplementedException();
}

public static class AuditModuleRegistration
{
    public static IServiceCollection AddAuditModule(
        this IServiceCollection services, Func<IServiceProvider, string> connectionString)
        => services.AddSingleton<IAudit>(sp => new AuditModule(() => connectionString(sp)));
}
