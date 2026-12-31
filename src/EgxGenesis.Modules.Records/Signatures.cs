using Microsoft.Extensions.DependencyInjection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using EgxGenesis.Modules.Audit;
using EgxGenesis.Persistence;
using Npgsql;
using NpgsqlTypes;
using PdfSharp.Drawing;
using PdfSharp.Pdf.IO;
using PdfSharpDocument = PdfSharp.Pdf.PdfDocument;

namespace EgxGenesis.Modules.Records;

/// <summary>Placement modes of a Signature Step (ADR-0060, lead decision): mode 1 the approver
/// taps where the signature goes (default box bottom of the last page), mode 2 a fixed
/// page + centre position chosen by the Creator, mode 3 a fixed default box on the last page.
/// Coordinates are fractions of the page (0..1, origin top-left); the client coordinates are
/// ignored in modes 2 and 3.</summary>
public static class SignaturePlacements
{
    public const string Tap = "tap";
    public const string Fixed = "fixed";
    public const string LastPage = "last-page";
    public const double DefaultBoxWidth = 0.28;
    public const double DefaultBoxHeight = 0.12;
    public const double DefaultCenterX = 0.5;
    public const double DefaultCenterY = 0.90;

    public static bool IsValidMode(string? mode) => mode is Tap or Fixed or LastPage;
}

public static class SignatureMethods
{
    public const string Draw = "draw";
    public const string SavedImage = "saved-image";
    public static readonly string[] All = [Draw, SavedImage];
    public static bool IsValid(string? method) => method is Draw or SavedImage;
}

/// <summary>The signature settings snapshotted on a Human Task at creation: whether the step
/// requires a signature, the Attachment field whose PDF is signed, the allowed methods and
/// the placement mode (fixed page/position in mode 2).</summary>
public sealed record SignatureStepSnapshot(bool Enabled, string? Field, string[] Methods,
    string PlacementMode = SignaturePlacements.Tap, int? Page = null, double? X = null, double? Y = null)
{
    public static readonly SignatureStepSnapshot Disabled = new(false, null, []);

    public bool Allows(string? method) => method is not null
        && Methods.Contains(method, StringComparer.Ordinal);
}

/// <summary>The resolved mark box on a page: page is 1-based; CentreX/CentreY and Width/Height
/// are fractions of the page dimensions; Width/Height are the box extents.</summary>
public sealed record SignaturePlacement(string Mode, int Page, double CentreX, double CentreY,
    double Width = SignaturePlacements.DefaultBoxWidth, double Height = SignaturePlacements.DefaultBoxHeight);

public sealed record SignaturePdfCheck(SignaturePdfStatus Status, int PageCount = 0);

public enum SignaturePdfStatus { Ok, NotPdf, TooLarge, TooManyPages, Encrypted, ActiveContent, Corrupt, OutputInvalid }

public enum SignaturePrepareStatus
{
    Ok, NotPdf, Encrypted, ActiveContent, Corrupt, TooManyPages, TooLarge,
    PlacementInvalid, ImageInvalid, ImageNotFound, MethodNotAllowed, ImageTooLarge, OutputInvalid, Unavailable, Failed,
}

public sealed record SignaturePrepareRequest(Guid ApplicationId, Guid HumanTaskId, string Action,
    Guid ActorId, string ActorDisplayName, string Method, Guid AttachmentId, string Field, Guid RecordId,
    SignatureStepSnapshot Snapshot, int? Page, double? X, double? Y,
    byte[]? DrawnImage, Guid? SavedImageId, byte[] OriginalBytes, string OriginalSha256,
    string FileName, string? OriginalContentType, long? OriginalDocumentId, long? OriginalFileId);

public sealed record SignaturePrepareResult(SignaturePrepareStatus Status, string? ErrorCode = null,
    SignaturePlacement? Placement = null, string? SignedSha256 = null, long? SignedDocumentId = null,
    long? SignedFileId = null, string? StagedKey = null, string? Method = null, string? ActorName = null,
    Guid? ActorId = null, string? OriginalSha256 = null, long? OriginalDocumentId = null,
    long? OriginalFileId = null);

/// <summary>The capture data the browser posts on Approve: never the signed PDF. Placement
/// coordinates are honoured only in tap mode; modes 2 and 3 ignore them server-side.</summary>
public sealed record SignatureSubmission(string? Method = null, string? ImageBase64 = null,
    Guid? SavedImageId = null, int? Page = null, double? X = null, double? Y = null);

public sealed record SignatureRecordInfo(Guid ApplicationId, Guid HumanTaskId, string Action, Guid ActorId,
    string ActorName, string Method, Guid AttachmentId, string Field, SignaturePlacement Placement,
    string OriginalSha256, long? OriginalDocumentId, long? OriginalFileId, string SignedSha256,
    long SignedDocumentId, long SignedFileId, string StagedKey, DateTimeOffset CreatedAt);

public sealed record SignedCopyBytes(AttachmentOutcome Outcome, byte[]? Bytes = null, string? FileName = null,
    string? ContentType = null, string? Sha256 = null);

public sealed record SavedSignatureImageInfo(Guid Id, string ContentType, int Width, int Height,
    int SizeBytes, DateTimeOffset CreatedAt);

public sealed record SavedSignatureImageContent(SavedSignatureImageInfo Info, byte[] Bytes);

public sealed record SavedSignatureImageSaveResult(bool Ok, SavedSignatureImageInfo? Image = null,
    string? ErrorCode = null);

public interface ISignatures
{
    /// <summary>True when the document store (Mayan) is configured; signing fails closed without it.</summary>
    bool Enabled { get; }

    SignaturePdfCheck InspectPdf(byte[] bytes);

    Task<SavedSignatureImageSaveResult> SaveImageAsync(Guid applicationId, Guid actorId, byte[] bytes,
        CancellationToken cancellationToken = default);
    Task<IReadOnlyList<SavedSignatureImageInfo>> ListImagesAsync(Guid applicationId, Guid actorId,
        CancellationToken cancellationToken = default);
    Task<SavedSignatureImageContent?> GetImageAsync(Guid applicationId, Guid actorId, Guid imageId,
        CancellationToken cancellationToken = default);
    Task<bool> DeleteImageAsync(Guid applicationId, Guid actorId, Guid imageId,
        CancellationToken cancellationToken = default);

    /// <summary>Produces the Signed Copy and stores it as a new private Mayan document, or
    /// returns the already-recorded operation for this task id + action.</summary>
    Task<SignaturePrepareResult> PrepareAsync(SignaturePrepareRequest request,
        CancellationToken cancellationToken = default);

    Task<SignatureRecordInfo?> GetRecordAsync(Guid applicationId, Guid humanTaskId, string? action = null,
        CancellationToken cancellationToken = default);

    Task<SignedCopyBytes> OpenSignedCopyAsync(Guid applicationId, Guid humanTaskId, int maxBytes,
        string? action = null, CancellationToken cancellationToken = default);
}

/// <summary>Validates and sanitizes signature images (PNG/JPEG) with bounded parsing and no
/// external decoder: PNG chunks are validated and only image chunks are kept (metadata
/// stripped); JPEG APP/COM segments are dropped. Dimensions are bounded to 1024x1024.</summary>
public static class SignatureImages
{
    public const int MaxInputBytes = 2 * 1024 * 1024;
    public const int MaxDimension = 1024;
    private static readonly byte[] PngMagic = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    public sealed record SanitizedImage(string ContentType, byte[] Bytes, int Width, int Height);

    public static SanitizedImage? Sanitize(byte[] bytes, bool pngOnly)
    {
        if (bytes.Length is 0 or > MaxInputBytes) return null;
        if (bytes.AsSpan().StartsWith(PngMagic)) return SanitizePng(bytes);
        return pngOnly ? null : SanitizeJpeg(bytes);
    }

    private static SanitizedImage? SanitizePng(byte[] bytes)
    {
        var offset = 8;
        var output = new MemoryStream();
        output.Write(bytes, 0, 8);
        int width = 0, height = 0, chunks = 0;
        var seenIhdr = false;
        var seenIdat = false;
        var seenIend = false;
        while (offset + 12 <= bytes.Length && !seenIend)
        {
            if (++chunks > 4096) return null;
            var length = (bytes[offset] << 24) | (bytes[offset + 1] << 16) | (bytes[offset + 2] << 8) | bytes[offset + 3];
            if (length < 0 || length > MaxInputBytes || offset + 12L + length > bytes.Length) return null;
            var type = Encoding.ASCII.GetString(bytes, offset + 4, 4);
            var data = bytes.AsSpan(offset + 8, length);
            var critical = char.IsUpper(type[0]);
            if (type == "IHDR")
            {
                if (seenIhdr || length != 13) return null;
                width = (data[0] << 24) | (data[1] << 16) | (data[2] << 8) | data[3];
                height = (data[4] << 24) | (data[5] << 16) | (data[6] << 8) | data[7];
                if (width <= 0 || height <= 0 || width > MaxDimension || height > MaxDimension) return null;
                var bitDepth = data[8];
                var colorType = data[9];
                if (!ValidPngColor(bitDepth, colorType) || data[10] != 0 || data[11] != 0 || data[12] > 1) return null;
                seenIhdr = true;
                CopyChunk(output, bytes, offset, length, type);
            }
            else if (type == "IDAT")
            {
                if (!seenIhdr) return null;
                seenIdat = true;
                CopyChunk(output, bytes, offset, length, type);
            }
            else if (type == "IEND")
            {
                if (!seenIhdr || !seenIdat || length != 0) return null;
                CopyChunk(output, bytes, offset, length, type);
                seenIend = true;
            }
            else if (type is "PLTE" or "tRNS")
            {
                if (!seenIhdr) return null;
                CopyChunk(output, bytes, offset, length, type);
            }
            else if (critical)
            {
                return null;
            }
            offset += 12 + length;
        }
        if (!seenIend || !seenIdat) return null;
        return new SanitizedImage("image/png", output.ToArray(), width, height);
    }

    private static bool ValidPngColor(byte bitDepth, byte colorType) => colorType switch
    {
        0 => bitDepth is 1 or 2 or 4 or 8 or 16,
        2 => bitDepth is 8 or 16,
        3 => bitDepth is 1 or 2 or 4 or 8,
        4 => bitDepth is 8 or 16,
        6 => bitDepth is 8 or 16,
        _ => false,
    };

    private static void CopyChunk(Stream output, byte[] bytes, int offset, int length, string type)
    {
        // Recompute CRC so a crafted input cannot smuggle malformed chunk metadata.
        output.Write(bytes, offset, 8 + length);
        var crc = Crc32(bytes.AsSpan(offset + 4, 4 + length));
        output.WriteByte((byte)(crc >> 24));
        output.WriteByte((byte)(crc >> 16));
        output.WriteByte((byte)(crc >> 8));
        output.WriteByte((byte)crc);
    }

    private static uint Crc32(ReadOnlySpan<byte> data)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var value in data)
        {
            crc ^= value;
            for (var bit = 0; bit < 8; bit++)
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
        }
        return ~crc;
    }

    private static SanitizedImage? SanitizeJpeg(byte[] bytes)
    {
        if (bytes.Length < 4 || bytes[0] != 0xFF || bytes[1] != 0xD8) return null;
        var output = new MemoryStream();
        output.WriteByte(0xFF);
        output.WriteByte(0xD8);
        var offset = 2;
        int width = 0, height = 0, segments = 0;
        var seenSof = false;
        var seenSos = false;
        var seenEoi = false;
        while (offset + 2 <= bytes.Length && !seenEoi)
        {
            if (++segments > 8192) return null;
            if (bytes[offset] != 0xFF) return null;
            while (offset < bytes.Length && bytes[offset] == 0xFF) offset++;
            if (offset >= bytes.Length) return null;
            var marker = bytes[offset++];
            if (marker == 0xD9)
            {
                output.WriteByte(0xFF);
                output.WriteByte(0xD9);
                seenEoi = true;
                break;
            }
            if (marker is >= 0xD0 and <= 0xD8 or 0x01)
            {
                output.WriteByte(0xFF);
                output.WriteByte(marker);
                continue;
            }
            if (offset + 2 > bytes.Length) return null;
            var length = (bytes[offset] << 8) | bytes[offset + 1];
            if (length < 2 || offset + length > bytes.Length) return null;
            if (marker == 0xDA)
            {
                // Entropy-coded scan data runs to EOI; copy verbatim (already bounded input).
                if (!seenSof) return null;
                seenSos = true;
                output.WriteByte(0xFF);
                output.WriteByte(marker);
                output.Write(bytes, offset, bytes.Length - offset);
                offset = bytes.Length;
                break;
            }
            var isSof = marker is 0xC0 or 0xC1 or 0xC2 or 0xC3 or 0xC5 or 0xC6 or 0xC7
                or 0xC9 or 0xCA or 0xCB or 0xCD or 0xCE or 0xCF;
            if (isSof)
            {
                if (length < 8) return null;
                height = (bytes[offset + 3] << 8) | bytes[offset + 4];
                width = (bytes[offset + 5] << 8) | bytes[offset + 6];
                if (width <= 0 || height <= 0 || width > MaxDimension || height > MaxDimension) return null;
                seenSof = true;
            }
            // Drop APPn (metadata/EXIF/XMP) and COM comments; keep the rest.
            var strip = marker is >= 0xE0 and <= 0xEF or 0xFE;
            if (!strip)
            {
                output.WriteByte(0xFF);
                output.WriteByte(marker);
                output.Write(bytes, offset, length);
            }
            offset += length;
        }
        if (!seenSof || !seenSos) return null;
        var result = output.ToArray();
        if (result.Length > MaxInputBytes) return null;
        return new SanitizedImage("image/jpeg", result, width, height);
    }
}

/// <summary>Bounded PDF validation and PDFsharp stamping (ADR-0060): only a valid, unencrypted,
/// active-content-free PDF is accepted; the original bytes are opened read-only and a new
/// document imports its pages (Arabic text and page structure preserved) and appends the
/// signature image. The output is re-validated before it is staged or stored.</summary>
public static class SignaturePdf
{
    public const int MaxBytes = AttachmentContent.MaxBytes;
    public const int MaxPages = 100;
    private static readonly byte[][] ActiveTokens =
    [
        "/JavaScript"u8.ToArray(), "/JS"u8.ToArray(), "/EmbeddedFile"u8.ToArray(),
        "/EmbeddedFiles"u8.ToArray(), "/Filespec"u8.ToArray(), "/Launch"u8.ToArray(),
        "/OpenAction"u8.ToArray(), "/AA"u8.ToArray(), "/RichMedia"u8.ToArray(), "/XFA"u8.ToArray(),
    ];

    public static SignaturePdfCheck Inspect(byte[] bytes)
    {
        if (bytes.Length == 0 || bytes.Length > MaxBytes) return new SignaturePdfCheck(SignaturePdfStatus.TooLarge);
        if (!bytes.AsSpan().StartsWith("%PDF-"u8)) return new SignaturePdfCheck(SignaturePdfStatus.NotPdf);
        if (ContainsToken(bytes, "/Encrypt"u8)) return new SignaturePdfCheck(SignaturePdfStatus.Encrypted);
        foreach (var token in ActiveTokens)
            if (ContainsToken(bytes, token)) return new SignaturePdfCheck(SignaturePdfStatus.ActiveContent);
        try
        {
            using var stream = new MemoryStream(bytes, writable: false);
            using var document = PdfReader.Open(stream, PdfDocumentOpenMode.Import);
            if (document.PageCount == 0) return new SignaturePdfCheck(SignaturePdfStatus.Corrupt);
            if (document.PageCount > MaxPages) return new SignaturePdfCheck(SignaturePdfStatus.TooManyPages);
            return new SignaturePdfCheck(SignaturePdfStatus.Ok, document.PageCount);
        }
        catch (Exception)
        {
            return new SignaturePdfCheck(SignaturePdfStatus.Corrupt);
        }
    }

    // PDF names are delimited by whitespace or PDF delimiters; a boundary check keeps binary
    // stream data from matching a bare /JS or /AA by accident.
    private static bool ContainsToken(ReadOnlySpan<byte> bytes, ReadOnlySpan<byte> token)
    {
        var start = 0;
        while (start <= bytes.Length - token.Length)
        {
            var at = bytes[start..].IndexOf(token);
            if (at < 0) return false;
            at += start;
            var beforeOk = at == 0 || IsDelimiter(bytes[at - 1]);
            var after = at + token.Length;
            var afterOk = after >= bytes.Length || IsDelimiter(bytes[after]) || bytes[after] == (byte)'/';
            if (beforeOk && afterOk) return true;
            start = at + 1;
        }
        return false;
    }

    private static bool IsDelimiter(byte value) => value is (byte)' ' or (byte)'\n' or (byte)'\r'
        or (byte)'\t' or (byte)'<' or (byte)'>' or (byte)'[' or (byte)']' or (byte)'(' or (byte)')';

    public static SignaturePlacement ResolvePlacement(SignatureStepSnapshot snapshot, int pageCount,
        int? requestedPage, double? requestedX, double? requestedY)
    {
        switch (snapshot.PlacementMode)
        {
            case SignaturePlacements.Fixed:
                if (snapshot.Page is not { } fixedPage || fixedPage < 1 || fixedPage > pageCount
                    || snapshot.X is not { } fixedX || snapshot.Y is not { } fixedY
                    || !ValidFraction(fixedX) || !ValidFraction(fixedY))
                    throw new InvalidOperationException("signature_placement_invalid");
                return new SignaturePlacement(SignaturePlacements.Fixed, fixedPage, fixedX, fixedY);
            case SignaturePlacements.LastPage:
                return new SignaturePlacement(SignaturePlacements.LastPage, pageCount,
                    SignaturePlacements.DefaultCenterX, SignaturePlacements.DefaultCenterY);
            default:
                var page = requestedPage ?? pageCount;
                var x = requestedX ?? SignaturePlacements.DefaultCenterX;
                var y = requestedY ?? SignaturePlacements.DefaultCenterY;
                if (page < 1 || page > pageCount || !ValidFraction(x) || !ValidFraction(y))
                    throw new InvalidOperationException("signature_placement_invalid");
                return new SignaturePlacement(SignaturePlacements.Tap, page, x, y);
        }
    }

    private static bool ValidFraction(double value) => !double.IsNaN(value) && value is >= 0 and <= 1;

    public static byte[] Stamp(byte[] original, SignatureImages.SanitizedImage image, SignaturePlacement placement)
    {
        using var inputStream = new MemoryStream(original, writable: false);
        using var input = PdfReader.Open(inputStream, PdfDocumentOpenMode.Import);
        using var output = new PdfSharpDocument();
        foreach (var page in input.Pages)
            output.AddPage(page);
        var target = output.Pages[placement.Page - 1];
        var width = target.Width.Point;
        var height = target.Height.Point;
        using (var graphics = XGraphics.FromPdfPage(target, XGraphicsPdfPageOptions.Append))
        using (var imageStream = new MemoryStream(image.Bytes, writable: false))
        using (var xImage = XImage.FromStream(imageStream))
        {
            var boxWidth = width * placement.Width;
            var aspect = xImage.PixelHeight / (double)Math.Max(1, xImage.PixelWidth);
            var boxHeight = Math.Min(height * placement.Height, boxWidth * aspect);
            if (boxHeight >= height * placement.Height)
                boxWidth = boxHeight / Math.Max(0.01, aspect);
            var x = Math.Clamp(placement.CentreX * width - boxWidth / 2, 0, Math.Max(0, width - boxWidth));
            var y = Math.Clamp(placement.CentreY * height - boxHeight / 2, 0, Math.Max(0, height - boxHeight));
            graphics.DrawImage(xImage, new XRect(x, y, boxWidth, boxHeight));
        }
        using var result = new MemoryStream();
        output.Save(result, false);
        return result.ToArray();
    }
}

internal sealed class SignaturesModule(Func<string> connectionString, IAttachmentStore store,
    IMayanClient mayan, MayanOptions mayanOptions, ISecretStore secrets, Func<string, string?> setting)
    : ISignatures
{
    private const string DefaultKeyReference = "SignatureImageKey";
    public const long MaxSignedBytes = 16 * 1024 * 1024;

    public bool Enabled => mayanOptions.Enabled;

    public SignaturePdfCheck InspectPdf(byte[] bytes) => SignaturePdf.Inspect(bytes);

    // --- Saved Signature Images: owner-only, AES-256-GCM at rest, key by Secret Reference ---

    public async Task<SavedSignatureImageSaveResult> SaveImageAsync(Guid applicationId, Guid actorId,
        byte[] bytes, CancellationToken cancellationToken = default)
    {
        var image = SignatureImages.Sanitize(bytes, pngOnly: false);
        if (image is null)
            return new SavedSignatureImageSaveResult(false, ErrorCode: "invalid_image");
        var key = await KeyAsync(cancellationToken);
        var nonce = RandomNumberGenerator.GetBytes(12);
        var tag = new byte[16];
        var ciphertext = new byte[image.Bytes.Length];
        using (var aes = new AesGcm(key, 16))
            aes.Encrypt(nonce, image.Bytes, ciphertext, tag, null);
        var sealedBytes = new byte[ciphertext.Length + tag.Length];
        Buffer.BlockCopy(ciphertext, 0, sealedBytes, 0, ciphertext.Length);
        Buffer.BlockCopy(tag, 0, sealedBytes, ciphertext.Length, tag.Length);
        var id = Guid.NewGuid();
        var sha256 = Convert.ToHexStringLower(SHA256.HashData(image.Bytes));
        var createdAt = DateTimeOffset.UtcNow;
        await ApplicationScope.RunAsync(ConnectionString(), applicationId, actorId, PartnerScope.Internal,
            async conn =>
            {
                await using var insert = new NpgsqlCommand(
                    """
                    INSERT INTO records.saved_signature_images
                        (id, application_id, owner_id, content_type, width, height, size_bytes, sha256,
                         nonce, ciphertext, created_at)
                    VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11)
                    """, conn);
                insert.Parameters.AddWithValue(id);
                insert.Parameters.AddWithValue(applicationId);
                insert.Parameters.AddWithValue(actorId);
                insert.Parameters.AddWithValue(image.ContentType);
                insert.Parameters.AddWithValue(image.Width);
                insert.Parameters.AddWithValue(image.Height);
                insert.Parameters.AddWithValue(image.Bytes.Length);
                insert.Parameters.AddWithValue(sha256);
                insert.Parameters.AddWithValue(nonce);
                insert.Parameters.AddWithValue(sealedBytes);
                insert.Parameters.AddWithValue(createdAt);
                await insert.ExecuteNonQueryAsync(cancellationToken);
                return 0;
            });
        return new SavedSignatureImageSaveResult(true, new SavedSignatureImageInfo(id, image.ContentType,
            image.Width, image.Height, image.Bytes.Length, createdAt));
    }

    public async Task<IReadOnlyList<SavedSignatureImageInfo>> ListImagesAsync(Guid applicationId,
        Guid actorId, CancellationToken cancellationToken = default) =>
        await ApplicationScope.RunAsync(ConnectionString(), applicationId, actorId, PartnerScope.Internal,
            async conn =>
            {
                await using var select = new NpgsqlCommand(
                    """
                    SELECT id, content_type, width, height, size_bytes, created_at
                    FROM records.saved_signature_images
                    WHERE application_id = $1 AND owner_id = $2
                    ORDER BY created_at DESC, id
                    """, conn);
                select.Parameters.AddWithValue(applicationId);
                select.Parameters.AddWithValue(actorId);
                var rows = new List<SavedSignatureImageInfo>();
                await using var reader = await select.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                    rows.Add(new SavedSignatureImageInfo(reader.GetGuid(0), reader.GetString(1),
                        reader.GetInt32(2), reader.GetInt32(3), reader.GetInt32(4),
                        reader.GetFieldValue<DateTimeOffset>(5)));
                return (IReadOnlyList<SavedSignatureImageInfo>)rows;
            });

    public async Task<SavedSignatureImageContent?> GetImageAsync(Guid applicationId, Guid actorId,
        Guid imageId, CancellationToken cancellationToken = default)
    {
        var row = await ReadImageAsync(applicationId, actorId, imageId, cancellationToken);
        return row is null ? null : await OpenImageAsync(row, cancellationToken);
    }

    public async Task<bool> DeleteImageAsync(Guid applicationId, Guid actorId, Guid imageId,
        CancellationToken cancellationToken = default) =>
        await ApplicationScope.RunAsync(ConnectionString(), applicationId, actorId, PartnerScope.Internal,
            async conn =>
            {
                await using var delete = new NpgsqlCommand(
                    """
                    DELETE FROM records.saved_signature_images
                    WHERE application_id = $1 AND owner_id = $2 AND id = $3
                    """, conn);
                delete.Parameters.AddWithValue(applicationId);
                delete.Parameters.AddWithValue(actorId);
                delete.Parameters.AddWithValue(imageId);
                return await delete.ExecuteNonQueryAsync(cancellationToken) > 0;
            });

    private sealed record EncryptedImage(SavedSignatureImageInfo Info, byte[] Nonce, byte[] Ciphertext);

    private async Task<EncryptedImage?> ReadImageAsync(Guid applicationId, Guid actorId, Guid imageId,
        CancellationToken cancellationToken) =>
        await ApplicationScope.RunAsync<EncryptedImage?>(ConnectionString(), applicationId, actorId,
            PartnerScope.Internal, async conn =>
            {
                await using var select = new NpgsqlCommand(
                    """
                    SELECT id, content_type, width, height, size_bytes, created_at, nonce, ciphertext
                    FROM records.saved_signature_images
                    WHERE application_id = $1 AND owner_id = $2 AND id = $3
                    """, conn);
                select.Parameters.AddWithValue(applicationId);
                select.Parameters.AddWithValue(actorId);
                select.Parameters.AddWithValue(imageId);
                await using var reader = await select.ExecuteReaderAsync(cancellationToken);
                if (!await reader.ReadAsync(cancellationToken)) return null;
                var info = new SavedSignatureImageInfo(reader.GetGuid(0), reader.GetString(1),
                    reader.GetInt32(2), reader.GetInt32(3), reader.GetInt32(4),
                    reader.GetFieldValue<DateTimeOffset>(5));
                return new EncryptedImage(info, (byte[])reader.GetValue(6), (byte[])reader.GetValue(7));
            });

    private async Task<SavedSignatureImageContent?> OpenImageAsync(EncryptedImage row,
        CancellationToken cancellationToken)
    {
        var key = await KeyAsync(cancellationToken);
        var sealedBytes = row.Ciphertext;
        if (sealedBytes.Length < 16) return null;
        var ciphertext = sealedBytes.AsSpan(0, sealedBytes.Length - 16);
        var tag = sealedBytes.AsSpan(sealedBytes.Length - 16);
        var plaintext = new byte[ciphertext.Length];
        try
        {
            using var aes = new AesGcm(key, 16);
            aes.Decrypt(row.Nonce, ciphertext, tag, plaintext, null);
        }
        catch (CryptographicException)
        {
            return null;
        }
        // Re-check what was stored before handing it to the PDF pipeline.
        var sanitized = SignatureImages.Sanitize(plaintext, row.Info.ContentType == "image/png");
        return sanitized is null ? null : new SavedSignatureImageContent(row.Info, sanitized.Bytes);
    }

    private async Task<byte[]> KeyAsync(CancellationToken cancellationToken)
    {
        var reference = setting("Signatures:ImageKeyReference");
        if (string.IsNullOrWhiteSpace(reference)) reference = DefaultKeyReference;
        string value;
        try
        {
            value = await secrets.ResolveAsync(reference.Trim(), cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            throw new InvalidOperationException(
                $"The Saved Signature Image key reference '{reference}' could not be resolved.", exception);
        }
        byte[] key;
        try
        {
            key = value.Trim().StartsWith("0x", StringComparison.OrdinalIgnoreCase)
                ? Convert.FromHexString(value.Trim()[2..])
                : Convert.FromBase64String(value.Trim());
        }
        catch (FormatException)
        {
            throw new InvalidOperationException("The Saved Signature Image key is not valid base64 or hex.");
        }
        if (key.Length != 32)
            throw new InvalidOperationException("The Saved Signature Image key must be 32 bytes (AES-256).");
        return key;
    }

    // --- Signed Copy pipeline ---

    public async Task<SignaturePrepareResult> PrepareAsync(SignaturePrepareRequest request,
        CancellationToken cancellationToken = default)
    {
        if (!Enabled)
            return new SignaturePrepareResult(SignaturePrepareStatus.Unavailable,
                ErrorCode: "document_store_unavailable");
        var existing = await GetRecordAsync(request.ApplicationId, request.HumanTaskId, request.Action,
            cancellationToken);
        if (existing is not null)
        {
            if (existing.AttachmentId == request.AttachmentId
                && string.Equals(existing.OriginalSha256, request.OriginalSha256, StringComparison.Ordinal))
                return ResultOf(existing);
            // The source was replaced after an earlier preparation: void the intent and stage
            // a fresh copy for the new source (the operation key still yields one outcome).
        }
        var pdf = InspectPdf(request.OriginalBytes);
        if (pdf.Status != SignaturePdfStatus.Ok)
            return Failure(pdf.Status);
        SignaturePlacement placement;
        try
        {
            placement = SignaturePdf.ResolvePlacement(request.Snapshot, pdf.PageCount, request.Page,
                request.X, request.Y);
        }
        catch (InvalidOperationException)
        {
            return new SignaturePrepareResult(SignaturePrepareStatus.PlacementInvalid,
                ErrorCode: "signature_placement_invalid");
        }

        SignatureImages.SanitizedImage? signatureImage;
        if (request.Method == SignatureMethods.Draw)
        {
            signatureImage = request.DrawnImage is null
                ? null
                : SignatureImages.Sanitize(request.DrawnImage, pngOnly: true);
            if (signatureImage is null)
                return new SignaturePrepareResult(SignaturePrepareStatus.ImageInvalid,
                    ErrorCode: "signature_image_invalid");
        }
        else if (request.Method == SignatureMethods.SavedImage)
        {
            if (request.SavedImageId is not { } imageId)
                return new SignaturePrepareResult(SignaturePrepareStatus.ImageNotFound,
                    ErrorCode: "signature_image_not_found");
            var saved = await ReadImageAsync(request.ApplicationId, request.ActorId, imageId, cancellationToken);
            if (saved is null)
                return new SignaturePrepareResult(SignaturePrepareStatus.ImageNotFound,
                    ErrorCode: "signature_image_not_found");
            var opened = await OpenImageAsync(saved, cancellationToken);
            if (opened is null)
                return new SignaturePrepareResult(SignaturePrepareStatus.ImageNotFound,
                    ErrorCode: "signature_image_not_found");
            signatureImage = SignatureImages.Sanitize(opened.Bytes, saved.Info.ContentType == "image/png");
            if (signatureImage is null)
                return new SignaturePrepareResult(SignaturePrepareStatus.ImageInvalid,
                    ErrorCode: "signature_image_invalid");
        }
        else
        {
            return new SignaturePrepareResult(SignaturePrepareStatus.MethodNotAllowed,
                ErrorCode: "signature_method_not_allowed");
        }

        byte[] stamped;
        try
        {
            stamped = SignaturePdf.Stamp(request.OriginalBytes, signatureImage, placement);
            var check = InspectPdf(stamped);
            if (check.Status != SignaturePdfStatus.Ok || check.PageCount != pdf.PageCount
                || stamped.Length > SignaturePdf.MaxBytes)
                return new SignaturePrepareResult(SignaturePrepareStatus.OutputInvalid,
                    ErrorCode: "signature_output_invalid");
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return new SignaturePrepareResult(SignaturePrepareStatus.Failed,
                ErrorCode: "signature_output_invalid");
        }
        var signedSha = Convert.ToHexStringLower(SHA256.HashData(stamped));
        var label = Label(request.HumanTaskId, request.Action);
        var stagedKey = $"signatures/{request.ApplicationId:N}/{request.HumanTaskId:N}/{request.Action}";
        try
        {
            await store.PutAsync(stagedKey, new MemoryStream(stamped, writable: false), cancellationToken);
            var documentTypeId = (await mayan.EnsureDocumentTypeAsync(request.ApplicationId, cancellationToken)).Id;
            var existingDoc = await mayan.FindByLabelAsync(label, cancellationToken);
            long documentId;
            byte[] verifiedBytes;
            if (existingDoc is not null)
            {
                documentId = existingDoc.Id;
                var current = await mayan.GetDocumentAsync(documentId, cancellationToken)
                    ?? throw new MayanUnavailableException("The signed Mayan document disappeared.");
                if (current.FileId is not { } existingFile)
                    throw new MayanUnavailableException("The signed Mayan document has no file yet.");
                verifiedBytes = await mayan.DownloadFileAsync(documentId, existingFile, SignaturePdf.MaxBytes,
                    cancellationToken);
                if (!string.Equals(Convert.ToHexStringLower(SHA256.HashData(verifiedBytes)), signedSha,
                        StringComparison.Ordinal))
                    return new SignaturePrepareResult(SignaturePrepareStatus.Unavailable,
                        ErrorCode: "document_store_unavailable");
            }
            else
            {
                documentId = await mayan.UploadAsync(documentTypeId, label, "eng", $"signed-{request.FileName}",
                    "application/pdf", stamped, cancellationToken);
                var current = await mayan.GetDocumentAsync(documentId, cancellationToken);
                var fileId = current?.FileId
                    ?? throw new MayanUnavailableException("The signed Mayan document has no file id yet.");
                verifiedBytes = await mayan.DownloadFileAsync(documentId, fileId, SignaturePdf.MaxBytes,
                    cancellationToken);
                if (!string.Equals(Convert.ToHexStringLower(SHA256.HashData(verifiedBytes)), signedSha,
                        StringComparison.Ordinal))
                    return new SignaturePrepareResult(SignaturePrepareStatus.Unavailable,
                        ErrorCode: "document_store_unavailable");
            }
            var stored = await mayan.GetDocumentAsync(documentId, cancellationToken);
            var storedFile = stored?.FileId
                ?? throw new MayanUnavailableException("The signed Mayan document has no file id.");
            var record = new SignatureRecordInfo(request.ApplicationId, request.HumanTaskId, request.Action,
                request.ActorId, request.ActorDisplayName, request.Method, request.AttachmentId,
                request.Field, placement, request.OriginalSha256, request.OriginalDocumentId,
                request.OriginalFileId, signedSha, documentId, storedFile, stagedKey, DateTimeOffset.UtcNow);
            await UpsertOperationAsync(record, cancellationToken);
            return ResultOf(record);
        }
        catch (MayanUnavailableException)
        {
            return new SignaturePrepareResult(SignaturePrepareStatus.Unavailable,
                ErrorCode: "document_store_unavailable");
        }
    }

    private static string Label(Guid taskId, string action)
    {
        var safe = new string(action.Where(character => char.IsLetterOrDigit(character) || character is '-' or '_')
            .ToArray());
        if (safe.Length == 0) safe = "sign";
        return $"genesis-signed-{taskId:N}-{safe}";
    }

    private static SignaturePrepareResult Failure(SignaturePdfStatus status) => status switch
    {
        SignaturePdfStatus.NotPdf => new SignaturePrepareResult(SignaturePrepareStatus.NotPdf,
            ErrorCode: "signature_non_pdf"),
        SignaturePdfStatus.Encrypted => new SignaturePrepareResult(SignaturePrepareStatus.Encrypted,
            ErrorCode: "signature_pdf_encrypted"),
        SignaturePdfStatus.ActiveContent => new SignaturePrepareResult(SignaturePrepareStatus.ActiveContent,
            ErrorCode: "signature_pdf_active_content"),
        SignaturePdfStatus.TooManyPages => new SignaturePrepareResult(SignaturePrepareStatus.TooManyPages,
            ErrorCode: "signature_pdf_too_many_pages"),
        SignaturePdfStatus.TooLarge => new SignaturePrepareResult(SignaturePrepareStatus.TooLarge,
            ErrorCode: "signature_pdf_too_large"),
        _ => new SignaturePrepareResult(SignaturePrepareStatus.Corrupt, ErrorCode: "signature_pdf_corrupt"),
    };

    private static SignaturePrepareResult ResultOf(SignatureRecordInfo record) =>
        new(SignaturePrepareStatus.Ok, Placement: record.Placement, SignedSha256: record.SignedSha256,
            SignedDocumentId: record.SignedDocumentId, SignedFileId: record.SignedFileId,
            StagedKey: record.StagedKey, Method: record.Method, ActorName: record.ActorName,
            ActorId: record.ActorId, OriginalSha256: record.OriginalSha256,
            OriginalDocumentId: record.OriginalDocumentId, OriginalFileId: record.OriginalFileId);

    private async Task UpsertOperationAsync(SignatureRecordInfo record, CancellationToken cancellationToken) =>
        await ApplicationScope.RunAsync(ConnectionString(), record.ApplicationId, record.ActorId,
            PartnerScope.Internal, async conn =>
            {
                await using var upsert = new NpgsqlCommand(
                    """
                    INSERT INTO records.signature_operations
                        (application_id, human_task_id, action, actor_id, actor_name, method, attachment_id,
                         field, placement, original_sha256, original_document_id, original_file_id,
                         signed_sha256, signed_document_id, signed_file_id, staged_key)
                    VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9::jsonb, $10, $11, $12, $13, $14, $15, $16)
                    ON CONFLICT (application_id, human_task_id, action) DO UPDATE SET
                        actor_id = EXCLUDED.actor_id, actor_name = EXCLUDED.actor_name,
                        method = EXCLUDED.method, attachment_id = EXCLUDED.attachment_id,
                        field = EXCLUDED.field, placement = EXCLUDED.placement,
                        original_sha256 = EXCLUDED.original_sha256,
                        original_document_id = EXCLUDED.original_document_id,
                        original_file_id = EXCLUDED.original_file_id,
                        signed_sha256 = EXCLUDED.signed_sha256,
                        signed_document_id = EXCLUDED.signed_document_id,
                        signed_file_id = EXCLUDED.signed_file_id, staged_key = EXCLUDED.staged_key,
                        updated_at = now()
                    """, conn);
                upsert.Parameters.AddWithValue(record.ApplicationId);
                upsert.Parameters.AddWithValue(record.HumanTaskId);
                upsert.Parameters.AddWithValue(record.Action);
                upsert.Parameters.AddWithValue(record.ActorId);
                upsert.Parameters.AddWithValue(record.ActorName);
                upsert.Parameters.AddWithValue(record.Method);
                upsert.Parameters.AddWithValue(record.AttachmentId);
                upsert.Parameters.AddWithValue(record.Field);
                upsert.Parameters.Add(new NpgsqlParameter
                {
                    Value = JsonSerializer.Serialize(record.Placement),
                    NpgsqlDbType = NpgsqlDbType.Jsonb,
                });
                upsert.Parameters.AddWithValue(record.OriginalSha256);
                upsert.Parameters.AddWithValue(record.OriginalDocumentId is { } od ? od : DBNull.Value);
                upsert.Parameters.AddWithValue(record.OriginalFileId is { } of ? of : DBNull.Value);
                upsert.Parameters.AddWithValue(record.SignedSha256);
                upsert.Parameters.AddWithValue(record.SignedDocumentId);
                upsert.Parameters.AddWithValue(record.SignedFileId);
                upsert.Parameters.AddWithValue(record.StagedKey);
                await upsert.ExecuteNonQueryAsync(cancellationToken);
                return 0;
            });

    public async Task<SignatureRecordInfo?> GetRecordAsync(Guid applicationId, Guid humanTaskId,
        string? action = null, CancellationToken cancellationToken = default) =>
        await ApplicationScope.RunAsync<SignatureRecordInfo?>(ConnectionString(), applicationId, null,
            PartnerScope.Internal, async conn =>
            {
                await using var select = new NpgsqlCommand(
                    """
                    SELECT application_id, human_task_id, action, actor_id, actor_name, method, attachment_id,
                           field, placement::text, original_sha256, original_document_id, original_file_id,
                           signed_sha256, signed_document_id, signed_file_id, staged_key, created_at
                    FROM records.signature_operations
                    WHERE application_id = $1 AND human_task_id = $2
                      AND ($3::text IS NULL OR action = $3)
                    ORDER BY created_at DESC
                    LIMIT 1
                    """, conn);
                select.Parameters.AddWithValue(applicationId);
                select.Parameters.AddWithValue(humanTaskId);
                select.Parameters.AddWithValue(action is null ? DBNull.Value : action);
                await using var reader = await select.ExecuteReaderAsync(cancellationToken);
                if (!await reader.ReadAsync(cancellationToken)) return null;
                var placement = JsonSerializer.Deserialize<SignaturePlacement>(reader.GetString(8))
                    ?? throw new InvalidOperationException("The signature placement row is invalid.");
                return new SignatureRecordInfo(
                    reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2), reader.GetGuid(3),
                    reader.GetString(4), reader.GetString(5), reader.GetGuid(6), reader.GetString(7),
                    placement, reader.GetString(9),
                    reader.IsDBNull(10) ? null : reader.GetInt64(10),
                    reader.IsDBNull(11) ? null : reader.GetInt64(11),
                    reader.GetString(12), reader.GetInt64(13), reader.GetInt64(14), reader.GetString(15),
                    reader.GetFieldValue<DateTimeOffset>(16));
            });

    public async Task<SignedCopyBytes> OpenSignedCopyAsync(Guid applicationId, Guid humanTaskId,
        int maxBytes, string? action = null, CancellationToken cancellationToken = default)
    {
        if (!Enabled)
            return new SignedCopyBytes(AttachmentOutcome.Unavailable);
        var record = await GetRecordAsync(applicationId, humanTaskId, action, cancellationToken);
        if (record is null) return new SignedCopyBytes(AttachmentOutcome.NotFound);
        try
        {
            var bytes = await mayan.DownloadFileAsync(record.SignedDocumentId, record.SignedFileId,
                Math.Min(maxBytes, (int)MaxSignedBytes), cancellationToken);
            var actual = Convert.ToHexStringLower(SHA256.HashData(bytes));
            if (!string.Equals(actual, record.SignedSha256, StringComparison.Ordinal))
                return new SignedCopyBytes(AttachmentOutcome.Unavailable);
            return new SignedCopyBytes(AttachmentOutcome.Ok, bytes,
                $"signed-{humanTaskId:N}.pdf", "application/pdf", record.SignedSha256);
        }
        catch (MayanUnavailableException)
        {
            return new SignedCopyBytes(AttachmentOutcome.Unavailable);
        }
    }

    private string ConnectionString() => connectionString();
}

public static partial class RecordsModuleRegistration
{
    /// <summary>ADR-0060: registers the Signature Step service (Saved Signature Images,
    /// PDFsharp stamping, private Signed Copy staging and Mayan service-identity upload).
    /// It shares the Attachment store, Mayan client and Settings already registered by
    /// <c>AddMayanAttachments</c>.</summary>
    public static IServiceCollection AddSignatures(this IServiceCollection services,
        Func<IServiceProvider, string> connectionString, Func<IServiceProvider, string, string?> setting)
    {
        services.AddSingleton<ISignatures>(sp => new SignaturesModule(
            () => connectionString(sp),
            sp.GetRequiredService<IAttachmentStore>(),
            sp.GetRequiredService<IMayanClient>(),
            sp.GetRequiredService<MayanOptions>(),
            sp.GetRequiredService<EgxGenesis.Persistence.ISecretStore>(),
            key => setting(sp, key)));
        return services;
    }
}
