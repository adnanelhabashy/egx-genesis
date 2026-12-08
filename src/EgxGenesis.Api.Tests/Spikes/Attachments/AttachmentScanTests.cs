// Phase 0 gate P10 (issue #51): prove uploads are type-checked from content,
// quarantined, scanned with ClamAV, and unopenable until clean (ADR-0028).
// Vocabulary: GLOSSARY.md — Attachment, quarantine.

using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Reflection.PortableExecutable;

namespace EgxGenesis.Api.Tests.Spikes.Attachments;

/// <summary>Runs against the live ClamAV container from compose.yml (port 3310).</summary>
public class AttachmentScanTests(AttachmentScanSpike spike) : IClassFixture<AttachmentScanSpike>
{
    [Fact]
    public async Task A_renamed_executable_is_rejected_by_content_signature()
    {
        var executable = await File.ReadAllBytesAsync(Path.Combine(AppContext.BaseDirectory, "EgxGenesis.Api.dll"));
        using var pe = new PEReader(new MemoryStream(executable));
        Assert.NotNull(pe.PEHeaders.PEHeader);
        Assert.True(pe.PEHeaders.CorHeader?.EntryPointTokenOrRelativeVirtualAddress > 0);
        var before = spike.QuarantinedFileCount; // The fixture is shared across the class.

        var response = await spike.UploadAsync("board-resolution.pdf", executable);
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, response.StatusCode);

        // A truncated ZIP body named .docx is rejected, not a 500: the type-check
        // gate must answer, never crash, on crafted short content.
        var shortZip = await spike.UploadAsync("truncated.docx", [0x50, 0x4B, 0x03, 0x04, 0x00]);
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, shortZip.StatusCode);

        Assert.Equal(before, spike.QuarantinedFileCount);
    }

    [Fact]
    public async Task An_oversized_file_is_rejected_before_it_is_stored()
    {
        var pdf = AttachmentScanSpike.MinimalPdf("Oversized disclosure.");
        var tooBig = new byte[AttachmentScanSpike.MaxBytes + 1];
        pdf.CopyTo(tooBig, 0);
        var before = spike.QuarantinedFileCount; // The fixture is shared across the class.

        var response = await spike.UploadAsync("annual-report.pdf", tooBig);

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        Assert.Equal(before, spike.QuarantinedFileCount);
    }

    [Theory]
    [InlineData("word/document.xml", "application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml", "<document xmlns='http://schemas.openxmlformats.org/wordprocessingml/2006/main'><body/></document>", HttpStatusCode.Created)]
    [InlineData("xl/workbook.xml", "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml", "<workbook xmlns='http://schemas.openxmlformats.org/spreadsheetml/2006/main'><sheets/></workbook>", HttpStatusCode.Created)]
    [InlineData("ppt/presentation.xml", "application/vnd.openxmlformats-officedocument.presentationml.presentation.main+xml", "<presentation xmlns='http://schemas.openxmlformats.org/presentationml/2006/main'/>", HttpStatusCode.UnsupportedMediaType)]
    [InlineData("word/document.xml", null, "<document xmlns='http://schemas.openxmlformats.org/wordprocessingml/2006/main'/>", HttpStatusCode.UnsupportedMediaType)]
    [InlineData("word/document.xml", "application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml", "<part/>", HttpStatusCode.UnsupportedMediaType)]
    public async Task The_Office_package_main_part_determines_the_type(
        string partName, string? contentType, string mainPart, HttpStatusCode expected)
    {
        using var bytes = new MemoryStream();
        using (var archive = new ZipArchive(bytes, ZipArchiveMode.Create, leaveOpen: true))
        {
            // Keep metadata after other content to exercise packages with arbitrary entry order.
            WriteEntry(archive, "note.txt", new string('a', 1024));
            WriteEntry(archive, partName, mainPart);
            WriteEntry(archive, "_rels/.rels", $"""
                <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
                  <Relationship Id="office" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="{partName}"/>
                </Relationships>
                """);
            if (contentType is not null)
            {
                WriteEntry(archive, "[Content_Types].xml", $"""
                    <Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">
                      <Override PartName="/{partName}" ContentType="{contentType}"/>
                    </Types>
                    """);
            }
        }

        var before = spike.QuarantinedFileCount;
        var upload = await spike.UploadAsync("report.bin", bytes.ToArray());
        Assert.Equal(expected, upload.StatusCode);
        if (expected == HttpStatusCode.Created)
        {
            var id = Assert.IsType<Guid>(upload.Id);
            Assert.True(spike.IsQuarantined(id));
            await spike.WaitUntilScannedAsync(id);
        }
        else
        {
            Assert.Equal(before, spike.QuarantinedFileCount);
        }
    }

    private static void WriteEntry(ZipArchive archive, string name, string text)
    {
        using var writer = new StreamWriter(archive.CreateEntry(name, CompressionLevel.NoCompression).Open());
        writer.Write(text);
    }

    [Fact]
    public async Task A_partial_scanner_reply_is_not_a_verdict()
    {
        await using var complete = new MemoryStream("stream: OK\0"u8.ToArray());
        Assert.Equal("stream: OK", await AttachmentScanSpike.ReadClamdVerdictAsync(complete, CancellationToken.None));

        await using var incomplete = new MemoryStream("stream: OK"u8.ToArray());
        await Assert.ThrowsAsync<IOException>(() =>
            AttachmentScanSpike.ReadClamdVerdictAsync(incomplete, CancellationToken.None));
    }

    [Fact]
    public async Task A_file_cannot_be_downloaded_before_a_clean_scan()
    {
        var pdf = AttachmentScanSpike.MinimalPdf("Quarterly disclosure, all clean.");
        spike.HoldScans(); // Deterministic pending window; clamd scans in ~8 ms warm.
        Guid id;
        try
        {
            var upload = await spike.UploadAsync("quarterly-disclosure.pdf", pdf);
            Assert.Equal(HttpStatusCode.Created, upload.StatusCode);
            id = Assert.IsType<Guid>(upload.Id);
            Assert.True(spike.IsQuarantined(id));
            var before = await spike.DownloadAsync(id);
            Assert.Equal(HttpStatusCode.Forbidden, before.StatusCode);
            Assert.Equal(AttachmentScanSpike.StatusPendingScan, before.Status);
        }
        finally
        {
            spike.ReleaseScans();
        }

        await spike.WaitUntilScannedAsync(id);
        var after = await spike.DownloadAsync(id);
        Assert.Equal(HttpStatusCode.OK, after.StatusCode);
        Assert.Equal(AttachmentScanSpike.StatusClean, after.Status);
        // What comes back is exactly what was uploaded, byte for byte.
        Assert.Equal(pdf, after.Bytes);
    }

    [Fact]
    public async Task An_EICAR_file_is_caught_and_isolated()
    {
        // The standard EICAR test string reaches ClamAV inside a PDF content stream.
        var pdf = AttachmentScanSpike.MinimalPdf(AttachmentScanSpike.EicarTestString);
        var upload = await spike.UploadAsync("financial-statements.pdf", pdf);
        Assert.Equal(HttpStatusCode.Created, upload.StatusCode);

        var id = Assert.IsType<Guid>(upload.Id);
        await spike.WaitUntilScannedAsync(id);
        var status = await spike.StatusAsync(id);
        Assert.Equal(AttachmentScanSpike.StatusInfected, status.Status);
        Assert.Contains("Eicar", status.Signature);

        // Isolated: kept in quarantine, never downloadable.
        var download = await spike.DownloadAsync(id);
        Assert.Equal(HttpStatusCode.Forbidden, download.StatusCode);
        Assert.True(spike.IsQuarantined(id));
    }
}

/// <summary>Runs against an unreachable clamd: proves the pipeline fails closed.</summary>
public class ScanOutageTests(ScanOutageFixture spike) : IClassFixture<ScanOutageFixture>
{
    [Fact]
    public async Task A_scan_outage_leaves_the_attachment_unopenable()
    {
        var upload = await spike.UploadAsync("urgent-letter.pdf", AttachmentScanSpike.MinimalPdf("Scan me, if you can."));
        Assert.Equal(HttpStatusCode.Created, upload.StatusCode);

        var id = Assert.IsType<Guid>(upload.Id);
        await spike.WaitUntilScanFailedAsync(id);

        var status = await spike.StatusAsync(id);
        Assert.Equal(AttachmentScanSpike.StatusPendingScan, status.Status);
        Assert.True(status.ScanFailed);
        Assert.Null(status.Signature);

        var download = await spike.DownloadAsync(id);
        Assert.Equal(HttpStatusCode.Forbidden, download.StatusCode);
        Assert.True(spike.IsQuarantined(id));
    }
}

public class ScanOutageFixture : AttachmentScanSpike
{
    private readonly Socket _boundSocket;

    public ScanOutageFixture() : this(ReserveUnusedPort()) { }

    private ScanOutageFixture(Socket socket) : base("127.0.0.1", ((IPEndPoint)socket.LocalEndPoint!).Port)
    {
        _boundSocket = socket;
    }

    public override async Task DisposeAsync()
    {
        using (_boundSocket)
            await base.DisposeAsync();
    }

    private static Socket ReserveUnusedPort()
    {
        // Bind without listening so the kernel refuses connections to this port.
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        return socket;
    }
}
