using System.IO.Compression;
using System.Xml;
using System.Xml.Linq;

namespace EgxGenesis.Modules.Records;

/// <summary>The verdict of the type gate (ADR-0028): the bytes decide, never the file name or
/// the declared content type. Only the allowlisted types reach quarantine.</summary>
public enum AttachmentCheckOutcome
{
    Ok,
    UnsupportedType,
    PayloadTooLarge,
    /// <summary>ZIP entry count or uncompressed size above the cap (a ZIP bomb).</summary>
    ZipLimitExceeded,
    /// <summary>PDF JavaScript/embedded files or an Office macro part.</summary>
    ActiveContent,
}

/// <summary>The stored type and, on refusal, the error code the API answers.</summary>
public sealed record AttachmentCheck(AttachmentCheckOutcome Outcome, string? ContentType = null)
{
    public string? ErrorCode => Outcome switch
    {
        AttachmentCheckOutcome.Ok => null,
        AttachmentCheckOutcome.UnsupportedType => "unsupported_type",
        AttachmentCheckOutcome.PayloadTooLarge => "payload_too_large",
        AttachmentCheckOutcome.ZipLimitExceeded => "zip_limit_exceeded",
        _ => "active_content",
    };
}

/// <summary>
/// The content-signature gate for uploads (issue #79 step 2): PDF, DOCX, XLSX, PNG and JPEG
/// only; the Office package's relationship, declared main content type and main part decide
/// DOCX versus XLSX. Before scanning, ZIP bombs and active content (PDF JavaScript and
/// embedded files, Office macros) are refused outright.
/// </summary>
public static class AttachmentContent
{
    private static readonly byte[] PngMagic = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
    private static readonly byte[] JpegMagic = [0xFF, 0xD8, 0xFF];
    private static readonly byte[] ZipMagic = [0x50, 0x4B, 0x03, 0x04];

    public const int MaxBytes = 10 * 1024 * 1024;
    public const int MaxZipEntries = 256;
    public const long MaxUncompressedBytes = 50L * 1024 * 1024;

    public static AttachmentCheck Check(byte[] bytes)
    {
        if (bytes.Length > MaxBytes)
            return new AttachmentCheck(AttachmentCheckOutcome.PayloadTooLarge);

        if (bytes.AsSpan().StartsWith("%PDF-"u8))
            return HasPdfActiveContent(bytes)
                ? new AttachmentCheck(AttachmentCheckOutcome.ActiveContent)
                : new AttachmentCheck(AttachmentCheckOutcome.Ok, "application/pdf");
        if (bytes.AsSpan().StartsWith(PngMagic))
            return new AttachmentCheck(AttachmentCheckOutcome.Ok, "image/png");
        if (bytes.AsSpan().StartsWith(JpegMagic))
            return new AttachmentCheck(AttachmentCheckOutcome.Ok, "image/jpeg");
        if (bytes.AsSpan().StartsWith(ZipMagic))
            return CheckOfficePackage(bytes);
        return new AttachmentCheck(AttachmentCheckOutcome.UnsupportedType);
    }

    // PDF names stay literal outside compressed streams, so a raw scan catches the usual
    // carriers. shortcut: JavaScript hidden inside a compressed object stream needs a PDF
    // parser; the scanner still sees the bytes and #40's ICAP/sandbox question covers it.
    private static bool HasPdfActiveContent(byte[] bytes) =>
        bytes.AsSpan().IndexOf("/JavaScript"u8) >= 0
        || bytes.AsSpan().IndexOf("/JS"u8) >= 0
        || bytes.AsSpan().IndexOf("/EmbeddedFile"u8) >= 0
        || bytes.AsSpan().IndexOf("/EmbeddedFiles"u8) >= 0;

    private static AttachmentCheck CheckOfficePackage(byte[] bytes)
    {
        try
        {
            using var stream = new MemoryStream(bytes, writable: false);
            using var archive = new ZipArchive(stream, ZipArchiveMode.Read);
            // Read only the central directory: no entry is decompressed here, so a bomb's
            // declared sizes are refused before any work grows with them.
            if (archive.Entries.Count > MaxZipEntries)
                return new AttachmentCheck(AttachmentCheckOutcome.ZipLimitExceeded);
            long uncompressed = 0;
            foreach (var entry in archive.Entries)
            {
                if (entry.FullName.EndsWith("vbaProject.bin", StringComparison.OrdinalIgnoreCase))
                    return new AttachmentCheck(AttachmentCheckOutcome.ActiveContent);
                uncompressed += entry.Length;
                if (uncompressed > MaxUncompressedBytes)
                    return new AttachmentCheck(AttachmentCheckOutcome.ZipLimitExceeded);
            }
            var storedType = OfficeMainType(archive);
            return storedType is null
                ? new AttachmentCheck(AttachmentCheckOutcome.UnsupportedType)
                : new AttachmentCheck(AttachmentCheckOutcome.Ok, storedType);
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException
            or XmlException or NotSupportedException)
        {
            return new AttachmentCheck(AttachmentCheckOutcome.UnsupportedType);
        }
    }

    private static string? OfficeMainType(ZipArchive archive)
    {
        const string relationshipType =
            "http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument";
        const string strictRelationshipType =
            "http://purl.oclc.org/ooxml/officeDocument/relationships/officeDocument";
        XNamespace relationships = "http://schemas.openxmlformats.org/package/2006/relationships";
        XNamespace contentTypes = "http://schemas.openxmlformats.org/package/2006/content-types";

        var packageRelationships = ReadPackageMetadata(archive, "_rels/.rels");
        if (packageRelationships?.Name != relationships + "Relationships")
            return null;
        var officeParts = packageRelationships.Elements(relationships + "Relationship")
            .Where(element => (string?)element.Attribute("Type") is relationshipType or strictRelationshipType)
            .Take(2)
            .ToArray();
        if (officeParts is not [var relationship]
            || (string?)relationship.Attribute("TargetMode") is not (null or "Internal"))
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
            ("application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml",
                "document",
                "http://schemas.openxmlformats.org/wordprocessingml/2006/main"
                    or "http://purl.oclc.org/ooxml/wordprocessingml/main")
                => "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
            ("application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml",
                "workbook",
                "http://schemas.openxmlformats.org/spreadsheetml/2006/main"
                    or "http://purl.oclc.org/ooxml/spreadsheetml/main")
                => "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            _ => null,
        };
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
}
