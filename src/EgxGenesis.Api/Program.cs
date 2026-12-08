using EgxGenesis.Api;
using EgxGenesis.Api.Auth;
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

// The Api is the BFF (ADR-0025): OIDC to Keycloak (ADR-0014), cookie session backed by the
// Access module's server-side store, so the browser holds only a host-only session cookie.
builder.Services.AddBffAuthentication(builder.Configuration);
builder.Services.AddAuthorization();

var app = builder.Build();

app.UseApplicationHost(builder.Configuration["Platform:Domain"]
    ?? throw new InvalidOperationException("Platform:Domain is required (ADR-0020)."));

app.UseAuthentication();
app.UseAuthorization();
app.UseMiddleware<CsrfMiddleware>();

app.MapBffEndpoints();
app.MapGet("/healthz", () => Results.Ok(new { status = "ok" }));

app.Run();

public partial class Program;
