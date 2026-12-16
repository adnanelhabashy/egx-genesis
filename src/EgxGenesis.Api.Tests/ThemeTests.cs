using System.Text.Json;
using System.Text.Json.Nodes;
using EgxGenesis.Themes;

namespace EgxGenesis.Api.Tests;

public class ThemeTests
{
    private const string TwelveTokenJson =
        """{"nameArabic":"الإفصاح","nameEnglish":"Disclosure","logo":{"contentType":"image/png","base64":"iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg=="},"primary":"#0f766e","secondary":"#b45309","background":"#ffffff","text":"#111827","font":"Noto Sans Arabic","cornerRadius":"0.5rem","density":"regular","mode":"light","layoutTemplate":"sidebar"}""";

    [Fact]
    public void Contrast_below_AA_is_rejected()
    {
        var theme = ThemeDefinition.Default with { Text = "#777777", Background = "#ffffff" };
        var errors = ThemeTokens.Validate(theme);
        Assert.Contains(errors, error => error.Contains("contrast", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Unbundled_font_rejected()
    {
        var errors = ThemeTokens.Validate(ThemeDefinition.Default with { Font = "Comic Sans MS" });
        Assert.Contains("font_not_bundled", errors);
    }

    [Fact]
    public void Ui_pair_below_3_to_1_is_rejected()
    {
        var errors = ThemeTokens.Validate(ThemeDefinition.Default with { Primary = "#cccccc" });
        Assert.Contains(errors, error => error.Contains("contrast", StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData("#000000", "#ffffff", 21.0)]
    [InlineData("#777777", "#ffffff", 4.478)]
    [InlineData("#000", "#fff", 21.0)]
    public void Contrast_ratio_matches_wcag(string foreground, string background, double expected)
    {
        Assert.Equal(expected, ThemeTokens.ContrastRatio(foreground, background), precision: 2);
    }

    [Theory]
    [InlineData("spacious")]
    [InlineData("dense")]
    public void Invalid_density_or_mode_is_invalid_token(string density)
    {
        Assert.Contains("invalid_token", ThemeTokens.Validate(ThemeDefinition.Default with { Density = density }));
        Assert.Contains("invalid_token", ThemeTokens.Validate(ThemeDefinition.Default with { Mode = "sepia" }));
    }

    [Fact]
    public void Richer_theme_passes()
    {
        var theme = ThemeDefinition.Default with
        {
            Accent = "#0f766e",
            Surface = "#f8fafc",
            Elevation = "lifted",
            HeaderStyle = "brand",
        };
        Assert.Empty(ThemeTokens.Validate(theme));
        Assert.Empty(ThemeTokens.ValidateJson(JsonSerializer.Serialize(theme, ThemeDefinition.JsonOptions)));
    }

    [Fact]
    public void Twelve_token_theme_json_gets_the_new_defaults()
    {
        var theme = JsonSerializer.Deserialize<ThemeDefinition>(TwelveTokenJson, ThemeDefinition.JsonOptions)!;
        Assert.Equal("#b8893b", theme.Accent);
        Assert.Equal("#ffffff", theme.Surface);
        Assert.Equal("soft", theme.Elevation);
        Assert.Equal("plain", theme.HeaderStyle);
        Assert.Empty(ThemeTokens.ValidateJson(TwelveTokenJson));
    }

    [Theory]
    [InlineData("accent", "gold")]
    [InlineData("surface", "#12345")]
    [InlineData("elevation", "heavy")]
    [InlineData("headerStyle", "fancy")]
    public void Bad_new_token_value_is_invalid_token(string property, string value)
    {
        var json = JsonNode.Parse(TwelveTokenJson)!.AsObject();
        json[property] = value;
        Assert.Contains(ThemeTokens.ValidateJson(json.ToJsonString()),
            error => error.StartsWith("invalid_token", StringComparison.Ordinal));
    }

    [Fact]
    public void Low_contrast_accent_or_surface_is_rejected()
    {
        var accent = ThemeTokens.Validate(ThemeDefinition.Default with { Accent = "#eeeeee" });
        Assert.Contains(accent, error => error.Contains("accent/background contrast", StringComparison.Ordinal));

        var surface = ThemeTokens.Validate(ThemeDefinition.Default with { Surface = "#777777" });
        Assert.Contains(surface, error => error.Contains("text/surface contrast", StringComparison.Ordinal));
    }

    [Fact]
    public void Custom_css_is_still_unknown_token()
    {
        var json = JsonNode.Parse(TwelveTokenJson)!.AsObject();
        json["customCss"] = "body { display: none }";
        Assert.Equal(["unknown_token"], ThemeTokens.ValidateJson(json.ToJsonString()));
    }
}
