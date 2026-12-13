namespace EgxGenesis.Api.Tests.Docs;

public sealed class PluginAdrTests
{
    [Fact]
    public void Plugin_extension_points_are_documented()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(root.FullName, "scripts", "build.sh")))
            root = root.Parent!;
        var adr = File.ReadAllText(Path.Combine(root.FullName, "docs", "adr", "0056-plugins.md"));
        foreach (var point in new[] { "Activity", "Connector", "Trusted Rule function", "Form component" })
            Assert.Contains($"- **{point}:**", adr);
    }
}
