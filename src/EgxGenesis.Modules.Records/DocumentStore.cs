namespace EgxGenesis.Modules.Records;

/// <summary>A document the store holds. Ids are opaque to Genesis: only the store that issued
/// them reads meaning into them.</summary>
public sealed record StoredDocument(string Id, string Label, string? FileId, string? VersionId);

public sealed record DocumentVersion(string Id, DateTimeOffset? Timestamp, string Comment, bool Active);

public sealed record DocumentMetadataValue(string Name, string Label, string Value);

public sealed record DocumentTag(string Label, string? Color);

public sealed record DocumentRetention(int? TrashPeriod, string? TrashUnit, int? DeletePeriod, string? DeleteUnit);

public sealed record DocumentFileSignature(string? SignatureId, string? FileName, object? Status);

public sealed record DocumentDetails(string Label, string Language, string DocumentTypeId,
    IReadOnlyList<DocumentVersion> Versions, IReadOnlyList<DocumentMetadataValue> Metadata,
    IReadOnlyList<DocumentTag> Tags, DocumentRetention Retention,
    IReadOnlyList<DocumentFileSignature> Signatures);

/// <summary>A picture of a document, or of one page of it; null bytes mean there is none. A store
/// that cannot draw pages answers with the PDF itself, and the browser draws the page.</summary>
public sealed record DocumentImage(byte[]? Bytes, string? ContentType);

/// <summary>A new document. <see cref="Language"/> null means the store's default.</summary>
public sealed record DocumentUpload(Guid ApplicationId, string Label, string FileName, string ContentType,
    byte[] Bytes, string? Language = null);

/// <summary>Where a pushed Attachment belongs in Genesis, kept next to the stored document.</summary>
public sealed record DocumentOrigin(Guid ApplicationId, Guid AttachmentId, Guid? RecordId, string Field);

/// <summary>An Application whose documents the store could delete on its own.</summary>
public sealed record DocumentRetentionDrift(Guid ApplicationId, string DocumentTypeId, bool Missing);

/// <summary>The store could not be reached or answered with a server error; callers fail closed
/// with a retryable <c>document_store_unavailable</c> and never fall back to stale bytes.</summary>
public class DocumentStoreUnavailableException(string message, Exception? inner = null)
    : Exception(message, inner);

/// <summary>The request certainly did not create anything remotely (refused/DNS before send,
/// auth/throttle/4xx response): safe to try the upload again after backoff.</summary>
public sealed class DocumentNotSentException(string message, Exception? inner = null)
    : DocumentStoreUnavailableException(message, inner);

/// <summary>The store answered that the pinned file does not exist: persistence drift, not an
/// outage.</summary>
public sealed class DocumentFileMissingException(string message, Exception? inner = null)
    : DocumentStoreUnavailableException(message, inner);

/// <summary>The store would delete this Application's documents on its own; nothing is stored
/// until the retention is cleared.</summary>
public sealed class DocumentRetentionException(Guid applicationId, string documentTypeId)
    : Exception($"Document type {documentTypeId} has non-null retention.")
{
    public Guid ApplicationId { get; } = applicationId;
    public string DocumentTypeId { get; } = documentTypeId;
}

/// <summary>The document store seam (ADR-0059): everything Genesis needs from the system that
/// keeps its documents. Mayan EDMS is one adapter (<see cref="MayanDocumentStore"/>); another
/// archive is another adapter, and <see cref="ObjectDocumentStore"/> serves a Genesis without
/// one. The store never authorizes anyone: callers authorize first and take the ids from their
/// own rows.</summary>
public interface IDocumentStore
{
    /// <summary>True for an archive outside Genesis: Clean Attachments are pushed to it and read
    /// back from it. False when documents simply stay in Genesis's own object store.</summary>
    bool Archives { get; }

    /// <summary>Whether this store issued the id. A document recorded while another store was
    /// configured is not here.</summary>
    bool Issued(string documentId);

    /// <summary>Makes the Application ready to receive documents. Called before every save, so
    /// a failure here proves nothing was sent.</summary>
    Task PrepareAsync(Guid applicationId, CancellationToken cancellationToken = default);

    /// <summary>Stores a new document and returns its id. <see cref="DocumentNotSentException"/>
    /// means nothing was stored; any other failure is ambiguous and is reconciled by label.</summary>
    Task<string> SaveAsync(DocumentUpload upload, CancellationToken cancellationToken = default);

    Task DescribeAsync(string documentId, DocumentOrigin origin, CancellationToken cancellationToken = default);

    /// <summary>The document now: FileId is null while the store still processes the upload.</summary>
    Task<StoredDocument?> GetAsync(string documentId, CancellationToken cancellationToken = default);

    Task<StoredDocument?> FindByLabelAsync(Guid applicationId, string label,
        CancellationToken cancellationToken = default);

    Task<byte[]> OpenFileAsync(string documentId, string fileId, int maxBytes,
        CancellationToken cancellationToken = default);

    Task<DocumentImage> PreviewAsync(string documentId, CancellationToken cancellationToken = default);

    /// <summary>One 1-based page of a pinned version: a PNG, or the whole PDF.</summary>
    Task<DocumentImage> PageAsync(string documentId, string versionId, int pageNumber, int maxBytes,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<DocumentVersion>> VersionsAsync(string documentId,
        CancellationToken cancellationToken = default);

    /// <summary>The text read from the document's pages (OCR).</summary>
    Task<string> TextAsync(string documentId, CancellationToken cancellationToken = default);

    Task<DocumentDetails> DetailsAsync(string documentId, CancellationToken cancellationToken = default);

    /// <summary>Ids of this Application's documents that contain the words.</summary>
    Task<IReadOnlyList<string>> SearchAsync(Guid applicationId, string query, int take,
        CancellationToken cancellationToken = default);

    /// <summary>Applications whose documents the store would delete on its own.</summary>
    Task<IReadOnlyList<DocumentRetentionDrift>> RetentionDriftAsync(
        CancellationToken cancellationToken = default);
}
