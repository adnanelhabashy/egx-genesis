using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace EgxGenesis.Themes;

public sealed record ThemeLogo(string ContentType, string Base64);

public sealed record ThemeDefinition(
    string NameArabic, string NameEnglish, ThemeLogo Logo,
    string Primary, string Secondary, string Background, string Text,
    string Font, string CornerRadius, string Density, string Mode, string LayoutTemplate,
    string Accent = "#b8893b", string Surface = "#ffffff",
    string Elevation = "soft", string HeaderStyle = "plain")
{
    public static ThemeDefinition Default { get; } = new(
        "الإفصاح", "Disclosure",
        new ThemeLogo("image/png", "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg=="),
        "#0f766e", "#b45309", "#ffffff", "#111827",
        "Noto Sans Arabic", "0.5rem", "regular", "light", "sidebar",
        "#b8893b", "#ffffff", "soft", "plain");

    public static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };
}

// Theme token validation (ADR-0021, issue #105): a fixed token set, WCAG 2.2 AA contrast,
// bundled fonts and platform Layout Templates only, and PNG/JPEG logos checked by magic bytes.
public static partial class ThemeTokens
{
    public const int MaxLogoBytes = 512 * 1024;
    public static readonly IReadOnlyList<string> BundledFonts = ["Noto Sans Arabic"];
    public static readonly IReadOnlyList<string> Templates = ["sidebar", "topbar", "portal"];

    private static readonly byte[] PngMagic = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
    private static readonly byte[] JpegMagic = [0xFF, 0xD8, 0xFF];

    private static readonly HashSet<string> KnownProperties = new(StringComparer.Ordinal)
    {
        "nameArabic", "nameEnglish", "logo", "primary", "secondary", "background",
        "text", "font", "cornerRadius", "density", "mode", "layoutTemplate",
        "accent", "surface", "elevation", "headerStyle",
    };

    private static readonly HashSet<string> KnownLogoProperties = new(StringComparer.Ordinal)
    {
        "contentType", "base64",
    };

    public static double ContrastRatio(string foreground, string background)
    {
        if (!TryParseHex(foreground, out var fg) || !TryParseHex(background, out var bg))
            return 0;
        var l1 = RelativeLuminance(fg);
        var l2 = RelativeLuminance(bg);
        return (Math.Max(l1, l2) + 0.05) / (Math.Min(l1, l2) + 0.05);
    }

    public static IReadOnlyList<string> ValidatePalette(string foreground, string background)
    {
        if (!TryParseHex(foreground, out _) || !TryParseHex(background, out _))
            return ["invalid_token: colours must be #RGB or #RRGGBB hex values."];
        var ratio = ContrastRatio(foreground, background);
        return ratio >= 4.5
            ? []
            : [$"text/background contrast {ratio:F2}:1 is below WCAG 2.2 AA 4.5:1."];
    }

    public static IReadOnlyList<string> Validate(ThemeDefinition definition)
    {
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(definition.NameArabic) || string.IsNullOrWhiteSpace(definition.NameEnglish))
            errors.Add("invalid_token: nameArabic and nameEnglish are required.");

        if (TryParseHex(definition.Background, out _))
        {
            if (TryParseHex(definition.Primary, out _))
            {
                var primary = ContrastRatio(definition.Primary, definition.Background);
                if (primary < 3.0)
                    errors.Add($"primary/background contrast {primary:F2}:1 is below WCAG 2.2 AA 3.0:1.");
            }
            if (TryParseHex(definition.Secondary, out _))
            {
                var secondary = ContrastRatio(definition.Secondary, definition.Background);
                if (secondary < 3.0)
                    errors.Add($"secondary/background contrast {secondary:F2}:1 is below WCAG 2.2 AA 3.0:1.");
            }
            if (TryParseHex(definition.Accent, out _))
            {
                var accent = ContrastRatio(definition.Accent, definition.Background);
                if (accent < 3.0)
                    errors.Add($"accent/background contrast {accent:F2}:1 is below WCAG 2.2 AA 3.0:1.");
            }
        }
        if (!TryParseHex(definition.Primary, out _) || !TryParseHex(definition.Secondary, out _))
            errors.Add("invalid_token: primary and secondary must be #RGB or #RRGGBB hex values.");
        if (!TryParseHex(definition.Accent, out _))
            errors.Add("invalid_token: accent must be a #RGB or #RRGGBB hex value.");
        errors.AddRange(ValidatePalette(definition.Text, definition.Background));
        if (!TryParseHex(definition.Surface, out _))
        {
            errors.Add("invalid_token: surface must be a #RGB or #RRGGBB hex value.");
        }
        else if (TryParseHex(definition.Text, out _))
        {
            var surface = ContrastRatio(definition.Text, definition.Surface);
            if (surface < 4.5)
                errors.Add($"text/surface contrast {surface:F2}:1 is below WCAG 2.2 AA 4.5:1.");
        }
        if (definition.Elevation is not ("flat" or "soft" or "lifted"))
            errors.Add("invalid_token: elevation must be flat, soft or lifted.");
        if (definition.HeaderStyle is not ("plain" or "brand" or "tinted"))
            errors.Add("invalid_token: headerStyle must be plain, brand or tinted.");

        if (!BundledFonts.Contains(definition.Font, StringComparer.Ordinal))
            errors.Add("font_not_bundled");
        if (definition.Density is not ("compact" or "regular") || definition.Mode is not ("light" or "dark"))
            errors.Add("invalid_token");
        if (definition.CornerRadius is null || !CornerRadiusPattern().IsMatch(definition.CornerRadius))
            errors.Add("invalid_token");
        if (!Templates.Contains(definition.LayoutTemplate, StringComparer.Ordinal))
            errors.Add("unknown_template");

        ValidateLogo(definition.Logo, errors);
        return errors;
    }

    /// <summary>Validates a Theme Draft's JSON: an object with only the known token properties,
    /// then the token rules. A stray property such as <c>customCss</c> is <c>unknown_token</c>.</summary>
    public static IReadOnlyList<string> ValidateJson(string content)
    {
        JsonElement root;
        try
        {
            using var document = JsonDocument.Parse(content);
            root = document.RootElement.Clone();
        }
        catch (JsonException)
        {
            return ["invalid_token: Theme must be a JSON object."];
        }
        if (root.ValueKind != JsonValueKind.Object)
            return ["invalid_token: Theme must be a JSON object."];
        if (root.EnumerateObject().Any(property => !KnownProperties.Contains(property.Name))
            || (root.TryGetProperty("logo", out var logo) && logo.ValueKind == JsonValueKind.Object
                && logo.EnumerateObject().Any(property => !KnownLogoProperties.Contains(property.Name))))
            return ["unknown_token"];

        try
        {
            return JsonSerializer.Deserialize<ThemeDefinition>(root.GetRawText(), ThemeDefinition.JsonOptions) is { } theme
                ? Validate(theme)
                : ["invalid_token: Theme must be a JSON object."];
        }
        catch (JsonException)
        {
            return ["invalid_token"];
        }
    }

    private static void ValidateLogo(ThemeLogo? logo, List<string> errors)
    {
        if (logo?.ContentType is not ("image/png" or "image/jpeg"))
        {
            errors.Add("logo_type_not_allowed");
            return;
        }
        byte[] bytes;
        try
        {
            bytes = Convert.FromBase64String(logo.Base64);
        }
        catch (FormatException)
        {
            errors.Add("logo_content_invalid");
            return;
        }
        if (bytes.Length == 0 || bytes.Length > MaxLogoBytes)
        {
            errors.Add("logo_content_invalid");
            return;
        }
        var matches = logo.ContentType == "image/png"
            ? bytes.AsSpan().StartsWith(PngMagic)
            : bytes.AsSpan().StartsWith(JpegMagic);
        if (!matches)
            errors.Add("logo_content_invalid");
    }

    private static bool TryParseHex(string? value, out (double R, double G, double B) rgb)
    {
        rgb = default;
        if (value is null || value.Length is < 4 or > 7 || value[0] != '#')
            return false;
        var hex = value.AsSpan(1);
        if (hex.Length is not (3 or 6))
            return false;
        Span<byte> channels = stackalloc byte[3];
        for (var i = 0; i < 3; i++)
        {
            var hi = HexValue(hex[hex.Length == 3 ? i : 2 * i]);
            var lo = HexValue(hex[hex.Length == 3 ? i : 2 * i + 1]);
            if (hi is null || lo is null)
                return false;
            channels[i] = (byte)(hi.Value * 16 + lo.Value);
        }
        rgb = (channels[0] / 255.0, channels[1] / 255.0, channels[2] / 255.0);
        return true;
    }

    private static int? HexValue(char c) => c switch
    {
        >= '0' and <= '9' => c - '0',
        >= 'a' and <= 'f' => c - 'a' + 10,
        >= 'A' and <= 'F' => c - 'A' + 10,
        _ => null,
    };

    private static double RelativeLuminance((double R, double G, double B) rgb)
    {
        static double Linear(double channel) =>
            channel <= 0.04045 ? channel / 12.92 : Math.Pow((channel + 0.055) / 1.055, 2.4);
        return 0.2126 * Linear(rgb.R) + 0.7152 * Linear(rgb.G) + 0.0722 * Linear(rgb.B);
    }

    [GeneratedRegex(@"^(0|\d+(\.\d+)?(rem|px|em))$", RegexOptions.CultureInvariant)]
    private static partial Regex CornerRadiusPattern();
}
