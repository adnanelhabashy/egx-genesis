using EgxGenesis.Modules.Workflows;
using Microsoft.Extensions.DependencyInjection;

namespace EgxGenesis.Api.Tests;

public class PlatformActivitiesTests
{
    [Fact]
    public void Both_hosts_register_platform_activities()
    {
        var runtime = new ServiceCollection();
        runtime.AddWorkflowEngine(PostgresTestSettings.AdminConnectionString);
        var design = new ServiceCollection();
        design.AddWorkflowDesignHost(PostgresTestSettings.AdminConnectionString, _ => { });

        Assert.Contains(runtime, d => d.ServiceType == typeof(PlatformActivitiesRegistered));
        Assert.Contains(design, d => d.ServiceType == typeof(PlatformActivitiesRegistered));
    }
}
