// Phase 0 gate P10 spike (issue #51): a minimal upload → type-check → quarantine →
// ClamAV scan → gated download pipeline over real infrastructure.
//
// This is a proof of ADR-0028, not product code: private object storage is a
// temp directory, the registry is in-memory, and the scan runs inline in the
// background of an upload. What it proves is the ordering of the gates: nothing
// is openable until a clean verdict exists, and no verdict can be forged by the
// uploader. Zero new packages: the clamd INSTREAM protocol is ~40 lines.

using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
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

    private readonly record struct Attachment(Guid Id, string FileName, byte[] Bytes, string Status, string? Signature, int ScanAttempts);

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
    private readonly Dictionary<Guid, Attachment> _attachments = [];
    private readonly string _quarantineRoot = Path.Combine(Path.GetTempPath(), $"egx_p10_{Guid.NewGuid():N}");
    private WebApplication? _app;
    private HttpClient? _client;

    public int QuarantinedFileCount => Directory.EnumerateFiles(_quarantineRoot, "*", SearchOption.AllDirectories).Count();

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_quarantineRoot);
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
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
            var attachment = new Attachment(Guid.NewGuid(), file.FileName, bytes, StatusPendingScan, null, 0);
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
            return Results.Json(new { attachment.Status, attachment.Signature, attachment.ScanAttempts });
        });

        await app.StartAsync();
        _app = app;
        _client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
    }

    public async Task DisposeAsync()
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
        var response = await _client!.PostAsync("/attachments", form);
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
        var response = await _client!.GetAsync($"/attachments/{id}");
        if (!response.IsSuccessStatusCode)
        {
            var body = await response.Content.ReadFromJsonAsync<BlockedBody>();
            return new DownloadResult(response.StatusCode, body?.Status, null);
        }
        return new DownloadResult(response.StatusCode, "Clean", await response.Content.ReadAsByteArrayAsync());
    }

    public async Task<StatusResult> StatusAsync(Guid id) =>
        await _client!.GetFromJsonAsync<StatusResult>($"/attachments/{id}/status") ?? throw new InvalidOperationException();

    public Task WaitUntilScannedAsync(Guid id) => WaitUntilAsync(async () =>
        (await StatusAsync(id)).Status != StatusPendingScan,
        timeout: TimeSpan.FromSeconds(120), description: $"scan verdict for attachment {id}");

    public Task WaitUntilScanAttemptedAsync(Guid id) => WaitUntilAsync(async () =>
        (await StatusAsync(id)).ScanAttempts >= 1,
        timeout: TimeSpan.FromSeconds(30), description: $"first scan attempt for attachment {id}");

    public bool IsQuarantined(Guid id) => File.Exists(QuarantinePath(id));

    // --- Content signature (ADR-0028: the bytes, never the name) -------------

    /// <summary>Allowlisted real types: PDF, PNG, JPEG, GIF, OOXML (DOCX/XLSX, both ZIP-based).</summary>
    private static string? SniffContentType(byte[] bytes) =>
        bytes switch
        {
            [0x25, 0x50, 0x44, 0x46, ..] => "application/pdf",                      // %PDF-
            [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, ..] => "image/png",    // PNG magic
            [0xFF, 0xD8, 0xFF, ..] => "image/jpeg",                                 // JPEG SOI
            [0x47, 0x49, 0x46, 0x38, ..] => "image/gif",                            // GIF8
            [0x50, 0x4B, 0x03, 0x04, ..] => IsOoxml(bytes) ? "application/ooxml" : null, // PK..
            _ => null,
        };

    /// <summary>OOXML packages carry [Content_Types].xml in their first local file entries.</summary>
    private static bool IsOoxml(byte[] bytes)
    {
        var probe = "[Content_Types].xml"u8;
        // A truncated ZIP (PK magic but shorter than a local header) is not OOXML.
        if (bytes.Length <= 30)
            return false;
        var window = bytes.AsSpan(30, Math.Min(bytes.Length - 30, 512));
        return window.IndexOf(probe) >= 0;
    }

    // --- Scan pipeline -------------------------------------------------------

    private async Task ScanInBackgroundAsync(Guid id)
    {
        await _scanGate.Task;
        var attachment = _attachments[id];
        _attachments[id] = attachment with { ScanAttempts = attachment.ScanAttempts + 1 };
        try
        {
            var (infected, signature) = await ClamDInstreamScanAsync(attachment.Bytes);
            var current = _attachments[id];
            _attachments[id] = current with
            {
                Status = infected ? StatusInfected : StatusClean,
                Signature = infected ? signature : null,
            };
        }
        catch (Exception ex)
        {
            // Scan outage or scanner error: no verdict, no opening. Fail closed;
            // the Attachment stays PendingScan (ADR-0028), with the reason
            // surfaced for the uploader and the operator.
            _attachments[id] = _attachments[id] with { Signature = $"scan-error: {ex.GetType().Name}: {ex.Message}" };
        }
    }

    /// <summary>
    /// clamd INSTREAM over raw TCP: 4-byte big-endian length-prefixed chunks,
    /// a zero length to finish, then one verdict line ("stream: OK" or
    /// "stream: &lt;signature&gt; FOUND"). No client library needed.
    /// </summary>
    private async Task<(bool Infected, string Signature)> ClamDInstreamScanAsync(byte[] bytes)
    {
        using var client = new TcpClient();
        await client.ConnectAsync(_clamdHost, _clamdPort);
        await using var stream = client.GetStream();

        // The clamd TCP protocol is command-based: the session opens with the
        // null-terminated INSTREAM command, then the chunks follow.
        await stream.WriteAsync("zINSTREAM\0"u8.ToArray());

        foreach (var chunk in bytes.Chunk(64 * 1024))
        {
            stream.Write(BitConverter.GetBytes(Convert.ToUInt32(chunk.Length)).Reverse().ToArray());
            await stream.WriteAsync(chunk);
        }
        await stream.WriteAsync(BitConverter.GetBytes(0u).Reverse().ToArray());
        await stream.FlushAsync();

        // clamd answers with one line and keeps the session open, so read the
        // line — never wait for EOF.
        using var reader = new StreamReader(stream, System.Text.Encoding.ASCII, bufferSize: 1024, leaveOpen: true);
        var verdict = (await reader.ReadLineAsync() ?? "").Trim('\0', '\r', '\n', ' ');
        if (!verdict.StartsWith("stream: ", StringComparison.Ordinal))
            throw new IOException($"Unexpected clamd verdict: '{verdict}'");
        var body = verdict["stream: ".Length..];
        if (body == "OK")
            return (false, "");
        if (body.EndsWith(" FOUND", StringComparison.Ordinal))
            return (true, body[..^" FOUND".Length]);
        throw new IOException($"clamd scan error: '{verdict}'");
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

    /// <summary>A structurally valid single-page PDF whose content stream carries the text.</summary>
    public static byte[] MinimalPdf(string text)
    {
        // The EICAR string must survive byte-for-byte for the signature to match,
        // so it rides as a header comment (raw, spec-legal) instead of inside a
        // PDF string literal, which would escape its parentheses and backslash.
        var eicar = text == EicarTestString;
        var headerComment = eicar ? $"\n%{text}\n" : "\n";
        var content = eicar ? text : text.Replace("\\", "\\\\").Replace("(", "\\(").Replace(")", "\\)");
        var body = $"""
            %PDF-1.4{headerComment}1 0 obj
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
    public record StatusResult(string Status, string? Signature, int ScanAttempts);

    private sealed record UploadBody(Guid Id);
    private sealed record BlockedBody(string? Status);
}
