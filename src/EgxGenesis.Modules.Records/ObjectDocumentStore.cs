using System.Security.Cryptography;

namespace EgxGenesis.Modules.Records;

/// <summary>The document store for a Genesis without an archive system (ADR-0059): documents
/// stay in Genesis's own object store. A document id is its object key, a file id is the hash of
/// its bytes, and a document has one version, because nothing ever rewrites it. It reads no
/// text, so search and text find nothing, and the browser draws PDF pages itself.</summary>
internal sealed class ObjectDocumentStore(IAttachmentStore store) : IDocumentStore
{
    private const string OnlyVersion = "1";

    public bool Archives => false;

    public bool Issued(string documentId) => documentId.Contains('/');

    private static string Key(Guid applicationId, string label) => $"documents/{applicationId}/{label}";

    public Task PrepareAsync(Guid applicationId, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;

    public async Task<string> SaveAsync(DocumentUpload upload, CancellationToken cancellationToken = default)
    {
        var key = Key(upload.ApplicationId, upload.Label);
        await ReachAsync(async () =>
        {
            await store.PutAsync(key, new MemoryStream(upload.Bytes, writable: false), cancellationToken);
            return true;
        });
        return key;
    }

    public Task DescribeAsync(string documentId, DocumentOrigin origin,
        CancellationToken cancellationToken = default) => Task.CompletedTask;

    public async Task<StoredDocument?> GetAsync(string documentId, CancellationToken cancellationToken = default)
    {
        var bytes = await ReadAsync(documentId, SignaturePdf.MaxBytes, cancellationToken);
        return bytes is null
            ? null
            : new StoredDocument(documentId, documentId[(documentId.LastIndexOf('/') + 1)..], Hash(bytes),
                OnlyVersion);
    }

    public Task<StoredDocument?> FindByLabelAsync(Guid applicationId, string label,
        CancellationToken cancellationToken = default) => GetAsync(Key(applicationId, label), cancellationToken);

    public async Task<byte[]> OpenFileAsync(string documentId, string fileId, int maxBytes,
        CancellationToken cancellationToken = default)
    {
        var bytes = await ReadAsync(documentId, maxBytes, cancellationToken);
        return bytes is not null && Hash(bytes) == fileId
            ? bytes
            : throw new DocumentFileMissingException("The object does not hold the recorded file.");
    }

    public Task<DocumentImage> PreviewAsync(string documentId, CancellationToken cancellationToken = default) =>
        Task.FromResult(new DocumentImage(null, null));

    public async Task<DocumentImage> PageAsync(string documentId, string versionId, int pageNumber,
        int maxBytes, CancellationToken cancellationToken = default)
    {
        var bytes = await ReadAsync(documentId, SignaturePdf.MaxBytes, cancellationToken);
        return bytes is not null && SignaturePdf.Inspect(bytes) is { Status: SignaturePdfStatus.Ok } pdf
            && pageNumber <= pdf.PageCount
                ? new DocumentImage(bytes, "application/pdf")
                : new DocumentImage(null, null);
    }

    public Task<IReadOnlyList<DocumentVersion>> VersionsAsync(string documentId,
        CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<DocumentVersion>>([new DocumentVersion(OnlyVersion, null, "", true)]);

    public Task<string> TextAsync(string documentId, CancellationToken cancellationToken = default) =>
        Task.FromResult("");

    public Task<DocumentDetails> DetailsAsync(string documentId, CancellationToken cancellationToken = default) =>
        Task.FromResult(new DocumentDetails(documentId, "", "",
            [new DocumentVersion(OnlyVersion, null, "", true)], [], [],
            new DocumentRetention(null, null, null, null), []));

    public Task<IReadOnlyList<string>> SearchAsync(Guid applicationId, string query, int take,
        CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<string>>([]);

    public Task<IReadOnlyList<DocumentRetentionDrift>> RetentionDriftAsync(
        CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<DocumentRetentionDrift>>([]);

    private static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private Task<byte[]?> ReadAsync(string documentId, int maxBytes, CancellationToken cancellationToken) =>
        ReachAsync(async () =>
        {
            await using var content = await store.OpenAsync(documentId, cancellationToken);
            if (content is null) return null;
            using var buffer = new MemoryStream();
            var chunk = new byte[64 * 1024];
            int read;
            while ((read = await content.ReadAsync(chunk, cancellationToken)) > 0)
            {
                if (buffer.Length + read > maxBytes)
                    throw new DocumentStoreUnavailableException("The object exceeded the size limit.");
                buffer.Write(chunk, 0, read);
            }
            return buffer.ToArray();
        });

    // Callers fail closed on one exception type, whatever the object store client throws.
    private static async Task<T> ReachAsync<T>(Func<Task<T>> work)
    {
        try
        {
            return await work();
        }
        catch (Exception exception) when (exception is not (OperationCanceledException
            or DocumentStoreUnavailableException))
        {
            throw new DocumentStoreUnavailableException("The object store could not be reached.", exception);
        }
    }
}
