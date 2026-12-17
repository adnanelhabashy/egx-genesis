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

    [Fact]
    public void ECharts_renders_arabic_charts_with_right_side_axis()
    {
        var description = spike.Text("chart", "description");
        Assert.StartsWith("هذا رسم بياني", description);
        Assert.Contains("قيمة العنصر يناير هي 4.2", description);
        Assert.Contains("قيمة العنصر فبراير هي 5.8", description);
        Assert.Equal("يناير", spike.Text("chart", "firstCategory"));
        Assert.Equal("right", spike.Text("chart", "yAxisPosition"));
        Assert.True(spike.Flag("chart", "firstCategoryIsRightmost"));
        Assert.True(spike.Number("chart", "canvasPixels") > 0);
        Assert.Contains("حجم التداول", spike.Text("chart", "tooltipText"));
    }
}
