using EgxGenesis.Modules.Access;
using EgxGenesis.Modules.Applications;
using EgxGenesis.Modules.Audit;
using EgxGenesis.Modules.Endpoints;
using EgxGenesis.Modules.Integrations;
using EgxGenesis.Modules.Records;
using EgxGenesis.Modules.Rules;
using EgxGenesis.Modules.Workflows;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace EgxGenesis.Worker;

public static class WorkerHost
{
    public static IHost Build(string[] args)
    {
        var builder = Host.CreateApplicationBuilder(args);
        builder.Services
            .AddApplicationsModule()
            .AddAccessModule()
            .AddRecordsModule()
            .AddWorkflowsModule()
            .AddRulesModule()
            .AddIntegrationsModule()
            .AddEndpointsModule()
            .AddAuditModule();
        builder.Services.AddHostedService<Worker>();
        return builder.Build();
    }
}
