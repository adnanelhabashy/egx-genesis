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
            .AddApplicationsModule(sp => sp.GetRequiredService<Microsoft.Extensions.Configuration.IConfiguration>()["Applications:ConnectionString"]
                ?? throw new InvalidOperationException("Applications:ConnectionString is required (Application registry, ADR-0020)."))
            .AddAccessModule(sp => sp.GetRequiredService<Microsoft.Extensions.Configuration.IConfiguration>()["Access:ConnectionString"]
                ?? throw new InvalidOperationException("Access:ConnectionString is required (Membership, ADR-0015)."))
            .AddRecordsModule(sp => sp.GetRequiredService<Microsoft.Extensions.Configuration.IConfiguration>()["Records:ConnectionString"]
                ?? throw new InvalidOperationException("Records:ConnectionString is required (Business Records, ADR-0001)."))
            .AddWorkflowsModule()
            .AddRulesModule()
            .AddIntegrationsModule()
            .AddEndpointsModule()
            .AddAuditModule(sp => sp.GetRequiredService<Microsoft.Extensions.Configuration.IConfiguration>()["Audit:ConnectionString"]
                ?? throw new InvalidOperationException("Audit:ConnectionString is required (audit trail, ADR-0023)."));
        builder.Services.AddHostedService<Worker>();
        builder.Services.AddHostedService<AuditJobs>();
        return builder.Build();
    }
}
