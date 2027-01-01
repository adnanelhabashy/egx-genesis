using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace EgxGenesis.Modules.Records;

/// <summary>Mayan EDMS connection settings (ADR-0059). The service identity is a
/// non-superuser Mayan account; its password arrives by Secret Reference. An empty
/// BaseUrl disables the integration (existing Attachment behaviour is unchanged).</summary>
public sealed record MayanOptions(
    string BaseUrl, string Username, string Password, long SourceId, string OcrLanguage,
    string Token = "", string TokenFile = "", int BodyTimeoutSeconds = 30)
{
    public bool Enabled => !string.IsNullOrWhiteSpace(BaseUrl);
}

public sealed record MayanDocumentType(long Id, string Label, bool RetentionIsNull);

public sealed record MayanDocumentInfo(long Id, string Label, long? FileId, long? VersionId);

public sealed record MayanVersionInfo(long Id, DateTimeOffset? Timestamp, string Comment, bool Active);

public sealed record MayanMetadataValue(string Name, string Label, string Value);

public sealed record MayanTag(string Label, string? Color);

public sealed record MayanRetention(int? TrashPeriod, string? TrashUnit,
    int? DeletePeriod, string? DeleteUnit)
{
    public bool IsNull => TrashPeriod is null && TrashUnit is null && DeletePeriod is null && DeleteUnit is null;
}

public sealed record MayanSignature(string? SignatureId, string? FileName, object? Status);

public sealed record MayanDocumentDetails(string Label, string Language, long DocumentTypeId,
    long? FileId, IReadOnlyList<MayanVersionInfo> Versions, IReadOnlyList<MayanMetadataValue> Metadata,
    IReadOnlyList<MayanTag> Tags, MayanRetention Retention, IReadOnlyList<MayanSignature> Signatures);

public sealed record MayanSearchHit(long DocumentId, string? Label);

public enum MayanPreviewKind { Ok, NoPages }

public sealed record MayanPreviewResult(MayanPreviewKind Kind, byte[]? Bytes, string? ContentType);

/// <summary>Mayan could not be reached or answered with a server error; callers fail closed
/// with a retryable <c>document_store_unavailable</c> and never fall back to stale bytes.</summary>
public class MayanUnavailableException(string message, Exception? inner = null)
    : Exception(message, inner);

/// <summary>The request certainly did not create anything remotely (refused/DNS before send,
/// auth/throttle/4xx response): safe to try the upload again after backoff.</summary>
public sealed class MayanNotSentException(string message, Exception? inner = null)
    : MayanUnavailableException(message, inner);

/// <summary>Mayan answered 404 for the pinned document file: persistence drift, not an outage.</summary>
public sealed class MayanFileMissingException(string message, Exception? inner = null)
    : MayanUnavailableException(message, inner);

public interface IMayanClient
{
    Task<MayanDocumentType> EnsureDocumentTypeAsync(Guid applicationId, CancellationToken cancellationToken = default);
    Task<MayanDocumentType?> GetDocumentTypeAsync(long documentTypeId, CancellationToken cancellationToken = default);
    Task<long> EnsureMetadataTypeAsync(string name, string label, CancellationToken cancellationToken = default);
    Task EnsureMetadataTypeAttachedAsync(long documentTypeId, long metadataTypeId, CancellationToken cancellationToken = default);
    Task SetMetadataAsync(long documentId, long metadataTypeId, string value, CancellationToken cancellationToken = default);
    Task<long> UploadAsync(long documentTypeId, string label, string language, string fileName,
        string contentType, byte[] bytes, CancellationToken cancellationToken = default);
    Task<MayanDocumentInfo?> GetDocumentAsync(long documentId, CancellationToken cancellationToken = default);
    Task<MayanDocumentInfo?> FindByLabelAsync(string label, CancellationToken cancellationToken = default);
    Task<byte[]> DownloadFileAsync(long documentId, long fileId, int maxBytes,
        CancellationToken cancellationToken = default);
    Task<MayanPreviewResult> PreviewAsync(long documentId, long versionId,
        CancellationToken cancellationToken = default);
    /// <summary>The page image for one 1-based page of a pinned version (T8 signing preview).</summary>
    Task<byte[]?> PagePreviewAsync(long documentId, long versionId, int pageNumber, int maxBytes,
        CancellationToken cancellationToken = default);
    Task<IReadOnlyList<MayanVersionInfo>> VersionsAsync(long documentId,
        CancellationToken cancellationToken = default);
    Task<string> OcrTextAsync(long documentId, long versionId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<MayanSearchHit>> SearchAsync(string query, int take, long? documentTypeId = null,
        CancellationToken cancellationToken = default);
    Task<MayanDocumentDetails> DetailsAsync(long documentId, CancellationToken cancellationToken = default);
}

/// <summary>Minimal Mayan REST client over the standard library (ADR-0050): token auth,
/// bounded bodies and timeouts, origin-checked preview URLs. No Mayan URL or redirect is
/// ever returned to a browser.</summary>
public sealed class MayanClient : IMayanClient
{
    private const int MaxJsonBytes = 4 * 1024 * 1024;
    private readonly HttpClient http;
    private readonly MayanOptions options;
    private readonly SemaphoreSlim tokenGate = new(1, 1);
    private string? token;
    private Uri? baseUri;

    public MayanClient(HttpClient http, MayanOptions options)
    {
        this.http = http;
        this.options = options;
        if (options.Enabled)
            baseUri = new Uri(options.BaseUrl.TrimEnd('/') + "/");
    }

    private Uri Api(string path) => new(baseUri!, "api/v4/" + path.TrimStart('/'));

    private async Task<string> TokenAsync(CancellationToken cancellationToken)
    {
        if (token is not null) return token;
        await tokenGate.WaitAsync(cancellationToken);
        try
        {
            if (token is not null) return token;
            // The service identity's DRF API token is provisioned by mayan-setup (Mayan's OIDC
            // backend replaces password login, so the token cannot be obtained with a password).
            if (!string.IsNullOrEmpty(options.Token))
                return token = options.Token;
            if (!string.IsNullOrEmpty(options.TokenFile))
            {
                string fromFile;
                try
                {
                    fromFile = (await File.ReadAllTextAsync(options.TokenFile, cancellationToken)).Trim();
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
                    && !cancellationToken.IsCancellationRequested)
                {
                    throw new MayanNotSentException("Mayan service token file is unreadable.", exception);
                }
                if (fromFile.Length == 0)
                    throw new MayanNotSentException("Mayan service token file is empty.");
                return token = fromFile;
            }
            using var request = new HttpRequestMessage(HttpMethod.Post, Api("auth/token/obtain/"))
            {
                Content = new StringContent(JsonSerializer.Serialize(new
                {
                    username = options.Username,
                    password = options.Password,
                }), Encoding.UTF8, "application/json"),
            };
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            using var response = await SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
                throw new MayanNotSentException($"Mayan token request failed ({(int)response.StatusCode}).");
            using var body = await ReadJsonAsync(response, cancellationToken);
            token = body.RootElement.TryGetProperty("token", out var value) ? value.GetString() : null;
            if (string.IsNullOrEmpty(token))
                throw new MayanNotSentException("Mayan token response had no token.");
            return token;
        }
        finally
        {
            tokenGate.Release();
        }
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        try
        {
            return await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        }
        catch (HttpRequestException exception) when (exception.HttpRequestError
            is HttpRequestError.ConnectionError or HttpRequestError.NameResolutionError)
        {
            throw new MayanNotSentException("Mayan is unreachable.", exception);
        }
        catch (Exception exception) when (exception is HttpRequestException
            or TaskCanceledException or OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            throw new MayanUnavailableException("Mayan is unreachable.", exception);
        }
    }

    private async Task<HttpResponseMessage> SendAuthorizedAsync(Func<HttpRequestMessage> factory,
        CancellationToken cancellationToken)
    {
        var retriedAuth = false;
        for (var throttleAttempt = 0; ; throttleAttempt++)
        {
            var authToken = await TokenAsync(cancellationToken);
            using var request = factory();
            request.Headers.Authorization = new AuthenticationHeaderValue("Token", authToken);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            var response = await SendAsync(request, cancellationToken);
            // Mayan 4.12 throttles the REST API with 429 + Retry-After; back off and retry.
            if (response.StatusCode == HttpStatusCode.TooManyRequests && throttleAttempt < 5)
            {
                var wait = response.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(1);
                response.Dispose();
                await Task.Delay(wait > TimeSpan.FromSeconds(5) ? TimeSpan.FromSeconds(5) : wait,
                    cancellationToken);
                continue;
            }
            if (response.StatusCode == HttpStatusCode.Unauthorized && !retriedAuth)
            {
                response.Dispose();
                token = null;
                retriedAuth = true;
                continue;
            }
            if ((int)response.StatusCode >= 500)
            {
                var status = (int)response.StatusCode;
                response.Dispose();
                throw new MayanUnavailableException($"Mayan answered {status}.");
            }
            return response;
        }
    }

    private async Task<JsonDocument> ReadJsonAsync(HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream();
        return await ReadBodyAsync(async token =>
        {
            await using var stream = await response.Content.ReadAsStreamAsync(token);
            await CopyBoundedAsync(stream, buffer, MaxJsonBytes, token);
            buffer.Position = 0;
            return await JsonDocument.ParseAsync(buffer, cancellationToken: token);
        }, cancellationToken);
    }

    // A response is returned at headers (ResponseHeadersRead), so the client timeout no
    // longer covers body reads: bound every body read separately.
    private async Task<T> ReadBodyAsync<T>(Func<CancellationToken, Task<T>> read,
        CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(options.BodyTimeoutSeconds > 0
            ? options.BodyTimeoutSeconds : 30));
        try
        {
            return await read(timeout.Token);
        }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            throw new MayanUnavailableException("Mayan response body timed out.", exception);
        }
        catch (Exception exception) when ((exception is IOException or HttpRequestException or JsonException)
            && !cancellationToken.IsCancellationRequested)
        {
            throw new MayanUnavailableException("Mayan response body could not be read.", exception);
        }
    }

    private async Task<JsonDocument?> GetJsonAsync(string path, CancellationToken cancellationToken)
    {
        using var response = await SendAuthorizedAsync(() => new HttpRequestMessage(HttpMethod.Get, Api(path)),
            cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
            return null;
        if (!response.IsSuccessStatusCode)
            throw new MayanUnavailableException($"Mayan GET {path} failed ({(int)response.StatusCode}).");
        return await ReadJsonAsync(response, cancellationToken);
    }

    private async Task<JsonDocument> PostJsonAsync(string path, object body,
        CancellationToken cancellationToken, params HttpStatusCode[] accepted)
    {
        using var response = await SendAuthorizedAsync(() =>
        {
            var request = new HttpRequestMessage(HttpMethod.Post, Api(path))
            {
                Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"),
            };
            return request;
        }, cancellationToken);
        if (!response.IsSuccessStatusCode && !accepted.Contains(response.StatusCode))
            throw new MayanUnavailableException($"Mayan POST {path} failed ({(int)response.StatusCode}).");
        if (response.Content.Headers.ContentLength == 0 && response.StatusCode == HttpStatusCode.NoContent)
            return JsonDocument.Parse("{}");
        return await ReadJsonAsync(response, cancellationToken);
    }

    public async Task<MayanDocumentType> EnsureDocumentTypeAsync(Guid applicationId,
        CancellationToken cancellationToken = default)
    {
        var label = $"Genesis {applicationId:N}";
        // T24/#137: Mayan rejects a second POST for an existing label (400 "label already
        // exists"), so resolve the exact label before creating (the DB resolver should have
        // found it already; this covers a type created remotely or by an interrupted push).
        var existing = await FindDocumentTypeByLabelAsync(label, cancellationToken);
        if (existing is { } found)
        {
            if (!found.RetentionIsNull)
                throw new MayanUnavailableException("Mayan document type was found with non-null retention.");
            return found;
        }
        // Exactly the four retention fields, all null (Mayan defaults delete period/unit to 30 days).
        object body = new
        {
            label,
            trash_time_period = (int?)null,
            trash_time_unit = (string?)null,
            delete_time_period = (int?)null,
            delete_time_unit = (string?)null,
        };
        using var created = await PostJsonAsync("document_types/", body, cancellationToken);
        var type = ParseDocumentType(created.RootElement);
        if (!type.RetentionIsNull)
            throw new MayanUnavailableException("Mayan document type was created with non-null retention.");
        return type;
    }

    private async Task<MayanDocumentType?> FindDocumentTypeByLabelAsync(string label,
        CancellationToken cancellationToken)
    {
        // Bounded scan of the small document-type catalog avoids relying on an unverified
        // server-side label filter (T24); Mayan's default page size is 25.
        for (var page = 1; page <= 20; page++)
        {
            using var body = await GetJsonAsync(
                $"document_types/?page={page}&page_size=100", cancellationToken);
            if (body is null) return null;
            if (!body.RootElement.TryGetProperty("results", out var results)
                || results.ValueKind != JsonValueKind.Array)
                return null;
            var count = 0;
            foreach (var element in results.EnumerateArray())
            {
                count++;
                if (!element.TryGetProperty("label", out var value)
                    || !string.Equals(value.GetString(), label, StringComparison.Ordinal))
                    continue;
                return ParseDocumentType(element);
            }
            if (!body.RootElement.TryGetProperty("next", out var next)
                || next.ValueKind == JsonValueKind.Null || count == 0)
                return null;
        }
        return null;
    }

    public async Task<MayanDocumentType?> GetDocumentTypeAsync(long documentTypeId,
        CancellationToken cancellationToken = default)
    {
        using var body = await GetJsonAsync($"document_types/{documentTypeId}/", cancellationToken);
        return body is null ? null : ParseDocumentType(body.RootElement);
    }

    private static MayanDocumentType ParseDocumentType(JsonElement element) =>
        new(element.GetProperty("id").GetInt64(),
            element.TryGetProperty("label", out var label) ? label.GetString() ?? "" : "",
            IsNull(element, "trash_time_period") && IsNull(element, "trash_time_unit")
            && IsNull(element, "delete_time_period") && IsNull(element, "delete_time_unit"));

    private static bool IsNull(JsonElement element, string name) =>
        !element.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null;

    public async Task<long> EnsureMetadataTypeAsync(string name, string label,
        CancellationToken cancellationToken = default)
    {
        var existing = await FindPagedAsync("metadata_types/?page_size=100", "name", name, cancellationToken);
        if (existing is { } found) return found.GetProperty("id").GetInt64();
        using var created = await PostJsonAsync("metadata_types/", new { name, label }, cancellationToken,
            HttpStatusCode.BadRequest);
        if (created.RootElement.TryGetProperty("id", out var id) && id.TryGetInt64(out var value))
            return value;
        // A concurrent create won the race; look it up again.
        existing = await FindPagedAsync("metadata_types/?page_size=100", "name", name, cancellationToken);
        return existing is { } e
            ? e.GetProperty("id").GetInt64()
            : throw new MayanUnavailableException($"Mayan metadata type '{name}' could not be resolved.");
    }

    public async Task EnsureMetadataTypeAttachedAsync(long documentTypeId, long metadataTypeId,
        CancellationToken cancellationToken = default)
    {
        using var _ = await PostJsonAsync($"document_types/{documentTypeId}/metadata_types/",
            new { metadata_type_id = metadataTypeId, required = false }, cancellationToken,
            HttpStatusCode.BadRequest, HttpStatusCode.Conflict);
    }

    public async Task SetMetadataAsync(long documentId, long metadataTypeId, string value,
        CancellationToken cancellationToken = default)
    {
        using var _ = await PostJsonAsync($"documents/{documentId}/metadata/",
            new { metadata_type_id = metadataTypeId, value }, cancellationToken,
            HttpStatusCode.BadRequest);
    }

    public async Task<long> UploadAsync(long documentTypeId, string label, string language,
        string fileName, string contentType, byte[] bytes, CancellationToken cancellationToken = default)
    {
        var arguments = JsonSerializer.Serialize(new
        {
            document_type_id = documentTypeId,
            label,
            language,
            immediate_mode = true,
        });
        using var response = await SendAuthorizedAsync(() =>
        {
            // Fresh multipart content for every attempt: a retried request cannot reuse
            // content disposed by the prior attempt.
            var form = new MultipartFormDataContent();
            var file = new ByteArrayContent(bytes);
            file.Headers.ContentType = MediaTypeHeaderValue.Parse(
                string.IsNullOrWhiteSpace(contentType) ? "application/octet-stream" : contentType);
            form.Add(file, "file", fileName);
            form.Add(new StringContent(arguments, Encoding.UTF8, "application/json"), "arguments");
            return new HttpRequestMessage(HttpMethod.Post,
                Api($"sources/{options.SourceId}/actions/document_upload/execute/"))
            {
                Content = form,
            };
        }, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            // Any non-success HTTP answer (auth, throttle, 4xx) means no document was created.
            throw new MayanNotSentException($"Mayan upload failed ({(int)response.StatusCode}).");
        }
        using var body = await ReadJsonAsync(response, cancellationToken);
        if (body.RootElement.TryGetProperty("id", out var id) && id.TryGetInt64(out var documentId))
            return documentId;
        throw new MayanUnavailableException("Mayan upload response had no document id.");
    }

    public async Task<MayanDocumentInfo?> GetDocumentAsync(long documentId,
        CancellationToken cancellationToken = default)
    {
        using var body = await GetJsonAsync($"documents/{documentId}/", cancellationToken);
        return body is null ? null : ParseDocument(body.RootElement);
    }

    private static MayanDocumentInfo ParseDocument(JsonElement element)
    {
        long? fileId = null;
        if (element.TryGetProperty("file_latest", out var file) && file.ValueKind == JsonValueKind.Object
            && file.TryGetProperty("id", out var id) && id.TryGetInt64(out var value))
            fileId = value;
        long? versionId = null;
        if (element.TryGetProperty("version_active", out var version) && version.ValueKind == JsonValueKind.Object
            && version.TryGetProperty("id", out var vid) && vid.TryGetInt64(out var versionValue))
            versionId = versionValue;
        return new MayanDocumentInfo(
            element.GetProperty("id").GetInt64(),
            element.TryGetProperty("label", out var label) ? label.GetString() ?? "" : "",
            fileId, versionId);
    }

    public async Task<MayanDocumentInfo?> FindByLabelAsync(string label,
        CancellationToken cancellationToken = default)
    {
        var hits = await SearchAsync(label, 1000, null, cancellationToken);
        foreach (var hit in hits)
        {
            if (!string.Equals(hit.Label, label, StringComparison.Ordinal)) continue;
            var document = await GetDocumentAsync(hit.DocumentId, cancellationToken);
            if (document is not null && string.Equals(document.Label, label, StringComparison.Ordinal))
                return document;
        }
        return null;
    }

    public async Task<byte[]> DownloadFileAsync(long documentId, long fileId, int maxBytes,
        CancellationToken cancellationToken = default)
    {
        using var response = await SendAuthorizedAsync(() =>
            new HttpRequestMessage(HttpMethod.Get, Api($"documents/{documentId}/files/{fileId}/download/")),
            cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
            throw new MayanFileMissingException($"Mayan file {fileId} was not found.");
        if (!response.IsSuccessStatusCode)
            throw new MayanUnavailableException($"Mayan download failed ({(int)response.StatusCode}).");
        return await ReadBodyAsync(async token =>
        {
            using var buffer = new MemoryStream();
            await using var stream = await response.Content.ReadAsStreamAsync(token);
            await CopyBoundedAsync(stream, buffer, maxBytes, token);
            return buffer.ToArray();
        }, cancellationToken);
    }

    public async Task<byte[]?> PagePreviewAsync(long documentId, long versionId, int pageNumber,
        int maxBytes, CancellationToken cancellationToken = default)
    {
        if (pageNumber < 1) return null;
        using var body = await GetJsonAsync(
            $"documents/{documentId}/versions/{versionId}/pages/?page_size=100", cancellationToken);
        if (body is null || !body.RootElement.TryGetProperty("results", out var results))
            return null;
        var pages = results.EnumerateArray().ToArray();
        if (pages.Length == 0) return null;
        JsonElement selected = default;
        var found = false;
        foreach (var page in pages)
        {
            if (page.ValueKind == JsonValueKind.Object
                && page.TryGetProperty("number", out var number) && number.TryGetInt32(out var value)
                && value == pageNumber)
            {
                selected = page;
                found = true;
                break;
            }
        }
        if (!found && pageNumber <= pages.Length) selected = pages[pageNumber - 1];
        if (!found && selected.ValueKind != JsonValueKind.Object) return null;
        if (!selected.TryGetProperty("image_url", out var imageUrlElement)) return null;
        var imageUrl = imageUrlElement.GetString();
        if (!Uri.TryCreate(imageUrl, UriKind.Absolute, out var uri) || uri.Scheme != baseUri!.Scheme
            || !string.Equals(uri.Authority, baseUri.Authority, StringComparison.OrdinalIgnoreCase))
            throw new MayanUnavailableException("Mayan returned a preview URL outside its origin.");
        using var response = await SendAuthorizedAsync(() => new HttpRequestMessage(HttpMethod.Get, uri),
            cancellationToken);
        if (!response.IsSuccessStatusCode)
            throw new MayanUnavailableException($"Mayan page preview failed ({(int)response.StatusCode}).");
        return await ReadBodyAsync(async token =>
        {
            using var buffer = new MemoryStream();
            await using var stream = await response.Content.ReadAsStreamAsync(token);
            var chunk = new byte[64 * 1024];
            int read;
            while ((read = await stream.ReadAsync(chunk, token)) > 0)
            {
                if (buffer.Length + read > maxBytes) return Array.Empty<byte>();
                buffer.Write(chunk, 0, read);
            }
            return buffer.ToArray();
        }, cancellationToken) is { Length: > 0 } bytes ? bytes : null;
    }

    public async Task<MayanPreviewResult> PreviewAsync(long documentId, long versionId,
        CancellationToken cancellationToken = default)
    {
        using var body = await GetJsonAsync($"documents/{documentId}/versions/{versionId}/pages/?page_size=1",
            cancellationToken);
        if (body is null || !body.RootElement.TryGetProperty("results", out var results))
            return new MayanPreviewResult(MayanPreviewKind.NoPages, null, null);
        var pages = results.EnumerateArray().ToArray();
        if (pages.Length == 0 || !pages[0].TryGetProperty("image_url", out var imageUrlElement))
            return new MayanPreviewResult(MayanPreviewKind.NoPages, null, null);
        var imageUrl = imageUrlElement.GetString();
        // Never follow an off-origin URL Mayan returned; the origin must be the configured Mayan.
        if (!Uri.TryCreate(imageUrl, UriKind.Absolute, out var uri) || uri.Scheme != baseUri!.Scheme
            || !string.Equals(uri.Authority, baseUri.Authority, StringComparison.OrdinalIgnoreCase))
            throw new MayanUnavailableException("Mayan returned a preview URL outside its origin.");
        using var response = await SendAuthorizedAsync(() => new HttpRequestMessage(HttpMethod.Get, uri),
            cancellationToken);
        if (!response.IsSuccessStatusCode)
            throw new MayanUnavailableException($"Mayan preview failed ({(int)response.StatusCode}).");
        var bytes = await ReadBodyAsync(async token =>
        {
            using var buffer = new MemoryStream();
            await using var stream = await response.Content.ReadAsStreamAsync(token);
            await CopyBoundedAsync(stream, buffer, 16 * 1024 * 1024, token);
            return buffer.ToArray();
        }, cancellationToken);
        var contentType = response.Content.Headers.ContentType?.ToString() ?? "application/octet-stream";
        if (!contentType.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
            throw new MayanUnavailableException("Mayan preview was not an image.");
        return new MayanPreviewResult(MayanPreviewKind.Ok, bytes, contentType);
    }

    public async Task<IReadOnlyList<MayanVersionInfo>> VersionsAsync(long documentId,
        CancellationToken cancellationToken = default)
    {
        var versions = new List<MayanVersionInfo>();
        await ForEachPageAsync($"documents/{documentId}/versions/?page_size=100", item =>
        {
            versions.Add(new MayanVersionInfo(
                item.GetProperty("id").GetInt64(),
                item.TryGetProperty("timestamp", out var timestamp) && timestamp.ValueKind == JsonValueKind.String
                    && DateTimeOffset.TryParse(timestamp.GetString(), out var parsed) ? parsed : null,
                item.TryGetProperty("comment", out var comment) ? comment.GetString() ?? "" : "",
                item.TryGetProperty("active", out var active) && active.ValueKind == JsonValueKind.True));
            return true;
        }, cancellationToken);
        return versions;
    }

    public async Task<string> OcrTextAsync(long documentId, long versionId,
        CancellationToken cancellationToken = default)
    {
        var pageIds = new List<long>();
        await ForEachPageAsync($"documents/{documentId}/versions/{versionId}/pages/?page_size=100", item =>
        {
            pageIds.Add(item.GetProperty("id").GetInt64());
            return true;
        }, cancellationToken);
        var text = new StringBuilder();
        foreach (var pageId in pageIds)
        {
            using var body = await GetJsonAsync(
                $"documents/{documentId}/versions/{versionId}/pages/{pageId}/ocr/", cancellationToken);
            if (body is null) continue;
            if (body.RootElement.TryGetProperty("content", out var content)
                && content.ValueKind == JsonValueKind.String)
            {
                if (text.Length > 0) text.Append('\n');
                text.Append(content.GetString());
            }
        }
        return text.ToString();
    }

    public Task<IReadOnlyList<MayanSearchHit>> SearchAsync(string query, int take,
        long? documentTypeId = null, CancellationToken cancellationToken = default) =>
        SearchPagesAsync(query, take, documentTypeId, cancellationToken);

    private async Task<IReadOnlyList<MayanSearchHit>> SearchPagesAsync(string query, int take,
        long? documentTypeId, CancellationToken cancellationToken)
    {
        var hits = new List<MayanSearchHit>();
        var wanted = Math.Clamp(take, 1, 1000);
        var pageSize = Math.Min(100, wanted);
        // document_type__id restricts the Mayan query to this Application's document type;
        // _match_all=yes ANDs it with the text query (Mayan defaults to OR across fields).
        var scope = documentTypeId is { } typeId
            ? $"&document_type__id={typeId}&_match_all=yes" : "";
        string? next =
            $"search/documents.DocumentSearchResult/?q={Uri.EscapeDataString(query)}&page_size={pageSize}{scope}";
        while (next is not null && hits.Count < wanted)
        {
            using var body = await GetJsonAsync(next, cancellationToken);
            if (body is null) break;
            if (body.RootElement.TryGetProperty("results", out var results))
            {
                foreach (var item in results.EnumerateArray())
                {
                    if (hits.Count >= wanted) break;
                    if (item.TryGetProperty("id", out var id) && id.TryGetInt64(out var documentId))
                        hits.Add(new MayanSearchHit(documentId,
                            item.TryGetProperty("label", out var label) ? label.GetString() : null));
                }
            }
            next = null;
            if (body.RootElement.TryGetProperty("next", out var nextElement)
                && nextElement.ValueKind == JsonValueKind.String)
            {
                var nextUrl = nextElement.GetString();
                if (Uri.TryCreate(nextUrl, UriKind.Absolute, out var uri)
                    && uri.Scheme == baseUri!.Scheme
                    && string.Equals(uri.Authority, baseUri.Authority, StringComparison.OrdinalIgnoreCase)
                    && uri.AbsolutePath.StartsWith("/api/v4/", StringComparison.Ordinal))
                {
                    next = uri.PathAndQuery["/api/v4/".Length..];
                }
            }
        }
        return hits;
    }

    public async Task<MayanDocumentDetails> DetailsAsync(long documentId,
        CancellationToken cancellationToken = default)
    {
        using var docBody = await GetJsonAsync($"documents/{documentId}/", cancellationToken)
            ?? throw new MayanUnavailableException("Mayan document not found.");
        var doc = docBody.RootElement;
        var documentTypeId = doc.GetProperty("document_type").GetProperty("id").GetInt64();
        var label = doc.TryGetProperty("label", out var labelElement) ? labelElement.GetString() ?? "" : "";
        var language = doc.TryGetProperty("language", out var languageElement)
            ? languageElement.GetString() ?? "" : "";
        long? fileId = null;
        if (doc.TryGetProperty("file_latest", out var file) && file.ValueKind == JsonValueKind.Object
            && file.TryGetProperty("id", out var fid) && fid.TryGetInt64(out var fileValue))
            fileId = fileValue;

        var versions = await VersionsAsync(documentId, cancellationToken);

        var metadata = new List<MayanMetadataValue>();
        await ForEachPageAsync($"documents/{documentId}/metadata/?page_size=100", item =>
        {
            var type = item.TryGetProperty("metadata_type", out var metadataType) ? metadataType : default;
            metadata.Add(new MayanMetadataValue(
                type.ValueKind == JsonValueKind.Object && type.TryGetProperty("name", out var name)
                    ? name.GetString() ?? "" : "",
                type.ValueKind == JsonValueKind.Object && type.TryGetProperty("label", out var metaLabel)
                    ? metaLabel.GetString() ?? "" : "",
                item.TryGetProperty("value", out var value) && value.ValueKind == JsonValueKind.String
                    ? value.GetString() ?? "" : ""));
            return true;
        }, cancellationToken);

        var tags = new List<MayanTag>();
        await ForEachPageAsync($"documents/{documentId}/tags/?page_size=100", item =>
        {
            tags.Add(new MayanTag(
                item.TryGetProperty("label", out var tagLabel) ? tagLabel.GetString() ?? "" : "",
                item.TryGetProperty("color", out var color) && color.ValueKind == JsonValueKind.String
                    ? color.GetString() : null));
            return true;
        }, cancellationToken);

        using var typeBody = await GetJsonAsync($"document_types/{documentTypeId}/", cancellationToken)
            ?? throw new MayanUnavailableException("Mayan document type not found.");
        var typeElement = typeBody.RootElement;
        var retention = new MayanRetention(
            NullableInt(typeElement, "trash_time_period"),
            NullableString(typeElement, "trash_time_unit"),
            NullableInt(typeElement, "delete_time_period"),
            NullableString(typeElement, "delete_time_unit"));

        var signatures = new List<MayanSignature>();
        if (fileId is { } fileIdValue)
        {
            await ForEachPageAsync($"documents/{documentId}/files/{fileIdValue}/signatures/detached/?page_size=100",
                item =>
                {
                    signatures.Add(new MayanSignature(
                        NullableString(item, "signature_id"),
                        NullableString(item, "filename"),
                        item.TryGetProperty("signature_file", out var status) && status.ValueKind != JsonValueKind.Null
                            ? status.ValueKind switch
                            {
                                JsonValueKind.String => status.GetString(),
                                _ => status.ToString(),
                            } : null));
                    return true;
                }, cancellationToken);
        }

        return new MayanDocumentDetails(label, language, documentTypeId, fileId, versions, metadata,
            tags, retention, signatures);
    }

    private static int? NullableInt(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number
            && value.TryGetInt32(out var parsed) ? parsed : null;

    private static string? NullableString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;

    private async Task<JsonElement?> FindPagedAsync(string path, string field, string value,
        CancellationToken cancellationToken)
    {
        JsonElement? match = null;
        await ForEachPageAsync(path, item =>
        {
            if (item.TryGetProperty(field, out var candidate) && candidate.GetString() == value)
            {
                match = item.Clone();
                return false;
            }
            return true;
        }, cancellationToken);
        return match;
    }

    private async Task ForEachPageAsync(string path, Func<JsonElement, bool> onItem,
        CancellationToken cancellationToken)
    {
        string? next = path;
        while (next is not null)
        {
            using var body = await GetJsonAsync(next, cancellationToken);
            if (body is null) return;
            if (body.RootElement.TryGetProperty("results", out var results))
            {
                foreach (var item in results.EnumerateArray())
                {
                    if (!onItem(item)) return;
                }
            }
            next = null;
            if (body.RootElement.TryGetProperty("next", out var nextElement)
                && nextElement.ValueKind == JsonValueKind.String)
            {
                // Paging URLs are Mayan-absolute; keep only path + query against our origin.
                var nextUrl = nextElement.GetString();
                if (Uri.TryCreate(nextUrl, UriKind.Absolute, out var uri)
                    && uri.Scheme == baseUri!.Scheme
                    && string.Equals(uri.Authority, baseUri.Authority, StringComparison.OrdinalIgnoreCase)
                    && uri.AbsolutePath.StartsWith("/api/v4/", StringComparison.Ordinal))
                {
                    next = uri.PathAndQuery["/api/v4/".Length..];
                }
            }
        }
    }

    private static async Task CopyBoundedAsync(Stream source, Stream target, int maxBytes,
        CancellationToken cancellationToken)
    {
        var chunk = new byte[64 * 1024];
        int read;
        try
        {
            while ((read = await source.ReadAsync(chunk, cancellationToken)) > 0)
            {
                if (target.Length + read > maxBytes)
                    throw new MayanUnavailableException("Mayan response exceeded the size limit.");
                target.Write(chunk, 0, read);
            }
        }
        catch (Exception exception) when (exception is IOException or HttpRequestException
            or OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            throw new MayanUnavailableException("Mayan response stream failed.", exception);
        }
    }
}
