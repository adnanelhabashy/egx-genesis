namespace EgxGenesis.Api.Tests.Spikes.Formio;

/// <summary>
/// Phase 0 gate P4 acceptance criteria (issue #46). Offline or RTL failure
/// reopens ADR-0003.
/// </summary>
[Collection("web-offline-spikes")]
public sealed class FormioOfflineTests(FormioOfflineSpike spike) : IClassFixture<FormioOfflineSpike>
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
    public void Arabic_rtl_renders_with_the_bootstrap_rtl_build()
    {
        Assert.Equal("rtl", spike.Text("rtl", "areaDirection"));
        Assert.Equal("ar", spike.Text("rtl", "areaLang"));
        Assert.Equal("rtl", spike.Text("rtl", "inputDirection"));
        Assert.Contains("الاسم", spike.Text("rtl", "labelText"));
        Assert.Equal("16px", spike.Text("rtl", "insideRight"));
        Assert.Equal("0px", spike.Text("rtl", "insideLeft"));
        Assert.Equal("0px", spike.Text("rtl", "outsideRight"));
        Assert.Equal("0px", spike.Text("rtl", "outsideLeft"));
    }

    [Fact]
    public void Theme_tokens_reach_the_form_through_bootstrap_variables()
    {
        // sampleTheme: primary #0f766e, cornerRadius 0.5rem (8px), Noto Sans Arabic
        // font stack (ADR-0021).
        Assert.Equal("#0f766e", spike.Text("theme", "primary"));
        Assert.Equal("rgb(15, 118, 110)", spike.Text("theme", "buttonBackground"));
        Assert.Equal("8px", spike.Text("theme", "inputBorderRadius"));
        Assert.Contains("Noto Sans Arabic", spike.Text("theme", "inputFont"));
        Assert.True(spike.Flag("theme", "fontLoaded"));
    }

    [Fact]
    public void Custom_js_calculated_values_and_logic_are_impossible()
    {
        // The malicious schema's canaries must never run (noeval), while the
        // supported subset keeps validating (validation is not evaluation).
        Assert.True(spike.IsNull("noeval", "canary"));
        Assert.True(spike.Flag("noeval", "validationStillWorks"));
        Assert.Equal(0, spike.Count("lockdown", "forbiddenTitles"));
        Assert.Equal(0, spike.Count("lockdown", "forbiddenKeys"));
    }

    [Fact]
    public void Palette_offers_only_the_supported_subset()
    {
        // Premium File/Nested Form (ADR-0050) and everything outside the
        // ADR-0017 subset stay out of the builder palette.
        Assert.True(spike.Flag("lockdown", "paletteMatches"));
        Assert.True(spike.Flag("lockdown", "paletteHasAttachment"));
        Assert.True(spike.Flag("lockdown", "builderDragWorked"));
    }

    [Fact]
    public void Minimal_attachment_component_renders_offline_and_in_rtl()
    {
        Assert.True(spike.Flag("attachment", "rendered"));
        Assert.Equal("rtl", spike.Text("attachment", "inputDirection"));
        Assert.Equal("مرفق القرار", spike.Text("attachment", "label"));
    }

    [Fact]
    public void Browser_agrees_with_the_parity_corpus()
    {
        Assert.True(spike.AllCorpusCasesPass());
    }
}
