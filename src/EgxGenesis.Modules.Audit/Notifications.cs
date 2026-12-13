using EgxGenesis.Persistence;
using Npgsql;

namespace EgxGenesis.Modules.Audit;

/// <summary>One in-app notification as the bell lists it (#82): a short localised message and
/// a relative link, never record data.</summary>
public sealed record NotificationItem(
    Guid Id, string Kind, string Message, string Link, DateTimeOffset CreatedAt, DateTimeOffset? ReadAt);

/// <summary>The bell list and its mark-read action (#177, #82). Both read only the signed-in
/// user's rows with no Application scope; the row-level policy enforces it.</summary>
public interface INotifications
{
    Task<IReadOnlyList<NotificationItem>> ListAsync(Guid userId, string language, int take,
        CancellationToken cancellationToken = default);

    /// <summary>Marks one of the user's notifications read; false when the id is unknown or
    /// belongs to someone else, so the endpoint can answer the same 404 to both.</summary>
    Task<bool> MarkReadAsync(Guid userId, Guid id, CancellationToken cancellationToken = default);
}

internal sealed class Notifications(Func<string> connectionString) : INotifications
{
    private string? resolved;

    public async Task<IReadOnlyList<NotificationItem>> ListAsync(Guid userId, string language, int take,
        CancellationToken cancellationToken = default)
    {
        take = Math.Clamp(take, 1, 100);
        var arabic = string.Equals(language, "ar", StringComparison.OrdinalIgnoreCase);
        return await ApplicationScope.RunAsync(ConnectionString(), null, userId, PartnerScope.Internal, async conn =>
        {
            await using var cmd = new NpgsqlCommand(
                """
                SELECT id, kind, CASE WHEN $1 THEN message_ar ELSE message_en END, link, created_at, read_at
                FROM audit.notifications
                ORDER BY created_at DESC, id
                LIMIT $2
                """, conn);
            cmd.Parameters.AddWithValue(arabic);
            cmd.Parameters.AddWithValue(take);
            var items = new List<NotificationItem>();
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                items.Add(new NotificationItem(
                    reader.GetGuid(0),
                    reader.GetString(1),
                    reader.GetString(2),
                    reader.GetString(3),
                    reader.GetFieldValue<DateTimeOffset>(4),
                    reader.IsDBNull(5) ? null : reader.GetFieldValue<DateTimeOffset>(5)));
            }
            return (IReadOnlyList<NotificationItem>)items;
        });
    }

    public async Task<bool> MarkReadAsync(Guid userId, Guid id, CancellationToken cancellationToken = default) =>
        await ApplicationScope.RunAsync(ConnectionString(), null, userId, PartnerScope.Internal, async conn =>
        {
            await using var cmd = new NpgsqlCommand(
                "UPDATE audit.notifications SET read_at = now() WHERE id = $1 RETURNING id", conn);
            cmd.Parameters.AddWithValue(id);
            return await cmd.ExecuteScalarAsync(cancellationToken) is not null;
        });

    private string ConnectionString() => resolved ??= connectionString();
}
