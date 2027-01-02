using System.Text;
using EgxGenesis.Modules.Records;
using PdfSharpDocument = PdfSharp.Pdf.PdfDocument;

namespace EgxGenesis.Api.Tests.Signatures;

/// <summary>T8/T15 unit gates on the untrusted PDF/image pipeline: only a valid, unencrypted,
/// active-content-free PDF is stamped; active content is found through parsed objects
/// (including compressed object streams) rather than a raw byte search; the real rendered
/// Arabic fixture keeps its pages and Arabic text when signed; the signature image is
/// validated and stripped of metadata; the 3 placement modes behave as specified.</summary>
public sealed class SignaturePdfTests
{
    private static readonly byte[] Signature = SignatureTestData.ValidPng();

    [Fact]
    public void Non_pdf_is_refused()
    {
        var check = SignaturePdf.Inspect("%PDF-"u8.ToArray() is { } _ ? "PK\u0003\u0004 not a pdf"u8.ToArray() : []);
        Assert.Equal(SignaturePdfStatus.NotPdf, check.Status);
        Assert.Equal(SignaturePdfStatus.NotPdf, SignaturePdf.Inspect(SignatureTestData.ValidPng()).Status);
    }

    [Fact]
    public void Encrypted_pdf_is_refused()
    {
        using var document = new PdfSharpDocument();
        document.AddPage();
        document.SecuritySettings.UserPassword = "secret";
        document.SecuritySettings.OwnerPassword = "owner";
        using var buffer = new MemoryStream();
        document.Save(buffer, false);
        Assert.Equal(SignaturePdfStatus.Encrypted, SignaturePdf.Inspect(buffer.ToArray()).Status);
    }

    [Fact]
    public void Parsed_action_and_embedded_file_objects_are_refused()
    {
        var javascript = SignatureTestData.PdfWithCatalog(
            "/OpenAction << /S /JavaScript /JS (app.alert(1)) >>");
        Assert.Equal(SignaturePdfStatus.ActiveContent, SignaturePdf.Inspect(javascript).Status);

        var embedded = SignatureTestData.PdfWithCatalog(
            "/Names << /EmbeddedFiles << /Names [(x) 1 0 R] >> >>");
        Assert.Equal(SignaturePdfStatus.ActiveContent, SignaturePdf.Inspect(embedded).Status);

        var pageAction = SignatureTestData.PdfWithPageExtra(
            "/AA << /O << /S /JavaScript /JS (app.alert(1)) >> >>");
        Assert.Equal(SignaturePdfStatus.ActiveContent, SignaturePdf.Inspect(pageAction).Status);

        var remote = SignatureTestData.PdfWithCatalog("/OpenAction << /S /GoToR /F (elsewhere.pdf) >>");
        Assert.Equal(SignaturePdfStatus.ActiveContent, SignaturePdf.Inspect(remote).Status);

        var gotoR = SignatureTestData.PdfWithPageExtra(
            "/Annots [<< /Type /Annot /Subtype /Link /A << /S /GoToR /F (elsewhere.pdf) >> >>]");
        Assert.Equal(SignaturePdfStatus.ActiveContent, SignaturePdf.Inspect(gotoR).Status);

        var launch = SignatureTestData.PdfWithPageExtra(
            "/Annots [<< /Type /Annot /Subtype /Link /A << /S /Launch /F (other.exe) >> >>]");
        Assert.Equal(SignaturePdfStatus.ActiveContent, SignaturePdf.Inspect(launch).Status);
    }

    [Fact]
    public void Benign_text_mentioning_javascript_is_not_active_content()
    {
        // T15: the gate reads parsed objects, not raw characters inside page content.
        var benign = SignatureTestData.Pdf(1,
            "BT /F1 12 Tf 72 720 Td (mention /JavaScript /AA in text) Tj ET");
        Assert.Equal(SignaturePdfStatus.Ok, SignaturePdf.Inspect(benign).Status);
    }

    [Fact]
    public void Compressed_object_stream_action_is_rejected()
    {
        var pdf = SignatureTestData.CompressedObjectStreamActionPdf();
        Assert.DoesNotContain("/JavaScript"u8.ToArray(), pdf);
        Assert.Equal(SignaturePdfStatus.ActiveContent, SignaturePdf.Inspect(pdf).Status);
    }

    [Fact]
    public void Corrupt_and_too_many_pages_are_refused()
    {
        Assert.Equal(SignaturePdfStatus.Corrupt, SignaturePdf.Inspect("%PDF-1.6 garbage"u8.ToArray()).Status);
        var tooMany = SignatureTestData.Pdf(SignaturePdf.MaxPages + 1);
        Assert.Equal(SignaturePdfStatus.TooManyPages, SignaturePdf.Inspect(tooMany).Status);
    }

    [Fact]
    public void Real_rendered_arabic_pdf_keeps_pages_and_rendered_text_when_signed()
    {
        var original = SignatureTestData.RealArabicPdf();
        var originalHash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(original));
        var check = SignaturePdf.Inspect(original);
        Assert.Equal(SignaturePdfStatus.Ok, check.Status);
        Assert.True(check.PageCount >= 1);

        var arabicBefore = SignatureTestData.RenderedArabicText(original);
        Assert.NotEmpty(arabicBefore);
        Assert.Contains(arabicBefore, character => character is >= '\u0600' and <= '\u06FF'
            or >= '\uFE70' and <= '\uFEFF');
        var streamsBefore = SignatureTestData.DecodedStreams(original);
        Assert.Contains(streamsBefore, stream => stream.Contains("begincmap", StringComparison.Ordinal));
        Assert.Contains(streamsBefore, stream => stream.Contains("ActualText", StringComparison.Ordinal));

        var placement = SignaturePdf.ResolvePlacement(
            new SignatureStepSnapshot(true, "doc", ["draw"], SignaturePlacements.Tap), check.PageCount,
            1, 0.5, 0.9);
        var sanitized = SignatureImages.Sanitize(Signature, pngOnly: true)!;
        var stamped = SignaturePdf.Stamp(original, sanitized, placement);
        var outputCheck = SignaturePdf.Inspect(stamped);
        Assert.Equal(SignaturePdfStatus.Ok, outputCheck.Status);
        Assert.Equal(check.PageCount, outputCheck.PageCount);
        Assert.Equal(originalHash, Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(original)));
        Assert.NotEqual(originalHash, Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(stamped)));

        // The rendered Arabic text and its mapping survive byte-for-byte, and no signer/date
        // annotation text is drawn on the document (the Signature Record holds those details).
        Assert.Equal(arabicBefore, SignatureTestData.RenderedArabicText(stamped));
        var streamsAfter = SignatureTestData.DecodedStreams(stamped);
        Assert.Contains(streamsAfter, stream => stream.Contains("begincmap", StringComparison.Ordinal));
        Assert.Contains(streamsAfter, stream => stream.Contains("ActualText", StringComparison.Ordinal));
    }

    [Fact]
    public void Output_gate_is_repeated_on_the_stamped_document()
    {
        var original = SignatureTestData.Pdf(1);
        var placement = SignaturePdf.ResolvePlacement(
            new SignatureStepSnapshot(true, "doc", ["draw"], SignaturePlacements.Tap), 1, 1, 0.5, 0.8);
        var stamped = SignaturePdf.Stamp(original, SignatureImages.Sanitize(Signature, pngOnly: true)!,
            placement);
        Assert.Equal(SignaturePdfStatus.Ok, SignaturePdf.Inspect(stamped).Status);
        Assert.Equal(SignaturePdfStatus.Ok, SignaturePdf.Inspect(SignaturePdf.Stamp(stamped,
            SignatureImages.Sanitize(Signature, pngOnly: true)!, placement)).Status);

        // A compact active document is rejected by the same gate wherever it is produced.
        Assert.Equal(SignaturePdfStatus.ActiveContent,
            SignaturePdf.Inspect(SignatureTestData.CompressedObjectStreamActionPdf()).Status);
    }

    [Fact]
    public void Placement_modes_follow_the_lead_decision()
    {
        var tap = SignaturePdf.ResolvePlacement(
            new SignatureStepSnapshot(true, "doc", ["draw"], SignaturePlacements.Tap), 3, 2, 0.25, 0.35);
        Assert.Equal((2, 0.25, 0.35), (tap.Page, tap.CentreX, tap.CentreY));
        Assert.Equal((3, 0.5, 0.9), TapDefault());

        var fixedPlacement = SignaturePdf.ResolvePlacement(
            new SignatureStepSnapshot(true, "doc", ["draw"], SignaturePlacements.Fixed, 1, 0.8, 0.15), 3,
            2, 0.1, 0.1);
        Assert.Equal((1, 0.8, 0.15), (fixedPlacement.Page, fixedPlacement.CentreX, fixedPlacement.CentreY));

        var lastPage = SignaturePdf.ResolvePlacement(
            new SignatureStepSnapshot(true, "doc", ["draw"], SignaturePlacements.LastPage), 3, 1, 0.1, 0.1);
        Assert.Equal((3, 0.5, 0.9), (lastPage.Page, lastPage.CentreX, lastPage.CentreY));

        Assert.Throws<InvalidOperationException>(() => SignaturePdf.ResolvePlacement(
            new SignatureStepSnapshot(true, "doc", ["draw"], SignaturePlacements.Tap), 2, 3, 0.5, 0.5));
        Assert.Throws<InvalidOperationException>(() => SignaturePdf.ResolvePlacement(
            new SignatureStepSnapshot(true, "doc", ["draw"], SignaturePlacements.Tap), 2, 1, 1.5, 0.5));
        Assert.Throws<InvalidOperationException>(() => SignaturePdf.ResolvePlacement(
            new SignatureStepSnapshot(true, "doc", ["draw"], SignaturePlacements.Fixed, 4, 0.5, 0.5), 2,
            1, 0.5, 0.5));
        return;

        (int Page, double CentreX, double CentreY) TapDefault()
        {
            var placement = SignaturePdf.ResolvePlacement(
                new SignatureStepSnapshot(true, "doc", ["draw"], SignaturePlacements.Tap), 3, null, null, null);
            return (placement.Page, placement.CentreX, placement.CentreY);
        }
    }

    [Fact]
    public void Png_and_jpeg_are_sanitized_and_metadata_stripped()
    {
        var withText = SignatureTestData.PngWithText("Comment", "secret-metadata");
        Assert.Contains("secret-metadata"u8.ToArray(), withText);
        var png = SignatureImages.Sanitize(withText, pngOnly: true)!;
        Assert.Equal("image/png", png.ContentType);
        Assert.Equal(2, png.Width);
        Assert.Equal(1, png.Height);
        Assert.DoesNotContain("secret-metadata"u8.ToArray(), png.Bytes);
        Assert.Equal(SignaturePdfStatus.Ok, SignaturePdf.Inspect(SignatureTestData.Pdf(1)).Status);

        var exif = SignatureTestData.JpegWithExif();
        Assert.Contains("secret-location"u8.ToArray(), exif);
        var jpeg = SignatureImages.Sanitize(exif, pngOnly: false)!;
        Assert.Equal("image/jpeg", jpeg.ContentType);
        Assert.Equal(2, jpeg.Width);
        Assert.Equal(1, jpeg.Height);
        Assert.DoesNotContain("secret-location"u8.ToArray(), jpeg.Bytes);
        Assert.Null(SignatureImages.Sanitize(exif, pngOnly: true));
        Assert.Null(SignatureImages.Sanitize("not an image"u8.ToArray(), pngOnly: false));
    }
}
