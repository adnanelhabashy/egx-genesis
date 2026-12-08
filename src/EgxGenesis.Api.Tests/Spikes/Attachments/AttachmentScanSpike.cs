// Phase 0 gate P10 spike (issue #51): a minimal upload → type-check → quarantine →
// ClamAV scan → gated download pipeline over real infrastructure.
//
// This is a proof of ADR-0028, not product code: private object storage is a
// temp directory, the registry is in-memory, and the scan runs inline in the
// background of an upload. What it proves is the ordering of the gates: nothing
// is openable until a clean verdict exists, and no verdict can be forged by the
// uploader. Zero new packages: the clamd INSTREAM protocol is ~40 lines.

using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace EgxGenesis.Api.Tests.Spikes.Attachments;

/// <summary>
/// Phase 0 gate P10 spike: upload → content-signature type check → quarantine →
/// ClamAV scan → gated download, over the real ClamAV container.
/// </summary>
public class AttachmentScanSpike : IAsyncLifetime
{
    public const string StatusPendingScan = "PendingScan";
    public const string StatusClean = "Clean";
    public const string StatusInfected = "Infected";
    private readonly string _clamdHost;
    private readonly int _clamdPort;

    /// <summary>Default fixture: the ClamAV container from compose.yml.</summary>
    public AttachmentScanSpike() : this("127.0.0.1", 3310) { }

    protected AttachmentScanSpike(string clamdHost, int clamdPort)
    {
        _clamdHost = clamdHost;
        _clamdPort = clamdPort;
    }

    public const int MaxBytes = 10 * 1024 * 1024;

    /// <summary>The industry-standard antivirus test string (68 printable bytes, not malware).</summary>
    public const string EicarTestString =
        "X5O!P%@AP[4\\PZX54(P^)7CC)7}$EICAR-STANDARD-ANTIVIRUS-TEST-FILE!$H+H*";

    private sealed record Attachment(Guid Id, string FileName, byte[] Bytes)
    {
        public string Status { get; init; } = StatusPendingScan;
        public string? Signature { get; init; }
        public bool ScanFailed { get; init; }
    }

    /// <summary>
    /// Test orchestration for observing the pending window: a warm clamd answers in
    /// single-digit milliseconds, faster than any follow-up request. Holding the scan
    /// simulates real-world scan latency so "unopenable before the verdict" is
    /// deterministic. Open by default (no hold).
    /// </summary>
    private TaskCompletionSource _scanGate = Completed();

    private static TaskCompletionSource Completed()
    {
        var source = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        source.SetResult();
        return source;
    }

    public void HoldScans() => _scanGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

    public void ReleaseScans() => _scanGate.TrySetResult();

    private readonly string _appId = "app-disclosures";
    private readonly ConcurrentDictionary<Guid, Attachment> _attachments = new();
    private readonly string _quarantineRoot = Path.Combine(Path.GetTempPath(), $"egx_p10_{Guid.NewGuid():N}");
    private WebApplication? _app;
    private HttpClient? _client;

    public int QuarantinedFileCount => Directory.EnumerateFiles(_quarantineRoot, "*", SearchOption.AllDirectories).Count();

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_quarantineRoot);
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.Logging.AddSimpleConsole();
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        var app = builder.Build();

        app.MapPost("/attachments", async (HttpContext context) =>
        {
            var form = await context.Request.ReadFormAsync();
            var file = form.Files.SingleOrDefault();
            if (file is null || file.Length == 0)
                return Results.BadRequest("A file part named 'file' is required.");
            if (file.Length > MaxBytes)
                return Results.StatusCode(StatusCodes.Status413RequestEntityTooLarge);

            await using var stream = file.OpenReadStream();
            using var buffered = new MemoryStream();
            await stream.CopyToAsync(buffered);
            var bytes = buffered.ToArray();

            if (SniffContentType(bytes) is null)
                return Results.StatusCode(StatusCodes.Status415UnsupportedMediaType);

            // Land in quarantine first; the verdict — and only the verdict — opens it.
            var attachment = new Attachment(Guid.NewGuid(), file.FileName, bytes);
            var quarantinePath = QuarantinePath(attachment.Id);
            Directory.CreateDirectory(Path.GetDirectoryName(quarantinePath)!);
            await File.WriteAllBytesAsync(quarantinePath, bytes);
            _attachments[attachment.Id] = attachment;
            _ = ScanInBackgroundAsync(attachment.Id);
            return Results.Created($"/attachments/{attachment.Id}",
                new { attachment.Id, Status = attachment.Status, attachment.FileName });
        });

        app.MapGet("/attachments/{id:guid}", (Guid id) =>
        {
            if (!_attachments.TryGetValue(id, out var attachment))
                return Results.NotFound();
            return attachment.Status switch
            {
                StatusClean => Results.File(attachment.Bytes, "application/octet-stream", attachment.FileName),
                _ => Results.Json(
                    new { attachment.Status, attachment.Signature },
                    statusCode: StatusCodes.Status403Forbidden),
            };
        });

        app.MapGet("/attachments/{id:guid}/status", (Guid id) =>
        {
            if (!_attachments.TryGetValue(id, out var attachment))
                return Results.NotFound();
            return Results.Json(new { attachment.Status, attachment.Signature, attachment.ScanFailed });
        });

        await app.StartAsync();
        _app = app;
        _client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
    }

    public virtual async Task DisposeAsync()
    {
        _client?.Dispose();
        if (_app is not null)
            await _app.StopAsync();
        if (Directory.Exists(_quarantineRoot))
            Directory.Delete(_quarantineRoot, recursive: true);
    }

    // --- Test-facing surface -------------------------------------------------

    public async Task<UploadResult> UploadAsync(string fileName, byte[] bytes)
    {
        using var form = new MultipartFormDataContent();
        using var content = new ByteArrayContent(bytes);
        form.Add(content, "file", fileName);
        using var response = await _client!.PostAsync("/attachments", form);
        Guid? id = null;
        if (response.IsSuccessStatusCode)
        {
            var body = await response.Content.ReadFromJsonAsync<UploadBody>();
            id = body?.Id;
        }
        return new UploadResult(response.StatusCode, id);
    }

    public async Task<DownloadResult> DownloadAsync(Guid id)
    {
        using var response = await _client!.GetAsync($"/attachments/{id}");
        if (!response.IsSuccessStatusCode)
        {
            var body = await response.Content.ReadFromJsonAsync<BlockedBody>();
            return new DownloadResult(response.StatusCode, body?.Status, null);
        }
        return new DownloadResult(response.StatusCode, StatusClean, await response.Content.ReadAsByteArrayAsync());
    }

    public async Task<StatusResult> StatusAsync(Guid id) =>
        await _client!.GetFromJsonAsync<StatusResult>($"/attachments/{id}/status") ?? throw new InvalidOperationException();

    public Task WaitUntilScannedAsync(Guid id) => WaitUntilAsync(async () =>
    {
        var status = await StatusAsync(id);
        Assert.False(status.ScanFailed, $"Scanner failed for Attachment {id}.");
        return status.Status != StatusPendingScan;
    },
        timeout: TimeSpan.FromSeconds(120), description: $"scan verdict for attachment {id}");

    public Task WaitUntilScanFailedAsync(Guid id) => WaitUntilAsync(async () =>
        (await StatusAsync(id)).ScanFailed,
        timeout: TimeSpan.FromSeconds(30), description: $"scan failure for attachment {id}");

    public bool IsQuarantined(Guid id) => File.Exists(QuarantinePath(id));

    // --- Content signature (ADR-0028: the bytes, never the name) -------------

    /// <summary>Allowlisted types: PDF, PNG, JPEG, GIF, DOCX, and XLSX.</summary>
    private static string? SniffContentType(byte[] bytes) =>
        bytes switch
        {
            [0x25, 0x50, 0x44, 0x46, 0x2D, ..] => "application/pdf",                // %PDF-
            [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, ..] => "image/png",    // PNG magic
            [0xFF, 0xD8, 0xFF, ..] => "image/jpeg",                                 // JPEG SOI
            [0x47, 0x49, 0x46, 0x38, 0x37 or 0x39, 0x61, ..] => "image/gif",       // GIF87a / GIF89a
            [0x50, 0x4B, 0x03, 0x04, ..] => SniffOfficePackage(bytes),
            _ => null,
        };

    private static string? SniffOfficePackage(byte[] bytes)
    {
        const string relationshipType = "http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument";
        const string strictRelationshipType = "http://purl.oclc.org/ooxml/officeDocument/relationships/officeDocument";
        XNamespace relationships = "http://schemas.openxmlformats.org/package/2006/relationships";
        XNamespace contentTypes = "http://schemas.openxmlformats.org/package/2006/content-types";
        try
        {
            using var stream = new MemoryStream(bytes);
            using var archive = new ZipArchive(stream, ZipArchiveMode.Read);
            var packageRelationships = ReadPackageMetadata(archive, "_rels/.rels");
            if (packageRelationships?.Name != relationships + "Relationships")
                return null;
            var officeParts = packageRelationships.Elements(relationships + "Relationship")
                .Where(element => (string?)element.Attribute("Type") is relationshipType or strictRelationshipType)
                .Take(2)
                .ToArray();
            if (officeParts is not [var relationship] || (string?)relationship.Attribute("TargetMode") is not (null or "Internal"))
                return null;

            var target = ((string?)relationship.Attribute("Target"))?.TrimStart('/');
            if (string.IsNullOrWhiteSpace(target) || FindPart(archive, target) is not { } mainPart)
                return null;

            var types = ReadPackageMetadata(archive, "[Content_Types].xml");
            if (types?.Name != contentTypes + "Types")
                return null;
            var declaredTypes = types.Elements(contentTypes + "Override")
                .Where(element => (string?)element.Attribute("PartName") == "/" + target)
                .Select(element => (string?)element.Attribute("ContentType"))
                .Take(2)
                .ToArray();
            if (declaredTypes is not [var declaredType])
                return null;

            using var partStream = mainPart.Open();
            using var reader = XmlReader.Create(partStream, PackageXmlSettings);
            reader.MoveToContent();
            return (declaredType, reader.LocalName, reader.NamespaceURI) switch
            {
                ("application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml", "document",
                    "http://schemas.openxmlformats.org/wordprocessingml/2006/main" or "http://purl.oclc.org/ooxml/wordprocessingml/main")
                    => "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
                ("application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml", "workbook",
                    "http://schemas.openxmlformats.org/spreadsheetml/2006/main" or "http://purl.oclc.org/ooxml/spreadsheetml/main")
                    => "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
                _ => null,
            };
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or XmlException or NotSupportedException)
        {
            return null;
        }
    }

    private static ZipArchiveEntry? FindPart(ZipArchive archive, string name) =>
        archive.Entries.Where(entry => entry.FullName == name).Take(2).ToArray() is [var part] ? part : null;

    private static XElement? ReadPackageMetadata(ZipArchive archive, string name)
    {
        var part = FindPart(archive, name);
        if (part is null)
            return null;
        using var stream = part.Open();
        using var reader = XmlReader.Create(stream, PackageXmlSettings);
        return XDocument.Load(reader).Root;
    }

    private static readonly XmlReaderSettings PackageXmlSettings = new()
    {
        DtdProcessing = DtdProcessing.Prohibit,
        MaxCharactersInDocument = 256 * 1024,
    };

    // --- Scan pipeline -------------------------------------------------------

    private async Task ScanInBackgroundAsync(Guid id)
    {
        await _scanGate.Task;
        var attachment = _attachments[id];
        try
        {
            var (infected, signature) = await ClamDInstreamScanAsync(attachment.Bytes);
            _attachments[id] = attachment with
            {
                Status = infected ? StatusInfected : StatusClean,
                Signature = infected ? signature : null,
            };
        }
        catch (Exception ex) when (ex is SocketException or IOException or OperationCanceledException)
        {
            // Scan outage or scanner error: no verdict, no opening. Fail closed;
            // the Attachment stays PendingScan (ADR-0028).
            _app!.Logger.LogWarning(ex, "Scan failed for Attachment {AttachmentId}", id);
            _attachments[id] = attachment with { ScanFailed = true };
        }
    }

    /// <summary>
    /// clamd INSTREAM over raw TCP: 4-byte big-endian length-prefixed chunks,
    /// a zero length to finish, then one NUL-terminated verdict ("stream: OK" or
    /// "stream: &lt;signature&gt; FOUND"). No client library needed.
    /// </summary>
    private async Task<(bool Infected, string Signature)> ClamDInstreamScanAsync(byte[] bytes)
    {
        using var client = new TcpClient();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var cancellationToken = timeout.Token;
        await client.ConnectAsync(_clamdHost, _clamdPort, cancellationToken);
        await using var stream = client.GetStream();

        await stream.WriteAsync("zINSTREAM\0"u8.ToArray(), cancellationToken);
        const int chunkSize = 64 * 1024;
        var length = new byte[sizeof(uint)];
        for (var offset = 0; offset < bytes.Length; offset += chunkSize)
        {
            var chunk = bytes.AsMemory(offset, Math.Min(chunkSize, bytes.Length - offset));
            BinaryPrimitives.WriteUInt32BigEndian(length, (uint)chunk.Length);
            await stream.WriteAsync(length, cancellationToken);
            await stream.WriteAsync(chunk, cancellationToken);
        }
        BinaryPrimitives.WriteUInt32BigEndian(length, 0);
        await stream.WriteAsync(length, cancellationToken);

        var verdict = await ReadClamdVerdictAsync(stream, cancellationToken);
        if (!verdict.StartsWith("stream: ", StringComparison.Ordinal))
            throw new IOException($"Unexpected clamd verdict: '{verdict}'");
        var body = verdict["stream: ".Length..];
        if (body == "OK")
            return (false, "");
        if (body.EndsWith(" FOUND", StringComparison.Ordinal))
            return (true, body[..^" FOUND".Length]);
        throw new IOException($"clamd scan error: '{verdict}'");
    }

    internal static async Task<string> ReadClamdVerdictAsync(Stream stream, CancellationToken cancellationToken)
    {
        var reply = new byte[1024];
        var length = 0;
        while (length < reply.Length)
        {
            var count = await stream.ReadAsync(reply.AsMemory(length), cancellationToken);
            if (count == 0)
                throw new IOException("clamd disconnected before the verdict terminator.");
            var terminator = Array.IndexOf(reply, (byte)0, length, count);
            if (terminator >= 0)
                return Encoding.ASCII.GetString(reply, 0, terminator);
            length += count;
        }
        throw new IOException("clamd verdict exceeded the reply limit.");
    }

    // --- Helpers -------------------------------------------------------------

    private string QuarantinePath(Guid id) => Path.Combine(_quarantineRoot, _appId, id.ToString("N"));

    private static async Task WaitUntilAsync(Func<Task<bool>> predicate, TimeSpan timeout, string description)
    {
        using var cts = new CancellationTokenSource(timeout);
        while (!await predicate())
        {
            try
            {
                await Task.Delay(200, cts.Token);
            }
            catch (TaskCanceledException)
            {
                Assert.Fail($"Timed out waiting for {description}.");
            }
        }
    }

    /// <summary>A minimal single-page PDF fixture whose content stream carries the text.</summary>
    public static byte[] MinimalPdf(string text)
    {
        // The EICAR string must survive byte-for-byte for the signature to match,
        // so keep it raw in the content stream.
        var eicar = text == EicarTestString;
        var escaped = text.Replace("\\", "\\\\").Replace("(", "\\(").Replace(")", "\\)");
        var content = eicar ? text : $"BT /F1 12 Tf 72 720 Td ({escaped}) Tj ET";
        var body = $"""
            %PDF-1.4
            1 0 obj
            << /Type /Catalog /Pages 2 0 R >>
            endobj
            2 0 obj
            << /Type /Pages /Kids [3 0 R] /Count 1 >>
            endobj
            3 0 obj
            << /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Contents 4 0 R /Resources << /Font << /F1 5 0 R >> >> >>
            endobj
            5 0 obj
            << /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>
            endobj
            4 0 obj
            << /Length {System.Text.Encoding.ASCII.GetByteCount(content)} >>
            stream
            {content}
            endstream
            endobj
            trailer
            << /Root 1 0 R /Size 6 >>
            """;
        return System.Text.Encoding.ASCII.GetBytes(body);
    }

    public record UploadResult(HttpStatusCode StatusCode, Guid? Id);
    public record DownloadResult(HttpStatusCode StatusCode, string? Status, byte[]? Bytes);
    public record StatusResult(string Status, string? Signature, bool ScanFailed);

    private sealed record UploadBody(Guid Id);
    private sealed record BlockedBody(string? Status);
}
