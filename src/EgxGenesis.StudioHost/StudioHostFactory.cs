using System.Security.Cryptography.X509Certificates;
using Elsa.Studio.Authentication.OpenIdConnect.BlazorServer.Controllers;
using Elsa.Studio.Authentication.OpenIdConnect.BlazorServer.Extensions;
using Elsa.Studio.Authentication.OpenIdConnect.HttpMessageHandlers;
using Elsa.Studio.Core.BlazorServer.Extensions;
using Elsa.Studio.Dashboard.Extensions;
using Elsa.Studio.Contracts;
using Elsa.Studio.Extensions;
using Elsa.Studio.Models;
using Elsa.Studio.Shell.Extensions;
using Elsa.Studio.Workflows.Designer.Extensions;
using Elsa.Studio.Workflows.Extensions;
using EgxGenesis.StudioHost.Components;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace EgxGenesis.StudioHost;

public sealed record StudioHostOptions(
    string RealmUrl,
    string ClientId,
    string ClientSecret,
    string BackendApiUrl,
    X509Certificate2 TlsCertificate);

/// <summary>
/// Builds the Elsa Studio (Blazor) host the Phase 0 P2 spike runs, mirroring upstream's
/// Elsa.Studio.Host.Server with <c>Authentication:Provider = OpenIdConnect</c>: a cookie
/// session established through a Keycloak OIDC code flow, and a remote backend whose
/// requests carry the signed-in user's access token (ADR-0026, ADR-0014).
///
/// Only Creator, Reviewer and Admin realm roles may enter (ADR-0015); every other
/// authenticated user is refused by the <see cref="DesignRolesPolicy"/> endpoint policy.
/// </summary>
public static class StudioHostFactory
{
    public const string DesignRolesPolicy = "EgxDesignRoles";

    public static WebApplication Create(StudioHostOptions options)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            ApplicationName = typeof(StudioHostFactory).Assembly.GetName().Name,
            EnvironmentName = Environments.Development,
        });
        // Dynamic port so parallel spike fixtures do not collide.
        builder.WebHost.UseUrls("https://127.0.0.1:0");

        // The OIDC module hardcodes a Secure cookie, so the spike serves real TLS.
        builder.WebHost.UseKestrel(kestrel => kestrel.ConfigureHttpsDefaults(https => https.ServerCertificate = options.TlsCertificate));

        builder.Services.AddRazorComponents()
            .AddInteractiveServerComponents(circuits => circuits.RootComponents.RegisterCustomElsaStudioElements());

        // Hosts the OIDC module's /authentication login and logout controller.
        builder.Services.AddControllers().AddApplicationPart(typeof(AuthenticationController).Assembly);
        builder.Services.AddOpenIdConnectAuth(oidc =>
        {
            oidc.Authority = options.RealmUrl;
            oidc.ClientId = options.ClientId;
            oidc.ClientSecret = options.ClientSecret;
            oidc.RequireHttpsMetadata = false; // dev-only throwaway realm over http
            oidc.AuthenticationScopes = ["openid", "profile"];
        });

        // Anonymous page requests start the OIDC challenge instead of a bare 401.
        builder.Services.PostConfigureApplicationCookie();

        builder.Services.AddAuthorization(authorization => authorization.AddPolicy(DesignRolesPolicy, policy =>
            policy.RequireAssertion(context => KeycloakRealmRoles.Read(context.User).Overlaps(KeycloakRealmRoles.DesignRoles))));

        var backend = new BackendApiConfig
        {
            ConfigureBackendOptions = backendOptions => backendOptions.Url = new Uri(options.BackendApiUrl),
            ConfigureHttpClientBuilder = backendOptions =>
            {
                // Attach the signed-in user's OIDC access token to every Elsa API call.
                backendOptions.AuthenticationHandler = typeof(OidcAuthenticatingApiHttpMessageHandler);
            },
        };

        builder.Services.AddCore();
        builder.Services.AddShell();
        builder.Services.AddRemoteBackend(backend);
        builder.Services.AddDashboardModule();
        builder.Services.AddWorkflowsModule();

        var app = builder.Build();

        app.UseStaticFiles();
        app.UseAuthentication();
        app.UseAuthorization();
        app.UseAntiforgery();

        // /authentication/login and /authentication/logout from the OIDC module.
        app.MapControllers();

        // Spike-only observability point: returns the exact access token the studio would
        // attach to backend API calls, so tests prove that token cannot publish.
        app.MapGet("/spike/access-token", async (HttpContext context) =>
            await context.GetTokenAsync("access_token") is { Length: > 0 } token
                ? Results.Content(token, "text/plain")
                : Results.NotFound()).RequireAuthorization(DesignRolesPolicy);

        // The studio's routable pages live in the module assemblies (Dashboard,
        // Workflows, ...), not in this host; MapRazorComponents maps the root
        // assembly plus whatever is declared here.
        using (var scope = app.Services.CreateScope())
        {
            app.MapRazorComponents<App>()
                .AddInteractiveServerRenderMode()
                .AddAdditionalAssemblies(scope.ServiceProvider.GetRequiredService<IEnumerable<IFeature>>()
                    .Select(feature => feature.GetType().Assembly)
                    .Distinct()
                    .ToArray())
                .RequireAuthorization(DesignRolesPolicy);
        }

        return app;
    }
}

file static class CookieConfiguration
{
    public static void PostConfigureApplicationCookie(this IServiceCollection services) =>
        services.PostConfigure<CookieAuthenticationOptions>(CookieAuthenticationDefaults.AuthenticationScheme, cookie =>
        {
            cookie.LoginPath = "/authentication/login";
            cookie.AccessDeniedPath = "/authentication/logout";
        });
}
