namespace EgxGenesis.Api.Tests.Spikes.UiRtl;

/// <summary>
/// Phase 0 gate P9 acceptance criteria (issue #50), the UI-library half:
/// TanStack Table, ECharts and Puck usable in Arabic RTL and fully offline.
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
    public void TanStack_table_renders_and_sorts_in_rtl()
    {
        Assert.Equal("rtl", spike.Text("grid", "direction"));
        Assert.Equal(3, spike.Number("grid", "headerCount"));
        Assert.Equal("الشركة", spike.Text("grid", "firstHeader"));
        Assert.Equal("الهرم للأوراق المالية", spike.Text("grid", "firstRowBefore"));
        Assert.Equal(4, spike.Number("grid", "rowCount"));
        // Visual RTL: the first (company) column is the rightmost one.
        Assert.True(spike.Flag("grid", "firstColumnIsRightmost"));
        // Activating the value header with the keyboard sorts desc, then asc.
        Assert.Equal("الوادي لصناعة السكر", spike.Text("grid", "firstRowAfterDesc"));
        Assert.Equal("النيل للاتصالات", spike.Text("grid", "firstRowAfterAsc"));
        Assert.True(spike.Flag("grid", "keyboardFocusVisible"));
        Assert.Equal("descending", spike.Text("grid", "descSort"));
        Assert.Equal("ascending", spike.Text("grid", "ascSort"));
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

    [Fact]
    public void Puck_editor_works_in_rtl()
    {
        Assert.Equal("rtl", spike.Text("puck", "drawerDirection"));
        Assert.Equal("rtl", spike.Text("puck", "canvasDirection"));
        Assert.Equal("ar", spike.Text("puck", "canvasLanguage"));
        Assert.Contains("صافي الأرباح", spike.Text("puck", "cardText"));
        Assert.Equal(1, spike.Number("puck", "contentCount"));
        Assert.Equal("إجمالي الأرباح", spike.Text("puck", "editedTitle"));
    }
}
