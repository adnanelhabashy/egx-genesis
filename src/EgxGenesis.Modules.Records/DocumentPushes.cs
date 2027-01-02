using System.Collections.Concurrent;
using System.Security.Cryptography;
using EgxGenesis.Modules.Audit;
using EgxGenesis.Persistence;
using Npgsql;

namespace EgxGenesis.Modules.Records;

/// <summary>Gets Clean Attachments into the document store and keeps them there (ADR-0059): the
/// clean-only push worker, the backfill enqueue, and the retention, search and integrity checks.
/// It knows the store only through <see cref="IDocumentStore"/>.</summary>
public interface IDocumentPushes
{
    bool Enabled { get; }

    /// <summary>One claimed push operation: reconcile by correlation, upload if absent,
    /// verify SHA-256, and only then link the Attachment to the stored document.</summary>
    Task<bool> PushNextAsync(CancellationToken cancellationToken = default);

    /// <summary>Enqueue the same push operation for pre-existing Clean rows (no deletion).</summary>
    Task<int> BackfillAsync(int limit, CancellationToken cancellationToken = default);

    /// <summary>Checks every Genesis-owned document type still has all four retention
    /// fields null; a drift opens an Incident and is audited.</summary>
    Task<bool> CheckRetentionAsync(CancellationToken cancellationToken = default);

    /// <summary>Checks that stored documents with OCR text are found by full-text search;
    /// a bounded miss is recorded as an Incident.</summary>
    Task<int> CheckSearchReadinessAsync(int limit, CancellationToken cancellationToken = default);

    /// <summary>Bounded check that Stored rows still hash to the recorded SHA-256;
    /// a mismatch opens an Incident and is audited (never silently served).</summary>
    Task<int> CheckIntegrityAsync(int limit, CancellationToken cancellationToken = default);

    /// <summary>Record a stored-file integrity drift for one Attachment (audit + Incident).</summary>
    Task ReportIntegrityDriftAsync(Guid applicationId, Guid attachmentId, string sha256,
        string documentId, string fileId, CancellationToken cancellationToken = default);
}

/// <summary>Where the Records module reports an exhausted push, retention drift or
/// search-index miss as an Incident (implemented by Integrations to avoid a cycle).</summary>
public interface IDocumentIncidentSink
{
    Task OpenAsync(Guid applicationId, string sourceKey, int attempt, string outcome,
        string errorCode, CancellationToken cancellationToken = default);
}

internal sealed class DocumentPushes : IDocumentPushes
{
    public const int MaxPushAttempts = 8;
    private const int MaxDownloadBytes = 16 * 1024 * 1024;
    private const int MaxSearchChecks = 8;
    public const int MaxSearchCandidates = 10000;

    private readonly Func<string> connectionString;
    private readonly IDocumentStore documents;
    private readonly IAttachmentStore store;
    private readonly IAudit audit;
    private readonly IDocumentIncidentSink? incidents;
    private string? resolved;

    public DocumentPushes(Func<string> connectionString, IDocumentStore documents, IAttachmentStore store,
        IAudit audit, IDocumentIncidentSink? incidents)
    {
        this.connectionString = connectionString;
        this.documents = documents;
        this.store = store;
        this.audit = audit;
        this.incidents = incidents;
    }

    private string ConnectionString() => resolved ??= connectionString();

    public bool Enabled => documents.Archives;

    private sealed record Claim(
        Guid AttachmentId, Guid ApplicationId, Guid CorrelationId, int Attempts,
        string Sha256, string FileName, string StoredContentType, string StorageKey,
        Guid? RecordId, string Field, string? RemoteDocumentId, long ClaimSeq, bool UploadForwarded);

    private async Task<Claim?> ClaimAsync(CancellationToken cancellationToken) =>
        await ApplicationScope.RunAsDocumentWorkerAsync(ConnectionString(), async (conn, tx) =>
        {
            await using var cmd = new NpgsqlCommand(
                """
                WITH candidate AS (
                    SELECT o.attachment_id
                    FROM records.attachment_document_operations o
                    WHERE (o.state IN ('Pending', 'Reconciling') AND o.next_attempt_at <= now())
                       OR (o.state = 'InFlight' AND o.claimed_at < now() - interval '5 minutes')
                    ORDER BY o.next_attempt_at, o.attachment_id
                    LIMIT 1
                    FOR UPDATE SKIP LOCKED
                )
                UPDATE records.attachment_document_operations o
                SET state = 'InFlight', claimed_at = now(), attempts = o.attempts + 1,
                    claim_seq = o.claim_seq + 1, updated_at = now()
                FROM candidate c
                JOIN records.attachments a ON a.id = c.attachment_id
                WHERE o.attachment_id = c.attachment_id
                RETURNING o.attachment_id, o.application_id, o.correlation_id, o.attempts,
                          a.sha256, a.file_name, a.stored_content_type, a.storage_key,
                          a.record_id, a.field, o.document_id, o.claim_seq, o.upload_forwarded
                """, conn, tx);
            try
            {
                await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
                if (!await reader.ReadAsync(cancellationToken)) return null;
                return new Claim(
                    reader.GetGuid(0), reader.GetGuid(1), reader.GetGuid(2), reader.GetInt32(3),
                    reader.GetString(4), reader.GetString(5), reader.GetString(6), reader.GetString(7),
                    reader.IsDBNull(8) ? null : reader.GetGuid(8), reader.GetString(9),
                    reader.IsDBNull(10) ? null : reader.GetString(10), reader.GetInt64(11),
                    reader.GetBoolean(12));
            }
            catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.UndefinedTable)
            {
                // A host running without the document store migration yet simply has nothing to push.
                return null;
            }
        }, cancellationToken);

    public async Task<bool> PushNextAsync(CancellationToken cancellationToken = default)
    {
        if (!documents.Archives) return false;
        var claim = await ClaimAsync(cancellationToken);
        if (claim is null) return false;
        try
        {
            var label = $"genesis-{claim.AttachmentId:N}";
            // Reconcile before any create: a persisted remote id or an exact label match proves
            // the upload exists; an ambiguous prior upload is NEVER sent a second time.
            StoredDocument? existing = claim.RemoteDocumentId is { } knownId
                ? await documents.GetAsync(knownId, cancellationToken)
                : null;
            existing ??= await documents.FindByLabelAsync(claim.ApplicationId, label, cancellationToken);
            byte[]? verifiedBytes = null;
            if (existing is null)
            {
                if (claim.UploadForwarded)
                {
                    await RetryAsync(claim, "upload_ambiguous",
                        "Reconciliation has not found the forwarded upload yet.", cancellationToken);
                    return true;
                }
                await using var content = await store.OpenAsync(claim.StorageKey, cancellationToken);
                if (content is null)
                {
                    await FailAsync(claim, "clean_bytes_missing", permanent: true, cancellationToken);
                    return true;
                }
                using var buffer = new MemoryStream();
                try
                {
                    await CopyBoundedAsync(content, buffer, MaxDownloadBytes, cancellationToken);
                }
                catch (Exception exception) when (exception is IOException && !cancellationToken.IsCancellationRequested)
                {
                    throw new DocumentStoreUnavailableException("Clean object could not be read.", exception);
                }
                verifiedBytes = buffer.ToArray();
                // Hash the exact bytes locally BEFORE any remote write (no unverified ingestion).
                var localHash = Convert.ToHexStringLower(SHA256.HashData(verifiedBytes));
                if (!string.Equals(localHash, claim.Sha256, StringComparison.Ordinal))
                {
                    await FailAsync(claim, "source_hash_mismatch", permanent: true, cancellationToken);
                    return true;
                }
            }

            await documents.PrepareAsync(claim.ApplicationId, cancellationToken);
            string documentId;
            if (existing is not null)
            {
                documentId = existing.Id;
                await PersistRemoteIdAsync(claim, documentId, cancellationToken);
            }
            else
            {
                if (!await MarkUploadForwardedAsync(claim, cancellationToken)) return true;
                try
                {
                    documentId = await documents.SaveAsync(new DocumentUpload(claim.ApplicationId, label,
                        claim.FileName, claim.StoredContentType, verifiedBytes!), cancellationToken);
                }
                catch (DocumentNotSentException exception)
                {
                    // Definitely not created remotely: allow a later attempt to upload.
                    await ResetUploadForwardedAsync(claim, cancellationToken);
                    await RetryAsync(claim, "document_store_unavailable", exception.Message, cancellationToken);
                    return true;
                }
                await PersistRemoteIdAsync(claim, documentId, cancellationToken);
            }

            // The origin is a correlation aid, not the authority; the label is set at upload. A
            // failure here defers the push and never duplicates the document.
            await documents.DescribeAsync(documentId, new DocumentOrigin(claim.ApplicationId,
                claim.AttachmentId, claim.RecordId, claim.Field), cancellationToken);
            var document = await WaitForFileAsync(documentId, cancellationToken);
            var fileId = document.FileId!;
            var bytes = await documents.OpenFileAsync(documentId, fileId, MaxDownloadBytes, cancellationToken);
            var actual = Convert.ToHexStringLower(SHA256.HashData(bytes));
            if (!string.Equals(actual, claim.Sha256, StringComparison.Ordinal))
            {
                await FailAsync(claim, "hash_mismatch", permanent: true, cancellationToken);
                return true;
            }
            await CompleteStoredAsync(claim, documentId, fileId, cancellationToken);
        }
        catch (DocumentStoreUnavailableException exception)
        {
            await RetryAsync(claim, "document_store_unavailable", exception.Message, cancellationToken);
        }
        catch (DocumentRetentionException exception)
        {
            await ApplicationScope.RunAsDocumentWorkerAsync(ConnectionString(), async (conn, tx) =>
            {
                await audit.RecordAsync(conn, tx, new AuditEvent("attachment.document_retention_drift", "system",
                    new Dictionary<string, string?>
                    {
                        ["applicationId"] = exception.ApplicationId.ToString(),
                        ["documentTypeId"] = exception.DocumentTypeId,
                    }), cancellationToken);
                return 0;
            }, cancellationToken);
            await FailAsync(claim, "retention_drift", permanent: true, cancellationToken);
        }
        return true;
    }

    private async Task<StoredDocument> WaitForFileAsync(string documentId,
        CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 30; attempt++)
        {
            var info = await documents.GetAsync(documentId, cancellationToken);
            if (info is { FileId: not null }) return info;
            await Task.Delay(500, cancellationToken);
        }
        throw new DocumentStoreUnavailableException("The document store did not produce the document file in time.");
    }

    private async Task CompleteStoredAsync(Claim claim, string documentId, string fileId,
        CancellationToken cancellationToken)
    {
        await ApplicationScope.RunAsDocumentWorkerAsync(ConnectionString(), async (conn, tx) =>
        {
            int fenced;
            await using (var op = new NpgsqlCommand(
                """
                UPDATE records.attachment_document_operations
                SET state = 'Stored', document_id = $2, last_error = NULL, updated_at = now()
                WHERE application_id = $1 AND attachment_id = $3
                  AND state = 'InFlight' AND claim_seq = $4
                """, conn, tx))
            {
                op.Parameters.AddWithValue(claim.ApplicationId);
                op.Parameters.AddWithValue(documentId);
                op.Parameters.AddWithValue(claim.AttachmentId);
                op.Parameters.AddWithValue(claim.ClaimSeq);
                fenced = await op.ExecuteNonQueryAsync(cancellationToken);
            }
            if (fenced == 0) return 0;
            await using (var update = new NpgsqlCommand(
                """
                UPDATE records.attachments
                SET document_state = 'Stored', document_id = $2, document_file_id = $3,
                    document_stored_at = now(), legacy_clean = false, document_search_state = 'Pending',
                    document_search_checks = 0, document_integrity_state = 'Unknown'
                WHERE application_id = $1 AND id = $4
                """, conn, tx))
            {
                update.Parameters.AddWithValue(claim.ApplicationId);
                update.Parameters.AddWithValue(documentId);
                update.Parameters.AddWithValue(fileId);
                update.Parameters.AddWithValue(claim.AttachmentId);
                await update.ExecuteNonQueryAsync(cancellationToken);
            }
            await audit.RecordAsync(conn, tx, new AuditEvent("attachment.document_stored", "system",
                new Dictionary<string, string?>
                {
                    ["applicationId"] = claim.ApplicationId.ToString(),
                    ["attachmentId"] = claim.AttachmentId.ToString(),
                    ["documentId"] = documentId,
                    ["documentFileId"] = fileId,
                    ["sha256"] = claim.Sha256,
                }), cancellationToken);
            return 0;
        }, cancellationToken);
    }

    private Task<bool> PersistRemoteIdAsync(Claim claim, string documentId,
        CancellationToken cancellationToken) =>
        ApplicationScope.RunAsDocumentWorkerAsync(ConnectionString(), async (conn, tx) =>
        {
            await using var op = new NpgsqlCommand(
                """
                UPDATE records.attachment_document_operations
                SET document_id = $2, updated_at = now()
                WHERE application_id = $1 AND attachment_id = $3
                  AND state = 'InFlight' AND claim_seq = $4
                """, conn, tx);
            op.Parameters.AddWithValue(claim.ApplicationId);
            op.Parameters.AddWithValue(documentId);
            op.Parameters.AddWithValue(claim.AttachmentId);
            op.Parameters.AddWithValue(claim.ClaimSeq);
            return await op.ExecuteNonQueryAsync(cancellationToken) == 1;
        }, cancellationToken);

    private Task<bool> MarkUploadForwardedAsync(Claim claim, CancellationToken cancellationToken) =>
        ApplicationScope.RunAsDocumentWorkerAsync(ConnectionString(), async (conn, tx) =>
        {
            await using var op = new NpgsqlCommand(
                """
                UPDATE records.attachment_document_operations
                SET upload_forwarded = true, updated_at = now()
                WHERE application_id = $1 AND attachment_id = $2
                  AND state = 'InFlight' AND claim_seq = $3
                """, conn, tx);
            op.Parameters.AddWithValue(claim.ApplicationId);
            op.Parameters.AddWithValue(claim.AttachmentId);
            op.Parameters.AddWithValue(claim.ClaimSeq);
            return await op.ExecuteNonQueryAsync(cancellationToken) == 1;
        }, cancellationToken);

    private Task ResetUploadForwardedAsync(Claim claim, CancellationToken cancellationToken) =>
        ApplicationScope.RunAsDocumentWorkerAsync(ConnectionString(), async (conn, tx) =>
        {
            await using var op = new NpgsqlCommand(
                """
                UPDATE records.attachment_document_operations
                SET upload_forwarded = false, updated_at = now()
                WHERE application_id = $1 AND attachment_id = $2
                  AND state = 'InFlight' AND claim_seq = $3
                """, conn, tx);
            op.Parameters.AddWithValue(claim.ApplicationId);
            op.Parameters.AddWithValue(claim.AttachmentId);
            op.Parameters.AddWithValue(claim.ClaimSeq);
            await op.ExecuteNonQueryAsync(cancellationToken);
            return 0;
        }, cancellationToken);


    private async Task RetryAsync(Claim claim, string errorCode, string message,
        CancellationToken cancellationToken)
    {
        if (claim.Attempts >= MaxPushAttempts)
        {
            await FailAsync(claim, errorCode, permanent: true, cancellationToken);
            return;
        }
        var backoffSeconds = Math.Min(60, 1 << Math.Min(claim.Attempts, 6));
        await ApplicationScope.RunAsDocumentWorkerAsync(ConnectionString(), async (conn, tx) =>
        {
            await using var update = new NpgsqlCommand(
                """
                UPDATE records.attachment_document_operations
                SET state = 'Reconciling', next_attempt_at = now() + make_interval(secs => $2),
                    last_error = $3, updated_at = now()
                WHERE application_id = $1 AND attachment_id = $4
                  AND state = 'InFlight' AND claim_seq = $5
                """, conn, tx);
            update.Parameters.AddWithValue(claim.ApplicationId);
            update.Parameters.AddWithValue(backoffSeconds);
            update.Parameters.AddWithValue(Truncate(message, 500));
            update.Parameters.AddWithValue(claim.AttachmentId);
            update.Parameters.AddWithValue(claim.ClaimSeq);
            await update.ExecuteNonQueryAsync(cancellationToken);
            return 0;
        }, cancellationToken);
    }

    private async Task FailAsync(Claim claim, string errorCode, bool permanent,
        CancellationToken cancellationToken)
    {
        var applied = await ApplicationScope.RunAsDocumentWorkerAsync(ConnectionString(), async (conn, tx) =>
        {
            int fenced;
            await using (var op = new NpgsqlCommand(
                """
                UPDATE records.attachment_document_operations
                SET state = 'Failed', last_error = $2, updated_at = now()
                WHERE application_id = $1 AND attachment_id = $3
                  AND state = 'InFlight' AND claim_seq = $4
                """, conn, tx))
            {
                op.Parameters.AddWithValue(claim.ApplicationId);
                op.Parameters.AddWithValue(errorCode);
                op.Parameters.AddWithValue(claim.AttachmentId);
                op.Parameters.AddWithValue(claim.ClaimSeq);
                fenced = await op.ExecuteNonQueryAsync(cancellationToken);
            }
            if (fenced == 0) return false;
            await using (var attachment = new NpgsqlCommand(
                """
                UPDATE records.attachments SET document_state = 'Failed'
                WHERE application_id = $1 AND id = $2 AND document_id IS NULL
                """, conn, tx))
            {
                attachment.Parameters.AddWithValue(claim.ApplicationId);
                attachment.Parameters.AddWithValue(claim.AttachmentId);
                await attachment.ExecuteNonQueryAsync(cancellationToken);
            }
            await audit.RecordAsync(conn, tx, new AuditEvent("attachment.document_failed", "system",
                new Dictionary<string, string?>
                {
                    ["applicationId"] = claim.ApplicationId.ToString(),
                    ["attachmentId"] = claim.AttachmentId.ToString(),
                    ["errorCode"] = errorCode,
                    ["attempts"] = claim.Attempts.ToString(),
                }), cancellationToken);
            return true;
        }, cancellationToken);
        if (!applied) return;
        await OpenIncidentAsync(claim.ApplicationId, $"attachment:{claim.AttachmentId}", claim.Attempts,
            "failed", errorCode, cancellationToken);
    }

    private async Task<bool> OpenIncidentAsync(Guid applicationId, string sourceKey, int attempt,
        string outcome, string errorCode, CancellationToken cancellationToken)
    {
        try
        {
            if (incidents is not null)
                await incidents.OpenAsync(applicationId, sourceKey, attempt, outcome, errorCode,
                    cancellationToken);
            return true;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // The caller persists a pending marker and retries the Incident later.
            return false;
        }
    }

    public async Task<int> BackfillAsync(int limit, CancellationToken cancellationToken = default)
    {
        if (!documents.Archives || limit < 1) return 0;
        return await ApplicationScope.RunAsDocumentWorkerAsync(ConnectionString(), async (conn, tx) =>
        {
            await using var insert = new NpgsqlCommand(
                """
                WITH candidates AS (
                    SELECT a.id, a.application_id
                    FROM records.attachments a
                    LEFT JOIN records.attachment_document_operations o ON o.attachment_id = a.id
                    WHERE a.scan_state = 'Clean' AND a.document_id IS NULL
                      AND o.attachment_id IS NULL
                    ORDER BY a.uploaded_at, a.id
                    LIMIT $1
                ), inserted AS (
                    INSERT INTO records.attachment_document_operations (attachment_id, application_id, correlation_id)
                    SELECT id, application_id, gen_random_uuid() FROM candidates
                    ON CONFLICT (attachment_id) DO NOTHING
                    RETURNING attachment_id
                )
                UPDATE records.attachments a SET document_state = 'Pending'
                WHERE a.id IN (SELECT attachment_id FROM inserted)
                """, conn, tx);
            insert.Parameters.AddWithValue(limit);
            return await insert.ExecuteNonQueryAsync(cancellationToken);
        }, cancellationToken);
    }

    public async Task<bool> CheckRetentionAsync(CancellationToken cancellationToken = default)
    {
        if (!documents.Archives) return false;
        var drifted = await documents.RetentionDriftAsync(cancellationToken);
        foreach (var (applicationId, documentTypeId, missing) in drifted)
        {
            await ApplicationScope.RunAsDocumentWorkerAsync(ConnectionString(), async (conn, tx) =>
            {
                await audit.RecordAsync(conn, tx, new AuditEvent("attachment.document_retention_drift", "system",
                    new Dictionary<string, string?>
                    {
                        ["applicationId"] = applicationId.ToString(),
                        ["documentTypeId"] = documentTypeId,
                        ["missing"] = missing.ToString(),
                    }), cancellationToken);
                return 0;
            }, cancellationToken);
            await OpenIncidentAsync(applicationId, $"document_retention:{applicationId}", 1, "failed",
                "retention_drift", cancellationToken);
        }
        return drifted.Count > 0;
    }

    public async Task<int> CheckSearchReadinessAsync(int limit, CancellationToken cancellationToken = default)
    {
        if (!documents.Archives || limit < 1) return 0;
        var candidates = await ApplicationScope.RunAsDocumentWorkerAsync(ConnectionString(), async (conn, tx) =>
        {
            await using var select = new NpgsqlCommand(
                """
                SELECT application_id, id, document_id, document_search_checks
                FROM records.attachments
                WHERE document_state = 'Stored' AND document_search_state = 'Pending'
                  AND document_id IS NOT NULL
                  AND document_stored_at < now() - interval '5 seconds'
                ORDER BY document_stored_at, id
                LIMIT $1
                """, conn, tx);
            select.Parameters.AddWithValue(limit);
            var rows = new List<(Guid ApplicationId, Guid AttachmentId, string DocumentId, int Checks)>();
            await using var reader = await select.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                rows.Add((reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2), reader.GetInt32(3)));
            return rows;
        }, cancellationToken);
        var checkedCount = 0;
        foreach (var (applicationId, attachmentId, documentId, checks) in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var token = SearchToken(await documents.TextAsync(documentId, cancellationToken));
                if (token is not null)
                {
                    var hits = await documents.SearchAsync(applicationId, token, 100, cancellationToken);
                    if (hits.Contains(documentId))
                    {
                        await UpdateSearchStateAsync(applicationId, attachmentId, "Ready", checks,
                            checks + 1, cancellationToken);
                        checkedCount++;
                        continue;
                    }
                }
            }
            catch (DocumentStoreUnavailableException)
            {
                continue;
            }
            var nextChecks = checks + 1;
            var missed = nextChecks >= MaxSearchChecks;
            if (missed)
            {
                // The Missed transition, its audit row and the pending Incident marker commit
                // together: an audit outage rolls it back so the next poll retries the miss.
                var committed = await ApplicationScope.RunAsDocumentWorkerAsync(ConnectionString(), async (conn, tx) =>
                {
                    int updated;
                    await using (var update = new NpgsqlCommand(
                        """
                        UPDATE records.attachments
                        SET document_search_state = 'Missed', document_search_checks = $3,
                            document_search_checked_at = now(), document_search_incident_pending = true
                        WHERE application_id = $1 AND id = $2
                          AND document_search_state = 'Pending' AND document_search_checks = $4
                        """, conn, tx))
                    {
                        update.Parameters.AddWithValue(applicationId);
                        update.Parameters.AddWithValue(attachmentId);
                        update.Parameters.AddWithValue(nextChecks);
                        update.Parameters.AddWithValue(checks);
                        updated = await update.ExecuteNonQueryAsync(cancellationToken);
                    }
                    if (updated == 0) return false;
                    await audit.RecordAsync(conn, tx, new AuditEvent("attachment.document_search_missed", "system",
                        new Dictionary<string, string?>
                        {
                            ["applicationId"] = applicationId.ToString(),
                            ["attachmentId"] = attachmentId.ToString(),
                            ["documentId"] = documentId,
                        }), cancellationToken);
                    return true;
                }, cancellationToken);
                if (committed)
                    await DeliverSearchIncidentAsync(applicationId, attachmentId, nextChecks, cancellationToken);
            }
            else
            {
                await UpdateSearchStateAsync(applicationId, attachmentId, "Pending", checks,
                    nextChecks, cancellationToken);
            }
            checkedCount++;
        }
        // Retry any previously committed Missed transition whose Incident delivery failed.
        var pending = await ApplicationScope.RunAsDocumentWorkerAsync(ConnectionString(), async (conn, tx) =>
        {
            await using var select = new NpgsqlCommand(
                """
                SELECT application_id, id, document_search_checks
                FROM records.attachments
                WHERE document_search_state = 'Missed' AND document_search_incident_pending = true
                ORDER BY document_search_checked_at, id
                LIMIT $1
                """, conn, tx);
            select.Parameters.AddWithValue(limit);
            var rows = new List<(Guid ApplicationId, Guid AttachmentId, int Checks)>();
            await using var reader = await select.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                rows.Add((reader.GetGuid(0), reader.GetGuid(1), reader.GetInt32(2)));
            return rows;
        }, cancellationToken);
        foreach (var (applicationId, attachmentId, checks) in pending)
            await DeliverSearchIncidentAsync(applicationId, attachmentId, checks, cancellationToken);
        return checkedCount;
    }

    private async Task DeliverSearchIncidentAsync(Guid applicationId, Guid attachmentId, int checks,
        CancellationToken cancellationToken)
    {
        if (!await OpenIncidentAsync(applicationId, $"attachment_search:{attachmentId}", checks,
                "failed", "search_index_miss", cancellationToken))
            return;
        await ApplicationScope.RunAsDocumentWorkerAsync(ConnectionString(), async (conn, tx) =>
        {
            await using var update = new NpgsqlCommand(
                """
                UPDATE records.attachments SET document_search_incident_pending = false
                WHERE application_id = $1 AND id = $2
                """, conn, tx);
            update.Parameters.AddWithValue(applicationId);
            update.Parameters.AddWithValue(attachmentId);
            await update.ExecuteNonQueryAsync(cancellationToken);
            return 0;
        }, cancellationToken);
    }

    public async Task<int> CheckIntegrityAsync(int limit, CancellationToken cancellationToken = default)
    {
        if (!documents.Archives || limit < 1) return 0;
        var candidates = await ApplicationScope.RunAsDocumentWorkerAsync(ConnectionString(), async (conn, tx) =>
        {
            await using var select = new NpgsqlCommand(
                """
                SELECT application_id, id, sha256, document_id, document_file_id
                FROM records.attachments
                WHERE document_state = 'Stored' AND document_id IS NOT NULL
                  AND document_file_id IS NOT NULL
                  AND document_integrity_state <> 'Drift'
                ORDER BY document_integrity_checked_at NULLS FIRST, id
                LIMIT $1
                """, conn, tx);
            select.Parameters.AddWithValue(limit);
            var rows = new List<(Guid ApplicationId, Guid AttachmentId, string Sha256, string DocumentId, string FileId)>();
            await using var reader = await select.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                rows.Add((reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2),
                    reader.GetString(3), reader.GetString(4)));
            return rows;
        }, cancellationToken);
        var checkedCount = 0;
        foreach (var (applicationId, attachmentId, sha256, documentId, fileId) in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var bytes = await documents.OpenFileAsync(documentId, fileId, MaxDownloadBytes, cancellationToken);
                var actual = Convert.ToHexStringLower(SHA256.HashData(bytes));
                if (!string.Equals(actual, sha256, StringComparison.Ordinal))
                {
                    await ReportIntegrityDriftAsync(applicationId, attachmentId, sha256, documentId, fileId,
                        cancellationToken);
                    checkedCount++;
                    continue;
                }
                await MarkIntegrityCheckedAsync(applicationId, attachmentId, "Ok", cancellationToken);
                checkedCount++;
            }
            catch (DocumentFileMissingException)
            {
                // A 404 for the pinned id/file is persistence drift, not an outage.
                await ReportIntegrityDriftAsync(applicationId, attachmentId, sha256, documentId, fileId,
                    cancellationToken);
                checkedCount++;
            }
            catch (DocumentStoreUnavailableException)
            {
                // Not a drift: leave checked_at unchanged so the next tick retries.
            }
        }
        var pending = await ApplicationScope.RunAsDocumentWorkerAsync(ConnectionString(), async (conn, tx) =>
        {
            await using var select = new NpgsqlCommand(
                """
                SELECT application_id, id
                FROM records.attachments
                WHERE document_integrity_state = 'Drift' AND document_integrity_incident_pending = true
                ORDER BY document_integrity_checked_at, id
                LIMIT $1
                """, conn, tx);
            select.Parameters.AddWithValue(limit);
            var rows = new List<(Guid ApplicationId, Guid AttachmentId)>();
            await using var reader = await select.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                rows.Add((reader.GetGuid(0), reader.GetGuid(1)));
            return rows;
        }, cancellationToken);
        foreach (var (applicationId, attachmentId) in pending)
            await DeliverIntegrityIncidentAsync(applicationId, attachmentId, cancellationToken);
        return checkedCount;
    }

    public async Task ReportIntegrityDriftAsync(Guid applicationId, Guid attachmentId, string sha256,
        string documentId, string fileId, CancellationToken cancellationToken = default)
    {
        await ApplicationScope.RunAsDocumentWorkerAsync(ConnectionString(), async (conn, tx) =>
        {
            await using (var update = new NpgsqlCommand(
                """
                UPDATE records.attachments
                SET document_integrity_state = 'Drift', document_integrity_checked_at = now(),
                    document_integrity_incident_pending = true
                WHERE application_id = $1 AND id = $2
                """, conn, tx))
            {
                update.Parameters.AddWithValue(applicationId);
                update.Parameters.AddWithValue(attachmentId);
                await update.ExecuteNonQueryAsync(cancellationToken);
            }
            await audit.RecordAsync(conn, tx, new AuditEvent("attachment.document_integrity_drift", "system",
                new Dictionary<string, string?>
                {
                    ["applicationId"] = applicationId.ToString(),
                    ["attachmentId"] = attachmentId.ToString(),
                    ["documentId"] = documentId,
                    ["documentFileId"] = fileId,
                    ["sha256"] = sha256,
                }), cancellationToken);
            return 0;
        }, cancellationToken);
        await DeliverIntegrityIncidentAsync(applicationId, attachmentId, cancellationToken);
    }

    private async Task DeliverIntegrityIncidentAsync(Guid applicationId, Guid attachmentId,
        CancellationToken cancellationToken)
    {
        if (!await OpenIncidentAsync(applicationId, $"attachment:{attachmentId}:integrity", 1,
                "failed", "integrity_drift", cancellationToken))
            return;
        await ApplicationScope.RunAsDocumentWorkerAsync(ConnectionString(), async (conn, tx) =>
        {
            await using var update = new NpgsqlCommand(
                """
                UPDATE records.attachments SET document_integrity_incident_pending = false
                WHERE application_id = $1 AND id = $2
                """, conn, tx);
            update.Parameters.AddWithValue(applicationId);
            update.Parameters.AddWithValue(attachmentId);
            await update.ExecuteNonQueryAsync(cancellationToken);
            return 0;
        }, cancellationToken);
    }

    private Task MarkIntegrityCheckedAsync(Guid applicationId, Guid attachmentId, string state,
        CancellationToken cancellationToken) =>
        ApplicationScope.RunAsDocumentWorkerAsync(ConnectionString(), async (conn, tx) =>
        {
            await using var update = new NpgsqlCommand(
                """
                UPDATE records.attachments
                SET document_integrity_state = $3, document_integrity_checked_at = now()
                WHERE application_id = $1 AND id = $2
                """, conn, tx);
            update.Parameters.AddWithValue(applicationId);
            update.Parameters.AddWithValue(attachmentId);
            update.Parameters.AddWithValue(state);
            await update.ExecuteNonQueryAsync(cancellationToken);
            return 0;
        }, cancellationToken);

    private async Task UpdateSearchStateAsync(Guid applicationId, Guid attachmentId, string state,
        int expectedChecks, int checks, CancellationToken cancellationToken)
    {
        await ApplicationScope.RunAsDocumentWorkerAsync(ConnectionString(), async (conn, tx) =>
        {
            await using var update = new NpgsqlCommand(
                """
                UPDATE records.attachments
                SET document_search_state = $3, document_search_checks = $4, document_search_checked_at = now()
                WHERE application_id = $1 AND id = $2
                  AND document_search_state = 'Pending' AND document_search_checks = $5
                """, conn, tx);
            update.Parameters.AddWithValue(applicationId);
            update.Parameters.AddWithValue(attachmentId);
            update.Parameters.AddWithValue(state);
            update.Parameters.AddWithValue(checks);
            update.Parameters.AddWithValue(expectedChecks);
            await update.ExecuteNonQueryAsync(cancellationToken);
            return 0;
        }, cancellationToken);
    }

    private static async Task CopyBoundedAsync(Stream source, Stream target, int maxBytes,
        CancellationToken cancellationToken)
    {
        var chunk = new byte[64 * 1024];
        int read;
        while ((read = await source.ReadAsync(chunk, cancellationToken)) > 0)
        {
            if (target.Length + read > maxBytes)
                throw new DocumentStoreUnavailableException("Attachment content exceeded the size limit.");
            target.Write(chunk, 0, read);
        }
    }

    private static string? SearchToken(string ocr)
    {
        string? best = null;
        var current = new System.Text.StringBuilder();
        foreach (var character in ocr + " ")
        {
            if (char.IsLetterOrDigit(character))
            {
                current.Append(character);
                continue;
            }
            if (current.Length >= 4 && (best is null || current.Length > best.Length))
                best = current.ToString();
            current.Clear();
        }
        return best;
    }

    private static string Truncate(string value, int max) =>
        value.Length <= max ? value : value[..max];
}
