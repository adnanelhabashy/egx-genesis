namespace EgxGenesis.Modules.Integrations;

/// <summary>
/// Issue #160: the .NET mirror of <c>records.arabic_normalize</c> (#81, ADR-0038), so Lookup
/// search normalises before calling any source and an external source never needs a
/// PostgreSQL function. Keep this byte-for-byte aligned with migration 014 and
/// <c>Arabic_search_normalised</c>.
/// </summary>
public static class ArabicText
{
    private static readonly System.Text.RegularExpressions.Regex Whitespace =
        new(@"[ \t\n\r\f\v]+", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    public static string Normalize(string? text)
    {
        var value = (text ?? "").Replace("ـ", "", StringComparison.Ordinal);
        var mapped = value.ToCharArray();
        for (var index = 0; index < mapped.Length; index++)
        {
            mapped[index] = mapped[index] switch
            {
                'أ' or 'إ' or 'آ' => 'ا',
                // Migration 014's translate maps the 4th source character (ٱ) to the 4th target (ي).
                'ٱ' or 'ى' => 'ي',
                'ة' => 'ه',
                _ => mapped[index],
            };
        }
        var translated = new string(mapped);
        var cleaned = new string(translated.Where(character =>
            character is not (>= '\u064B' and <= '\u065F') && character != '\u0670').ToArray());
        return Whitespace.Replace(cleaned, " ").Trim(' ');
    }
}
