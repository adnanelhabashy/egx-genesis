using EgxGenesis.Forms;

namespace EgxGenesis.Api.Tests;

public class FormPaletteTests
{
    [Fact]
    public void Supported_types_match_palette()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "web", "package.json")))
            directory = directory.Parent;

        Assert.NotNull(directory);
        var builder = File.ReadAllText(Path.Combine(directory.FullName, "web", "src", "forms", "builder.ts"));
        const string marker = "export const SUPPORTED_TYPES = [";
        var start = builder.IndexOf(marker, StringComparison.Ordinal);
        Assert.True(start >= 0, "SUPPORTED_TYPES was not found in web/src/forms/builder.ts");
        var end = builder.IndexOf(']', start + marker.Length);
        Assert.True(end > start, "SUPPORTED_TYPES array literal is not closed");

        var palette = builder[(start + marker.Length)..end]
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(item => item.Trim('\'', '"', ' '))
            .OrderBy(type => type, StringComparer.Ordinal)
            .ToArray();

        Assert.Equal(FormioSchema.SupportedTypes.OrderBy(type => type, StringComparer.Ordinal), palette);
    }
}
