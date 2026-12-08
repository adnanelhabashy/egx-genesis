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
    .AddApplicationsModule(sp => sp.GetRequiredService<IConfiguration>()["Applications:ConnectionString"]
        ?? throw new InvalidOperationException("Applications:ConnectionString is required (Application registry, ADR-0020)."))
    .AddAccessModule(sp => sp.GetRequiredService<IConfiguration>()["Access:ConnectionString"]
        ?? throw new InvalidOperationException("Access:ConnectionString is required (Membership, ADR-0015)."))
    .AddRecordsModule()
    .AddWorkflowsModule()
    .AddRulesModule()
    .AddIntegrationsModule()
    .AddEndpointsModule()
    .AddAuditModule(sp => sp.GetRequiredService<IConfiguration>()["Audit:ConnectionString"]
        ?? throw new InvalidOperationException("Audit:ConnectionString is required (audit trail, ADR-0023)."));

// The Api is the BFF (ADR-0025): OIDC to Keycloak (ADR-0014), cookie session backed by the
// Access module's server-side store, so the browser holds only a host-only session cookie.
builder.Services.AddBffAuthentication(builder.Configuration);
builder.Services.AddAuthorization(options => options.AddPolicy(AdminEndpoints.PlatformAdminPolicy, policy =>
    policy.AddAuthenticationSchemes(Microsoft.AspNetCore.Authentication.Cookies.CookieAuthenticationDefaults.AuthenticationScheme)
        .RequireAuthenticatedUser()
        .RequireClaim("groups", "egx-admins")));
builder.Services.AddRazorPages(options => options.Conventions.AuthorizePage("/Index"));

var app = builder.Build();

app.UseApplicationHost(builder.Configuration["Platform:Domain"]
    ?? throw new InvalidOperationException("Platform:Domain is required (ADR-0020)."));

app.UseRequestLocalization("en", "ar");
app.UseAuthentication();
app.UseAuthorization();
app.UseMiddleware<CsrfMiddleware>();

app.MapBffEndpoints();
app.MapAdminEndpoints();
app.MapRazorPages();
app.MapGet("/healthz", () => Results.Ok(new { status = "ok" }));

app.Run();

public partial class Program;
