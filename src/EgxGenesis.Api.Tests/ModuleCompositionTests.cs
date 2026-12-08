using EgxGenesis.Modules.Access;
using EgxGenesis.Modules.Applications;
using EgxGenesis.Modules.Audit;
using EgxGenesis.Modules.Endpoints;
using EgxGenesis.Modules.Integrations;
using EgxGenesis.Modules.Records;
using EgxGenesis.Modules.Rules;
using EgxGenesis.Modules.Workflows;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace EgxGenesis.Api.Tests;

public class ModuleCompositionTests(WebApplicationFactory<Program> factory)
    : IClassFixture<WebApplicationFactory<Program>>
{
    [Fact]
    public void Api_starts_with_all_eight_modules_registered()
    {
        var services = factory.Services;

        Assert.NotNull(services.GetRequiredService<IApplications>());
        Assert.NotNull(services.GetRequiredService<IAccess>());
        Assert.NotNull(services.GetRequiredService<IRecords>());
        Assert.NotNull(services.GetRequiredService<IWorkflows>());
        Assert.NotNull(services.GetRequiredService<IRules>());
        Assert.NotNull(services.GetRequiredService<IIntegrations>());
        Assert.NotNull(services.GetRequiredService<IEndpoints>());
        Assert.NotNull(services.GetRequiredService<IAudit>());
    }
}
