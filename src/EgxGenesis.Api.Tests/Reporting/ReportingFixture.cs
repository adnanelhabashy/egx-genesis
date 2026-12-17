namespace EgxGenesis.Api.Tests.Reporting;

public sealed class ReportingFixture
{
    public static bool MirrorAvailable => Environment.GetEnvironmentVariable("TELERIK_MIRROR") is not null;
}
