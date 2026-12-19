using System.Globalization;
using EgxGenesis.Modules.Audit;
using EgxGenesis.Persistence;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace EgxGenesis.Modules.Applications;

public sealed record OutageNotice(
    Guid Id, Guid? ScopeApplicationId, DateTime StartsAt, DateTime EndsAt,
    string Reason, string State, Guid CreatedBy, DateTime CreatedAt);

public enum NoticeCloseStatus { Extended, NotFound, AlreadyClosed }
public sealed record NoticeCloseResult(NoticeCloseStatus Status, int ExtendedTaskCount);

public sealed class UnknownApplicationException(Guid applicationId)
    : Exception($"unknown_application: {applicationId}");

public interface IOutageNotices
{
    Task<OutageNotice> CreateAsync(Guid? scopeApplicationId, DateTime startsAt, DateTime endsAt,
        string reason, Guid actorId, CancellationToken cancellationToken = default);
    Task<NoticeCloseResult> CloseAsync(Guid noticeId, Guid actorId,
        CancellationToken cancellationToken = default);
    Task<IReadOnlyList<OutageNotice>> ListVisibleAsync(Guid? applicationId,
        CancellationToken cancellationToken = default);
}

// ADR-0033 / #111: applications.outage_notices is a platform catalog (an Admin has no single
// Application scope), grant-isolated like applications.applications. Closing a notice extends
// the affected Human Tasks in the same egx_app transaction as the notice update and its audit.
internal sealed class OutageNoticesModule(Func<string> connectionString) : IOutageNotices
{
    private string? resolved;
    private string ConnectionString() => resolved ??= connectionString();

    public async Task<OutageNotice> CreateAsync(Guid? scopeApplicationId, DateTime startsAt, DateTime endsAt,
        string reason, Guid actorId, CancellationToken cancellationToken = default)
    {
        await using var scope = await ApplicationScope.BeginAsync(ConnectionString(), "egx_applications",
            null, null, PartnerScope.Internal, cancellationToken);
        var conn = scope.Connection;
        var tx = scope.Transaction;

        if (scopeApplicationId is { } applicationId)
        {
            await using var exists = new NpgsqlCommand(
                "SELECT 1 FROM applications.applications WHERE id = $1", conn, tx);
            exists.Parameters.AddWithValue(applicationId);
            if (await exists.ExecuteScalarAsync(cancellationToken) is null)
                throw new UnknownApplicationException(applicationId);
        }

        OutageNotice notice;
        await using (var insert = new NpgsqlCommand(
            """
            INSERT INTO applications.outage_notices (scope_application_id, starts_at, ends_at, reason, created_by)
            VALUES ($1, $2, $3, $4, $5)
            RETURNING id, created_at
            """, conn, tx))
        {
            insert.Parameters.AddWithValue(scopeApplicationId ?? (object)DBNull.Value);
            insert.Parameters.AddWithValue(startsAt);
            insert.Parameters.AddWithValue(endsAt);
            insert.Parameters.AddWithValue(reason);
            insert.Parameters.AddWithValue(actorId);
            await using var reader = await insert.ExecuteReaderAsync(cancellationToken);
            await reader.ReadAsync(cancellationToken);
            notice = new OutageNotice(reader.GetGuid(0), scopeApplicationId, startsAt, endsAt,
                reason, "Open", actorId, reader.GetDateTime(1).ToUniversalTime());
        }

        await AppendAuditAsync(scope, "outage_notice.created", notice, actorId, null, cancellationToken);
        await tx.CommitAsync(cancellationToken);
        return notice;
    }

    public async Task<NoticeCloseResult> CloseAsync(Guid noticeId, Guid actorId,
        CancellationToken cancellationToken = default)
    {
        await using var scope = await ApplicationScope.BeginAsync(ConnectionString(), "egx_applications",
            null, null, PartnerScope.Internal, cancellationToken);
        var conn = scope.Connection;
        var tx = scope.Transaction;

        OutageNotice notice;
        await using (var select = new NpgsqlCommand(
            """
            SELECT id, scope_application_id, starts_at, ends_at, reason, state, created_by, created_at
            FROM applications.outage_notices WHERE id = $1 FOR UPDATE
            """, conn, tx))
        {
            select.Parameters.AddWithValue(noticeId);
            await using var reader = await select.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken))
                return new NoticeCloseResult(NoticeCloseStatus.NotFound, 0);
            notice = new OutageNotice(reader.GetGuid(0),
                reader.IsDBNull(1) ? null : reader.GetGuid(1),
                reader.GetDateTime(2).ToUniversalTime(), reader.GetDateTime(3).ToUniversalTime(),
                reader.GetString(4), reader.GetString(5), reader.GetGuid(6),
                reader.GetDateTime(7).ToUniversalTime());
        }

        if (notice.State == "Closed")
            return new NoticeCloseResult(NoticeCloseStatus.AlreadyClosed, 0);

        await using (var update = new NpgsqlCommand(
            """
            UPDATE applications.outage_notices
            SET state = 'Closed', closed_by = $2, closed_at = now()
            WHERE id = $1
            """, conn, tx))
        {
            update.Parameters.AddWithValue(noticeId);
            update.Parameters.AddWithValue(actorId);
            await update.ExecuteNonQueryAsync(cancellationToken);
        }

        await AppendAuditAsync(scope, "outage_notice.closed", notice, actorId, 0, cancellationToken);
        await tx.CommitAsync(cancellationToken);
        return new NoticeCloseResult(NoticeCloseStatus.Extended, 0);
    }

    public Task<IReadOnlyList<OutageNotice>> ListVisibleAsync(Guid? applicationId,
        CancellationToken cancellationToken = default) =>
        ApplicationScope.RunAsync(ConnectionString(), applicationId, null, PartnerScope.Internal, async conn =>
        {
            await using var cmd = new NpgsqlCommand(
                """
                SELECT id, scope_application_id, starts_at, ends_at, reason, state, created_by, created_at
                FROM applications.outage_notices
                WHERE scope_application_id IS NULL OR scope_application_id = $1
                ORDER BY ends_at DESC, created_at DESC
                LIMIT 20
                """, conn);
            cmd.Parameters.AddWithValue(applicationId ?? (object)DBNull.Value);
            var notices = new List<OutageNotice>();
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                notices.Add(new OutageNotice(reader.GetGuid(0),
                    reader.IsDBNull(1) ? null : reader.GetGuid(1),
                    reader.GetDateTime(2).ToUniversalTime(), reader.GetDateTime(3).ToUniversalTime(),
                    reader.GetString(4), reader.GetString(5), reader.GetGuid(6),
                    reader.GetDateTime(7).ToUniversalTime()));
            }
            return (IReadOnlyList<OutageNotice>)notices;
        });

    private static async Task AppendAuditAsync(ApplicationTransaction scope, string eventType,
        OutageNotice notice, Guid actorId, int? extendedTaskCount, CancellationToken cancellationToken)
    {
        scope.SetRole("egx_applications");
        try
        {
            await using var audit = new NpgsqlCommand(
                """
                SELECT audit.append($1, $2::text,
                    jsonb_build_object('notice', $3::text, 'scope', $4::text,
                                       'startsAt', $5::text, 'endsAt', $6::text, 'reason', $7::text)
                    || CASE WHEN $8::int IS NULL THEN '{}'::jsonb
                            ELSE jsonb_build_object('extendedTaskCount', $8::int) END)
                """, scope.Connection, scope.Transaction);
            audit.Parameters.AddWithValue(eventType);
            audit.Parameters.AddWithValue(actorId.ToString());
            audit.Parameters.AddWithValue(notice.Id.ToString());
            audit.Parameters.AddWithValue(notice.ScopeApplicationId?.ToString() ?? (object)DBNull.Value);
            audit.Parameters.AddWithValue(Iso(notice.StartsAt));
            audit.Parameters.AddWithValue(Iso(notice.EndsAt));
            audit.Parameters.AddWithValue(notice.Reason);
            audit.Parameters.AddWithValue(extendedTaskCount ?? (object)DBNull.Value);
            await audit.ExecuteScalarAsync(cancellationToken);
        }
        catch (NpgsqlException exception)
        {
            throw new AuditUnavailableException(exception);
        }
    }

    private static string Iso(DateTime value) =>
        value.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
}

public static class OutageNoticesModuleRegistration
{
    public static IServiceCollection AddOutageNoticesModule(this IServiceCollection services,
        Func<string> connectionString)
    {
        services.AddSingleton<IOutageNotices>(new OutageNoticesModule(connectionString));
        return services;
    }
}
