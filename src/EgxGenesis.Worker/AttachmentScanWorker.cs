using EgxGenesis.Modules.Records;
using EgxGenesis.Persistence;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace EgxGenesis.Worker;

/// <summary>
/// The scan worker (ADR-0028, issue #79 step 3): claims one Quarantined Attachment with
/// FOR UPDATE SKIP LOCKED under the named <c>app.scan_worker</c> scope, scans the bytes, and
/// stores Clean, Infected or Failed. A Clean file is copied to its clean key; the quarantined
/// bytes are deleted after the verdict commits. Nothing about a scanner failure can make a
/// row Clean.
/// </summary>
public sealed class AttachmentScanWorker(
    IConfiguration configuration,
    IAttachmentStore store,
    IAttachmentScanner scanner,
    ILogger<AttachmentScanWorker> logger) : BackgroundService
{
    private readonly string connectionString = configuration["Records:ConnectionString"]
        ?? throw new InvalidOperationException("Records:ConnectionString is required (Attachments, ADR-0028).");
    // ADR-0059: only a configured archive enqueues the clean-only push. Without one the row is
    // marked legacy_clean, so the file stays readable if an archive is configured later.
    private readonly bool documentsEnabled = !string.IsNullOrWhiteSpace(configuration["Mayan:BaseUrl"]);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var interval = TimeSpan.FromMilliseconds(configuration.GetValue("Attachments:ScanPollMilliseconds", 1000));
        using var timer = new PeriodicTimer(interval);
        do
        {
            try
            {
                while (await RunOnceAsync(stoppingToken))
                {
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                logger.LogError(exception, "Attachment scan iteration failed; the next tick retries.");
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    /// <summary>One claim, scan and verdict pass; false when nothing was quarantined.</summary>
    internal async Task<bool> RunOnceAsync(CancellationToken cancellationToken)
    {
        var quarantineKey = await ApplicationScope.RunAsScanWorkerAsync(connectionString,
            (conn, tx) => ScanOneAsync(conn, tx, cancellationToken), cancellationToken);
        if (quarantineKey is null)
            return false;

        // Quarantine retention is #191; the verdict removes the quarantined copy now. A failed
        // delete leaves bytes nobody can open (only Clean downloads are served).
        try
        {
            await store.DeleteAsync(quarantineKey, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning(exception, "Deleting quarantined bytes {Key} failed; #191 sweeps them.",
                quarantineKey);
        }
        return true;
    }

    private async Task<string?> ScanOneAsync(NpgsqlConnection conn, NpgsqlTransaction tx,
        CancellationToken cancellationToken)
    {
        await using var claim = new NpgsqlCommand(
            """
            SELECT id, application_id, storage_key FROM records.attachments
            WHERE scan_state = 'Quarantined'
            ORDER BY uploaded_at, id
            LIMIT 1
            FOR UPDATE SKIP LOCKED
            """, conn, tx);
        Guid id;
        Guid applicationId;
        string quarantineKey;
        await using (var reader = await claim.ExecuteReaderAsync(cancellationToken))
        {
            if (!await reader.ReadAsync(cancellationToken))
                return null;
            id = reader.GetGuid(0);
            applicationId = reader.GetGuid(1);
            quarantineKey = reader.GetString(2);
        }

        var (verdict, bytes) = await ScanAsync(quarantineKey, cancellationToken);
        var cleanKey = AttachmentKeys.Clean(applicationId, id);
        if (verdict == AttachmentScanVerdict.Clean && bytes is not null)
        {
            // The clean object exists before the row says Clean: a crash between the two
            // leaves a quarantined row that is rescanned, never a Clean row with no bytes.
            try
            {
                await store.PutAsync(cleanKey, new MemoryStream(bytes, writable: false), cancellationToken);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                logger.LogWarning(exception, "Storing the clean Attachment {AttachmentId} failed.", id);
                verdict = AttachmentScanVerdict.Failed;
            }
        }
        else if (verdict == AttachmentScanVerdict.Clean)
        {
            verdict = AttachmentScanVerdict.Failed;
        }

        var clean = verdict == AttachmentScanVerdict.Clean;
        await using (var update = new NpgsqlCommand(
            clean
                ? documentsEnabled
                    ? "UPDATE records.attachments SET scan_state = 'Clean', storage_key = $2, document_state = 'Pending' WHERE id = $1"
                    : "UPDATE records.attachments SET scan_state = 'Clean', storage_key = $2, legacy_clean = true WHERE id = $1"
                : "UPDATE records.attachments SET scan_state = $2 WHERE id = $1",
            conn, tx))
        {
            update.Parameters.AddWithValue(id);
            update.Parameters.AddWithValue(clean ? cleanKey : verdict.ToString());
            await update.ExecuteNonQueryAsync(cancellationToken);
        }
        if (clean && documentsEnabled)
        {
            // One durable push operation per Clean Attachment, committed with the verdict:
            // wrong-type, Infected, Failed and Quarantined rows never reach the document store.
            await using var enqueue = new NpgsqlCommand(
                """
                INSERT INTO records.attachment_document_operations (attachment_id, application_id, correlation_id)
                VALUES ($1, $2, gen_random_uuid())
                ON CONFLICT (attachment_id) DO NOTHING
                """, conn, tx);
            enqueue.Parameters.AddWithValue(id);
            enqueue.Parameters.AddWithValue(applicationId);
            await enqueue.ExecuteNonQueryAsync(cancellationToken);
        }
        return quarantineKey;
    }

    private async Task<(AttachmentScanVerdict Verdict, byte[]? Bytes)> ScanAsync(string key,
        CancellationToken cancellationToken)
    {
        try
        {
            await using var content = await store.OpenAsync(key, cancellationToken);
            if (content is null)
                return (AttachmentScanVerdict.Failed, null);
            using var buffer = new MemoryStream();
            await content.CopyToAsync(buffer, cancellationToken);
            var bytes = buffer.ToArray();
            await using var scan = new MemoryStream(bytes, writable: false);
            return (await scanner.ScanAsync(scan, cancellationToken), bytes);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning(exception, "Reading the quarantined Attachment failed; no verdict opens it.");
            return (AttachmentScanVerdict.Failed, null);
        }
    }
}
