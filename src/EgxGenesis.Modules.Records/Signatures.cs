using Microsoft.Extensions.DependencyInjection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using EgxGenesis.Modules.Audit;
using EgxGenesis.Persistence;
using Npgsql;
using NpgsqlTypes;
using PdfSharp.Drawing;
using PdfSharp.Pdf;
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
    Busy, Stale,
}

/// <summary>The server-held review intent (T15): the exact source the approver was shown,
/// bound to the assignment revision and the named approver. Completion refuses a replaced
/// Record Attachment or a moved remote active version before any claim or publish.</summary>
public sealed record SignatureIntent(Guid ApplicationId, Guid HumanTaskId, Guid ActorId,
    int AssignmentRevision, Guid RecordId, string Field, Guid AttachmentId, string OriginalSha256,
    string? DocumentId, string? FileId, string? VersionId, Guid Id = default);

public enum SignatureIntentStatus { Ok, Stale, Unavailable }

public sealed record SignaturePrepareRequest(Guid ApplicationId, Guid HumanTaskId, string Action,
    Guid ActorId, string ActorDisplayName, string Method, Guid AttachmentId, string Field, Guid RecordId,
    SignatureStepSnapshot Snapshot, int? Page, double? X, double? Y,
    byte[]? DrawnImage, Guid? SavedImageId, byte[] OriginalBytes, string OriginalSha256,
    string FileName, string? OriginalContentType, string? OriginalDocumentId, string? OriginalFileId,
    int AssignmentRevision = 0);

public sealed record SignaturePrepareResult(SignaturePrepareStatus Status, string? ErrorCode = null,
    SignaturePlacement? Placement = null, string? SignedSha256 = null, string? SignedDocumentId = null,
    string? SignedFileId = null, string? StagedKey = null, string? Method = null, string? ActorName = null,
    Guid? ActorId = null, string? OriginalSha256 = null, string? OriginalDocumentId = null,
    string? OriginalFileId = null);

/// <summary>The capture data the browser posts on Approve: never the signed PDF. Placement
/// coordinates are honoured only in tap mode; modes 2 and 3 ignore them server-side.</summary>
public sealed record SignatureSubmission(string? Method = null, string? ImageBase64 = null,
    Guid? SavedImageId = null, int? Page = null, double? X = null, double? Y = null,
    Guid? IntentId = null);

public sealed record SignatureRecordInfo(Guid ApplicationId, Guid HumanTaskId, string Action, Guid ActorId,
    string ActorName, string Method, Guid AttachmentId, string Field, SignaturePlacement Placement,
    string OriginalSha256, string? OriginalDocumentId, string? OriginalFileId, string SignedSha256,
    string SignedDocumentId, string SignedFileId, string StagedKey, DateTimeOffset CreatedAt,
    int AssignmentRevision = 0);

public sealed record SignedCopyBytes(AttachmentOutcome Outcome, byte[]? Bytes = null, string? FileName = null,
    string? ContentType = null, string? Sha256 = null);

public sealed record SavedSignatureImageInfo(Guid Id, string ContentType, int Width, int Height,
    int SizeBytes, DateTimeOffset CreatedAt);

public sealed record SavedSignatureImageContent(SavedSignatureImageInfo Info, byte[] Bytes);

public sealed record SavedSignatureImageSaveResult(bool Ok, SavedSignatureImageInfo? Image = null,
    string? ErrorCode = null);

public interface ISignatures
{
    SignaturePdfCheck InspectPdf(byte[] bytes);

    Task<SavedSignatureImageSaveResult> SaveImageAsync(Guid applicationId, Guid actorId, byte[] bytes,
        CancellationToken cancellationToken = default);
    Task<IReadOnlyList<SavedSignatureImageInfo>> ListImagesAsync(Guid applicationId, Guid actorId,
        CancellationToken cancellationToken = default);
    Task<SavedSignatureImageContent?> GetImageAsync(Guid applicationId, Guid actorId, Guid imageId,
        CancellationToken cancellationToken = default);
    Task<bool> DeleteImageAsync(Guid applicationId, Guid actorId, Guid imageId,
        CancellationToken cancellationToken = default);

    /// <summary>Produces the Signed Copy and stores it as a new private document, or
    /// returns the already-recorded operation for the same signer, assignment revision and
    /// source (T15); a different actor/revision/source is refused as stale.</summary>
    Task<SignaturePrepareResult> PrepareAsync(SignaturePrepareRequest request,
        CancellationToken cancellationToken = default);

    /// <summary>Records a new immutable review-time intent after an authorized preview of the
    /// pinned source and returns its unique id.</summary>
    Task<Guid> RecordIntentAsync(SignatureIntent intent, CancellationToken cancellationToken = default);

    /// <summary>Validates the recorded intent against the current source and the remote
    /// active file/version; Stale when replaced, reassigned or moved.</summary>
    Task<SignatureIntentStatus> ValidateIntentAsync(SignatureIntent expected,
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
    private const int MaxObjects = 20000;
    private const int MaxDepth = 32;
    private const int MaxArrayItems = 10000;

    // T15: parsed-object structural gates (never a raw byte search, so compressed object
    // streams are inspected too and benign text cannot false-positive or hide an action).
    private static readonly HashSet<string> ForbiddenKeys = new(StringComparer.Ordinal)
    {
        "/OpenAction", "/AA", "/JS", "/JavaScript", "/Launch", "/GoToR", "/GoToE",
        "/EmbeddedFile", "/EmbeddedFiles", "/Filespec", "/EF", "/RichMedia", "/RichMediaContent",
        "/RichMediaSettings", "/XFA", "/Collection", "/Movie", "/Sound", "/3D", "/3DView",
    };

    private static readonly HashSet<string> ForbiddenTypes = new(StringComparer.Ordinal)
    {
        "/Filespec", "/EmbeddedFile", "/RichMedia", "/3D", "/3DView", "/Movie", "/Sound",
        "/FileAttachment",
    };

    private static readonly HashSet<string> ForbiddenActions = new(StringComparer.Ordinal)
    {
        "/JavaScript", "/Launch", "/GoToR", "/GoToE", "/EmbeddedGoTo", "/SubmitForm", "/ImportData",
        "/Rendition", "/RichMediaExecute", "/Sound", "/Movie", "/Hide", "/ResetForm",
        "/SetOCGState", "/Thread",
    };

    public static SignaturePdfCheck Inspect(byte[] bytes)
    {
        if (bytes.Length == 0 || bytes.Length > MaxBytes) return new SignaturePdfCheck(SignaturePdfStatus.TooLarge);
        if (!bytes.AsSpan().StartsWith("%PDF-"u8)) return new SignaturePdfCheck(SignaturePdfStatus.NotPdf);
        PdfSharpDocument document;
        try
        {
            using var stream = new MemoryStream(bytes, writable: false);
            document = PdfReader.Open(stream, PdfDocumentOpenMode.Import);
        }
        catch (PdfReaderException exception)
        {
            return new SignaturePdfCheck(IsEncryptionMessage(exception.Message)
                ? SignaturePdfStatus.Encrypted
                : SignaturePdfStatus.Corrupt);
        }
        catch (Exception)
        {
            return new SignaturePdfCheck(SignaturePdfStatus.Corrupt);
        }
        using (document)
        {
            try
            {
                if (document.SecuritySettings.IsEncrypted)
                    return new SignaturePdfCheck(SignaturePdfStatus.Encrypted);
                var objects = document.Internals.AllObjects;
                if (objects.Length > MaxObjects) return new SignaturePdfCheck(SignaturePdfStatus.Corrupt);
                var pageCheck = CheckPageTree(document);
                if (pageCheck.Status != SignaturePdfStatus.Ok) return pageCheck;
                var state = new ScanState();
                foreach (var item in objects)
                {
                    var status = ScanItem(item, 0, state, out var active);
                    if (active) return new SignaturePdfCheck(SignaturePdfStatus.ActiveContent);
                    if (status != SignaturePdfStatus.Ok) return new SignaturePdfCheck(status);
                }
                if (document.PageCount == 0) return new SignaturePdfCheck(SignaturePdfStatus.Corrupt);
                if (document.PageCount > MaxPages) return new SignaturePdfCheck(SignaturePdfStatus.TooManyPages);
                return new SignaturePdfCheck(SignaturePdfStatus.Ok, document.PageCount);
            }
            catch (Exception)
            {
                return new SignaturePdfCheck(SignaturePdfStatus.Corrupt);
            }
        }
    }

    private static bool IsEncryptionMessage(string message) =>
        message.Contains("password", StringComparison.OrdinalIgnoreCase)
        || message.Contains("encrypt", StringComparison.OrdinalIgnoreCase);

    private sealed class ScanState
    {
        public HashSet<int> VisitedRefs { get; } = [];
        public int Objects;
    }

    // Bounded structural scan: every parsed dictionary/array is checked for active-content
    // keys, action types, file specs and embedded files; depth, reference and array sizes are
    // bounded and any dangling reference fails closed.
    private static SignaturePdfStatus ScanItem(PdfItem? item, int depth, ScanState state, out bool active)
    {
        active = false;
        if (depth > MaxDepth || ++state.Objects > MaxObjects) return SignaturePdfStatus.Corrupt;
        switch (item)
        {
            case null:
                return SignaturePdfStatus.Corrupt;
            case PdfSharp.Pdf.Advanced.PdfReference reference:
            {
                if (++state.Objects > MaxObjects) return SignaturePdfStatus.Corrupt;
                var value = reference.Value;
                if (value is null) return SignaturePdfStatus.Corrupt;
                if (!state.VisitedRefs.Add(reference.ObjectNumber)) return SignaturePdfStatus.Ok;
                return ScanItem(value, depth + 1, state, out active);
            }
            case PdfArray array:
            {
                if (array.Elements.Count > MaxArrayItems) return SignaturePdfStatus.Corrupt;
                foreach (var entry in array.Elements)
                {
                    var status = ScanItem(entry, depth + 1, state, out active);
                    if (active || status != SignaturePdfStatus.Ok) return status;
                }
                return SignaturePdfStatus.Ok;
            }
            case PdfDictionary dictionary:
            {
                PdfItem? typeItem = null, subtypeItem = null, actionItem = null;
                foreach (var entry in dictionary.Elements)
                {
                    var key = NormalizeName(entry.Key);
                    if (ForbiddenKeys.Contains(key))
                    {
                        active = true;
                        return SignaturePdfStatus.ActiveContent;
                    }
                    if (key == "/Type") typeItem = entry.Value;
                    else if (key == "/Subtype") subtypeItem = entry.Value;
                    else if (key == "/S") actionItem = entry.Value;
                }
                var type = NameValue(typeItem);
                if (ForbiddenTypes.Contains(type) || ForbiddenTypes.Contains(NameValue(subtypeItem)))
                {
                    active = true;
                    return SignaturePdfStatus.ActiveContent;
                }
                var action = NameValue(actionItem);
                if (ForbiddenActions.Contains(action)
                    || (type == "/Action" && action.Length > 0 && action is not "/GoTo" and not "/URI"))
                {
                    active = true;
                    return SignaturePdfStatus.ActiveContent;
                }
                foreach (var entry in dictionary.Elements)
                {
                    var status = ScanItem(entry.Value, depth + 1, state, out active);
                    if (active || status != SignaturePdfStatus.Ok) return status;
                }
                return SignaturePdfStatus.Ok;
            }
            default:
                return SignaturePdfStatus.Ok;
        }
    }

    private static string NormalizeName(string? name) =>
        string.IsNullOrEmpty(name) ? "" : name[0] == '/' ? name : "/" + name;

    private static PdfItem? Dereference(PdfItem? item)
    {
        for (var hops = 0; item is PdfSharp.Pdf.Advanced.PdfReference reference && hops < 16; hops++)
            item = reference.Value;
        return item is PdfSharp.Pdf.Advanced.PdfReference ? null : item;
    }

    private static string NameValue(PdfItem? item) =>
        Dereference(item) is PdfName name ? NormalizeName(name.Value) : "";

    // The parsed page tree is walked with explicit depth/node bounds before PDFsharp's
    // PageCount is trusted, and the declared /Count is rejected early when over the limit.
    private static SignaturePdfCheck CheckPageTree(PdfSharpDocument document)
    {
        var root = document.Internals.Catalog.Pages;
        if (root.Elements.TryGetValue("/Count", out var countItem)
            && Dereference(countItem) is PdfInteger declared)
        {
            if (declared.Value < 0) return new SignaturePdfCheck(SignaturePdfStatus.Corrupt);
            if (declared.Value > MaxPages) return new SignaturePdfCheck(SignaturePdfStatus.TooManyPages);
        }
        var visited = new HashSet<int>();
        var stack = new Stack<(PdfItem Item, int Depth)>();
        stack.Push((root, 1));
        int pages = 0, nodes = 0;
        while (stack.Count > 0)
        {
            var (raw, depth) = stack.Pop();
            if (depth > MaxDepth || ++nodes > MaxObjects)
                return new SignaturePdfCheck(SignaturePdfStatus.Corrupt);
            if (raw is PdfSharp.Pdf.Advanced.PdfReference reference && !visited.Add(reference.ObjectNumber))
                return new SignaturePdfCheck(SignaturePdfStatus.Corrupt);
            if (Dereference(raw) is not PdfDictionary node)
                return new SignaturePdfCheck(SignaturePdfStatus.Corrupt);
            var type = NameValue(node.Elements.GetValue("/Type"));
            if (type == "/Page")
            {
                if (++pages > MaxPages) return new SignaturePdfCheck(SignaturePdfStatus.TooManyPages);
                continue;
            }
            if (type != "/Pages") return new SignaturePdfCheck(SignaturePdfStatus.Corrupt);
            if (Dereference(node.Elements.GetValue("/Kids")) is not PdfArray kids
                || kids.Elements.Count > MaxObjects)
                return new SignaturePdfCheck(SignaturePdfStatus.Corrupt);
            for (var i = kids.Elements.Count - 1; i >= 0; i--)
                stack.Push((kids.Elements[i], depth + 1));
        }
        if (pages == 0) return new SignaturePdfCheck(SignaturePdfStatus.Corrupt);
        return new SignaturePdfCheck(SignaturePdfStatus.Ok, pages);
    }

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
    IDocumentStore documents, ISecretStore secrets, Func<string, string?> setting)
    : ISignatures
{
    private const string DefaultKeyReference = "SignatureImageKey";
    public const long MaxSignedBytes = 16 * 1024 * 1024;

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

    // --- Review-time signing intent (T15) ---

    public async Task<Guid> RecordIntentAsync(SignatureIntent intent, CancellationToken cancellationToken = default)
    {
        if (intent.DocumentId is not { } documentId || intent.FileId is not { } fileId
            || intent.VersionId is not { } versionId)
            throw new ArgumentException("A signing intent needs the pinned document, file and version.",
                nameof(intent));
        var id = Guid.NewGuid();
        await ApplicationScope.RunAsync(ConnectionString(), intent.ApplicationId, intent.ActorId,
            PartnerScope.Internal, async conn =>
            {
                await using var insert = new NpgsqlCommand(
                    """
                    INSERT INTO records.signature_intents
                        (id, application_id, human_task_id, actor_id, assignment_revision, record_id, field,
                         attachment_id, original_sha256, document_id, document_file_id, document_version_id)
                    VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $12)
                    """, conn);
                insert.Parameters.AddWithValue(id);
                insert.Parameters.AddWithValue(intent.ApplicationId);
                insert.Parameters.AddWithValue(intent.HumanTaskId);
                insert.Parameters.AddWithValue(intent.ActorId);
                insert.Parameters.AddWithValue(intent.AssignmentRevision);
                insert.Parameters.AddWithValue(intent.RecordId);
                insert.Parameters.AddWithValue(intent.Field);
                insert.Parameters.AddWithValue(intent.AttachmentId);
                insert.Parameters.AddWithValue(intent.OriginalSha256);
                insert.Parameters.AddWithValue(documentId);
                insert.Parameters.AddWithValue(fileId);
                insert.Parameters.AddWithValue(versionId);
                await insert.ExecuteNonQueryAsync(cancellationToken);
                return 0;
            });
        return id;
    }

    public async Task<SignatureIntentStatus> ValidateIntentAsync(SignatureIntent expected,
        CancellationToken cancellationToken = default)
    {
        if (expected.Id == Guid.Empty) return SignatureIntentStatus.Stale;
        var stored = await ReadIntentAsync(expected.ApplicationId, expected.ActorId, expected.Id,
            cancellationToken);
        if (stored is null) return SignatureIntentStatus.Stale;
        if (stored.HumanTaskId != expected.HumanTaskId
            || stored.ActorId != expected.ActorId
            || stored.AssignmentRevision != expected.AssignmentRevision
            || stored.RecordId != expected.RecordId
            || !string.Equals(stored.Field, expected.Field, StringComparison.Ordinal)
            || stored.AttachmentId != expected.AttachmentId
            || !string.Equals(stored.OriginalSha256, expected.OriginalSha256, StringComparison.Ordinal)
            || expected.DocumentId is { } expectedDocument && expectedDocument != stored.DocumentId
            || expected.FileId is { } expectedFile && expectedFile != stored.FileId
            || expected.VersionId is { } expectedVersion && expectedVersion != stored.VersionId)
            return SignatureIntentStatus.Stale;
        if (stored.DocumentId is not { } documentId || stored.FileId is not { } fileId
            || stored.VersionId is not { } versionId)
            return SignatureIntentStatus.Stale;
        try
        {
            var current = await documents.GetAsync(documentId, cancellationToken);
            return current is not null && current.FileId == fileId && current.VersionId == versionId
                ? SignatureIntentStatus.Ok
                : SignatureIntentStatus.Stale;
        }
        catch (DocumentStoreUnavailableException)
        {
            return SignatureIntentStatus.Unavailable;
        }
    }

    private async Task<SignatureIntent?> ReadIntentAsync(Guid applicationId, Guid actorId, Guid intentId,
        CancellationToken cancellationToken) =>
        await ApplicationScope.RunAsync<SignatureIntent?>(ConnectionString(), applicationId, actorId,
            PartnerScope.Internal, async conn =>
            {
                await using var select = new NpgsqlCommand(
                    """
                    SELECT human_task_id, actor_id, assignment_revision, record_id, field, attachment_id,
                           original_sha256, document_id, document_file_id, document_version_id
                    FROM records.signature_intents
                    WHERE application_id = $1 AND id = $2
                    """, conn);
                select.Parameters.AddWithValue(applicationId);
                select.Parameters.AddWithValue(intentId);
                await using var reader = await select.ExecuteReaderAsync(cancellationToken);
                if (!await reader.ReadAsync(cancellationToken)) return null;
                return new SignatureIntent(applicationId, reader.GetGuid(0), reader.GetGuid(1),
                    reader.GetInt32(2), reader.GetGuid(3), reader.GetString(4), reader.GetGuid(5),
                    reader.GetString(6), reader.GetString(7), reader.GetString(8), reader.GetString(9),
                    intentId);
            });

    // --- Signed Copy pipeline ---

    private const int ClaimLeaseMinutes = 5;

    private sealed record OperationRow(Guid ApplicationId, Guid HumanTaskId, string Action, Guid ActorId,
        string ActorName, string Method, Guid AttachmentId, string Field, SignaturePlacement Placement,
        string OriginalSha256, string? OriginalDocumentId, string? OriginalFileId, int AssignmentRevision,
        string? SignedSha256, string? SignedDocumentId, string? SignedFileId, string? StagedKey,
        string State, long ClaimSeq, bool UploadForwarded, DateTimeOffset? ClaimedAt);

    private sealed record LocalSigned(byte[] Bytes, SignaturePlacement Placement);

    // T15: reuse is only the same operation (signer + assignment revision + source), never an
    // Attachment id/hash coincidence from another actor or revision.
    private static bool SameOperation(OperationRow operation, SignaturePrepareRequest request) =>
        operation.ActorId == request.ActorId
        && operation.AssignmentRevision == request.AssignmentRevision
        && operation.AttachmentId == request.AttachmentId
        && string.Equals(operation.OriginalSha256, request.OriginalSha256, StringComparison.Ordinal);

    private static SignaturePrepareResult StaleResult() =>
        new(SignaturePrepareStatus.Stale, ErrorCode: "signature_source_changed");

    private static SignaturePrepareResult BusyResult() =>
        new(SignaturePrepareStatus.Busy, ErrorCode: "signature_in_progress");

    private static SignaturePrepareResult UnavailableResult() =>
        new(SignaturePrepareStatus.Unavailable, ErrorCode: "document_store_unavailable");

    private static string StagedKey(Guid applicationId, Guid humanTaskId, string action, string signedSha) =>
        $"signatures/{applicationId:N}/{humanTaskId:N}/{action}/{signedSha}";

    private static string Sha256(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private async Task<(LocalSigned? Local, SignaturePrepareResult? Failure)> BuildSignedAsync(
        SignaturePrepareRequest request, CancellationToken cancellationToken)
    {
        var pdf = InspectPdf(request.OriginalBytes);
        if (pdf.Status != SignaturePdfStatus.Ok)
            return (null, Failure(pdf.Status));
        SignaturePlacement placement;
        try
        {
            placement = SignaturePdf.ResolvePlacement(request.Snapshot, pdf.PageCount, request.Page,
                request.X, request.Y);
        }
        catch (InvalidOperationException)
        {
            return (null, new SignaturePrepareResult(SignaturePrepareStatus.PlacementInvalid,
                ErrorCode: "signature_placement_invalid"));
        }

        SignatureImages.SanitizedImage? signatureImage;
        if (request.Method == SignatureMethods.Draw)
        {
            signatureImage = request.DrawnImage is null
                ? null
                : SignatureImages.Sanitize(request.DrawnImage, pngOnly: true);
            if (signatureImage is null)
                return (null, new SignaturePrepareResult(SignaturePrepareStatus.ImageInvalid,
                    ErrorCode: "signature_image_invalid"));
        }
        else if (request.Method == SignatureMethods.SavedImage)
        {
            if (request.SavedImageId is not { } imageId)
                return (null, new SignaturePrepareResult(SignaturePrepareStatus.ImageNotFound,
                    ErrorCode: "signature_image_not_found"));
            var saved = await ReadImageAsync(request.ApplicationId, request.ActorId, imageId, cancellationToken);
            if (saved is null)
                return (null, new SignaturePrepareResult(SignaturePrepareStatus.ImageNotFound,
                    ErrorCode: "signature_image_not_found"));
            var opened = await OpenImageAsync(saved, cancellationToken);
            if (opened is null)
                return (null, new SignaturePrepareResult(SignaturePrepareStatus.ImageNotFound,
                    ErrorCode: "signature_image_not_found"));
            signatureImage = SignatureImages.Sanitize(opened.Bytes, saved.Info.ContentType == "image/png");
            if (signatureImage is null)
                return (null, new SignaturePrepareResult(SignaturePrepareStatus.ImageInvalid,
                    ErrorCode: "signature_image_invalid"));
        }
        else
        {
            return (null, new SignaturePrepareResult(SignaturePrepareStatus.MethodNotAllowed,
                ErrorCode: "signature_method_not_allowed"));
        }

        try
        {
            var stamped = SignaturePdf.Stamp(request.OriginalBytes, signatureImage, placement);
            var check = InspectPdf(stamped);
            if (check.Status != SignaturePdfStatus.Ok || check.PageCount != pdf.PageCount
                || stamped.Length > SignaturePdf.MaxBytes)
                return (null, new SignaturePrepareResult(SignaturePrepareStatus.OutputInvalid,
                    ErrorCode: "signature_output_invalid"));
            return (new LocalSigned(stamped, placement), null);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return (null, new SignaturePrepareResult(SignaturePrepareStatus.Failed,
                ErrorCode: "signature_output_invalid"));
        }
    }

    public async Task<SignaturePrepareResult> PrepareAsync(SignaturePrepareRequest request,
        CancellationToken cancellationToken = default)
    {
        var existing = await ReadOperationAsync(request.ApplicationId, request.HumanTaskId, request.Action,
            cancellationToken);
        if (existing is not null)
        {
            if (existing.State == "Committed")
                return SameOperation(existing, request) ? ResultOf(existing) : StaleResult();
            if (!SameOperation(existing, request)) return StaleResult();
            if (existing.State == "Failed") return UnavailableResult();
            if (existing.State == "InFlight"
                && (existing.ClaimedAt is null
                    || existing.ClaimedAt > DateTimeOffset.UtcNow.AddMinutes(-ClaimLeaseMinutes)))
                return BusyResult();
            var claim = await ReclaimAsync(existing, cancellationToken);
            if (claim is null)
            {
                var raced = await ReadOperationAsync(request.ApplicationId, request.HumanTaskId, request.Action,
                    cancellationToken);
                if (raced is not null && raced.State == "Committed" && SameOperation(raced, request))
                    return ResultOf(raced);
                return raced is not null && !SameOperation(raced, request) ? StaleResult() : BusyResult();
            }
            return await PublishAsync(request, claim, null, cancellationToken);
        }

        var (local, failure) = await BuildSignedAsync(request, cancellationToken);
        if (failure is not null) return failure;
        var stamped = local!.Bytes;
        var signedSha = Sha256(stamped);
        var stagedKey = StagedKey(request.ApplicationId, request.HumanTaskId, request.Action, signedSha);
        var operation = await InsertClaimAsync(request, local.Placement, signedSha, stagedKey,
            cancellationToken);
        if (operation is null)
        {
            var raced = await ReadOperationAsync(request.ApplicationId, request.HumanTaskId, request.Action,
                cancellationToken);
            if (raced is not null && raced.State == "Committed" && SameOperation(raced, request))
                return ResultOf(raced);
            return raced is not null && !SameOperation(raced, request) ? StaleResult() : BusyResult();
        }
        return await PublishAsync(request, operation, stamped, cancellationToken);
    }

    private async Task<SignaturePrepareResult> PublishAsync(SignaturePrepareRequest request, OperationRow claim,
        byte[]? localBytes, CancellationToken cancellationToken)
    {
        var signedSha = claim.SignedSha256!;
        var stagedKey = claim.StagedKey!;
        byte[]? staged = null;
        try
        {
            await using var stream = await store.OpenAsync(stagedKey, cancellationToken);
            if (stream is not null) staged = await ReadStagedAsync(stream, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return UnavailableResult();
        }
        if (staged is not null && !string.Equals(Sha256(staged), signedSha, StringComparison.Ordinal))
        {
            await FailOperationAsync(claim, "staged_hash_mismatch", cancellationToken);
            return UnavailableResult();
        }
        if (staged is null)
        {
            if (claim.UploadForwarded)
            {
                await MarkReconcilingAsync(claim, "staged_bytes_missing", cancellationToken);
                return UnavailableResult();
            }
            if (localBytes is null)
            {
                await ReleaseClaimAsync(claim, cancellationToken);
                return UnavailableResult();
            }
            try
            {
                await store.PutAsync(stagedKey, new MemoryStream(localBytes, writable: false),
                    cancellationToken);
                staged = localBytes;
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                await ReleaseClaimAsync(claim, cancellationToken);
                return UnavailableResult();
            }
        }

        var label = Label(request.HumanTaskId, request.Action);
        var uploadMayHaveHappened = claim.UploadForwarded;
        try
        {
            await documents.PrepareAsync(request.ApplicationId, cancellationToken);
            StoredDocument? document = null;
            if (claim.SignedDocumentId is { } knownDocumentId && documents.Issued(knownDocumentId))
                document = await documents.GetAsync(knownDocumentId, cancellationToken);
            document ??= await documents.FindByLabelAsync(request.ApplicationId, label, cancellationToken);
            if (document is null)
            {
                if (claim.UploadForwarded)
                {
                    // Only an archive can hold a copy it does not show yet. Genesis's own object
                    // store overwrites the same object, and an id from a store configured before
                    // proves that upload never reached this one.
                    if (documents.Archives
                        && (claim.SignedDocumentId is null || documents.Issued(claim.SignedDocumentId)))
                    {
                        await MarkReconcilingAsync(claim, "upload_ambiguous", cancellationToken);
                        return UnavailableResult();
                    }
                    await ResetUploadForwardedAsync(claim, cancellationToken);
                }
                if (!await MarkUploadForwardedAsync(claim, cancellationToken))
                    return await LostClaimAsync(request, cancellationToken);
                uploadMayHaveHappened = true;
                string documentId;
                try
                {
                    documentId = await documents.SaveAsync(new DocumentUpload(request.ApplicationId, label,
                        $"signed-{request.FileName}", "application/pdf", staged, "eng"), cancellationToken);
                }
                catch (DocumentNotSentException)
                {
                    await ResetUploadForwardedAsync(claim, cancellationToken);
                    await ReleaseClaimAsync(claim, cancellationToken);
                    return UnavailableResult();
                }
                await PersistRemoteIdAsync(claim, documentId, cancellationToken);
                document = await documents.GetAsync(documentId, cancellationToken);
                if (document is null)
                {
                    await MarkReconcilingAsync(claim, "upload_unconfirmed", cancellationToken);
                    return UnavailableResult();
                }
            }
            if (document.FileId is null)
            {
                // The store processes uploaded files asynchronously (T26/#144): wait briefly so the
                // first signing attempt succeeds; the persisted claim keeps any timeout retry-safe.
                document = await WaitForFileReadyAsync(document, cancellationToken);
            }
            if (document.FileId is not { } fileId)
            {
                await PersistRemoteIdAsync(claim, document.Id, cancellationToken);
                await MarkReconcilingAsync(claim, "file_not_ready", cancellationToken);
                return UnavailableResult();
            }
            var verified = await documents.OpenFileAsync(document.Id, fileId, SignaturePdf.MaxBytes,
                cancellationToken);
            if (!string.Equals(Sha256(verified), signedSha, StringComparison.Ordinal))
            {
                await FailOperationAsync(claim, "hash_mismatch", cancellationToken);
                return UnavailableResult();
            }
            if (!await FinalizeOperationAsync(claim, document.Id, fileId, cancellationToken))
                return await LostClaimAsync(request, cancellationToken);
            var record = new SignatureRecordInfo(claim.ApplicationId, claim.HumanTaskId, claim.Action,
                claim.ActorId, claim.ActorName, claim.Method, claim.AttachmentId, claim.Field, claim.Placement,
                claim.OriginalSha256, claim.OriginalDocumentId, claim.OriginalFileId, signedSha, document.Id,
                fileId, stagedKey, DateTimeOffset.UtcNow, claim.AssignmentRevision);
            return ResultOf(record);
        }
        catch (DocumentStoreUnavailableException)
        {
            if (uploadMayHaveHappened || claim.SignedDocumentId is not null)
                await MarkReconcilingAsync(claim, "document_store_unavailable", cancellationToken);
            else
                await ReleaseClaimAsync(claim, cancellationToken);
            return UnavailableResult();
        }
    }

    private async Task<SignaturePrepareResult> LostClaimAsync(SignaturePrepareRequest request,
        CancellationToken cancellationToken)
    {
        var current = await ReadOperationAsync(request.ApplicationId, request.HumanTaskId, request.Action,
            cancellationToken);
        if (current is not null && current.State == "Committed" && SameOperation(current, request))
            return ResultOf(current);
        return current is not null && !SameOperation(current, request) ? StaleResult() : BusyResult();
    }

    private async Task<StoredDocument> WaitForFileReadyAsync(StoredDocument document,
        CancellationToken cancellationToken)
    {
        var timeoutMs = SettingMilliseconds("Signatures:FileReadyTimeoutMs", 10_000);
        var pollMs = SettingMilliseconds("Signatures:FileReadyPollMs", 300);
        var deadline = DateTimeOffset.UtcNow.AddMilliseconds(timeoutMs);
        while (document.FileId is null)
        {
            if (DateTimeOffset.UtcNow >= deadline) break;
            // Always a full interval: a sub-millisecond remainder rounds to no delay and spins on the store.
            await Task.Delay(pollMs, cancellationToken);
            var refreshed = await documents.GetAsync(document.Id, cancellationToken);
            if (refreshed is null) return document;
            document = refreshed;
        }
        return document;
    }

    private int SettingMilliseconds(string key, int fallback) =>
        int.TryParse(setting(key), out var value) && value > 0 ? value : fallback;

    private static async Task<byte[]?> ReadStagedAsync(Stream content, CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[64 * 1024];
        int read;
        while ((read = await content.ReadAsync(chunk, cancellationToken)) > 0)
        {
            if (buffer.Length + read > SignaturePdf.MaxBytes) return null;
            buffer.Write(chunk, 0, read);
        }
        return buffer.ToArray();
    }

    private async Task<OperationRow?> ReadOperationAsync(Guid applicationId, Guid humanTaskId, string action,
        CancellationToken cancellationToken) =>
        await ApplicationScope.RunAsync<OperationRow?>(ConnectionString(), applicationId, null,
            PartnerScope.Internal, async conn =>
            {
                await using var select = new NpgsqlCommand(
                    """
                    SELECT application_id, human_task_id, action, actor_id, actor_name, method, attachment_id,
                           field, placement::text, original_sha256, original_document_id, original_file_id,
                           assignment_revision, signed_sha256, signed_document_id, signed_file_id, staged_key,
                           state, claim_seq, upload_forwarded, claimed_at
                    FROM records.signature_operations
                    WHERE application_id = $1 AND human_task_id = $2 AND action = $3
                    """, conn);
                select.Parameters.AddWithValue(applicationId);
                select.Parameters.AddWithValue(humanTaskId);
                select.Parameters.AddWithValue(action);
                await using var reader = await select.ExecuteReaderAsync(cancellationToken);
                if (!await reader.ReadAsync(cancellationToken)) return null;
                var placement = JsonSerializer.Deserialize<SignaturePlacement>(reader.GetString(8))
                    ?? throw new InvalidOperationException("The signature placement row is invalid.");
                return new OperationRow(
                    reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2), reader.GetGuid(3),
                    reader.GetString(4), reader.GetString(5), reader.GetGuid(6), reader.GetString(7),
                    placement, reader.GetString(9),
                    reader.IsDBNull(10) ? null : reader.GetString(10),
                    reader.IsDBNull(11) ? null : reader.GetString(11),
                    reader.GetInt32(12),
                    reader.IsDBNull(13) ? null : reader.GetString(13),
                    reader.IsDBNull(14) ? null : reader.GetString(14),
                    reader.IsDBNull(15) ? null : reader.GetString(15),
                    reader.IsDBNull(16) ? null : reader.GetString(16),
                    reader.GetString(17), reader.GetInt64(18), reader.GetBoolean(19),
                    reader.IsDBNull(20) ? null : reader.GetFieldValue<DateTimeOffset>(20));
            });

    private async Task<OperationRow?> InsertClaimAsync(SignaturePrepareRequest request,
        SignaturePlacement placement, string signedSha, string stagedKey, CancellationToken cancellationToken) =>
        await ApplicationScope.RunAsync<OperationRow?>(ConnectionString(), request.ApplicationId, request.ActorId,
            PartnerScope.Internal, async conn =>
            {
                await using var insert = new NpgsqlCommand(
                    """
                    INSERT INTO records.signature_operations
                        (application_id, human_task_id, action, actor_id, actor_name, method, attachment_id,
                         field, placement, original_sha256, original_document_id, original_file_id,
                         assignment_revision, signed_sha256, staged_key, state, claim_seq, claimed_at, attempts)
                    VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9::jsonb, $10, $11, $12, $13, $14, $15,
                            'InFlight', 1, now(), 1)
                    ON CONFLICT (application_id, human_task_id, action) DO NOTHING
                    RETURNING claim_seq
                    """, conn);
                insert.Parameters.AddWithValue(request.ApplicationId);
                insert.Parameters.AddWithValue(request.HumanTaskId);
                insert.Parameters.AddWithValue(request.Action);
                insert.Parameters.AddWithValue(request.ActorId);
                insert.Parameters.AddWithValue(request.ActorDisplayName);
                insert.Parameters.AddWithValue(request.Method);
                insert.Parameters.AddWithValue(request.AttachmentId);
                insert.Parameters.AddWithValue(request.Field);
                insert.Parameters.Add(new NpgsqlParameter
                {
                    Value = JsonSerializer.Serialize(placement),
                    NpgsqlDbType = NpgsqlDbType.Jsonb,
                });
                insert.Parameters.AddWithValue(request.OriginalSha256);
                insert.Parameters.AddWithValue(request.OriginalDocumentId is { } od ? od : DBNull.Value);
                insert.Parameters.AddWithValue(request.OriginalFileId is { } of ? of : DBNull.Value);
                insert.Parameters.AddWithValue(request.AssignmentRevision);
                insert.Parameters.AddWithValue(signedSha);
                insert.Parameters.AddWithValue(stagedKey);
                var claimSeq = await insert.ExecuteScalarAsync(cancellationToken);
                if (claimSeq is null or DBNull) return null;
                return new OperationRow(request.ApplicationId, request.HumanTaskId, request.Action,
                    request.ActorId, request.ActorDisplayName, request.Method, request.AttachmentId,
                    request.Field, placement, request.OriginalSha256, request.OriginalDocumentId,
                    request.OriginalFileId, request.AssignmentRevision, signedSha, null, null, stagedKey,
                    "InFlight", Convert.ToInt64(claimSeq), false, DateTimeOffset.UtcNow);
            });

    private async Task<OperationRow?> ReclaimAsync(OperationRow operation, CancellationToken cancellationToken) =>
        await ApplicationScope.RunAsync<OperationRow?>(ConnectionString(), operation.ApplicationId,
            operation.ActorId, PartnerScope.Internal, async conn =>
            {
                await using var update = new NpgsqlCommand(
                    """
                    UPDATE records.signature_operations
                    SET state = 'InFlight', claimed_at = now(), claim_seq = claim_seq + 1,
                        attempts = attempts + 1, updated_at = now()
                    WHERE application_id = $1 AND human_task_id = $2 AND action = $3
                      AND actor_id = $4 AND assignment_revision = $5
                      AND attachment_id = $6 AND original_sha256 = $7
                      AND (state = 'Reconciling'
                           OR (state = 'InFlight' AND (claimed_at IS NULL
                               OR claimed_at < now() - interval '5 minutes')))
                    RETURNING application_id, human_task_id, action, actor_id, actor_name, method,
                              attachment_id, field, placement::text, original_sha256, original_document_id,
                              original_file_id, assignment_revision, signed_sha256, signed_document_id,
                              signed_file_id, staged_key, state, claim_seq, upload_forwarded, claimed_at
                    """, conn);
                update.Parameters.AddWithValue(operation.ApplicationId);
                update.Parameters.AddWithValue(operation.HumanTaskId);
                update.Parameters.AddWithValue(operation.Action);
                update.Parameters.AddWithValue(operation.ActorId);
                update.Parameters.AddWithValue(operation.AssignmentRevision);
                update.Parameters.AddWithValue(operation.AttachmentId);
                update.Parameters.AddWithValue(operation.OriginalSha256);
                await using var reader = await update.ExecuteReaderAsync(cancellationToken);
                if (!await reader.ReadAsync(cancellationToken)) return null;
                var placement = JsonSerializer.Deserialize<SignaturePlacement>(reader.GetString(8))
                    ?? throw new InvalidOperationException("The signature placement row is invalid.");
                return new OperationRow(
                    reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2), reader.GetGuid(3),
                    reader.GetString(4), reader.GetString(5), reader.GetGuid(6), reader.GetString(7),
                    placement, reader.GetString(9),
                    reader.IsDBNull(10) ? null : reader.GetString(10),
                    reader.IsDBNull(11) ? null : reader.GetString(11),
                    reader.GetInt32(12),
                    reader.IsDBNull(13) ? null : reader.GetString(13),
                    reader.IsDBNull(14) ? null : reader.GetString(14),
                    reader.IsDBNull(15) ? null : reader.GetString(15),
                    reader.IsDBNull(16) ? null : reader.GetString(16),
                    reader.GetString(17), reader.GetInt64(18), reader.GetBoolean(19),
                    reader.IsDBNull(20) ? null : reader.GetFieldValue<DateTimeOffset>(20));
            });

    private Task<bool> MarkUploadForwardedAsync(OperationRow operation, CancellationToken cancellationToken) =>
        ExecuteOperationAsync(
            """
            UPDATE records.signature_operations
            SET upload_forwarded = true, updated_at = now()
            WHERE application_id = $1 AND human_task_id = $2 AND action = $3
              AND state = 'InFlight' AND claim_seq = $4 AND upload_forwarded = false
            """, operation, cancellationToken);

    private Task ResetUploadForwardedAsync(OperationRow operation, CancellationToken cancellationToken) =>
        ExecuteOperationAsync(
            """
            UPDATE records.signature_operations
            SET upload_forwarded = false, updated_at = now()
            WHERE application_id = $1 AND human_task_id = $2 AND action = $3
              AND state = 'InFlight' AND claim_seq = $4
            """, operation, cancellationToken);

    private Task PersistRemoteIdAsync(OperationRow operation, string documentId,
        CancellationToken cancellationToken) =>
        ExecuteOperationAsync(
            """
            UPDATE records.signature_operations
            SET signed_document_id = $5, updated_at = now()
            WHERE application_id = $1 AND human_task_id = $2 AND action = $3
              AND state = 'InFlight' AND claim_seq = $4
            """, operation, cancellationToken, documentId);

    private Task MarkReconcilingAsync(OperationRow operation, string errorCode,
        CancellationToken cancellationToken) =>
        ExecuteOperationAsync(
            """
            UPDATE records.signature_operations
            SET state = 'Reconciling', last_error = $5, updated_at = now()
            WHERE application_id = $1 AND human_task_id = $2 AND action = $3
              AND state = 'InFlight' AND claim_seq = $4
            """, operation, cancellationToken, errorCode);

    private Task FailOperationAsync(OperationRow operation, string errorCode,
        CancellationToken cancellationToken) =>
        ExecuteOperationAsync(
            """
            UPDATE records.signature_operations
            SET state = 'Failed', last_error = $5, updated_at = now()
            WHERE application_id = $1 AND human_task_id = $2 AND action = $3
              AND state = 'InFlight' AND claim_seq = $4
            """, operation, cancellationToken, errorCode);

    private Task<bool> FinalizeOperationAsync(OperationRow operation, string documentId, string fileId,
        CancellationToken cancellationToken) =>
        ExecuteOperationAsync(
            """
            UPDATE records.signature_operations
            SET state = 'Committed', signed_document_id = $5, signed_file_id = $6, last_error = NULL,
                updated_at = now()
            WHERE application_id = $1 AND human_task_id = $2 AND action = $3
              AND state = 'InFlight' AND claim_seq = $4
              AND signed_sha256 = $7
            """, operation, cancellationToken, documentId, fileId, operation.SignedSha256);

    private Task ReleaseClaimAsync(OperationRow operation, CancellationToken cancellationToken) =>
        ExecuteOperationAsync(
            """
            DELETE FROM records.signature_operations
            WHERE application_id = $1 AND human_task_id = $2 AND action = $3
              AND state = 'InFlight' AND claim_seq = $4 AND upload_forwarded = false
            """, operation, cancellationToken);

    private async Task<bool> ExecuteOperationAsync(string sql, OperationRow operation,
        CancellationToken cancellationToken, params object[] extra)
    {
        var updated = await ApplicationScope.RunAsync(ConnectionString(), operation.ApplicationId,
            operation.ActorId, PartnerScope.Internal, async conn =>
            {
                await using var command = new NpgsqlCommand(sql, conn);
                command.Parameters.AddWithValue(operation.ApplicationId);
                command.Parameters.AddWithValue(operation.HumanTaskId);
                command.Parameters.AddWithValue(operation.Action);
                command.Parameters.AddWithValue(operation.ClaimSeq);
                foreach (var value in extra) command.Parameters.AddWithValue(value);
                return await command.ExecuteNonQueryAsync(cancellationToken);
            });
        return updated > 0;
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

    private static SignaturePrepareResult ResultOf(OperationRow operation) =>
        new(SignaturePrepareStatus.Ok, Placement: operation.Placement, SignedSha256: operation.SignedSha256,
            SignedDocumentId: operation.SignedDocumentId, SignedFileId: operation.SignedFileId,
            StagedKey: operation.StagedKey, Method: operation.Method, ActorName: operation.ActorName,
            ActorId: operation.ActorId, OriginalSha256: operation.OriginalSha256,
            OriginalDocumentId: operation.OriginalDocumentId, OriginalFileId: operation.OriginalFileId);

    public async Task<SignatureRecordInfo?> GetRecordAsync(Guid applicationId, Guid humanTaskId,
        string? action = null, CancellationToken cancellationToken = default) =>
        await ApplicationScope.RunAsync<SignatureRecordInfo?>(ConnectionString(), applicationId, null,
            PartnerScope.Internal, async conn =>
            {
                await using var select = new NpgsqlCommand(
                    """
                    SELECT application_id, human_task_id, action, actor_id, actor_name, method, attachment_id,
                           field, placement::text, original_sha256, original_document_id, original_file_id,
                           signed_sha256, signed_document_id, signed_file_id, staged_key, created_at,
                           assignment_revision
                    FROM records.signature_operations
                    WHERE application_id = $1 AND human_task_id = $2
                      AND ($3::text IS NULL OR action = $3)
                      AND state = 'Committed'
                      AND signed_sha256 IS NOT NULL AND signed_document_id IS NOT NULL
                      AND signed_file_id IS NOT NULL AND staged_key IS NOT NULL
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
                    reader.IsDBNull(10) ? null : reader.GetString(10),
                    reader.IsDBNull(11) ? null : reader.GetString(11),
                    reader.GetString(12), reader.GetString(13), reader.GetString(14), reader.GetString(15),
                    reader.GetFieldValue<DateTimeOffset>(16), reader.GetInt32(17));
            });

    public async Task<SignedCopyBytes> OpenSignedCopyAsync(Guid applicationId, Guid humanTaskId,
        int maxBytes, string? action = null, CancellationToken cancellationToken = default)
    {
        var record = await GetRecordAsync(applicationId, humanTaskId, action, cancellationToken);
        if (record is null) return new SignedCopyBytes(AttachmentOutcome.NotFound);
        try
        {
            var limit = Math.Min(maxBytes, (int)MaxSignedBytes);
            // Signed while another document store was configured: the staged bytes stay in
            // Genesis's object store, and the recorded hash below proves they are the copy.
            var bytes = documents.Issued(record.SignedDocumentId)
                ? await documents.OpenFileAsync(record.SignedDocumentId, record.SignedFileId, limit,
                    cancellationToken)
                : await new ObjectDocumentStore(store).OpenFileAsync(record.StagedKey, record.SignedSha256,
                    limit, cancellationToken);
            var actual = Convert.ToHexStringLower(SHA256.HashData(bytes));
            if (!string.Equals(actual, record.SignedSha256, StringComparison.Ordinal))
                return new SignedCopyBytes(AttachmentOutcome.Unavailable);
            return new SignedCopyBytes(AttachmentOutcome.Ok, bytes,
                $"signed-{humanTaskId:N}.pdf", "application/pdf", record.SignedSha256);
        }
        catch (DocumentStoreUnavailableException)
        {
            return new SignedCopyBytes(AttachmentOutcome.Unavailable);
        }
    }

    private string ConnectionString() => connectionString();
}

public static partial class RecordsModuleRegistration
{
    /// <summary>ADR-0060: registers the Signature Step service (Saved Signature Images,
    /// PDFsharp stamping, private Signed Copy staging and document store upload).
    /// It shares the Attachment store, document store and Settings already registered by
    /// <c>AddDocumentStore</c>.</summary>
    public static IServiceCollection AddSignatures(this IServiceCollection services,
        Func<IServiceProvider, string> connectionString, Func<IServiceProvider, string, string?> setting)
    {
        services.AddSingleton<ISignatures>(sp => new SignaturesModule(
            () => connectionString(sp),
            sp.GetRequiredService<IAttachmentStore>(),
            sp.GetRequiredService<IDocumentStore>(),
            sp.GetRequiredService<EgxGenesis.Persistence.ISecretStore>(),
            key => setting(sp, key)));
        return services;
    }
}
