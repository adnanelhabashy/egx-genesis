// Phase 0 gate P10 (issue #51): prove uploads are type-checked from content,
// quarantined, scanned with ClamAV, and unopenable until clean (ADR-0028).
// Vocabulary: GLOSSARY.md — Attachment, quarantine.

using System.Net;

namespace EgxGenesis.Api.Tests.Spikes.Attachments;

/// <summary>Runs against the live ClamAV container from compose.yml (port 3310).</summary>
public class AttachmentScanTests(AttachmentScanSpike spike) : IClassFixture<AttachmentScanSpike>
{
    [Fact]
    public async Task A_renamed_executable_is_rejected_by_content_signature()
    {
        // MZ header (Windows PE) named .pdf: the declared name lies, the bytes do not.
        var executable = new byte[] { 0x4D, 0x5A, 0x90, 0x00, 0x03, 0x00, 0x00, 0x00 }
            .Concat(new byte[64]).ToArray();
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
        var tooBig = new byte[AttachmentScanSpike.MaxBytes + 1];
        tooBig.AsSpan(0, 4).Fill((byte)'%'); // Would sniff as PDF; size must still reject.
        var before = spike.QuarantinedFileCount; // The fixture is shared across the class.

        var response = await spike.UploadAsync("annual-report.pdf", tooBig);

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        Assert.Equal(before, spike.QuarantinedFileCount);
    }

    [Fact]
    public async Task A_file_cannot_be_downloaded_before_a_clean_scan()
    {
        var pdf = AttachmentScanSpike.MinimalPdf("Quarterly disclosure, all clean.");
        spike.HoldScans(); // Deterministic pending window; clamd scans in ~8 ms warm.
        var upload = await spike.UploadAsync("quarterly-disclosure.pdf", pdf);
        Assert.Equal(HttpStatusCode.Created, upload.StatusCode);

        // PendingScan: the Attachment exists but is not openable yet.
        var before = await spike.DownloadAsync(upload.Id!.Value);
        try
        {
            Assert.Equal(HttpStatusCode.Forbidden, before.StatusCode);
            Assert.Equal(AttachmentScanSpike.StatusPendingScan, before.Status);
        }
        finally
        {
            spike.ReleaseScans();
        }

        await spike.WaitUntilScannedAsync(upload.Id.Value);

        var after = await spike.DownloadAsync(upload.Id.Value);
        Assert.Equal(HttpStatusCode.OK, after.StatusCode);
        Assert.Equal(AttachmentScanSpike.StatusClean, after.Status);
        // What comes back is exactly what was uploaded, byte for byte.
        Assert.Equal(pdf, after.Bytes);
    }

    [Fact]
    public async Task An_EICAR_file_is_caught_and_isolated()
    {
        // The industry-standard EICAR test string, carried inside a structurally
        // valid PDF so it passes the content-signature allowlist and reaches the
        // scanner — the realistic attack shape, not a bare .txt.
        var pdf = AttachmentScanSpike.MinimalPdf(AttachmentScanSpike.EicarTestString);
        var upload = await spike.UploadAsync("financial-statements.pdf", pdf);
        Assert.Equal(HttpStatusCode.Created, upload.StatusCode);

        await spike.WaitUntilScannedAsync(upload.Id.Value);
        var status = await spike.StatusAsync(upload.Id.Value);
        Assert.Equal(AttachmentScanSpike.StatusInfected, status.Status);
        Assert.Contains("Eicar", status.Signature);

        // Isolated: kept in quarantine, never downloadable.
        var download = await spike.DownloadAsync(upload.Id.Value);
        Assert.Equal(HttpStatusCode.Forbidden, download.StatusCode);
        Assert.True(spike.IsQuarantined(upload.Id.Value));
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

        await spike.WaitUntilScanAttemptedAsync(upload.Id!.Value);

        var status = await spike.StatusAsync(upload.Id.Value);
        Assert.Equal(AttachmentScanSpike.StatusPendingScan, status.Status); // No verdict, no opening.
        Assert.True(status.ScanAttempts >= 1);

        var download = await spike.DownloadAsync(upload.Id.Value);
        Assert.Equal(HttpStatusCode.Forbidden, download.StatusCode);
    }
}

public class ScanOutageFixture : AttachmentScanSpike
{
    // Nothing listens here: every scan attempt fails and the verdict stays unknown.
    public ScanOutageFixture() : base("127.0.0.1", 1) { }
}

