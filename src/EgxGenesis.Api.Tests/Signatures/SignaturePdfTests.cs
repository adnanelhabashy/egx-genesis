using System.Text;
using EgxGenesis.Modules.Records;

namespace EgxGenesis.Api.Tests.Signatures;

/// <summary>T8 unit gates on the untrusted PDF/image pipeline: only a valid, unencrypted,
/// active-content-free PDF is stamped; page structure and Arabic bytes are preserved; the
/// signature image is validated and stripped of metadata; the 3 placement modes behave as
/// specified and modes 2/3 ignore client coordinates.</summary>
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
        var pdf = SignatureTestData.Pdf(1,
            "BT /F1 12 Tf 72 720 Td (x) Tj ET % /Encrypt 5 0 R");
        Assert.Equal(SignaturePdfStatus.Encrypted, SignaturePdf.Inspect(pdf).Status);
    }

    [Fact]
    public void Javascript_and_embedded_files_are_refused()
    {
        var javascript = SignatureTestData.Pdf(1,
            "BT /F1 12 Tf 72 720 Td (x) Tj ET % <</JavaScript /AA 1>>");
        Assert.Equal(SignaturePdfStatus.ActiveContent, SignaturePdf.Inspect(javascript).Status);
        var embedded = SignatureTestData.Pdf(1,
            "BT /F1 12 Tf 72 720 Td (x) Tj ET % /EmbeddedFile");
        Assert.Equal(SignaturePdfStatus.ActiveContent, SignaturePdf.Inspect(embedded).Status);
    }

    [Fact]
    public void Corrupt_and_too_many_pages_are_refused()
    {
        Assert.Equal(SignaturePdfStatus.Corrupt, SignaturePdf.Inspect("%PDF-1.6 garbage"u8.ToArray()).Status);
        var tooMany = SignatureTestData.Pdf(SignaturePdf.MaxPages + 1);
        Assert.Equal(SignaturePdfStatus.TooManyPages, SignaturePdf.Inspect(tooMany).Status);
    }

    [Fact]
    public void Stamp_preserves_pages_and_arabic_content_and_leaves_original_unchanged()
    {
        var arabic = "التوقيع الداخلي للموافقة";
        var content = $"BT /F1 12 Tf 72 720 Td <{SignatureTestData.ArabicHex(arabic)}> Tj ET";
        var original = SignatureTestData.Pdf(2, content, "BT /F1 12 Tf 72 700 Td (Second page) Tj ET");
        var originalHash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(original));
        var check = SignaturePdf.Inspect(original);
        Assert.Equal(SignaturePdfStatus.Ok, check.Status);
        Assert.Equal(2, check.PageCount);

        var placement = SignaturePdf.ResolvePlacement(
            new SignatureStepSnapshot(true, "doc", ["draw"], SignaturePlacements.Tap), check.PageCount, 2, 0.3, 0.8);
        var sanitized = SignatureImages.Sanitize(Signature, pngOnly: true)!;
        var stamped = SignaturePdf.Stamp(original, sanitized, placement);
        var outputCheck = SignaturePdf.Inspect(stamped);
        Assert.Equal(SignaturePdfStatus.Ok, outputCheck.Status);
        Assert.Equal(2, outputCheck.PageCount);
        Assert.NotEqual(originalHash, Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(stamped)));
        Assert.Equal(originalHash, Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(original)));

        var expected = Encoding.ASCII.GetBytes(SignatureTestData.ArabicHex(arabic));
        Assert.NotEqual(originalHash, Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(stamped)));
        var streams = SignatureTestData.PdfStreams(stamped);
        Assert.Contains(streams, stream => Contains(stream, expected));
        Assert.True(streams.Any(stream => Encoding.ASCII.GetString(stream).Contains("Second page", StringComparison.Ordinal)));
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

    private static bool Contains(byte[] haystack, byte[] needle)
    {
        for (var i = 0; i <= haystack.Length - needle.Length; i++)
        {
            var match = true;
            for (var j = 0; j < needle.Length; j++)
                if (haystack[i + j] != needle[j]) { match = false; break; }
            if (match) return true;
        }
        return false;
    }
}
