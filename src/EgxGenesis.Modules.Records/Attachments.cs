using System.Security.Cryptography;
using EgxGenesis.Modules.Access;
using EgxGenesis.Persistence;
using Npgsql;

namespace EgxGenesis.Modules.Records;

public enum AttachmentOutcome
{
    Ok,
    NotFound,
    Denied,
    Invalid,
    /// <summary>Mayan is unreachable; the caller answers a retryable document_store_unavailable
    /// and never falls back to stale bytes (ADR-0059).</summary>
    Unavailable,
}

/// <summary>A task-scoped request is pinned to the task's actual Record and Attachment field
/// (T5 gate): the Workflows module resolves it from the task and its effective step field
/// access; the row must match it or the answer is the same 404 as an unknown Attachment.</summary>
public sealed record TaskAttachmentPin(Guid RecordId, string? Field, IReadOnlySet<string> HiddenFields);

public sealed record AttachmentSearchHit(Guid AttachmentId, string FileName, string ContentType);

public sealed record AttachmentUploadResult(AttachmentOutcome Outcome, Guid? Id = null,
    string? ErrorCode = null);

public sealed record AttachmentDownloadResult(AttachmentOutcome Outcome, string? FileName = null,
    string? ContentType = null, Stream? Content = null, string? Sha256 = null,
    long? MayanDocumentId = null, long? MayanFileId = null);

/// <summary>The scan state the Form component polls while an upload is quarantined, plus the
/// Mayan document readiness when the document store is enabled (ADR-0059).</summary>
public sealed record AttachmentStateResult(AttachmentOutcome Outcome, string? ScanState = null,
    string? DocumentState = null);

public sealed record AttachmentPreviewResult(AttachmentOutcome Outcome, byte[]? Content = null,
    string? ContentType = null);

/// <summary>The pinned signing source (T15): the stored Attachment hash and exact Mayan
/// document/file/version, resolved only while the remote active file is still the stored file.</summary>
public sealed record AttachmentSourcePinResult(AttachmentOutcome Outcome, string? FileName = null,
    string? ContentType = null, string? Sha256 = null, long? MayanDocumentId = null,
    long? MayanFileId = null, long? MayanVersionId = null);

public sealed record AttachmentVersionsResult(AttachmentOutcome Outcome,
    IReadOnlyList<MayanVersionInfo>? Versions = null);

public sealed record AttachmentOcrResult(AttachmentOutcome Outcome, string? Text = null);

public sealed record AttachmentDetailsResult(AttachmentOutcome Outcome,
    MayanDocumentDetails? Details = null);

public sealed record AttachmentSearchResult(AttachmentOutcome Outcome,
    IReadOnlyList<AttachmentSearchHit>? Hits = null);

/// <summary>Private object storage (SeaweedFS S3, ADR-0028): bytes by opaque key. The
/// quarantine and clean keys are Application- and Attachment-scoped, so one Application's
/// objects never share a prefix with another's.</summary>
public interface IAttachmentStore
{
    Task PutAsync(string key, Stream content, CancellationToken cancellationToken = default);
    Task<Stream?> OpenAsync(string key, CancellationToken cancellationToken = default);
    Task DeleteAsync(string key, CancellationToken cancellationToken = default);
}

/// <summary>The scanner seam (ADR-0028): ClamAV/ICAP in the worker, a fake in tests. A
/// timeout, a closed connection or a partial reply is <see cref="AttachmentScanVerdict.Failed"/>,
/// never Clean.</summary>
public enum AttachmentScanVerdict { Clean, Infected, Failed }

public interface IAttachmentScanner
{
    Task<AttachmentScanVerdict> ScanAsync(Stream content, CancellationToken cancellationToken = default);
}

public interface IAttachments
{
    /// <summary>Type-checks and quarantines one upload. Exactly one of recordId (a Business
    /// Record's field) or startId (the EntryPoint start Form, before the record exists) is
    /// given. The id the Form keeps is bound to the record by the record write.</summary>
    Task<AttachmentUploadResult> UploadAsync(Guid applicationId, Guid actorId,
        IReadOnlyCollection<string> groups, string? entity, Guid? recordId, Guid? startId,
        string field, string fileName, string declaredContentType, Stream content,
        CancellationToken cancellationToken = default);

    Task<AttachmentDownloadResult> DownloadAsync(Guid applicationId, Guid actorId,
        IReadOnlyCollection<string> groups, Guid attachmentId,
        CancellationToken cancellationToken = default, TaskAttachmentPin? pin = null);

    /// <summary>The scan state, for the Form component's progress; same visibility as a
    /// download, without requiring Clean.</summary>
    Task<AttachmentStateResult> GetStateAsync(Guid applicationId, Guid actorId,
        IReadOnlyCollection<string> groups, Guid attachmentId,
        CancellationToken cancellationToken = default, TaskAttachmentPin? pin = null);

    /// <summary>Mayan document reads (ADR-0059): every one runs the same Genesis
    /// authorization as a download before resolving the Attachment's Mayan ids server-side.</summary>
    Task<AttachmentPreviewResult> PreviewAsync(Guid applicationId, Guid actorId,
        IReadOnlyCollection<string> groups, Guid attachmentId,
        CancellationToken cancellationToken = default, TaskAttachmentPin? pin = null);

    /// <summary>One 1-based page image of a stored document, through the same Genesis
    /// authorization as a preview (T8 signature placement preview).</summary>
    Task<AttachmentPreviewResult> PreviewPageAsync(Guid applicationId, Guid actorId,
        IReadOnlyCollection<string> groups, Guid attachmentId, int pageNumber,
        CancellationToken cancellationToken = default, TaskAttachmentPin? pin = null,
        long? mayanVersionId = null);

    /// <summary>The pinned stored file/version and hash before showing or signing (T15):
    /// Invalid when the remote active file no longer matches the stored file.</summary>
    Task<AttachmentSourcePinResult> SourcePinAsync(Guid applicationId, Guid actorId,
        IReadOnlyCollection<string> groups, Guid attachmentId,
        CancellationToken cancellationToken = default, TaskAttachmentPin? pin = null);

    Task<AttachmentVersionsResult> VersionsAsync(Guid applicationId, Guid actorId,
        IReadOnlyCollection<string> groups, Guid attachmentId,
        CancellationToken cancellationToken = default, TaskAttachmentPin? pin = null);

    Task<AttachmentOcrResult> OcrAsync(Guid applicationId, Guid actorId,
        IReadOnlyCollection<string> groups, Guid attachmentId,
        CancellationToken cancellationToken = default, TaskAttachmentPin? pin = null);

    Task<AttachmentDetailsResult> DetailsAsync(Guid applicationId, Guid actorId,
        IReadOnlyCollection<string> groups, Guid attachmentId,
        CancellationToken cancellationToken = default, TaskAttachmentPin? pin = null);

    /// <summary>Full-text search scoped to this Application and re-authorized per hit.</summary>
    Task<AttachmentSearchResult> SearchAsync(Guid applicationId, Guid actorId,
        IReadOnlyCollection<string> groups, string query, int take,
        CancellationToken cancellationToken = default, TaskAttachmentPin? pin = null);

    Task<bool> CanBindAsync(Guid applicationId, Guid actorId,
        IReadOnlyCollection<string> groups, Guid attachmentId, Guid recordId,
        string field, Guid? taskAssigneeId, CancellationToken cancellationToken = default);

    /// <summary>The Attachment's Record and field with no authorization (T5 step gate):
    /// only the Workflows module calls it to pin a task request to the task's own Record,
    /// field and effective read permission before <see cref="DownloadAsync"/> and friends
    /// run. It grants nothing by itself.</summary>
    Task<(Guid? RecordId, string Field)?> TaskIdentityAsync(Guid applicationId, Guid attachmentId,
        CancellationToken cancellationToken = default);
}

// Runs as egx_records under the Application's (and the caller's Partner's) scope; the
// policies in 029_attachments.sql isolate every row and every object key by Application.
internal sealed class AttachmentsModule(Func<string> connectionString, IAccess access,
    IPartnerScope partnerScope, IAttachmentStore store, IMayanAttachments? mayan = null) : IAttachments
{
    /// <summary>500 MiB of live (quarantined or clean) bytes per Application.</summary>
    public const long ApplicationStoredLimit = 500L * 1024 * 1024;

    private string? resolved;

    private string ConnectionString() => resolved ??= connectionString();

    public async Task<AttachmentUploadResult> UploadAsync(Guid applicationId, Guid actorId,
        IReadOnlyCollection<string> groups, string? entity, Guid? recordId, Guid? startId,
        string field, string fileName, string declaredContentType, Stream content,
        CancellationToken cancellationToken = default)
    {
        groups ??= [];
        if (string.IsNullOrWhiteSpace(field))
            return Invalid("invalid_field");
        if ((recordId is null) == (startId is null))
            return Invalid("invalid_request");
        // #79 step 2: a start-Form upload names its Entity; the caller must hold create on
        // it and write on the field before any byte reaches quarantine.
        if (startId is not null && string.IsNullOrWhiteSpace(entity))
            return Invalid("invalid_request");

        var partner = await partnerScope.ResolveAsync(applicationId, actorId, groups, cancellationToken);
        if (recordId is { } existingRecord)
        {
            var authorized = await ApplicationScope.RunAsync(ConnectionString(), applicationId, actorId,
                partner, conn => AuthorizeRecordUploadAsync(conn, applicationId, actorId, groups, existingRecord,
                    field, cancellationToken), groups);
            if (authorized != AttachmentOutcome.Ok)
                return new AttachmentUploadResult(authorized, ErrorCode: authorized == AttachmentOutcome.Invalid
                    ? "invalid_field" : null);
        }
        else if (startId is not null)
        {
            if (!await access.CanAsync(applicationId, actorId, groups, "create", entity!, cancellationToken))
                return new AttachmentUploadResult(AttachmentOutcome.Denied);
            if (!await access.CanAsync(applicationId, actorId, groups, "write", $"{entity}.{field}",
                    cancellationToken))
                return new AttachmentUploadResult(AttachmentOutcome.Denied);
        }

        var bytes = await ReadBoundedAsync(content, AttachmentContent.MaxBytes, cancellationToken);
        if (bytes is null)
            return Invalid("payload_too_large");
        var check = AttachmentContent.Check(bytes);
        if (check.Outcome != AttachmentCheckOutcome.Ok)
            return Invalid(check.ErrorCode!);

        var id = Guid.NewGuid();
        var key = AttachmentKeys.Quarantine(applicationId, id);
        var safeName = SafeFileName(fileName);
        var declared = string.IsNullOrWhiteSpace(declaredContentType)
            ? "application/octet-stream"
            : declaredContentType;
        var sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes));

        // Refuse over-quota uploads before anything is stored.
        // The 500 MiB cap is per Application, so a Partner's quota is not theirs alone.
        var stored = await ApplicationScope.RunAsync(ConnectionString(), applicationId, null,
            PartnerScope.Internal, conn => StoredBytesAsync(conn, applicationId, cancellationToken));
        if (stored + bytes.Length > ApplicationStoredLimit)
            return Invalid("quota_exceeded");

        await store.PutAsync(key, new MemoryStream(bytes, writable: false), cancellationToken);
        try
        {
            var inserted = await ApplicationScope.RunAsync(ConnectionString(), applicationId, actorId, partner,
                async conn =>
                {
                    await using var insert = new NpgsqlCommand(
                        """
                        INSERT INTO records.attachments
                            (id, application_id, record_id, field, file_name, declared_content_type,
                             stored_content_type, size_bytes, sha256, scan_state, storage_key,
                             uploaded_by, partner_owner_id)
                        VALUES ($1, $2, NULL, $3, $4, $5, $6, $7, $8, 'Quarantined', $9, $10, $11)
                        """, conn);
                    insert.Parameters.AddWithValue(id);
                    insert.Parameters.AddWithValue(applicationId);
                    insert.Parameters.AddWithValue(field);
                    insert.Parameters.AddWithValue(safeName);
                    insert.Parameters.AddWithValue(declared);
                    insert.Parameters.AddWithValue(check.ContentType!);
                    insert.Parameters.AddWithValue(bytes.LongLength);
                    insert.Parameters.AddWithValue(sha256);
                    insert.Parameters.AddWithValue(key);
                    insert.Parameters.AddWithValue(actorId);
                    insert.Parameters.AddWithValue(partner.PartnerId is { } owner ? owner : DBNull.Value);
                    await insert.ExecuteNonQueryAsync(cancellationToken);
                    return new AttachmentUploadResult(AttachmentOutcome.Ok, id);
                }, groups);
            if (inserted.Outcome != AttachmentOutcome.Ok)
                await store.DeleteAsync(key, cancellationToken);
            return inserted;
        }
        catch
        {
            // No row, no orphaned bytes: the object is removed before the error escapes.
            await store.DeleteAsync(key, cancellationToken);
            throw;
        }
    }

    public async Task<AttachmentDownloadResult> DownloadAsync(Guid applicationId, Guid actorId,
        IReadOnlyCollection<string> groups, Guid attachmentId,
        CancellationToken cancellationToken = default, TaskAttachmentPin? pin = null)
    {
        var row = await LoadAsync(applicationId, actorId, groups, attachmentId, pin, cancellationToken);
        if (row is not { ScanState: "Clean" })
            return new AttachmentDownloadResult(AttachmentOutcome.NotFound);

        if (mayan is { Enabled: true })
        {
            // Mayan is the document store once configured: only a Stored Attachment (or a
            // pre-existing unmigrated row read from the legacy clean object, under the same
            // authorization) is readable. A Clean row awaiting its push is 404/processing.
            if (row.MayanState == "Stored" && row.MayanDocumentId is { } documentId
                && row.MayanFileId is { } fileId)
            {
                try
                {
                    var bytes = await mayan.OpenFileAsync(documentId, fileId, 16 * 1024 * 1024,
                        cancellationToken);
                    var actual = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes));
                    if (!string.Equals(actual, row.Sha256, StringComparison.Ordinal))
                    {
                        await mayan.ReportIntegrityDriftAsync(applicationId, attachmentId, row.Sha256,
                            documentId, fileId, cancellationToken);
                        return new AttachmentDownloadResult(AttachmentOutcome.Unavailable);
                    }
                    return new AttachmentDownloadResult(AttachmentOutcome.Ok, row.FileName,
                        row.StoredContentType, new MemoryStream(bytes, writable: false), row.Sha256,
                        documentId, fileId);
                }
                catch (MayanFileMissingException)
                {
                    // A 404 for the pinned file is persistence drift: audit + Incident, 503.
                    await mayan.ReportIntegrityDriftAsync(applicationId, attachmentId, row.Sha256,
                        documentId, fileId, cancellationToken);
                    return new AttachmentDownloadResult(AttachmentOutcome.Unavailable);
                }
                catch (MayanUnavailableException)
                {
                    return new AttachmentDownloadResult(AttachmentOutcome.Unavailable);
                }
            }
            if (!row.LegacyClean)
                return new AttachmentDownloadResult(AttachmentOutcome.NotFound);
        }

        // The verdict, not the object, opens the file: a missing clean object is a 404, never
        // an error that reveals the registry row.
        var content = await store.OpenAsync(row.StorageKey, cancellationToken);
        return content is null
            ? new AttachmentDownloadResult(AttachmentOutcome.NotFound)
            : new AttachmentDownloadResult(AttachmentOutcome.Ok, row.FileName, row.StoredContentType,
                content, row.Sha256, row.MayanDocumentId, row.MayanFileId);
    }

    public async Task<AttachmentStateResult> GetStateAsync(Guid applicationId, Guid actorId,
        IReadOnlyCollection<string> groups, Guid attachmentId,
        CancellationToken cancellationToken = default, TaskAttachmentPin? pin = null)
    {
        var row = await LoadAsync(applicationId, actorId, groups, attachmentId, pin, cancellationToken);
        if (row is null)
            return new AttachmentStateResult(AttachmentOutcome.NotFound);
        string? documentState = null;
        if (mayan is { Enabled: true })
        {
            documentState = row.MayanState == "Stored"
                || (row.LegacyClean && row.ScanState == "Clean")
                ? "Stored"
                : row.MayanState == "Failed" ? "Failed"
                : row.ScanState == "Clean" ? "Processing" : null;
        }
        return new AttachmentStateResult(AttachmentOutcome.Ok, row.ScanState, documentState);
    }

    public async Task<AttachmentPreviewResult> PreviewAsync(Guid applicationId, Guid actorId,
        IReadOnlyCollection<string> groups, Guid attachmentId,
        CancellationToken cancellationToken = default, TaskAttachmentPin? pin = null)
    {
        var row = await LoadStoredAsync(applicationId, actorId, groups, attachmentId, pin, cancellationToken);
        if (row is null) return new AttachmentPreviewResult(AttachmentOutcome.NotFound);
        try
        {
            var preview = await mayan!.PreviewAsync(row.MayanDocumentId!.Value, cancellationToken);
            return preview.Kind == MayanPreviewKind.NoPages || preview.Bytes is null
                ? new AttachmentPreviewResult(AttachmentOutcome.NotFound)
                : new AttachmentPreviewResult(AttachmentOutcome.Ok, preview.Bytes, preview.ContentType);
        }
        catch (MayanUnavailableException)
        {
            return new AttachmentPreviewResult(AttachmentOutcome.Unavailable);
        }
    }

    public async Task<AttachmentPreviewResult> PreviewPageAsync(Guid applicationId, Guid actorId,
        IReadOnlyCollection<string> groups, Guid attachmentId, int pageNumber,
        CancellationToken cancellationToken = default, TaskAttachmentPin? pin = null,
        long? mayanVersionId = null)
    {
        if (pageNumber < 1 || pageNumber > 100) return new AttachmentPreviewResult(AttachmentOutcome.NotFound);
        var row = await LoadStoredAsync(applicationId, actorId, groups, attachmentId, pin, cancellationToken);
        if (row is null) return new AttachmentPreviewResult(AttachmentOutcome.NotFound);
        if (mayanVersionId is null && row.MayanFileId is { } storedFile)
        {
            // T15: preview the stored file's version, never an unrelated active version.
            var pinned = await PinnedVersionIdAsync(row, storedFile, cancellationToken);
            if (pinned.Outcome != AttachmentOutcome.Ok)
                return new AttachmentPreviewResult(pinned.Outcome);
            mayanVersionId = pinned.MayanVersionId;
        }
        if (mayanVersionId is not { } versionId)
            return new AttachmentPreviewResult(AttachmentOutcome.NotFound);
        try
        {
            var bytes = await mayan!.PagePreviewAsync(row.MayanDocumentId!.Value, versionId, pageNumber,
                4 * 1024 * 1024, cancellationToken);
            return bytes is null
                ? new AttachmentPreviewResult(AttachmentOutcome.NotFound)
                : new AttachmentPreviewResult(AttachmentOutcome.Ok, bytes, "image/png");
        }
        catch (MayanUnavailableException)
        {
            return new AttachmentPreviewResult(AttachmentOutcome.Unavailable);
        }
    }

    public async Task<AttachmentSourcePinResult> SourcePinAsync(Guid applicationId, Guid actorId,
        IReadOnlyCollection<string> groups, Guid attachmentId,
        CancellationToken cancellationToken = default, TaskAttachmentPin? pin = null)
    {
        var row = await LoadStoredAsync(applicationId, actorId, groups, attachmentId, pin, cancellationToken);
        if (row is { MayanFileId: { } storedFile } && row.StoredContentType == "application/pdf")
        {
            var pinned = await PinnedVersionIdAsync(row, storedFile, cancellationToken);
            if (pinned.Outcome != AttachmentOutcome.Ok)
                return new AttachmentSourcePinResult(pinned.Outcome);
            return new AttachmentSourcePinResult(AttachmentOutcome.Ok, row.FileName, row.StoredContentType,
                row.Sha256, row.MayanDocumentId, storedFile, pinned.MayanVersionId);
        }
        return new AttachmentSourcePinResult(row is null ? AttachmentOutcome.NotFound : AttachmentOutcome.Invalid);
    }

    private async Task<AttachmentSourcePinResult> PinnedVersionIdAsync(AttachmentRow row, long storedFile,
        CancellationToken cancellationToken)
    {
        try
        {
            var document = await mayan!.PinnedDocumentAsync(row.MayanDocumentId!.Value, storedFile,
                cancellationToken);
            if (document?.VersionId is not { } versionId)
                return new AttachmentSourcePinResult(AttachmentOutcome.Invalid);
            return new AttachmentSourcePinResult(AttachmentOutcome.Ok, MayanVersionId: versionId);
        }
        catch (MayanUnavailableException)
        {
            return new AttachmentSourcePinResult(AttachmentOutcome.Unavailable);
        }
    }

    public async Task<AttachmentVersionsResult> VersionsAsync(Guid applicationId, Guid actorId,
        IReadOnlyCollection<string> groups, Guid attachmentId,
        CancellationToken cancellationToken = default, TaskAttachmentPin? pin = null)
    {
        var row = await LoadStoredAsync(applicationId, actorId, groups, attachmentId, pin, cancellationToken);
        if (row is null) return new AttachmentVersionsResult(AttachmentOutcome.NotFound);
        try
        {
            return new AttachmentVersionsResult(AttachmentOutcome.Ok,
                await mayan!.VersionsAsync(row.MayanDocumentId!.Value, cancellationToken));
        }
        catch (MayanUnavailableException)
        {
            return new AttachmentVersionsResult(AttachmentOutcome.Unavailable);
        }
    }

    public async Task<AttachmentOcrResult> OcrAsync(Guid applicationId, Guid actorId,
        IReadOnlyCollection<string> groups, Guid attachmentId,
        CancellationToken cancellationToken = default, TaskAttachmentPin? pin = null)
    {
        var row = await LoadStoredAsync(applicationId, actorId, groups, attachmentId, pin, cancellationToken);
        if (row is null) return new AttachmentOcrResult(AttachmentOutcome.NotFound);
        try
        {
            return new AttachmentOcrResult(AttachmentOutcome.Ok,
                await mayan!.OcrTextAsync(row.MayanDocumentId!.Value, cancellationToken));
        }
        catch (MayanUnavailableException)
        {
            return new AttachmentOcrResult(AttachmentOutcome.Unavailable);
        }
    }

    public async Task<AttachmentDetailsResult> DetailsAsync(Guid applicationId, Guid actorId,
        IReadOnlyCollection<string> groups, Guid attachmentId,
        CancellationToken cancellationToken = default, TaskAttachmentPin? pin = null)
    {
        var row = await LoadStoredAsync(applicationId, actorId, groups, attachmentId, pin, cancellationToken);
        if (row is null) return new AttachmentDetailsResult(AttachmentOutcome.NotFound);
        try
        {
            return new AttachmentDetailsResult(AttachmentOutcome.Ok,
                await mayan!.DetailsAsync(row.MayanDocumentId!.Value, cancellationToken));
        }
        catch (MayanUnavailableException)
        {
            return new AttachmentDetailsResult(AttachmentOutcome.Unavailable);
        }
    }

    public async Task<AttachmentSearchResult> SearchAsync(Guid applicationId, Guid actorId,
        IReadOnlyCollection<string> groups, string query, int take,
        CancellationToken cancellationToken = default, TaskAttachmentPin? pin = null)
    {
        groups ??= [];
        if (mayan is not { Enabled: true } || string.IsNullOrWhiteSpace(query) || query.Length > 200)
            return new AttachmentSearchResult(AttachmentOutcome.NotFound);
        var limit = Math.Clamp(take, 1, 50);
        var partner = await partnerScope.ResolveAsync(applicationId, actorId, groups, cancellationToken);
        var authorized = new List<AttachmentSearchHit>();
        var window = Math.Min(500, MayanAttachments.MaxSearchCandidates);
        try
        {
            // Keep paging and authorizing until enough authorized hits are found or Mayan has
            // no more; the safety cap is far above the first page so hidden matches cannot crowd
            // out visible ones. The returned limit applies to authorized hits only.
            while (true)
            {
                var mayanHits = await mayan.SearchAsync(applicationId, query.Trim(), window,
                    cancellationToken);
                var chunk = await ApplicationScope.RunAsync(ConnectionString(), applicationId, actorId,
                    partner, async conn =>
                    {
                        // Re-authorize every hit through the same Record/field/Partner (and task pin)
                        // rule before any count, snippet or result is built; unauthorized hits vanish.
                        var map = new List<AttachmentSearchHit>();
                        foreach (var hit in mayanHits)
                        {
                            if (map.Count >= limit) break;
                            Guid? attachmentId = null;
                            await using (var lookup = new NpgsqlCommand(
                                """
                                SELECT id FROM records.attachments
                                WHERE application_id = $1 AND mayan_document_id = $2 AND mayan_state = 'Stored'
                                """, conn))
                            {
                                lookup.Parameters.AddWithValue(applicationId);
                                lookup.Parameters.AddWithValue(hit.DocumentId);
                                if (await lookup.ExecuteScalarAsync(cancellationToken) is Guid found)
                                    attachmentId = found;
                            }
                            if (attachmentId is not { } id) continue;
                            var row = await LoadVisibleAsync(conn, applicationId, actorId, groups, id, pin,
                                cancellationToken);
                            if (row is not { ScanState: "Clean", MayanState: "Stored" }) continue;
                            map.Add(new AttachmentSearchHit(id, row.FileName, row.StoredContentType));
                        }
                        return map;
                    }, groups);
                foreach (var hit in chunk)
                {
                    if (authorized.Count >= limit || authorized.Any(a => a.AttachmentId == hit.AttachmentId)) continue;
                    authorized.Add(hit);
                }
                if (authorized.Count >= limit || mayanHits.Count < window ||
                    window >= MayanAttachments.MaxSearchCandidates)
                    break;
                window = Math.Min(window * 2, MayanAttachments.MaxSearchCandidates);
            }
        }
        catch (MayanUnavailableException)
        {
            return new AttachmentSearchResult(AttachmentOutcome.Unavailable);
        }
        return new AttachmentSearchResult(AttachmentOutcome.Ok, authorized);
    }

    public async Task<(Guid? RecordId, string Field)?> TaskIdentityAsync(Guid applicationId,
        Guid attachmentId, CancellationToken cancellationToken = default)
    {
        return await ApplicationScope.RunAsync<(Guid? RecordId, string Field)?>(ConnectionString(),
            applicationId, null, PartnerScope.Internal, async conn =>
            {
                await using var select = new NpgsqlCommand(
                    "SELECT record_id, field FROM records.attachments WHERE application_id = $1 AND id = $2",
                    conn);
                select.Parameters.AddWithValue(applicationId);
                select.Parameters.AddWithValue(attachmentId);
                await using var reader = await select.ExecuteReaderAsync(cancellationToken);
                if (!await reader.ReadAsync(cancellationToken)) return null;
                return ((Guid?)(reader.IsDBNull(0) ? null : reader.GetGuid(0)), reader.GetString(1));
            });
    }

    private async Task<AttachmentRow?> LoadAsync(Guid applicationId, Guid actorId,
        IReadOnlyCollection<string> groups, Guid attachmentId, TaskAttachmentPin? pin,
        CancellationToken cancellationToken)
    {
        groups ??= [];
        var partner = await partnerScope.ResolveAsync(applicationId, actorId, groups, cancellationToken);
        return await ApplicationScope.RunAsync(ConnectionString(), applicationId, actorId, partner,
            conn => LoadVisibleAsync(conn, applicationId, actorId, groups, attachmentId, pin,
                cancellationToken), groups);
    }

    private async Task<AttachmentRow?> LoadStoredAsync(Guid applicationId, Guid actorId,
        IReadOnlyCollection<string> groups, Guid attachmentId, TaskAttachmentPin? pin,
        CancellationToken cancellationToken)
    {
        if (mayan is not { Enabled: true }) return null;
        var row = await LoadAsync(applicationId, actorId, groups, attachmentId, pin, cancellationToken);
        // Only a Stored Mayan link is readable; legacy bytes never stand in for a Mayan feature.
        return row is { ScanState: "Clean", MayanState: "Stored", MayanDocumentId: not null } ? row : null;
    }

    public async Task<bool> CanBindAsync(Guid applicationId, Guid actorId,
        IReadOnlyCollection<string> groups, Guid attachmentId, Guid recordId,
        string field, Guid? taskAssigneeId, CancellationToken cancellationToken = default)
    {
        groups ??= [];
        var partner = await partnerScope.ResolveAsync(applicationId, actorId, groups, cancellationToken);
        return await ApplicationScope.RunAsync(ConnectionString(), applicationId, actorId, partner,
            async conn =>
            {
                var errors = await AttachmentBinding.LockAsync(conn, null, applicationId, actorId,
                    [(field, attachmentId)], partner, recordId, taskAssigneeId, cancellationToken);
                return errors.Count == 0;
            }, groups);
    }

    private async Task<AttachmentOutcome> AuthorizeRecordUploadAsync(NpgsqlConnection conn,
        Guid applicationId, Guid actorId, IReadOnlyCollection<string> groups, Guid recordId,
        string field, CancellationToken cancellationToken)
    {
        // RLS (Application) plus the RESTRICTIVE Partner policy decide whether the record is
        // visible at all; an invisible record is a 404, exactly like a nonexistent one.
        await using var record = new NpgsqlCommand(
            """
            SELECT entity, data_model_version FROM records.business_records
            WHERE application_id = $1 AND id = $2
            """, conn);
        record.Parameters.AddWithValue(applicationId);
        record.Parameters.AddWithValue(recordId);
        string entity;
        int version;
        await using (var reader = await record.ExecuteReaderAsync(cancellationToken))
        {
            if (!await reader.ReadAsync(cancellationToken))
                return AttachmentOutcome.NotFound;
            entity = reader.GetString(0);
            version = reader.GetInt32(1);
        }

        await using (var model = new NpgsqlCommand(
            """
            SELECT definition FROM records.data_model_versions
            WHERE application_id = $1 AND entity = $2 AND version = $3
            """, conn))
        {
            model.Parameters.AddWithValue(applicationId);
            model.Parameters.AddWithValue(entity);
            model.Parameters.AddWithValue(version);
            var definition = (string?)await model.ExecuteScalarAsync(cancellationToken);
            if (definition is null
                || DataModelDefinition.Parse(definition).FirstOrDefault(candidate => candidate.Name == field)
                    is not { Type: "attachment" })
                return AttachmentOutcome.Invalid;
        }

        if (!await access.CanAsync(applicationId, actorId, groups, "read", entity, cancellationToken))
            return AttachmentOutcome.Denied;
        return await access.CanAsync(applicationId, actorId, groups, "write", $"{entity}.{field}",
            cancellationToken)
            ? AttachmentOutcome.Ok
            : AttachmentOutcome.Denied;
    }

    // The same visibility as the record (ADR-0047, #77) for a bound Attachment; an unbound
    // start-Form upload is visible to its uploader alone (#191 removes what nobody binds).
    private async Task<AttachmentRow?> LoadVisibleAsync(NpgsqlConnection conn, Guid applicationId,
        Guid actorId, IReadOnlyCollection<string> groups, Guid attachmentId,
        TaskAttachmentPin? pin, CancellationToken cancellationToken)
    {
        await using var select = new NpgsqlCommand(
            """
            SELECT record_id, human_task_id, field, file_name, stored_content_type, scan_state,
                   storage_key, uploaded_by, mayan_document_id, mayan_file_id, mayan_state,
                   legacy_clean, sha256
            FROM records.attachments
            WHERE application_id = $1 AND id = $2
            """, conn);
        select.Parameters.AddWithValue(applicationId);
        select.Parameters.AddWithValue(attachmentId);
        AttachmentRow row;
        await using (var reader = await select.ExecuteReaderAsync(cancellationToken))
        {
            if (!await reader.ReadAsync(cancellationToken))
                return null;
            row = new AttachmentRow(
                reader.IsDBNull(0) ? null : reader.GetGuid(0),
                reader.IsDBNull(1) ? null : reader.GetGuid(1),
                reader.GetString(2), reader.GetString(3), reader.GetString(4), reader.GetString(5),
                reader.GetString(6), reader.GetGuid(7),
                reader.IsDBNull(8) ? null : reader.GetInt64(8),
                reader.IsDBNull(9) ? null : reader.GetInt64(9),
                reader.GetString(10), reader.GetBoolean(11), reader.GetString(12));
        }

        // A task-scoped request is pinned to that task's Record, field and step-hidden fields
        // (T5 gate): a different Record/field or a hidden field is the same 404 as an
        // invisible row.
        if (pin is not null && (row.RecordId != pin.RecordId
            || (pin.Field is not null && !string.Equals(row.Field, pin.Field, StringComparison.Ordinal))
            || pin.HiddenFields.Contains(row.Field)))
            return null;

        if (row.RecordId is not { } recordId)
            return row.UploadedBy == actorId ? row : null;

        await using var record = new NpgsqlCommand(
            "SELECT entity FROM records.business_records WHERE application_id = $1 AND id = $2", conn);
        record.Parameters.AddWithValue(applicationId);
        record.Parameters.AddWithValue(recordId);
        if (await record.ExecuteScalarAsync(cancellationToken) is not string entity)
            return null;
        if (!await access.CanAsync(applicationId, actorId, groups, "read", entity, cancellationToken)
            || !await access.CanAsync(applicationId, actorId, groups, "read", $"{entity}.{row.Field}",
                cancellationToken))
            return null;
        return row;
    }

    private static async Task<long> StoredBytesAsync(NpgsqlConnection conn, Guid applicationId,
        CancellationToken cancellationToken)
    {
        await using var sum = new NpgsqlCommand(
            """
            SELECT coalesce(sum(size_bytes), 0)::bigint FROM records.attachments
            WHERE application_id = $1 AND scan_state IN ('Quarantined', 'Clean')
            """, conn);
        sum.Parameters.AddWithValue(applicationId);
        return (long)(await sum.ExecuteScalarAsync(cancellationToken))!;
    }

    private static async Task<byte[]?> ReadBoundedAsync(Stream content, int maxBytes,
        CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[64 * 1024];
        int read;
        while ((read = await content.ReadAsync(chunk, cancellationToken)) > 0)
        {
            if (buffer.Length + read > maxBytes)
                return null;
            buffer.Write(chunk, 0, read);
        }
        return buffer.ToArray();
    }

    // The stored name is only a display/download hint; never a path.
    private static string SafeFileName(string? fileName)
    {
        var name = Path.GetFileName((fileName ?? "").Replace('\\', '/'));
        name = new string(name.Where(character => !char.IsControl(character)).ToArray()).Trim();
        return string.IsNullOrWhiteSpace(name) ? "attachment" : name;
    }

    private static AttachmentUploadResult Invalid(string errorCode) =>
        new(AttachmentOutcome.Invalid, ErrorCode: errorCode);

    private sealed record AttachmentRow(Guid? RecordId, Guid? HumanTaskId, string Field, string FileName,
        string StoredContentType, string ScanState, string StorageKey, Guid UploadedBy,
        long? MayanDocumentId, long? MayanFileId, string MayanState, bool LegacyClean,
        string Sha256);
}

/// <summary>The Application-scoped object keys: quarantine bytes while scanning, clean bytes
/// afterwards (ADR-0028). Both segments are the ids, so no two Applications share a prefix.</summary>
public static class AttachmentKeys
{
    public static string Quarantine(Guid applicationId, Guid attachmentId) =>
        $"quarantine/{applicationId:N}/{attachmentId:N}";

    public static string Clean(Guid applicationId, Guid attachmentId) =>
        $"clean/{applicationId:N}/{attachmentId:N}";
}

/// <summary>Binding an Attachment id into a Business Record (issue #79 step 5): same
/// Application, same Partner Owner, same field, Clean, not already bound to another record,
/// and uploaded by the caller or the task assignee. The row is locked before the record is
/// written, so two writes cannot bind one Attachment to two records.</summary>
internal static class AttachmentBinding
{
    /// <summary>The error list (empty when bindable) and the ids to bind after the write.</summary>
    public static async Task<IReadOnlyList<RecordError>> LockAsync(NpgsqlConnection conn,
        NpgsqlTransaction? transaction, Guid applicationId, Guid actorId,
        IReadOnlyList<(string Field, Guid Id)> bindings, PartnerScope partner, Guid? recordId,
        Guid? taskAssigneeId, CancellationToken cancellationToken)
    {
        if (bindings.Count == 0)
            return [];
        await using var select = new NpgsqlCommand(
            """
            SELECT id, field, record_id, scan_state, partner_owner_id, uploaded_by
            FROM records.attachments
            WHERE application_id = $1 AND id = ANY($2)
            FOR UPDATE
            """, conn, transaction);
        select.Parameters.AddWithValue(applicationId);
        select.Parameters.AddWithValue(bindings.Select(binding => binding.Id).Distinct().ToArray());
        var rows = new Dictionary<Guid, (string Field, Guid? RecordId, string ScanState, Guid? Partner, Guid UploadedBy)>();
        await using (var reader = await select.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
                rows[reader.GetGuid(0)] = (reader.GetString(1),
                    reader.IsDBNull(2) ? null : reader.GetGuid(2), reader.GetString(3),
                    reader.IsDBNull(4) ? null : reader.GetGuid(4), reader.GetGuid(5));
        }

        var errors = new List<RecordError>();
        foreach (var (field, id) in bindings)
        {
            // Already bound to this record's same field: an unchanged value, not a new binding,
            // so a reviewer who did not upload it (an Examiner, an internal user) can still save.
            if (rows.TryGetValue(id, out var bound) && recordId is not null
                && bound.RecordId == recordId && bound.Field == field)
                continue;
            if (!rows.TryGetValue(id, out var row)
                || row.Field != field
                || row.ScanState != "Clean"
                || (row.RecordId is { } boundTo && boundTo != recordId)
                || row.Partner != partner.PartnerId
                || (row.UploadedBy != actorId && row.UploadedBy != taskAssigneeId))
                errors.Add(new RecordError(field, "attachment_not_bindable"));
        }
        return errors;
    }

    /// <summary>Binds the locked ids to the record just written, in the same transaction.</summary>
    public static async Task BindAsync(NpgsqlConnection conn, NpgsqlTransaction? transaction,
        Guid applicationId, Guid recordId, IReadOnlyList<(string Field, Guid Id)> bindings,
        CancellationToken cancellationToken)
    {
        if (bindings.Count == 0)
            return;
        await using var update = new NpgsqlCommand(
            """
            UPDATE records.attachments SET record_id = $1
            WHERE application_id = $2 AND id = ANY($3)
            """, conn, transaction);
        update.Parameters.AddWithValue(recordId);
        update.Parameters.AddWithValue(applicationId);
        update.Parameters.AddWithValue(bindings.Select(binding => binding.Id).Distinct().ToArray());
        await update.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>The attachment-typed fields of one payload, as (field, id) pairs.</summary>
    public static IReadOnlyList<(string Field, Guid Id)> Values(
        IReadOnlyList<DataModelField> fields, System.Text.Json.JsonElement payload)
    {
        var bindings = new List<(string, Guid)>();
        foreach (var field in fields.Where(field => field.Type == "attachment"))
            if (payload.TryGetProperty(field.Name, out var value)
                && value.ValueKind == System.Text.Json.JsonValueKind.String
                && Guid.TryParse(value.GetString(), out var id))
                bindings.Add((field.Name, id));
        return bindings;
    }
}
