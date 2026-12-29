using System.IO.Compression;
using System.Reflection.PortableExecutable;
using EgxGenesis.Modules.Records;

namespace EgxGenesis.Api.Tests.Attachments;

/// <summary>The content-signature gate (ADR-0028, issue #79): the bytes decide the type, and
/// ZIP bombs and active PDF/Office content are refused before quarantine.</summary>
public class AttachmentContentTests
{
    [Theory]
    [MemberData(nameof(TypeCases))]
    public void Type_checks(string name, byte[] bytes, AttachmentCheckOutcome outcome, string? storedType)
    {
        var check = AttachmentContent.Check(bytes);

        Assert.True(check.Outcome == outcome, $"{name}: expected {outcome}, got {check.Outcome}");
        Assert.True(check.ContentType == storedType,
            $"{name}: expected stored type {storedType ?? "none"}, got {check.ContentType ?? "none"}");
        if (outcome != AttachmentCheckOutcome.Ok)
            Assert.NotNull(check.ErrorCode);
    }

    public static TheoryData<string, byte[], AttachmentCheckOutcome, string?> TypeCases()
    {
        var cases = new TheoryData<string, byte[], AttachmentCheckOutcome, string?>
        {
            { "pdf", "%PDF-1.7\n%%EOF"u8.ToArray(), AttachmentCheckOutcome.Ok, "application/pdf" },
            { "png", [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00], AttachmentCheckOutcome.Ok, "image/png" },
            { "jpeg", [0xFF, 0xD8, 0xFF, 0xE0, 0x00], AttachmentCheckOutcome.Ok, "image/jpeg" },
            { "docx", OfficePackage("word/document.xml",
                "application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml",
                "<document xmlns='http://schemas.openxmlformats.org/wordprocessingml/2006/main'><body/></document>"),
                AttachmentCheckOutcome.Ok, "application/vnd.openxmlformats-officedocument.wordprocessingml.document" },
            { "xlsx", OfficePackage("xl/workbook.xml",
                "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml",
                "<workbook xmlns='http://schemas.openxmlformats.org/spreadsheetml/2006/main'><sheets/></workbook>"),
                AttachmentCheckOutcome.Ok, "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet" },
            { "gif-is-not-allowlisted", [0x47, 0x49, 0x46, 0x38, 0x39, 0x61, 0x00], AttachmentCheckOutcome.UnsupportedType, null },
            { "truncated-zip", [0x50, 0x4B, 0x03, 0x04, 0x00], AttachmentCheckOutcome.UnsupportedType, null },
            { "pptx", OfficePackage("ppt/presentation.xml",
                "application/vnd.openxmlformats-officedocument.presentationml.presentation.main+xml",
                "<presentation xmlns='http://schemas.openxmlformats.org/presentationml/2006/main'/>"),
                AttachmentCheckOutcome.UnsupportedType, null },
            { "empty", [], AttachmentCheckOutcome.UnsupportedType, null },
        };
        return cases;
    }

    // Large payloads stay out of TypeCases: xUnit serializes theory data at discovery, and these
    // two rows cost it over 11 GB (#487).
    [Fact]
    public void Too_large_payload_is_refused()
    {
        var check = AttachmentContent.Check(new byte[AttachmentContent.MaxBytes + 1]);

        Assert.Equal(AttachmentCheckOutcome.PayloadTooLarge, check.Outcome);
        Assert.Null(check.ContentType);
        Assert.NotNull(check.ErrorCode);
    }

    // A renamed executable: the PE header, not the ".pdf" name, decides.
    [Fact]
    public void Renamed_executable_is_refused()
    {
        var check = AttachmentContent.Check(Executable());

        Assert.Equal(AttachmentCheckOutcome.UnsupportedType, check.Outcome);
        Assert.Null(check.ContentType);
        Assert.NotNull(check.ErrorCode);
    }

    [Fact]
    public void Pdf_javascript_is_refused()
    {
        foreach (var marker in new[] { "/JavaScript", "/JS", "/EmbeddedFile", "/EmbeddedFiles" })
        {
            var bytes = System.Text.Encoding.ASCII.GetBytes(
                $"%PDF-1.7\n1 0 obj\n<< /Type /Filespec {marker} 5 0 R >>\nendobj\n%%EOF");
            var check = AttachmentContent.Check(bytes);
            Assert.Equal(AttachmentCheckOutcome.ActiveContent, check.Outcome);
            Assert.Equal("active_content", check.ErrorCode);
        }

        Assert.Equal(AttachmentCheckOutcome.Ok, AttachmentContent.Check("%PDF-1.7\n%%EOF"u8.ToArray()).Outcome);
    }

    [Fact]
    public void Zip_bomb_is_refused()
    {
        // Too many entries: refused from the central directory alone.
        using var many = new MemoryStream();
        using (var archive = new ZipArchive(many, ZipArchiveMode.Create, leaveOpen: true))
            for (var index = 0; index <= AttachmentContent.MaxZipEntries; index++)
                archive.CreateEntry($"note-{index}.txt");
        var tooMany = AttachmentContent.Check(many.ToArray());
        Assert.Equal(AttachmentCheckOutcome.ZipLimitExceeded, tooMany.Outcome);
        Assert.Equal("zip_limit_exceeded", tooMany.ErrorCode);

        // A single entry whose declared uncompressed size is above the cap.
        var path = Path.Combine(Path.GetTempPath(), $"egx-zip-bomb-{Guid.NewGuid():N}.zip");
        try
        {
            using (var file = File.Create(path))
            using (var archive = new ZipArchive(file, ZipArchiveMode.Create))
            {
                using var entry = archive.CreateEntry("zeros.bin", CompressionLevel.Optimal).Open();
                var chunk = new byte[1024 * 1024];
                for (var written = 0L; written <= AttachmentContent.MaxUncompressedBytes; written += chunk.Length)
                    entry.Write(chunk);
            }
            var bomb = AttachmentContent.Check(File.ReadAllBytes(path));
            Assert.Equal(AttachmentCheckOutcome.ZipLimitExceeded, bomb.Outcome);
        }
        finally
        {
            File.Delete(path);
        }

        // An Office macro part is active content before any scan.
        using var macro = new MemoryStream();
        using (var archive = new ZipArchive(macro, ZipArchiveMode.Create, leaveOpen: true))
            archive.CreateEntry("word/vbaProject.bin");
        Assert.Equal(AttachmentCheckOutcome.ActiveContent, AttachmentContent.Check(macro.ToArray()).Outcome);
    }

    private static byte[] OfficePackage(string partName, string contentType, string mainPart)
    {
        using var bytes = new MemoryStream();
        using (var archive = new ZipArchive(bytes, ZipArchiveMode.Create, leaveOpen: true))
        {
            // Metadata after content, so entry order never decides the type.
            WriteEntry(archive, "note.txt", new string('a', 1024));
            WriteEntry(archive, partName, mainPart);
            WriteEntry(archive, "_rels/.rels", $"""
                <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
                  <Relationship Id="office" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="{partName}"/>
                </Relationships>
                """);
            WriteEntry(archive, "[Content_Types].xml", $"""
                <Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">
                  <Override PartName="/{partName}" ContentType="{contentType}"/>
                </Types>
                """);
        }
        return bytes.ToArray();
    }

    private static void WriteEntry(ZipArchive archive, string name, string text)
    {
        using var writer = new StreamWriter(archive.CreateEntry(name, CompressionLevel.NoCompression).Open());
        writer.Write(text);
    }

    private static byte[] Executable()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "EgxGenesis.Api.Tests.dll");
        var bytes = File.ReadAllBytes(path);
        using var pe = new PEReader(new MemoryStream(bytes));
        Assert.NotNull(pe.PEHeaders.PEHeader);
        return bytes;
    }
}
