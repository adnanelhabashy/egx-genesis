using System.Xml.Linq;
using EgxGenesis.Reporting;
using Xunit;

namespace EgxGenesis.Api.Tests.Reporting;

public sealed class ReportTemplatesTests
{
    [Fact]
    public void List_template_has_a_column_per_view_field()
    {
        var fields = new[] { new ViewField("company", "string"), new ViewField("amount", "decimal"), new ViewField("filed_at", "datetime") };

        var trdx = ReportTemplates.Generate(ReportTemplate.List, "disclosures_by_company", fields, theme: ReportTheme.Default);

        var doc = XDocument.Parse(trdx);
        var headers = doc.Descendants().Where(e => e.Name.LocalName == "TextBox" && (string?)e.Attribute("Name") is { } n && n.StartsWith("header_")).ToArray();
        Assert.Equal(["header_company", "header_amount", "header_filed_at"], headers.Select(h => (string)h.Attribute("Name")!));
    }

    [Fact]
    public void Summary_template_totals_numeric_fields()
    {
        var fields = new[] { new ViewField("company", "string"), new ViewField("amount", "decimal"), new ViewField("count", "int") };

        var trdx = ReportTemplates.Generate(ReportTemplate.Summary, "disclosures_by_company", fields, theme: ReportTheme.Default);

        var doc = XDocument.Parse(trdx);
        var values = doc.Descendants().Where(e => e.Name.LocalName == "TextBox")
            .Select(e => (string?)e.Attribute("Value")).ToArray();
        Assert.Contains("=Count()", values);
        Assert.Contains("=Sum(Fields.amount)", values);
        Assert.Contains("=Sum(Fields.count)", values);
        Assert.DoesNotContain("=Sum(Fields.company)", values);
    }

    [Fact]
    public void Arabic_app_template_is_rtl()
    {
        var fields = new[] { new ViewField("company", "string") };
        var theme = ReportTheme.Default with { RightToLeft = true };

        var trdx = ReportTemplates.Generate(ReportTemplate.List, "disclosures_by_company", fields, theme);

        var doc = XDocument.Parse(trdx);
        Assert.Equal("ar-EG", (string?)doc.Root!.Attribute("Culture"));
        Assert.All(doc.Descendants().Where(e => e.Name.LocalName == "TextBox"),
            box => Assert.Equal("Right", (string?)box.Element(box.Name.Namespace + "Style")?.Attribute("TextAlign")));
    }

    [Theory]
    [InlineData(ReportTemplate.List)]
    [InlineData(ReportTemplate.GroupedList)]
    [InlineData(ReportTemplate.Summary)]
    [InlineData(ReportTemplate.FormLetter)]
    public void Generated_templates_have_no_external_sources(ReportTemplate template)
    {
        var fields = new[] { new ViewField("company", "string"), new ViewField("amount", "decimal") };

        var trdx = ReportTemplates.Generate(template, "disclosures_by_company", fields, theme: ReportTheme.Default);

        Assert.Null(ReportLayoutValidator.Validate(trdx));
    }

#if TELERIK
    [SkippableTheory]
    [InlineData(ReportTemplate.List)]
    [InlineData(ReportTemplate.GroupedList)]
    [InlineData(ReportTemplate.Summary)]
    [InlineData(ReportTemplate.FormLetter)]
    public void Generated_templates_deserialize_in_telerik(ReportTemplate template)
    {
        Skip.IfNot(ReportingFixture.MirrorAvailable, "Requires the licensed Telerik mirror.");
        var fields = new[] { new ViewField("company", "string"), new ViewField("amount", "decimal") };
        var trdx = ReportTemplates.Generate(template, "disclosures_by_company", fields,
            ReportTheme.Default with { RightToLeft = true });

        var report = Assert.IsType<Telerik.Reporting.Report>(
            new Telerik.Reporting.XmlSerialization.ReportXmlSerializer().Deserialize(new StringReader(trdx)));
        Assert.Equal("ar-EG", report.Culture.Name);
        Assert.NotEmpty(report.Items);
    }
#endif

    [Theory]
    [InlineData("""<Report Width="6in" Name="x"><DataSources><SqlDataSource Name="ds" ConnectionString="Server=x" SelectCommand="SELECT * FROM business_records" /></DataSources></Report>""")]
    [InlineData("""<Report Width="6in" Name="x" DataSourceName="ds"><Items><SubReport Name="sub"><ReportSource xsi:type="UriReportSource" xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance"><Uri>https://evil.example/x.trdx</Uri></ReportSource></SubReport></Items></Report>""")]
    [InlineData("""<Report Width="6in" Name="x"><Items><TextBox Name="t" Value="=Fields.x" Style.BackgroundColor="url(https://evil.example/bg.png)" /></Items></Report>""")]
    [InlineData("<!DOCTYPE Report [<!ENTITY x SYSTEM 'file:///c:/windows/win.ini'>]><Report Name=\"&x;\" />")]
    [InlineData("<NotAReport />")]
    public void Layout_validator_rejects_own_sources_and_external_refs(string layout)
    {
        Assert.Equal("report_layout_unsafe", ReportLayoutValidator.Validate(layout));
    }
}
