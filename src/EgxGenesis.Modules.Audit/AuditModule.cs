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

/// <summary>One search of the audit trail (#240). Every filter is an exact match on
/// <c>audit.audit_records</c>; <paramref name="BeforeSeq"/> is the keyset cursor.</summary>
public sealed record AuditQuery(string? Application, string? Actor, string? Event,
    DateTimeOffset? From, DateTimeOffset? To, int Take, long? BeforeSeq, bool IncludeTotal = false);

public sealed record AuditRow(long Seq, DateTimeOffset OccurredAt, string EventType, string Actor,
    IReadOnlyDictionary<string, JsonElement> Details);

public sealed record AuditPage(IReadOnlyList<AuditRow> Items, long? NextBeforeSeq,
    int? Total, bool TotalCapped);

/// <summary>The Admin's read side of the audit trail (#240): search and chain verification,
/// both as the SELECT-only egx_audit_reader role.</summary>
public interface IAuditSearch
{
    Task<AuditPage> SearchAsync(AuditQuery query, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<AuditChainBreak>> VerifyAsync(CancellationToken cancellationToken = default);
}

// Reads audit.audit_records through ApplicationScope exactly like AuditChainVerifier, so only
// the reader role is ever used. The connection string is read lazily, like AuditModule's.
internal sealed class AuditSearchModule(Func<string> readerConnectionString) : IAuditSearch
{
    private const int MaxTake = 100;
    private const int TotalCap = 1000;
    private string? resolved;

    public async Task<AuditPage> SearchAsync(AuditQuery query, CancellationToken cancellationToken = default)
    {
        resolved ??= readerConnectionString();
        var take = Math.Clamp(query.Take, 1, MaxTake);
        // Each filter is backed by an index (021_audit_search_indexes.sql).
        var filters = new List<string>();
        var values = new List<(string Name, object Value)>();
        if (!string.IsNullOrWhiteSpace(query.Application))
        {
            filters.Add("details->>'application' = @application");
            values.Add(("application", query.Application));
        }
        if (!string.IsNullOrWhiteSpace(query.Actor))
        {
            filters.Add("actor = @actor");
            values.Add(("actor", query.Actor));
        }
        if (!string.IsNullOrWhiteSpace(query.Event))
        {
            filters.Add("event_type = @event");
            values.Add(("event", query.Event));
        }
        if (query.From is { } from)
        {
            filters.Add("occurred_at >= @from");
            values.Add(("from", from.UtcDateTime));
        }
        if (query.To is { } to)
        {
            filters.Add("occurred_at <= @to");
            values.Add(("to", to.UtcDateTime));
        }
        var filterClause = filters.Count == 0 ? "" : "WHERE " + string.Join(" AND ", filters);

        return await ApplicationScope.RunAsync(resolved, null, null, PartnerScope.Internal, async conn =>
        {
            // Keyset paging: one row more than asked tells the caller whether a next page exists.
            var cursor = query.BeforeSeq is { } beforeSeq
                ? (filters.Count == 0 ? "WHERE " : " AND ") + "seq < @beforeSeq" : "";
            await using var page = new NpgsqlCommand(
                $"""
                 SELECT seq, occurred_at, event_type, actor, details
                 FROM audit.audit_records {filterClause}{cursor}
                 ORDER BY seq DESC LIMIT @limit
                 """, conn);
            foreach (var (name, value) in values) page.Parameters.AddWithValue(name, value);
            if (query.BeforeSeq is { } seq) page.Parameters.AddWithValue("beforeSeq", seq);
            page.Parameters.AddWithValue("limit", take + 1);

            var rows = new List<AuditRow>();
            await using (var reader = await page.ExecuteReaderAsync(cancellationToken))
                while (await reader.ReadAsync(cancellationToken))
                    rows.Add(new AuditRow(reader.GetInt64(0), reader.GetFieldValue<DateTimeOffset>(1),
                        reader.GetString(2), reader.GetString(3),
                        JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(reader.GetString(4))!));
            var nextBeforeSeq = rows.Count > take ? rows[take - 1].Seq : (long?)null;
            if (rows.Count > take) rows.RemoveRange(take, rows.Count - take);

            int? total = null;
            var capped = false;
            if (query.IncludeTotal)
            {
                // The filters only, never the cursor: total counts every matching row, capped.
                await using var count = new NpgsqlCommand(
                    $"""
                     SELECT count(*) FROM (SELECT 1 FROM audit.audit_records {filterClause}
                     LIMIT {TotalCap + 1}) AS matching
                     """, conn);
                foreach (var (name, value) in values) count.Parameters.AddWithValue(name, value);
                var matching = (long)(await count.ExecuteScalarAsync(cancellationToken))!;
                total = (int)Math.Min(matching, TotalCap);
                capped = matching > TotalCap;
            }
            return new AuditPage(rows, nextBeforeSeq, total, capped);
        });
    }

    public Task<IReadOnlyList<AuditChainBreak>> VerifyAsync(CancellationToken cancellationToken = default)
    {
        resolved ??= readerConnectionString();
        return AuditChainVerifier.VerifyAsync(resolved, cancellationToken);
    }
}

public static class AuditSearchRegistration
{
    public static IServiceCollection AddAuditSearchModule(
        this IServiceCollection services, Func<IServiceProvider, string> readerConnectionString)
    {
        services.AddSingleton<IAuditSearch>(sp => new AuditSearchModule(() => readerConnectionString(sp)));
        return services;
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
