using System.Text.Json;
using EgxGenesis.Persistence;
using Npgsql;

namespace EgxGenesis.Modules.Audit;

/// <summary>
/// The forwarding half of the audit job (ADR-0023, issue #58): continuously copies new
/// audit records, chain hashes included, to a store outside the platform's control. In
/// this phase the external store is an append-only JSON-lines file at a configured path
/// (a mounted write-once volume on-prem); a SIEM connector can replace the sink without
/// touching the format. The copy carries the chain hashes, so truncating the database
/// tail is detectable against it. The cursor is the file itself: the last line's seq.
/// </summary>
public static class AuditForwarder
{
    public static async Task<int> ForwardAsync(
        string readerConnectionString, string forwardPath, CancellationToken cancellationToken = default)
    {
        var cursor = await LastForwardedSeqAsync(forwardPath, cancellationToken);

        var rows = await ApplicationScope.RunAsync(readerConnectionString, null, null, PartnerScope.Internal, async conn =>
        {
            var batch = new List<ForwardedAuditRecord>();
            await using var cmd = new NpgsqlCommand(
                """
                SELECT seq, occurred_at, event_type, actor, details,
                       encode(prev_hash, 'hex'), encode(hash, 'hex')
                FROM audit.audit_records WHERE seq > $1 ORDER BY seq
                """,
                conn);
            cmd.Parameters.AddWithValue(cursor);
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                batch.Add(new ForwardedAuditRecord(
                    reader.GetInt64(0),
                    reader.GetDateTime(1),
                    reader.GetString(2),
                    reader.GetString(3),
                    JsonDocument.Parse(reader.GetString(4)).RootElement.Clone(),
                    reader.IsDBNull(5) ? null : reader.GetString(5),
                    reader.GetString(6)));
            }
            return batch;
        });

        if (rows.Count == 0)
            return 0;

        await using var file = new FileStream(forwardPath, FileMode.Append, FileAccess.Write);
        await using var writer = new StreamWriter(file);
        foreach (var row in rows)
            await writer.WriteLineAsync(JsonSerializer.Serialize(row).AsMemory(), cancellationToken);
        return rows.Count;
    }

    /// <summary>The occurred_at of the last record in the external store, for the
    /// <c>egx.audit.forward_lag_seconds</c> metric (#186). Null when nothing is forwarded yet.</summary>
    public static async Task<DateTimeOffset?> LastForwardedAtAsync(
        string forwardPath, CancellationToken cancellationToken = default)
    {
        if (!File.Exists(forwardPath))
            return null;
        var lastLine = (await File.ReadAllLinesAsync(forwardPath, cancellationToken))
            .LastOrDefault(line => line.Length > 0);
        if (lastLine is null)
            return null;
        using var doc = JsonDocument.Parse(lastLine);
        return doc.RootElement.TryGetProperty("OccurredAt", out var value)
            && value.TryGetDateTimeOffset(out var occurredAt) ? occurredAt : null;
    }

    private static async Task<long> LastForwardedSeqAsync(string forwardPath, CancellationToken cancellationToken)
    {
        if (!File.Exists(forwardPath))
            return 0;
        var lastLine = (await File.ReadAllLinesAsync(forwardPath, cancellationToken))
            .LastOrDefault(line => line.Length > 0);
        if (lastLine is null)
            return 0;
        using var doc = JsonDocument.Parse(lastLine);
        return doc.RootElement.GetProperty("Seq").GetInt64();
    }

    private sealed record ForwardedAuditRecord(
        long Seq,
        DateTime OccurredAt,
        string EventType,
        string Actor,
        JsonElement Details,
        string? PrevHash,
        string Hash);
}
