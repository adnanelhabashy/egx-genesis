using EgxGenesis.Modules.Access;
using EgxGenesis.Modules.Applications;
using EgxGenesis.Modules.Audit;
using EgxGenesis.Modules.Endpoints;
using EgxGenesis.Modules.Integrations;
using EgxGenesis.Modules.Records;
using EgxGenesis.Modules.Rules;
using EgxGenesis.Modules.Workflows;

var builder = WebApplication.CreateBuilder(args);

builder.Services
    .AddApplicationsModule()
    .AddAccessModule()
    .AddRecordsModule()
    .AddWorkflowsModule()
    .AddRulesModule()
    .AddIntegrationsModule()
    .AddEndpointsModule()
    .AddAuditModule();

var app = builder.Build();

app.MapGet("/healthz", () => Results.Ok(new { status = "ok" }));

app.Run();

public partial class Program;
