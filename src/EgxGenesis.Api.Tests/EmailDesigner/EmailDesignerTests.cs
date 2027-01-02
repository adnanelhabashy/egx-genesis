using System.Security.Cryptography;
using EgxGenesis.Modules.Audit;
using Designer = EgxGenesis.Modules.Audit.EmailDesigner;

namespace EgxGenesis.Api.Tests.EmailDesigner;

/// <summary>T11: block rules, caps and contrast enforced on the server; the renderer encodes
/// every Admin text and injects the approval URL exactly once; sealed values round-trip.</summary>
public sealed class EmailDesignerTests
{
    private const string ApprovalUrl = "https://approve.egx.test/tok?x=1&y=2";

    private static string Serialize(Designer.EmailDesignDocument document) => Designer.Serialize(document);

    private static Designer.EmailDesignDocument DocumentWith(
        IReadOnlyList<Designer.EmailBlock>? en = null, IReadOnlyList<Designer.EmailBlock>? ar = null,
        Designer.EmailColours? colours = null) => new(
        new Dictionary<string, IReadOnlyList<Designer.EmailBlock>>(StringComparer.Ordinal)
        {
            ["en"] = en ?? DefaultBlocks(),
            ["ar"] = ar ?? DefaultBlocks(),
        },
        colours ?? new Designer.EmailColours("#ffffff", "#1f2937", "#0f766e", "#ffffff"));

    private static IReadOnlyList<Designer.EmailBlock> DefaultBlocks() =>
    [
        new Designer.EmailBlock("heading", "Approval requested", null),
        new Designer.EmailBlock("text", "Please review.", null),
        new Designer.EmailBlock("button", "Review and sign", null),
        new Designer.EmailBlock("footer", "EGX Genesis", null),
    ];

    [Fact]
    public void Default_document_validates_clean()
    {
        Assert.Empty(Designer.Validate(Serialize(Designer.DefaultDocument())));
    }

    [Fact]
    public void Two_button_blocks_are_refused_per_language()
    {
        var blocks = new List<Designer.EmailBlock>(DefaultBlocks()) { new("button", "Again", null) };
        var errors = Designer.Validate(Serialize(DocumentWith(en: blocks)));
        Assert.Contains(errors, error => error.StartsWith("en") && error.Contains("only one"));
    }

    [Fact]
    public void Missing_button_block_is_refused()
    {
        var blocks = DefaultBlocks().Where(block => block.Type != "button").ToList();
        var errors = Designer.Validate(Serialize(DocumentWith(en: blocks)));
        Assert.Contains(errors, error => error.Contains("button block is required"));
    }

    [Fact]
    public void Block_count_cap_is_enforced()
    {
        var blocks = Enumerable.Repeat(new Designer.EmailBlock("divider", "", null), 13).ToList();
        var errors = Designer.Validate(Serialize(DocumentWith(en: blocks)));
        Assert.Contains(errors, error => error.Contains("exceeds the 12 block limit"));
    }

    [Fact]
    public void Heading_cap_is_enforced()
    {
        var blocks = new List<Designer.EmailBlock>
        {
            new("heading", new string('x', 101), null), new("button", "Go", null),
        };
        var errors = Designer.Validate(Serialize(DocumentWith(en: blocks)));
        Assert.Contains(errors, error => error.Contains("exceeds the 100 limit"));
    }

    [Fact]
    public void Low_contrast_text_is_refused()
    {
        var errors = Designer.Validate(Serialize(DocumentWith(
            colours: new Designer.EmailColours("#ffffff", "#cccccc", "#0f766e", "#ffffff"))));
        Assert.Contains(errors, error => error.Contains("contrast is below WCAG 2.2 AA 4.5:1"));
    }

    [Fact]
    public void Unknown_block_type_is_refused()
    {
        var blocks = new List<Designer.EmailBlock> { new("video", "", null), new("button", "Go", null) };
        var errors = Designer.Validate(Serialize(DocumentWith(en: blocks)));
        Assert.Contains(errors, error => error.Contains("unknown block type 'video'"));
    }

    [Fact]
    public void Logo_without_an_image_is_refused_and_bad_bytes_are_refused()
    {
        var noImage = new List<Designer.EmailBlock>
        {
            new("logo", "", null), new("button", "Go", null),
        };
        Assert.Contains(Designer.Validate(Serialize(DocumentWith(en: noImage))),
            error => error.Contains("an image is required"));

        var gifBytes = new List<Designer.EmailBlock>
        {
            new("logo", "", new Designer.EmailImage("image/gif", Convert.ToBase64String([1, 2, 3]))),
            new("button", "Go", null),
        };
        Assert.Contains(Designer.Validate(Serialize(DocumentWith(en: gifBytes))),
            error => error.Contains("only PNG and JPEG images are allowed"));
    }

    [Fact]
    public void Oversized_image_is_refused()
    {
        var bytes = new byte[Designer.MaxImageBytes + 1];
        bytes[0] = 0x89; bytes[1] = 0x50; bytes[2] = 0x4E; bytes[3] = 0x47;
        var blocks = new List<Designer.EmailBlock>
        {
            new("logo", "", new Designer.EmailImage("image/png", Convert.ToBase64String(bytes))),
            new("button", "Go", null),
        };
        Assert.Contains(Designer.Validate(Serialize(DocumentWith(en: blocks))),
            error => error.Contains("exceeds the 256 KB limit"));
    }

    [Fact]
    public void Renderer_encodes_all_admin_text()
    {
        var document = DocumentWith(en:
        [
            new Designer.EmailBlock("heading", "<script>alert('x')</script>", null),
            new Designer.EmailBlock("button", "Review & sign <now>", null),
        ]);
        var (html, _, _) = Designer.Render(document, ApprovalUrl, "en");
        Assert.DoesNotContain("<script>", html);
        Assert.Contains("&lt;script&gt;", html);
        Assert.Contains("Review &amp; sign &lt;now&gt;", html);
    }

    [Fact]
    public void Renderer_sets_rtl_for_arabic_and_ltr_for_english()
    {
        var document = DocumentWith();
        Assert.Contains("lang=\"ar\" dir=\"rtl\"", Designer.Render(document, ApprovalUrl, "ar").Html);
        Assert.Contains("lang=\"en\" dir=\"ltr\"", Designer.Render(document, ApprovalUrl, "en").Html);
    }

    [Fact]
    public void Approval_url_appears_exactly_once_per_part()
    {
        var document = DocumentWith();
        var (html, text, _) = Designer.Render(document, ApprovalUrl, "en");
        // The HTML attribute carries the encoded form; the plain-text part the raw URL.
        var encoded = System.Net.WebUtility.HtmlEncode(ApprovalUrl);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(html, RegexEscape(encoded)));
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(text, RegexEscape(ApprovalUrl)));

        static string RegexEscape(string value) =>
            System.Text.RegularExpressions.Regex.Escape(value);
    }

    [Fact]
    public void Renderer_embeds_logo_as_cid_image()
    {
        var png = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2 };
        var document = DocumentWith(en:
        [
            new Designer.EmailBlock("logo", "", new Designer.EmailImage("image/png", Convert.ToBase64String(png))),
            new Designer.EmailBlock("button", "Go", null),
        ]);
        var (html, _, images) = Designer.Render(document, ApprovalUrl, "en");
        Assert.Contains("src=\"cid:egx-block-0\"", html);
        var image = Assert.Single(images);
        Assert.Equal("egx-block-0", image.ContentId);
        Assert.Equal(png, image.Bytes);
    }

    [Fact]
    public void Plain_text_part_mirrors_the_blocks()
    {
        var document = DocumentWith();
        var (_, text, _) = Designer.Render(document, ApprovalUrl, "en");
        Assert.Contains("Approval requested", text);
        Assert.Contains("Review and sign\n" + ApprovalUrl, text);
        Assert.Contains("EGX Genesis", text);
    }

    [Fact]
    public void Parse_refuses_structurally_malformed_json_with_argument_errors()
    {
        var coloursArray = """
            { "blocks": { "en": [ { "type": "button", "text": "Go" } ],
                          "ar": [ { "type": "button", "text": "Go" } ] },
              "colours": [ "#ffffff" ] }
            """;
        Assert.Throws<ArgumentException>(() => Designer.Parse(coloursArray));

        var scalarBlocks = """
            { "blocks": { "en": "not an array", "ar": [ { "type": "button", "text": "Go" } ] },
              "colours": { "background": "#ffffff", "text": "#1f2937",
                           "buttonBackground": "#0f766e", "buttonText": "#ffffff" } }
            """;
        Assert.Throws<ArgumentException>(() => Designer.Parse(scalarBlocks));
    }

    [Fact]
    public void Sealed_values_round_trip_and_tampering_is_detected()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        var sealedValue = Sealed.Seal(key, "https://approve.egx.test/secret-token");
        Assert.Equal("https://approve.egx.test/secret-token", Sealed.Open(key, sealedValue));

        var packed = Convert.FromBase64String(sealedValue);
        packed[^1] ^= 0x01;
        Assert.ThrowsAny<CryptographicException>(() => Sealed.Open(key, Convert.ToBase64String(packed)));
    }
}
