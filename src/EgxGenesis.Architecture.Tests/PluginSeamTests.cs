using EgxGenesis.SamplePlugin;

namespace EgxGenesis.Architecture.Tests;

// ADR-0056 / #163: a Code Plugin reaches Business Records only through Records.
public sealed class PluginSeamTests
{
    [Fact]
    public void Plugin_seam()
    {
        var leaks = ModuleRules.BusinessTableLeaks(typeof(AuditNoteActivity).Assembly,
            "EgxGenesis", ["SamplePlugin"]);
        Assert.Empty(leaks);
    }
}
