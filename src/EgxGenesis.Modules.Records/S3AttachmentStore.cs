using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;

namespace EgxGenesis.Modules.Records;

/// <summary>SeaweedFS S3 settings (ADR-0046): the private, Application-scoped object store
/// the quarantine and clean Attachment bytes live in.</summary>
public sealed record AttachmentStoreOptions(Uri Endpoint, string Bucket, string Region,
    string AccessKey, string SecretKey);

/// <summary>
/// A minimal S3 client (PUT/GET/DELETE, path-style, SigV4) over the standard library, so the
/// platform adds no storage SDK dependency (ADR-0050). Only the Attachment store's own keys
/// are addressed; the bucket is created on first use.
/// </summary>
public sealed class S3AttachmentStore : IAttachmentStore, IDisposable
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(30) };
    private readonly AttachmentStoreOptions options;
    private readonly SemaphoreSlim bucketGate = new(1, 1);
    private bool bucketReady;

    public S3AttachmentStore(AttachmentStoreOptions options)
    {
        if (string.IsNullOrWhiteSpace(options.Bucket))
            throw new ArgumentException("An Attachment bucket is required.", nameof(options));
        this.options = options;
    }

    public async Task PutAsync(string key, Stream content, CancellationToken cancellationToken = default)
    {
        await using var buffer = new MemoryStream();
        await content.CopyToAsync(buffer, cancellationToken);
        var bytes = buffer.ToArray();
        await EnsureBucketAsync(cancellationToken);
        using var response = await SendAsync(HttpMethod.Put, ObjectPath(options.Bucket, key), bytes,
            cancellationToken);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException(
                $"Attachment store PUT failed with {(int)response.StatusCode}.");
    }

    public async Task<Stream?> OpenAsync(string key, CancellationToken cancellationToken = default)
    {
        using var response = await SendAsync(HttpMethod.Get, ObjectPath(options.Bucket, key), null,
            cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
            return null;
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException(
                $"Attachment store GET failed with {(int)response.StatusCode}.");
        // The bytes stay in memory: an Attachment is capped at 10 MiB and the caller needs a
        // stream that outlives the response.
        await using var body = await response.Content.ReadAsStreamAsync(cancellationToken);
        var buffer = new MemoryStream();
        await body.CopyToAsync(buffer, cancellationToken);
        buffer.Position = 0;
        return buffer;
    }

    public async Task DeleteAsync(string key, CancellationToken cancellationToken = default)
    {
        using var response = await SendAsync(HttpMethod.Delete, ObjectPath(options.Bucket, key), null,
            cancellationToken);
        // Deleting an absent object is already the desired state.
        if (response.StatusCode != HttpStatusCode.NotFound && !response.IsSuccessStatusCode)
            throw new HttpRequestException(
                $"Attachment store DELETE failed with {(int)response.StatusCode}.");
    }

    private async Task EnsureBucketAsync(CancellationToken cancellationToken)
    {
        if (bucketReady) return;
        await bucketGate.WaitAsync(cancellationToken);
        try
        {
            if (bucketReady) return;
            using var response = await SendAsync(HttpMethod.Put, "/" + Escape(options.Bucket), [],
                cancellationToken);
            // 200/409 (owned or someone else's) both mean the bucket exists; 403 means it
            // exists and this identity may not create it, which PUT/GET may still allow.
            if (!response.IsSuccessStatusCode && response.StatusCode != HttpStatusCode.Conflict
                && response.StatusCode != HttpStatusCode.Forbidden)
                throw new HttpRequestException(
                    $"Attachment bucket creation failed with {(int)response.StatusCode}.");
            bucketReady = true;
        }
        finally
        {
            bucketGate.Release();
        }
    }

    private static string ObjectPath(string bucket, string key) =>
        "/" + Escape(bucket) + "/" + string.Join('/', key.Split('/').Select(Escape));

    // RFC 3986: every segment is escaped, slashes stay separators.
    private static string Escape(string segment) => Uri.EscapeDataString(segment);

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, byte[]? body,
        CancellationToken cancellationToken)
    {
        var payloadHash = Convert.ToHexStringLower(SHA256.HashData(body ?? []));
        var now = DateTime.UtcNow;
        var date = now.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        var timestamp = now.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
        var host = options.Endpoint.Authority;
        const string signedHeaders = "host;x-amz-content-sha256;x-amz-date";
        var canonicalHeaders = $"host:{host}\nx-amz-content-sha256:{payloadHash}\nx-amz-date:{timestamp}\n";
        var canonicalRequest = $"{method.Method}\n{path}\n\n{canonicalHeaders}\n{signedHeaders}\n{payloadHash}";
        var scope = $"{date}/{options.Region}/s3/aws4_request";
        var stringToSign = $"AWS4-HMAC-SHA256\n{timestamp}\n{scope}\n" +
            Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonicalRequest)));
        var signature = Convert.ToHexStringLower(Hmac(SigningKey(date),
            Encoding.UTF8.GetBytes(stringToSign)));

        using var request = new HttpRequestMessage(method, new Uri(options.Endpoint, path));
        request.Headers.Host = host;
        request.Headers.TryAddWithoutValidation("x-amz-date", timestamp);
        request.Headers.TryAddWithoutValidation("x-amz-content-sha256", payloadHash);
        request.Headers.Authorization = new AuthenticationHeaderValue("AWS4-HMAC-SHA256",
            $"Credential={options.AccessKey}/{scope}, SignedHeaders={signedHeaders}, Signature={signature}");
        if (body is not null)
        {
            request.Content = new ByteArrayContent(body);
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        }
        return await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
    }

    private byte[] SigningKey(string date)
    {
        var key = Hmac(Encoding.UTF8.GetBytes("AWS4" + options.SecretKey),
            Encoding.UTF8.GetBytes(date));
        key = Hmac(key, Encoding.UTF8.GetBytes(options.Region));
        key = Hmac(key, "s3"u8.ToArray());
        return Hmac(key, "aws4_request"u8.ToArray());
    }

    private static byte[] Hmac(byte[] key, byte[] data) => HMACSHA256.HashData(key, data);

    public void Dispose() => bucketGate.Dispose();
}
