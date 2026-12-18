using EgxGenesis.Reporting;

namespace EgxGenesis.Api.Tests.Reporting;

[Collection("Postgres")]
public sealed class ReportingTests(ReportingFixture fixture) : IClassFixture<ReportingFixture>
{
    [Fact]
    public async Task Report_reads_only_its_view()
    {
        var result = await fixture.Reports.RunAsync(fixture.HrId, fixture.AdminId, ["reader"], "orders-raw",
            new Dictionary<string, string?>(), ReportFormat.Pdf);
        Assert.Equal(ReportRunOutcome.InvalidSource, result.Outcome);
        Assert.Equal("reporting_view_required", result.Error);
    }
}
