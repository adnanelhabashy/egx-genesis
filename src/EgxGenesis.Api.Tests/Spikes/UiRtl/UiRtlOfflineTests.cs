namespace EgxGenesis.Api.Tests.Spikes.UiRtl;

/// <summary>
/// Phase 0 gate P9 acceptance criteria (issue #50), the UI-library half:
/// ECharts usable in Arabic RTL and fully offline. The TanStack Table proof
/// became the #101 runtime Grid tests; the Puck proof moved to the #204 Page
/// editor (web/tests/page-editor-rtl.mjs).
/// </summary>
[Collection("web-offline-spikes")]
public sealed class UiRtlOfflineTests(UiRtlOfflineSpike spike) : IClassFixture<UiRtlOfflineSpike>
{
    [Fact]
    public void All_assets_load_with_the_internet_blocked()
    {
        Assert.Equal(0, spike.Count("offline", "externalRequests"));
        Assert.Equal(0, spike.Count("offline", "sameOriginFailures"));
        Assert.Equal(0, spike.Count("offline", "consoleErrors"));
        Assert.Equal(0, spike.Count("offline", "pageErrors"));
    }
}
