using System.Collections.Concurrent;
using System.Globalization;
using EgxGenesis.Persistence;
using Npgsql;

namespace EgxGenesis.Modules.Records;

/// <summary>Mayan EDMS behind the document store seam (ADR-0059). Everything Mayan-shaped stays
/// here and in <see cref="MayanClient"/>: numeric ids, one document type per Application with
/// null retention, and metadata types.</summary>
internal sealed class MayanDocumentStore(Func<string> connectionString, IMayanClient client,
    MayanOptions options) : IDocumentStore
{
    private static readonly (string Name, string Label)[] OriginMetadata =
    [
        ("genesis_attachment_id", "Genesis Attachment id"),
        ("genesis_application_id", "Genesis Application id"),
        ("genesis_record_id", "Genesis Record id"),
        ("genesis_field", "Genesis field"),
    ];

    private readonly SemaphoreSlim metadataGate = new(1, 1);
    private readonly ConcurrentDictionary<string, long> metadataTypes = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<long, bool> attachedTypes = new();

    public bool Archives => true;

    public bool Issued(string documentId) => TryId(documentId, out _);

    private static string Text(long id) => id.ToString(CultureInfo.InvariantCulture);

    // An id another store issued is not a Mayan document: callers see it as missing.
    private static bool TryId(string id, out long value) =>
        long.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out value);

    private static long Id(string id) => TryId(id, out var value)
        ? value
        : throw new DocumentFileMissingException("The document was not stored in Mayan.");

    private static StoredDocument? Map(MayanDocumentInfo? document) => document is null
        ? null
        : new StoredDocument(Text(document.Id), document.Label,
            document.FileId is { } file ? Text(file) : null,
            document.VersionId is { } version ? Text(version) : null);

    private static DocumentVersion Map(MayanVersionInfo version) =>
        new(Text(version.Id), version.Timestamp, version.Comment, version.Active);

    /// <summary>The per-Application document type (T24): the stored type is verified to still exist
    /// with null retention, and one is created only when none is stored, so an existing type is
    /// never POSTed again (Mayan rejects that with "label already exists").</summary>
    public async Task PrepareAsync(Guid applicationId, CancellationToken cancellationToken = default)
    {
        if (await DocumentTypeIdAsync(applicationId, cancellationToken) is { } documentTypeId)
        {
            // Read-back fails closed: a drift is an Incident and no push uses a drifted type.
            var type = await client.GetDocumentTypeAsync(documentTypeId, cancellationToken)
                ?? throw new DocumentStoreUnavailableException("Genesis-owned Mayan document type is missing.");
            if (!type.RetentionIsNull)
                throw new DocumentRetentionException(applicationId, Text(documentTypeId));
            return;
        }
        var created = await client.EnsureDocumentTypeAsync(applicationId, cancellationToken);
        await ApplicationScope.RunAsDocumentWorkerAsync(connectionString(), async (conn, tx) =>
        {
            await using var insert = new NpgsqlCommand(
                """
                INSERT INTO records.mayan_document_types (application_id, document_type_id)
                VALUES ($1, $2)
                ON CONFLICT (application_id) DO NOTHING
                """, conn, tx);
            insert.Parameters.AddWithValue(applicationId);
            insert.Parameters.AddWithValue(created.Id);
            return await insert.ExecuteNonQueryAsync(cancellationToken);
        }, cancellationToken);
    }

    private Task<long?> DocumentTypeIdAsync(Guid applicationId, CancellationToken cancellationToken) =>
        ApplicationScope.RunAsDocumentWorkerAsync(connectionString(), async (conn, tx) =>
        {
            await using var select = new NpgsqlCommand(
                "SELECT document_type_id FROM records.mayan_document_types WHERE application_id = $1",
                conn, tx);
            select.Parameters.AddWithValue(applicationId);
            return await select.ExecuteScalarAsync(cancellationToken) as long?;
        }, cancellationToken);

    private async Task<long> PreparedTypeAsync(Guid applicationId, CancellationToken cancellationToken) =>
        await DocumentTypeIdAsync(applicationId, cancellationToken)
            ?? throw new DocumentNotSentException("The Application has no Mayan document type yet.");

    public async Task<string> SaveAsync(DocumentUpload upload, CancellationToken cancellationToken = default) =>
        Text(await client.UploadAsync(await PreparedTypeAsync(upload.ApplicationId, cancellationToken),
            upload.Label, upload.Language ?? options.OcrLanguage, upload.FileName, upload.ContentType,
            upload.Bytes, cancellationToken));

    public async Task DescribeAsync(string documentId, DocumentOrigin origin,
        CancellationToken cancellationToken = default)
    {
        var document = Id(documentId);
        await AttachMetadataTypesAsync(await PreparedTypeAsync(origin.ApplicationId, cancellationToken),
            cancellationToken);
        foreach (var (name, value) in new[]
                 {
                     ("genesis_attachment_id", origin.AttachmentId.ToString()),
                     ("genesis_application_id", origin.ApplicationId.ToString()),
                     ("genesis_record_id", origin.RecordId?.ToString()),
                     ("genesis_field", origin.Field),
                 })
        {
            if (string.IsNullOrEmpty(value) || !metadataTypes.TryGetValue(name, out var typeId)) continue;
            await client.SetMetadataAsync(document, typeId, value, cancellationToken);
        }
    }

    private async Task AttachMetadataTypesAsync(long documentTypeId, CancellationToken cancellationToken)
    {
        if (attachedTypes.ContainsKey(documentTypeId)) return;
        await metadataGate.WaitAsync(cancellationToken);
        try
        {
            if (attachedTypes.ContainsKey(documentTypeId)) return;
            foreach (var (name, label) in OriginMetadata)
            {
                if (!metadataTypes.TryGetValue(name, out var typeId))
                    metadataTypes[name] = typeId =
                        await client.EnsureMetadataTypeAsync(name, label, cancellationToken);
                await client.EnsureMetadataTypeAttachedAsync(documentTypeId, typeId, cancellationToken);
            }
            attachedTypes[documentTypeId] = true;
        }
        finally
        {
            metadataGate.Release();
        }
    }

    public async Task<StoredDocument?> GetAsync(string documentId, CancellationToken cancellationToken = default) =>
        TryId(documentId, out var id) ? Map(await client.GetDocumentAsync(id, cancellationToken)) : null;

    public async Task<StoredDocument?> FindByLabelAsync(Guid applicationId, string label,
        CancellationToken cancellationToken = default) =>
        Map(await client.FindByLabelAsync(label, cancellationToken));

    public Task<byte[]> OpenFileAsync(string documentId, string fileId, int maxBytes,
        CancellationToken cancellationToken = default) =>
        client.DownloadFileAsync(Id(documentId), Id(fileId), maxBytes, cancellationToken);

    private async Task<long> VersionIdAsync(long documentId, CancellationToken cancellationToken)
    {
        var document = await client.GetDocumentAsync(documentId, cancellationToken)
            ?? throw new DocumentStoreUnavailableException("Mayan document not found.");
        return document.VersionId
            ?? throw new DocumentStoreUnavailableException("Mayan document has no active version yet.");
    }

    public async Task<DocumentImage> PreviewAsync(string documentId,
        CancellationToken cancellationToken = default)
    {
        var id = Id(documentId);
        var preview = await client.PreviewAsync(id, await VersionIdAsync(id, cancellationToken),
            cancellationToken);
        return preview.Kind == MayanPreviewKind.NoPages
            ? new DocumentImage(null, null)
            : new DocumentImage(preview.Bytes, preview.ContentType);
    }

    public async Task<DocumentImage> PageAsync(string documentId, string versionId, int pageNumber,
        int maxBytes, CancellationToken cancellationToken = default) =>
        new(await client.PagePreviewAsync(Id(documentId), Id(versionId), pageNumber, maxBytes,
            cancellationToken), "image/png");

    public async Task<IReadOnlyList<DocumentVersion>> VersionsAsync(string documentId,
        CancellationToken cancellationToken = default) =>
        [.. (await client.VersionsAsync(Id(documentId), cancellationToken)).Select(Map)];

    public async Task<string> TextAsync(string documentId, CancellationToken cancellationToken = default)
    {
        var id = Id(documentId);
        return await client.OcrTextAsync(id, await VersionIdAsync(id, cancellationToken), cancellationToken);
    }

    public async Task<DocumentDetails> DetailsAsync(string documentId,
        CancellationToken cancellationToken = default)
    {
        var details = await client.DetailsAsync(Id(documentId), cancellationToken);
        return new DocumentDetails(details.Label, details.Language, Text(details.DocumentTypeId),
            [.. details.Versions.Select(Map)],
            [.. details.Metadata.Select(value => new DocumentMetadataValue(value.Name, value.Label, value.Value))],
            [.. details.Tags.Select(tag => new DocumentTag(tag.Label, tag.Color))],
            new DocumentRetention(details.Retention.TrashPeriod, details.Retention.TrashUnit,
                details.Retention.DeletePeriod, details.Retention.DeleteUnit),
            [.. details.Signatures.Select(signature =>
                new DocumentFileSignature(signature.SignatureId, signature.FileName, signature.Status))]);
    }

    public async Task<IReadOnlyList<string>> SearchAsync(Guid applicationId, string query, int take,
        CancellationToken cancellationToken = default) =>
        await DocumentTypeIdAsync(applicationId, cancellationToken) is { } typeId
            ? [.. (await client.SearchAsync(query, take, typeId, cancellationToken))
                .Select(hit => Text(hit.DocumentId))]
            : [];

    public async Task<IReadOnlyList<DocumentRetentionDrift>> RetentionDriftAsync(
        CancellationToken cancellationToken = default)
    {
        var types = await ApplicationScope.RunAsDocumentWorkerAsync(connectionString(), async (conn, tx) =>
        {
            await using var select = new NpgsqlCommand(
                "SELECT application_id, document_type_id FROM records.mayan_document_types", conn, tx);
            var rows = new List<(Guid ApplicationId, long DocumentTypeId)>();
            await using var reader = await select.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                rows.Add((reader.GetGuid(0), reader.GetInt64(1)));
            return rows;
        }, cancellationToken);
        var drifted = new List<DocumentRetentionDrift>();
        foreach (var (applicationId, documentTypeId) in types)
        {
            MayanDocumentType? type;
            try
            {
                type = await client.GetDocumentTypeAsync(documentTypeId, cancellationToken);
            }
            catch (DocumentStoreUnavailableException)
            {
                continue;
            }
            if (type is null || !type.RetentionIsNull)
                drifted.Add(new DocumentRetentionDrift(applicationId, Text(documentTypeId), type is null));
        }
        return drifted;
    }
}
