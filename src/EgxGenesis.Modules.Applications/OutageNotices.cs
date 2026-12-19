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

        var targetApplications = new List<Guid>();
        await using (var apps = new NpgsqlCommand(
            notice.ScopeApplicationId is { } scopedId
                ? "SELECT id FROM applications.applications WHERE id = $1"
                : "SELECT id FROM applications.applications ORDER BY id", conn, tx))
        {
            if (notice.ScopeApplicationId is { } scoped)
                apps.Parameters.AddWithValue(scoped);
            await using var reader = await apps.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                targetApplications.Add(reader.GetGuid(0));
        }

        var extended = 0;
        scope.SetRole("egx_workflows");
        foreach (var applicationId in targetApplications)
            extended += await ExtendApplicationAsync(conn, tx, applicationId, notice, actorId, cancellationToken);

        scope.SetRole("egx_applications");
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

        await AppendAuditAsync(scope, "outage_notice.closed", notice, actorId, extended, cancellationToken);
        await tx.CommitAsync(cancellationToken);
        return new NoticeCloseResult(NoticeCloseStatus.Extended, extended);
    }

    // #111: the ledger insert comes first; ON CONFLICT DO NOTHING makes a replay a no-op, so
    // neither the Due Time, the unsent timers nor the history row can be applied twice.
    private static async Task<int> ExtendApplicationAsync(NpgsqlConnection conn, NpgsqlTransaction tx,
        Guid applicationId, OutageNotice notice, Guid actorId, CancellationToken cancellationToken)
    {
        await using (var setScope = new NpgsqlCommand(
            "SELECT set_config('app.application_id', $1, true)", conn, tx))
        {
            setScope.Parameters.AddWithValue(applicationId.ToString());
            await setScope.ExecuteNonQueryAsync(cancellationToken);
        }

        await using var extend = new NpgsqlCommand(
            """
            WITH inserted AS (
                INSERT INTO workflows.deadline_extensions
                    (notice_id, application_id, human_task_id, old_due_at, new_due_at)
                SELECT $1, task.application_id, task.id, task.due_at, task.due_at + ($3 - $2)
                FROM workflows.human_tasks task
                WHERE task.application_id = $4
                  AND task.state IN ('Pending', 'Queued', 'Claimed', 'Escalated')
                  AND task.due_at >= $2 AND task.due_at < $3
                ON CONFLICT (notice_id, application_id, human_task_id) DO NOTHING
                RETURNING human_task_id, new_due_at
            ), moved_tasks AS (
                UPDATE workflows.human_tasks task
                SET due_at = inserted.new_due_at
                FROM inserted
                WHERE task.application_id = $4 AND task.id = inserted.human_task_id
                RETURNING task.id
            ), moved_timers AS (
                UPDATE workflows.human_task_timers timer
                SET fire_at = fire_at + ($3 - $2)
                FROM inserted
                WHERE timer.application_id = $4
                  AND timer.human_task_id = inserted.human_task_id
                  AND timer.sent_at IS NULL
                RETURNING timer.id
            ), logged AS (
                INSERT INTO workflows.human_task_events (application_id, human_task_id, event, actor_id)
                SELECT $4, human_task_id, 'deadline.extended', $5 FROM inserted
                RETURNING human_task_id
            )
            SELECT count(*) FROM inserted
            """, conn, tx);
        extend.Parameters.AddWithValue(notice.Id);
        extend.Parameters.AddWithValue(notice.StartsAt);
        extend.Parameters.AddWithValue(notice.EndsAt);
        extend.Parameters.AddWithValue(applicationId);
        extend.Parameters.AddWithValue(actorId);
        return Convert.ToInt32(await extend.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture);
    }

    public async Task<IReadOnlyList<OutageNotice>> ListVisibleAsync(Guid? applicationId,
        CancellationToken cancellationToken = default)
    {
        await using var scope = await ApplicationScope.BeginAsync(ConnectionString(), "egx_applications",
            applicationId, null, PartnerScope.Internal, cancellationToken);
        await using var cmd = new NpgsqlCommand(
            """
            SELECT id, scope_application_id, starts_at, ends_at, reason, state, created_by, created_at
            FROM applications.outage_notices
            WHERE scope_application_id IS NULL OR scope_application_id = $1
            ORDER BY ends_at DESC, created_at DESC
            LIMIT 20
            """, scope.Connection, scope.Transaction);
        cmd.Parameters.AddWithValue(applicationId ?? (object)DBNull.Value);
        var notices = new List<OutageNotice>();
        await using (var reader = await cmd.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                notices.Add(new OutageNotice(reader.GetGuid(0),
                    reader.IsDBNull(1) ? null : reader.GetGuid(1),
                    reader.GetDateTime(2).ToUniversalTime(), reader.GetDateTime(3).ToUniversalTime(),
                    reader.GetString(4), reader.GetString(5), reader.GetGuid(6),
                    reader.GetDateTime(7).ToUniversalTime()));
            }
        }
        await scope.Transaction.CommitAsync(cancellationToken);
        return notices;
    }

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
