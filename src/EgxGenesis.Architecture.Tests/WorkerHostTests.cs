using EgxGenesis.Modules.Access;
using EgxGenesis.Modules.Applications;
using EgxGenesis.Modules.Audit;
using EgxGenesis.Modules.Endpoints;
using EgxGenesis.Modules.Integrations;
using EgxGenesis.Modules.Records;
using EgxGenesis.Modules.Rules;
using EgxGenesis.Modules.Workflows;
using EgxGenesis.Worker;
using Microsoft.Extensions.DependencyInjection;

namespace EgxGenesis.Architecture.Tests;

public class WorkerHostTests
{
    [Fact]
    public async Task Worker_starts_with_all_eight_modules()
    {
        using var host = WorkerHost.Build([]);
        await host.StartAsync();

        var services = host.Services;
        Assert.NotNull(services.GetRequiredService<IApplications>());
        Assert.NotNull(services.GetRequiredService<IAccess>());
        Assert.NotNull(services.GetRequiredService<IRecords>());
        Assert.NotNull(services.GetRequiredService<IWorkflows>());
        Assert.NotNull(services.GetRequiredService<IRules>());
        Assert.NotNull(services.GetRequiredService<IIntegrations>());
        Assert.NotNull(services.GetRequiredService<IEndpoints>());
        Assert.NotNull(services.GetRequiredService<IAudit>());

        await host.StopAsync();
    }
}
