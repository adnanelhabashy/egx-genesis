using EgxGenesis.Themes;

namespace EgxGenesis.Api.Tests;

public class ThemeTests
{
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
}
