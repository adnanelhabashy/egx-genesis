using System.Collections.Concurrent;
using System.Security.Cryptography;
using EgxGenesis.Modules.Audit;
using EgxGenesis.Persistence;
using Npgsql;

namespace EgxGenesis.Modules.Records;

/// <summary>The Mayan-backed operations (ADR-0059): the clean-only push worker, the backfill
/// enqueue, retention/search readiness checks, and the authorized reads. Every read is
/// called only after the caller's Attachment row was authorized by <see cref="AttachmentsModule"/>;
/// Mayan ids come from that row, never from the request.</summary>
public interface IMayanAttachments
{
    bool Enabled { get; }

    /// <summary>One claimed push operation: reconcile by correlation, upload if absent,
    /// verify SHA-256, and only then link the Attachment to the Mayan document.</summary>
    Task<bool> PushNextAsync(CancellationToken cancellationToken = default);

    /// <summary>Enqueue the same push operation for pre-existing Clean rows (no deletion).</summary>
    Task<int> BackfillAsync(int limit, CancellationToken cancellationToken = default);

    /// <summary>Checks every Genesis-owned document type still has all four retention
    /// fields null; a drift opens an Incident and is audited.</summary>
    Task<bool> CheckRetentionAsync(CancellationToken cancellationToken = default);

    /// <summary>Checks that stored documents with OCR text are found by full-text search;
    /// a bounded miss is recorded as an Incident (no Mayan source fork).</summary>
    Task<int> CheckSearchReadinessAsync(int limit, CancellationToken cancellationToken = default);

    /// <summary>Bounded check that Stored rows still hash to the recorded SHA-256 in Mayan;
    /// a mismatch opens an Incident and is audited (never silently served).</summary>
    Task<int> CheckIntegrityAsync(int limit, CancellationToken cancellationToken = default);

    /// <summary>Record a stored-file integrity drift for one Attachment (audit + Incident).</summary>
    Task ReportIntegrityDriftAsync(Guid applicationId, Guid attachmentId, string sha256,
        long documentId, long fileId, CancellationToken cancellationToken = default);

    Task<byte[]?> OpenFileAsync(long documentId, long fileId, int maxBytes,
        CancellationToken cancellationToken = default);
    /// <summary>The Mayan document only when its active file is still the stored file id;
    /// null means the remote active version moved away from the recorded file (T15).</summary>
    Task<MayanDocumentInfo?> PinnedDocumentAsync(long documentId, long fileId,
        CancellationToken cancellationToken = default);
    Task<MayanPreviewResult> PreviewAsync(long documentId, CancellationToken cancellationToken = default);
    Task<byte[]?> PagePreviewAsync(long documentId, int pageNumber, int maxBytes,
        CancellationToken cancellationToken = default);
    Task<byte[]?> PagePreviewAsync(long documentId, long versionId, int pageNumber, int maxBytes,
        CancellationToken cancellationToken = default);
    Task<IReadOnlyList<MayanVersionInfo>> VersionsAsync(long documentId,
        CancellationToken cancellationToken = default);
    Task<string> OcrTextAsync(long documentId, CancellationToken cancellationToken = default);
    Task<MayanDocumentDetails> DetailsAsync(long documentId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<MayanSearchHit>> SearchAsync(Guid applicationId, string query, int take,
        CancellationToken cancellationToken = default);
}

/// <summary>Where the Records module reports an exhausted Mayan push, retention drift or
/// search-index miss as an Incident (implemented by Integrations to avoid a cycle).</summary>
public interface IMayanIncidentSink
{
    Task OpenAsync(Guid applicationId, string sourceKey, int attempt, string outcome,
        string errorCode, CancellationToken cancellationToken = default);
}

internal sealed class MayanAttachments : IMayanAttachments
{
    public const int MaxPushAttempts = 8;
    private const int MaxDownloadBytes = 16 * 1024 * 1024;
    private const int MaxSearchChecks = 8;
    public const int MaxSearchCandidates = 10000;

    private static readonly (string Name, string Label)[] CorrelationMetadata =
    [
        ("genesis_attachment_id", "Genesis Attachment id"),
        ("genesis_application_id", "Genesis Application id"),
        ("genesis_record_id", "Genesis Record id"),
        ("genesis_field", "Genesis field"),
    ];

    private readonly Func<string> connectionString;
    private readonly IMayanClient client;
    private readonly IAttachmentStore store;
    private readonly IAudit audit;
    private readonly IMayanIncidentSink? incidents;
    private readonly MayanOptions options;
    private readonly SemaphoreSlim metadataGate = new(1, 1);
    private readonly ConcurrentDictionary<string, long> metadataTypes = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<long, bool> attachedTypes = new();
    private string? resolved;

    public MayanAttachments(Func<string> connectionString, IMayanClient client, IAttachmentStore store,
        IAudit audit, IMayanIncidentSink? incidents, MayanOptions options)
    {
        this.connectionString = connectionString;
        this.client = client;
        this.store = store;
        this.audit = audit;
        this.incidents = incidents;
        this.options = options;
    }

    private string ConnectionString() => resolved ??= connectionString();

    public bool Enabled => options.Enabled;

    private sealed record Claim(
        Guid AttachmentId, Guid ApplicationId, Guid CorrelationId, int Attempts,
        string Sha256, string FileName, string StoredContentType, string StorageKey,
        Guid? RecordId, string Field, long? RemoteDocumentId, long ClaimSeq, bool UploadForwarded);

    private async Task<Claim?> ClaimAsync(CancellationToken cancellationToken) =>
        await ApplicationScope.RunAsMayanWorkerAsync(ConnectionString(), async (conn, tx) =>
        {
            await using var cmd = new NpgsqlCommand(
                """
                WITH candidate AS (
                    SELECT o.attachment_id
                    FROM records.attachment_mayan_operations o
                    WHERE (o.state IN ('Pending', 'Reconciling') AND o.next_attempt_at <= now())
                       OR (o.state = 'InFlight' AND o.claimed_at < now() - interval '5 minutes')
                    ORDER BY o.next_attempt_at, o.attachment_id
                    LIMIT 1
                    FOR UPDATE SKIP LOCKED
                )
                UPDATE records.attachment_mayan_operations o
                SET state = 'InFlight', claimed_at = now(), attempts = o.attempts + 1,
                    claim_seq = o.claim_seq + 1, updated_at = now()
                FROM candidate c
                JOIN records.attachments a ON a.id = c.attachment_id
                WHERE o.attachment_id = c.attachment_id
                RETURNING o.attachment_id, o.application_id, o.correlation_id, o.attempts,
                          a.sha256, a.file_name, a.stored_content_type, a.storage_key,
                          a.record_id, a.field, o.mayan_document_id, o.claim_seq, o.upload_forwarded
                """, conn, tx);
            try
            {
                await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
                if (!await reader.ReadAsync(cancellationToken)) return null;
                return new Claim(
                    reader.GetGuid(0), reader.GetGuid(1), reader.GetGuid(2), reader.GetInt32(3),
                    reader.GetString(4), reader.GetString(5), reader.GetString(6), reader.GetString(7),
                    reader.IsDBNull(8) ? null : reader.GetGuid(8), reader.GetString(9),
                    reader.IsDBNull(10) ? null : reader.GetInt64(10), reader.GetInt64(11),
                    reader.GetBoolean(12));
            }
            catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.UndefinedTable)
            {
                // A host running without the Mayan migration yet simply has nothing to push.
                return null;
            }
        }, cancellationToken);

    public async Task<bool> PushNextAsync(CancellationToken cancellationToken = default)
    {
        if (!options.Enabled) return false;
        var claim = await ClaimAsync(cancellationToken);
        if (claim is null) return false;
        try
        {
            var label = $"genesis-{claim.AttachmentId:N}";
            // Reconcile before any create: a persisted remote id or an exact label match proves
            // the upload exists; an ambiguous prior upload is NEVER sent a second time.
            MayanDocumentInfo? existing = claim.RemoteDocumentId is { } knownId
                ? await client.GetDocumentAsync(knownId, cancellationToken)
                : null;
            existing ??= await client.FindByLabelAsync(label, cancellationToken);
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
                    throw new MayanUnavailableException("Clean object could not be read.", exception);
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

            var documentTypeId = await EnsureDocumentTypeAsync(claim.ApplicationId, cancellationToken);
            long documentId;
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
                    documentId = await client.UploadAsync(documentTypeId, label, options.OcrLanguage,
                        claim.FileName, claim.StoredContentType, verifiedBytes!, cancellationToken);
                }
                catch (MayanNotSentException exception)
                {
                    // Definitely not created remotely: allow a later attempt to upload.
                    await ResetUploadForwardedAsync(claim, cancellationToken);
                    await RetryAsync(claim, "mayan_unavailable", exception.Message, cancellationToken);
                    return true;
                }
                await PersistRemoteIdAsync(claim, documentId, cancellationToken);
            }

            await SetCorrelationMetadataAsync(documentTypeId, documentId, claim, cancellationToken);
            var document = await WaitForFileAsync(documentId, cancellationToken);
            var fileId = document.FileId!.Value;
            var bytes = await client.DownloadFileAsync(documentId, fileId, MaxDownloadBytes, cancellationToken);
            var actual = Convert.ToHexStringLower(SHA256.HashData(bytes));
            if (!string.Equals(actual, claim.Sha256, StringComparison.Ordinal))
            {
                await FailAsync(claim, "hash_mismatch", permanent: true, cancellationToken);
                return true;
            }
            await CompleteStoredAsync(claim, documentId, fileId, cancellationToken);
        }
        catch (MayanUnavailableException exception)
        {
            await RetryAsync(claim, "mayan_unavailable", exception.Message, cancellationToken);
        }
        catch (RetentionDriftException exception)
        {
            await ApplicationScope.RunAsMayanWorkerAsync(ConnectionString(), async (conn, tx) =>
            {
                await audit.RecordAsync(conn, tx, new AuditEvent("attachment.mayan_retention_drift", "system",
                    new Dictionary<string, string?>
                    {
                        ["applicationId"] = exception.ApplicationId.ToString(),
                        ["documentTypeId"] = exception.DocumentTypeId.ToString(),
                    }), cancellationToken);
                return 0;
            }, cancellationToken);
            await FailAsync(claim, "retention_drift", permanent: true, cancellationToken);
        }
        return true;
    }

    private Task<long?> DocumentTypeIdAsync(Guid applicationId, CancellationToken cancellationToken) =>
        ApplicationScope.RunAsMayanWorkerAsync(ConnectionString(), async (conn, tx) =>
        {
            await using var select = new NpgsqlCommand(
                "SELECT document_type_id FROM records.mayan_document_types WHERE application_id = $1",
                conn, tx);
            select.Parameters.AddWithValue(applicationId);
            var value = await select.ExecuteScalarAsync(cancellationToken);
            return value is long id ? id : (long?)null;
        }, cancellationToken);

    private async Task<long> EnsureDocumentTypeAsync(Guid applicationId, CancellationToken cancellationToken) =>
        await MayanDocumentTypeResolver.EnsureAsync(ConnectionString(), client, applicationId, cancellationToken);

    private async Task SetCorrelationMetadataAsync(long documentTypeId, long documentId, Claim claim,
        CancellationToken cancellationToken)
    {
        if (!attachedTypes.ContainsKey(documentTypeId))
        {
            await metadataGate.WaitAsync(cancellationToken);
            try
            {
                if (!attachedTypes.ContainsKey(documentTypeId))
                {
                    foreach (var (name, label) in CorrelationMetadata)
                    {
                        if (!metadataTypes.TryGetValue(name, out var typeId))
                        {
                            typeId = await client.EnsureMetadataTypeAsync(name, label, cancellationToken);
                            metadataTypes[name] = typeId;
                        }
                        await client.EnsureMetadataTypeAttachedAsync(documentTypeId, typeId, cancellationToken);
                    }
                    attachedTypes[documentTypeId] = true;
                }
            }
            finally
            {
                metadataGate.Release();
            }
        }
        foreach (var (name, value) in new[]
                 {
                     ("genesis_attachment_id", claim.AttachmentId.ToString()),
                     ("genesis_application_id", claim.ApplicationId.ToString()),
                     ("genesis_record_id", claim.RecordId?.ToString()),
                     ("genesis_field", claim.Field),
                 })
        {
            if (string.IsNullOrEmpty(value)) continue;
            if (!metadataTypes.TryGetValue(name, out var typeId)) continue;
            try
            {
                await client.SetMetadataAsync(documentId, typeId, value, cancellationToken);
            }
            catch (MayanUnavailableException exception)
            {
                // Metadata is correlation aid, not the authority; the label is set at upload.
                // A transient metadata failure must not duplicate the document, so defer.
                throw new MayanUnavailableException("Mayan metadata was not stored.", exception);
            }
        }
    }

    private async Task<MayanDocumentInfo> WaitForFileAsync(long documentId,
        CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 30; attempt++)
        {
            var info = await client.GetDocumentAsync(documentId, cancellationToken);
            if (info is { FileId: not null }) return info;
            await Task.Delay(500, cancellationToken);
        }
        throw new MayanUnavailableException("Mayan did not produce the document file in time.");
    }

    private async Task CompleteStoredAsync(Claim claim, long documentId, long fileId,
        CancellationToken cancellationToken)
    {
        await ApplicationScope.RunAsMayanWorkerAsync(ConnectionString(), async (conn, tx) =>
        {
            int fenced;
            await using (var op = new NpgsqlCommand(
                """
                UPDATE records.attachment_mayan_operations
                SET state = 'Stored', mayan_document_id = $2, last_error = NULL, updated_at = now()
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
                SET mayan_state = 'Stored', mayan_document_id = $2, mayan_file_id = $3,
                    mayan_stored_at = now(), legacy_clean = false, mayan_search_state = 'Pending',
                    mayan_search_checks = 0, mayan_integrity_state = 'Unknown'
                WHERE application_id = $1 AND id = $4
                """, conn, tx))
            {
                update.Parameters.AddWithValue(claim.ApplicationId);
                update.Parameters.AddWithValue(documentId);
                update.Parameters.AddWithValue(fileId);
                update.Parameters.AddWithValue(claim.AttachmentId);
                await update.ExecuteNonQueryAsync(cancellationToken);
            }
            await audit.RecordAsync(conn, tx, new AuditEvent("attachment.mayan_stored", "system",
                new Dictionary<string, string?>
                {
                    ["applicationId"] = claim.ApplicationId.ToString(),
                    ["attachmentId"] = claim.AttachmentId.ToString(),
                    ["mayanDocumentId"] = documentId.ToString(),
                    ["mayanFileId"] = fileId.ToString(),
                    ["sha256"] = claim.Sha256,
                }), cancellationToken);
            return 0;
        }, cancellationToken);
    }

    private Task<bool> PersistRemoteIdAsync(Claim claim, long documentId,
        CancellationToken cancellationToken) =>
        ApplicationScope.RunAsMayanWorkerAsync(ConnectionString(), async (conn, tx) =>
        {
            await using var op = new NpgsqlCommand(
                """
                UPDATE records.attachment_mayan_operations
                SET mayan_document_id = $2, updated_at = now()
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
        ApplicationScope.RunAsMayanWorkerAsync(ConnectionString(), async (conn, tx) =>
        {
            await using var op = new NpgsqlCommand(
                """
                UPDATE records.attachment_mayan_operations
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
        ApplicationScope.RunAsMayanWorkerAsync(ConnectionString(), async (conn, tx) =>
        {
            await using var op = new NpgsqlCommand(
                """
                UPDATE records.attachment_mayan_operations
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
        await ApplicationScope.RunAsMayanWorkerAsync(ConnectionString(), async (conn, tx) =>
        {
            await using var update = new NpgsqlCommand(
                """
                UPDATE records.attachment_mayan_operations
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
        var applied = await ApplicationScope.RunAsMayanWorkerAsync(ConnectionString(), async (conn, tx) =>
        {
            int fenced;
            await using (var op = new NpgsqlCommand(
                """
                UPDATE records.attachment_mayan_operations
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
                UPDATE records.attachments SET mayan_state = 'Failed'
                WHERE application_id = $1 AND id = $2 AND mayan_document_id IS NULL
                """, conn, tx))
            {
                attachment.Parameters.AddWithValue(claim.ApplicationId);
                attachment.Parameters.AddWithValue(claim.AttachmentId);
                await attachment.ExecuteNonQueryAsync(cancellationToken);
            }
            await audit.RecordAsync(conn, tx, new AuditEvent("attachment.mayan_failed", "system",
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
        if (!options.Enabled || limit < 1) return 0;
        return await ApplicationScope.RunAsMayanWorkerAsync(ConnectionString(), async (conn, tx) =>
        {
            await using var insert = new NpgsqlCommand(
                """
                WITH candidates AS (
                    SELECT a.id, a.application_id
                    FROM records.attachments a
                    LEFT JOIN records.attachment_mayan_operations o ON o.attachment_id = a.id
                    WHERE a.scan_state = 'Clean' AND a.mayan_document_id IS NULL
                      AND o.attachment_id IS NULL
                    ORDER BY a.uploaded_at, a.id
                    LIMIT $1
                ), inserted AS (
                    INSERT INTO records.attachment_mayan_operations (attachment_id, application_id, correlation_id)
                    SELECT id, application_id, gen_random_uuid() FROM candidates
                    ON CONFLICT (attachment_id) DO NOTHING
                    RETURNING attachment_id
                )
                UPDATE records.attachments a SET mayan_state = 'Pending'
                WHERE a.id IN (SELECT attachment_id FROM inserted)
                """, conn, tx);
            insert.Parameters.AddWithValue(limit);
            return await insert.ExecuteNonQueryAsync(cancellationToken);
        }, cancellationToken);
    }

    public async Task<bool> CheckRetentionAsync(CancellationToken cancellationToken = default)
    {
        if (!options.Enabled) return false;
        var types = await ApplicationScope.RunAsMayanWorkerAsync(ConnectionString(), async (conn, tx) =>
        {
            await using var select = new NpgsqlCommand(
                "SELECT application_id, document_type_id FROM records.mayan_document_types", conn, tx);
            var rows = new List<(Guid ApplicationId, long DocumentTypeId)>();
            await using var reader = await select.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                rows.Add((reader.GetGuid(0), reader.GetInt64(1)));
            return rows;
        }, cancellationToken);
        var drift = false;
        foreach (var (applicationId, documentTypeId) in types)
        {
            MayanDocumentType? type;
            try
            {
                type = await client.GetDocumentTypeAsync(documentTypeId, cancellationToken);
            }
            catch (MayanUnavailableException)
            {
                continue;
            }
            if (type is not null && type.RetentionIsNull) continue;
            drift = true;
            await ApplicationScope.RunAsMayanWorkerAsync(ConnectionString(), async (conn, tx) =>
            {
                await audit.RecordAsync(conn, tx, new AuditEvent("attachment.mayan_retention_drift", "system",
                    new Dictionary<string, string?>
                    {
                        ["applicationId"] = applicationId.ToString(),
                        ["documentTypeId"] = documentTypeId.ToString(),
                        ["missing"] = (type is null).ToString(),
                    }), cancellationToken);
                return 0;
            }, cancellationToken);
            await OpenIncidentAsync(applicationId, $"mayan_retention:{applicationId}", 1, "failed",
                "retention_drift", cancellationToken);
        }
        return drift;
    }

    public async Task<int> CheckSearchReadinessAsync(int limit, CancellationToken cancellationToken = default)
    {
        if (!options.Enabled || limit < 1) return 0;
        var candidates = await ApplicationScope.RunAsMayanWorkerAsync(ConnectionString(), async (conn, tx) =>
        {
            await using var select = new NpgsqlCommand(
                """
                SELECT application_id, id, mayan_document_id, mayan_search_checks
                FROM records.attachments
                WHERE mayan_state = 'Stored' AND mayan_search_state = 'Pending'
                  AND mayan_document_id IS NOT NULL
                  AND mayan_stored_at < now() - interval '5 seconds'
                ORDER BY mayan_stored_at, id
                LIMIT $1
                """, conn, tx);
            select.Parameters.AddWithValue(limit);
            var rows = new List<(Guid ApplicationId, Guid AttachmentId, long DocumentId, int Checks)>();
            await using var reader = await select.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                rows.Add((reader.GetGuid(0), reader.GetGuid(1), reader.GetInt64(2), reader.GetInt32(3)));
            return rows;
        }, cancellationToken);
        var checkedCount = 0;
        var documentTypeIds = new Dictionary<Guid, long?>();
        foreach (var (applicationId, attachmentId, documentId, checks) in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string ocr;
            try
            {
                if (!documentTypeIds.TryGetValue(applicationId, out var documentTypeId))
                    documentTypeIds[applicationId] = documentTypeId =
                        await DocumentTypeIdAsync(applicationId, cancellationToken);
                var document = await client.GetDocumentAsync(documentId, cancellationToken);
                if (document?.VersionId is not { } versionId) continue;
                ocr = await client.OcrTextAsync(documentId, versionId, cancellationToken);
                var token = SearchToken(ocr);
                if (token is not null && documentTypeId is { } documentType)
                {
                    var hits = await client.SearchAsync(token, 100, documentType, cancellationToken);
                    if (hits.Any(hit => hit.DocumentId == documentId))
                    {
                        await UpdateSearchStateAsync(applicationId, attachmentId, "Ready", checks,
                            checks + 1, cancellationToken);
                        checkedCount++;
                        continue;
                    }
                }
            }
            catch (MayanUnavailableException)
            {
                continue;
            }
            var nextChecks = checks + 1;
            var missed = nextChecks >= MaxSearchChecks;
            if (missed)
            {
                // The Missed transition, its audit row and the pending Incident marker commit
                // together: an audit outage rolls it back so the next poll retries the miss.
                var committed = await ApplicationScope.RunAsMayanWorkerAsync(ConnectionString(), async (conn, tx) =>
                {
                    int updated;
                    await using (var update = new NpgsqlCommand(
                        """
                        UPDATE records.attachments
                        SET mayan_search_state = 'Missed', mayan_search_checks = $3,
                            mayan_search_checked_at = now(), mayan_search_incident_pending = true
                        WHERE application_id = $1 AND id = $2
                          AND mayan_search_state = 'Pending' AND mayan_search_checks = $4
                        """, conn, tx))
                    {
                        update.Parameters.AddWithValue(applicationId);
                        update.Parameters.AddWithValue(attachmentId);
                        update.Parameters.AddWithValue(nextChecks);
                        update.Parameters.AddWithValue(checks);
                        updated = await update.ExecuteNonQueryAsync(cancellationToken);
                    }
                    if (updated == 0) return false;
                    await audit.RecordAsync(conn, tx, new AuditEvent("attachment.mayan_search_missed", "system",
                        new Dictionary<string, string?>
                        {
                            ["applicationId"] = applicationId.ToString(),
                            ["attachmentId"] = attachmentId.ToString(),
                            ["mayanDocumentId"] = documentId.ToString(),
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
        var pending = await ApplicationScope.RunAsMayanWorkerAsync(ConnectionString(), async (conn, tx) =>
        {
            await using var select = new NpgsqlCommand(
                """
                SELECT application_id, id, mayan_search_checks
                FROM records.attachments
                WHERE mayan_search_state = 'Missed' AND mayan_search_incident_pending = true
                ORDER BY mayan_search_checked_at, id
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
        await ApplicationScope.RunAsMayanWorkerAsync(ConnectionString(), async (conn, tx) =>
        {
            await using var update = new NpgsqlCommand(
                """
                UPDATE records.attachments SET mayan_search_incident_pending = false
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
        if (!options.Enabled || limit < 1) return 0;
        var candidates = await ApplicationScope.RunAsMayanWorkerAsync(ConnectionString(), async (conn, tx) =>
        {
            await using var select = new NpgsqlCommand(
                """
                SELECT application_id, id, sha256, mayan_document_id, mayan_file_id
                FROM records.attachments
                WHERE mayan_state = 'Stored' AND mayan_document_id IS NOT NULL
                  AND mayan_file_id IS NOT NULL
                  AND mayan_integrity_state <> 'Drift'
                ORDER BY mayan_integrity_checked_at NULLS FIRST, id
                LIMIT $1
                """, conn, tx);
            select.Parameters.AddWithValue(limit);
            var rows = new List<(Guid ApplicationId, Guid AttachmentId, string Sha256, long DocumentId, long FileId)>();
            await using var reader = await select.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                rows.Add((reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2),
                    reader.GetInt64(3), reader.GetInt64(4)));
            return rows;
        }, cancellationToken);
        var checkedCount = 0;
        foreach (var (applicationId, attachmentId, sha256, documentId, fileId) in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var bytes = await client.DownloadFileAsync(documentId, fileId, MaxDownloadBytes, cancellationToken);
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
            catch (MayanFileMissingException)
            {
                // A 404 for the pinned id/file is persistence drift, not an outage.
                await ReportIntegrityDriftAsync(applicationId, attachmentId, sha256, documentId, fileId,
                    cancellationToken);
                checkedCount++;
            }
            catch (MayanUnavailableException)
            {
                // Not a drift: leave checked_at unchanged so the next tick retries.
            }
        }
        var pending = await ApplicationScope.RunAsMayanWorkerAsync(ConnectionString(), async (conn, tx) =>
        {
            await using var select = new NpgsqlCommand(
                """
                SELECT application_id, id
                FROM records.attachments
                WHERE mayan_integrity_state = 'Drift' AND mayan_integrity_incident_pending = true
                ORDER BY mayan_integrity_checked_at, id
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
        long documentId, long fileId, CancellationToken cancellationToken = default)
    {
        await ApplicationScope.RunAsMayanWorkerAsync(ConnectionString(), async (conn, tx) =>
        {
            await using (var update = new NpgsqlCommand(
                """
                UPDATE records.attachments
                SET mayan_integrity_state = 'Drift', mayan_integrity_checked_at = now(),
                    mayan_integrity_incident_pending = true
                WHERE application_id = $1 AND id = $2
                """, conn, tx))
            {
                update.Parameters.AddWithValue(applicationId);
                update.Parameters.AddWithValue(attachmentId);
                await update.ExecuteNonQueryAsync(cancellationToken);
            }
            await audit.RecordAsync(conn, tx, new AuditEvent("attachment.mayan_integrity_drift", "system",
                new Dictionary<string, string?>
                {
                    ["applicationId"] = applicationId.ToString(),
                    ["attachmentId"] = attachmentId.ToString(),
                    ["mayanDocumentId"] = documentId.ToString(),
                    ["mayanFileId"] = fileId.ToString(),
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
        await ApplicationScope.RunAsMayanWorkerAsync(ConnectionString(), async (conn, tx) =>
        {
            await using var update = new NpgsqlCommand(
                """
                UPDATE records.attachments SET mayan_integrity_incident_pending = false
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
        ApplicationScope.RunAsMayanWorkerAsync(ConnectionString(), async (conn, tx) =>
        {
            await using var update = new NpgsqlCommand(
                """
                UPDATE records.attachments
                SET mayan_integrity_state = $3, mayan_integrity_checked_at = now()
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
        await ApplicationScope.RunAsMayanWorkerAsync(ConnectionString(), async (conn, tx) =>
        {
            await using var update = new NpgsqlCommand(
                """
                UPDATE records.attachments
                SET mayan_search_state = $3, mayan_search_checks = $4, mayan_search_checked_at = now()
                WHERE application_id = $1 AND id = $2
                  AND mayan_search_state = 'Pending' AND mayan_search_checks = $5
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
                throw new MayanUnavailableException("Attachment content exceeded the size limit.");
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

    // ---- Authorized reads (the Attachment row was authorized by AttachmentsModule) ----

    public async Task<byte[]?> OpenFileAsync(long documentId, long fileId, int maxBytes,
        CancellationToken cancellationToken = default) =>
        await client.DownloadFileAsync(documentId, fileId, maxBytes, cancellationToken);

    private async Task<long> VersionIdAsync(long documentId, CancellationToken cancellationToken)
    {
        var document = await client.GetDocumentAsync(documentId, cancellationToken)
            ?? throw new MayanUnavailableException("Mayan document not found.");
        return document.VersionId
            ?? throw new MayanUnavailableException("Mayan document has no active version yet.");
    }

    public async Task<MayanPreviewResult> PreviewAsync(long documentId,
        CancellationToken cancellationToken = default) =>
        await client.PreviewAsync(documentId, await VersionIdAsync(documentId, cancellationToken),
            cancellationToken);

    public async Task<MayanDocumentInfo?> PinnedDocumentAsync(long documentId, long fileId,
        CancellationToken cancellationToken = default)
    {
        var document = await client.GetDocumentAsync(documentId, cancellationToken);
        return document is not null && document.FileId == fileId ? document : null;
    }

    public async Task<byte[]?> PagePreviewAsync(long documentId, int pageNumber, int maxBytes,
        CancellationToken cancellationToken = default) =>
        await client.PagePreviewAsync(documentId, await VersionIdAsync(documentId, cancellationToken),
            pageNumber, maxBytes, cancellationToken);

    public Task<byte[]?> PagePreviewAsync(long documentId, long versionId, int pageNumber, int maxBytes,
        CancellationToken cancellationToken = default) =>
        client.PagePreviewAsync(documentId, versionId, pageNumber, maxBytes, cancellationToken);

    public async Task<IReadOnlyList<MayanVersionInfo>> VersionsAsync(long documentId,
        CancellationToken cancellationToken = default) =>
        await client.VersionsAsync(documentId, cancellationToken);

    public async Task<string> OcrTextAsync(long documentId, CancellationToken cancellationToken = default) =>
        await client.OcrTextAsync(documentId, await VersionIdAsync(documentId, cancellationToken),
            cancellationToken);

    public async Task<MayanDocumentDetails> DetailsAsync(long documentId,
        CancellationToken cancellationToken = default) =>
        await client.DetailsAsync(documentId, cancellationToken);

    public async Task<IReadOnlyList<MayanSearchHit>> SearchAsync(Guid applicationId, string query,
        int take, CancellationToken cancellationToken = default)
    {
        var documentTypeId = await DocumentTypeIdAsync(applicationId, cancellationToken);
        return documentTypeId is { } typeId
            ? await client.SearchAsync(query, take, typeId, cancellationToken)
            : [];
    }

    private static string Truncate(string value, int max) =>
        value.Length <= max ? value : value[..max];
}

internal sealed class RetentionDriftException(Guid applicationId, long documentTypeId)
    : Exception($"Mayan document type {documentTypeId} has non-null retention.")
{
    public Guid ApplicationId { get; } = applicationId;
    public long DocumentTypeId { get; } = documentTypeId;
}

/// <summary>The single per-Application Mayan document type resolver (ADR-0059, T24): reads the
/// stored type, verifies it still exists with null retention, and only creates one when no
/// stored type exists. Shared by the Attachment push worker and the signing pipeline so
/// signing never re-POSTs an existing type (which Mayan rejects with "label already exists").</summary>
internal static class MayanDocumentTypeResolver
{
    public static async Task<long> EnsureAsync(string connectionString, IMayanClient client,
        Guid applicationId, CancellationToken cancellationToken = default)
    {
        var existing = await ApplicationScope.RunAsMayanWorkerAsync(connectionString, async (conn, tx) =>
        {
            await using var select = new NpgsqlCommand(
                "SELECT document_type_id FROM records.mayan_document_types WHERE application_id = $1",
                conn, tx);
            select.Parameters.AddWithValue(applicationId);
            var value = await select.ExecuteScalarAsync(cancellationToken);
            return value is long id ? id : (long?)null;
        }, cancellationToken);
        if (existing is { } documentTypeId)
        {
            // Read-back fails closed: a drift is an Incident and no push uses a drifted type.
            var type = await client.GetDocumentTypeAsync(documentTypeId, cancellationToken)
                ?? throw new MayanUnavailableException("Genesis-owned Mayan document type is missing.");
            if (!type.RetentionIsNull)
                throw new RetentionDriftException(applicationId, documentTypeId);
            return documentTypeId;
        }
        var created = await client.EnsureDocumentTypeAsync(applicationId, cancellationToken);
        var stored = await ApplicationScope.RunAsMayanWorkerAsync(connectionString, async (conn, tx) =>
        {
            await using var insert = new NpgsqlCommand(
                """
                INSERT INTO records.mayan_document_types (application_id, document_type_id)
                VALUES ($1, $2)
                ON CONFLICT (application_id) DO NOTHING
                """, conn, tx);
            insert.Parameters.AddWithValue(applicationId);
            insert.Parameters.AddWithValue(created.Id);
            await insert.ExecuteNonQueryAsync(cancellationToken);
            await using var select = new NpgsqlCommand(
                "SELECT document_type_id FROM records.mayan_document_types WHERE application_id = $1",
                conn, tx);
            select.Parameters.AddWithValue(applicationId);
            return (long)(await select.ExecuteScalarAsync(cancellationToken))!;
        }, cancellationToken);
        return stored;
    }
}
