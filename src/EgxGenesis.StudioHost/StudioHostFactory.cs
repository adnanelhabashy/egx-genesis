using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using Elsa.Common.Multitenancy;
using Elsa.Extensions;
using Elsa.Studio.Authentication.OpenIdConnect.BlazorServer.Controllers;
using Elsa.Studio.Authentication.OpenIdConnect.BlazorServer.Extensions;
using Elsa.Studio.Authentication.OpenIdConnect.HttpMessageHandlers;
using Elsa.Studio.Contracts;
using Elsa.Studio.Core.BlazorServer.Extensions;
using Elsa.Studio.Dashboard.Extensions;
using Elsa.Studio.Extensions;
using Elsa.Studio.Models;
using Elsa.Studio.Shell.Extensions;
using Elsa.Studio.Workflows.Designer.Extensions;
using Elsa.Tenants.Extensions;
using EgxGenesis.Modules.Access;
using EgxGenesis.Modules.Applications;
using EgxGenesis.Modules.Records;
using EgxGenesis.Modules.Workflows;
using EgxGenesis.Observability;
using EgxGenesis.Pages;
using EgxGenesis.StudioHost.Components;
using FastEndpoints;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.ApplicationModels;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace EgxGenesis.StudioHost;

public sealed record StudioHostOptions(
    string RealmUrl,
    string ClientId,
    string ClientSecret,
    string PlatformDomain,
    string ApplicationsConnectionString,
    string AccessConnectionString,
    string RecordsConnectionString,
    string WorkflowsConnectionString,
    string RuntimeAudience,
    X509Certificate2? TlsCertificate,
    string? ListenUrl = null,
    string? ReportingConnectionString = null)
{
    public static StudioHostOptions FromConfiguration(IConfiguration configuration)
    {
        string Required(string key) => configuration[key]
            ?? throw new InvalidOperationException($"{key} is required for the dev/test Elsa Studio host.");
        return new StudioHostOptions(Required("Auth:Authority"), Required("Auth:ClientId"),
            Required("Auth:ClientSecret"), Required("Platform:Domain"),
            Required("Applications:ConnectionString"), Required("Access:ConnectionString"),
            Required("Records:ConnectionString"), Required("Workflows:ConnectionString"),
            configuration["Platform:RuntimeAudience"] ?? "egx-api",
            TlsCertificate: null, configuration["Studio:ListenUrl"],
            Required("Reporting:ConnectionString"));
    }
}

/// <summary>The Studio runs only in Development and Test (ADR-0035) and its workflow designer is
/// Elsa's Monaco editor, which evaluates code, appends inline scripts and starts blob workers; so
/// this host alone allows <c>script-src 'unsafe-inline' 'unsafe-eval'</c> and <c>worker-src blob:</c>.
/// Blazor also needs <c>base-uri 'self'</c> (its <c>&lt;base href="/"&gt;</c> is ignored under 'none',
/// so deep routes resolve every relative asset to /workflows/…), and MudBlazor injects <c>&lt;style&gt;</c>
/// tags and a <c>data:</c> icon font. The platform policy in <c>SecurityHeaders</c> keeps
/// <c>script-src 'self'</c> for everything Applications render.</summary>
public static class StudioSecurityPolicy
{
    public const string ContentSecurityPolicy =
        "default-src 'self'; script-src 'self' 'unsafe-inline' 'unsafe-eval'; style-src 'self' 'unsafe-inline'; " +
        "img-src 'self' data:; font-src 'self' data:; connect-src 'self'; worker-src 'self' blob:; " +
        "frame-ancestors 'none'; base-uri 'self'; form-action 'self'; object-src 'none'";
}

/// <summary>The real Elsa Studio and its tenant-scoped Draft API, available only in Development and Test.</summary>
public static class StudioHostFactory
{
    public const string DesignRolesPolicy = "EgxDesignRoles";
    private const string AuthenticationPolicyScheme = "EgxStudioOrApi";

    private static async ValueTask<Stream> ConnectLocalhostToLoopbackAsync(SocketsHttpConnectionContext context,
        CancellationToken cancellationToken)
    {
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            if (context.DnsEndPoint.Host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase))
                await socket.ConnectAsync(IPAddress.Loopback, context.DnsEndPoint.Port, cancellationToken);
            else
                await socket.ConnectAsync(context.DnsEndPoint, cancellationToken);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    public static WebApplication Create(StudioHostOptions options, string[]? args = null,
        Action<IServiceCollection>? configureServices = null)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            ApplicationName = typeof(StudioHostFactory).Assembly.GetName().Name,
            Args = args,
        });
        // Same as the Api and worker hosts: Elsa's timers can log after shutdown, which
        // crashed the test process on Windows when the Event Log provider was disposed.
        if (OperatingSystem.IsWindows())
            builder.Logging.AddFilter<Microsoft.Extensions.Logging.EventLog.EventLogLoggerProvider>(_ => false);
        builder.Services.AddPlatformTelemetry(builder.Configuration, "egx-studio");
        builder.WebHost.UseUrls(options.ListenUrl ?? "https://127.0.0.1:0");
        if (options.TlsCertificate is { } certificate)
            builder.WebHost.UseKestrel(kestrel => kestrel.ConfigureHttpsDefaults(https => https.ServerCertificate = certificate));

        builder.Services.AddRazorComponents()
            .AddInteractiveServerComponents(circuits => circuits.RootComponents.RegisterCustomElsaStudioElements());
        builder.Services.AddControllers(options =>
            // #190 allowlist: Elsa's login action is the OIDC challenge entry point; without this
            // the fallback policy would 401 the very route the challenge redirects the browser to.
            options.Conventions.Add(new AllowAnonymousLoginConvention()))
            .AddApplicationPart(typeof(AuthenticationController).Assembly);
        builder.Services.AddOpenIdConnectAuth(oidc =>
        {
            oidc.Authority = options.RealmUrl;
            oidc.ClientId = options.ClientId;
            oidc.ClientSecret = options.ClientSecret;
            oidc.RequireHttpsMetadata = false;
            oidc.AuthenticationScopes = ["openid", "profile"];
        });
        builder.Services.AddAuthentication(authentication =>
            {
                authentication.DefaultScheme = AuthenticationPolicyScheme;
                authentication.DefaultAuthenticateScheme = AuthenticationPolicyScheme;
                authentication.DefaultChallengeScheme = AuthenticationPolicyScheme;
                authentication.DefaultForbidScheme = AuthenticationPolicyScheme;
            })
            .AddPolicyScheme(AuthenticationPolicyScheme, "Studio cookie or Elsa API bearer", policy =>
                policy.ForwardDefaultSelector = context =>
                    context.Request.Path.StartsWithSegments("/internal")
                        ? ServiceIdentityAuthentication.Scheme
                        : context.Request.Path.StartsWithSegments("/elsa/api")
                            ? JwtBearerDefaults.AuthenticationScheme
                            : CookieAuthenticationDefaults.AuthenticationScheme)
            .AddJwtBearer(jwt =>
            {
                jwt.Authority = options.RealmUrl;
                jwt.RequireHttpsMetadata = false;
                jwt.MapInboundClaims = false;
                jwt.TokenValidationParameters = new() { ValidAudience = options.ClientId };
            });

        builder.Services.AddServiceIdentityAuthentication(options.RealmUrl, options.RuntimeAudience,
            requireHttps: false);
        builder.Services.PostConfigureApplicationCookie();
        builder.Services.AddSingleton<IClaimsTransformation, StudioPermissionClaims>();
        // Deny by default (#190), before the DesignRoles policy below: an endpoint that forgets
        // its policy requires the Studio cookie session instead of serving anonymously.
        builder.Services.AddPlatformAuthorization();
        builder.Services.AddAuthorization(authorization => authorization.AddPolicy(DesignRolesPolicy, policy =>
            policy.AddAuthenticationSchemes(CookieAuthenticationDefaults.AuthenticationScheme)
                .RequireAuthenticatedUser()
                .RequireAssertion(async context =>
                {
                    if (context.Resource is not HttpContext httpContext
                        || ApplicationHost.ApplicationOf(httpContext) is not { } application
                        || DesignTimeAuthorization.ActorId(httpContext.User) is not { } actorId)
                        return false;
                    return await DesignTimeAuthorization.MayAsync(httpContext.User,
                        httpContext.RequestServices.GetRequiredService<IAccess>(), application.Id, actorId,
                        membership => membership.Creator || membership.Reviewer, httpContext.RequestAborted);
                })));

        builder.Services
            .AddApplicationsModule(_ => options.ApplicationsConnectionString,
                pageComponents: ComponentRegistry.FromUrlAllowlist(builder.Configuration["Pages:UrlAllowlist"]))
            .AddAccessModule(_ => options.AccessConnectionString)
            .AddRecordsModule(_ => options.RecordsConnectionString);
#if TELERIK
        ReportDesignerEndpoints.AddTelerikDesigner(builder.Services,
            options.ReportingConnectionString ?? throw new InvalidOperationException(
                "Reporting:ConnectionString is required (Report designer, #118)."));
#endif
        builder.Services.AddWorkflowDesignHost(options.WorkflowsConnectionString, elsa =>
        {
            elsa.UseTenants(tenants => tenants.ConfigureMultitenancy(multitenancy =>
                multitenancy.TenantResolverPipelineBuilder.Clear().Append<ApplicationTenantResolver>()));
            elsa.UseWorkflowsApi();
        });
        builder.Services.AddScoped<ITenantsProvider, ApplicationTenantsProvider>();

        var backend = new BackendApiConfig
        {
            ConfigureHttpClientBuilder = backendOptions =>
                backendOptions.AuthenticationHandler = typeof(OidcAuthenticatingApiHttpMessageHandler),
        };
        builder.Services.AddCore();
        builder.Services.AddShell();
        builder.Services.AddRemoteBackend(backend);
        // Studio calls its Elsa API server-side on the Application host. Windows does not resolve
        // *.localhost names (browsers do), so connect those to loopback; every other host uses DNS.
        builder.Services.ConfigureHttpClientDefaults(http => http.ConfigurePrimaryHttpMessageHandler(() =>
            new SocketsHttpHandler { ConnectCallback = ConnectLocalhostToLoopbackAsync }));
        builder.Services.Replace(ServiceDescriptor.Scoped<IRemoteBackendAccessor, ApplicationRemoteBackend>());
        builder.Services.AddDashboardModule();
        builder.Services.AddStudioWorkflows();
        builder.Services.AddSingleton<SyncSavedWorkflowDraft>();
        configureServices?.Invoke(builder.Services);

        var app = builder.Build();
        if (!app.Environment.IsDevelopment() && !app.Environment.IsEnvironment("Test"))
            throw new InvalidOperationException("Elsa Studio runs only in Development and Test (ADR-0035).");

        // Before static files so /_framework and /_content answers carry the policy too.
        app.Use(async (context, next) =>
        {
            var headers = context.Response.Headers;
            headers["Content-Security-Policy"] = StudioSecurityPolicy.ContentSecurityPolicy;
            headers["X-Content-Type-Options"] = "nosniff";
            headers["Referrer-Policy"] = "no-referrer";
            headers["Cross-Origin-Opener-Policy"] = "same-origin";
            headers["Permissions-Policy"] = "camera=(), microphone=(), geolocation=(), payment=(), usb=()";
            if (context.Request.IsHttps)
                headers["Strict-Transport-Security"] = "max-age=31536000; includeSubDomains";
            await next();
        });
        app.UseStaticFiles();
        // The bare platform host has no Application, so no Keycloak redirect URI is registered for it
        // and sign-in would crash with invalid redirect_uri. Say where Studio lives instead.
        app.Use(async (context, next) =>
        {
            if (string.Equals(context.Request.Host.Host, options.PlatformDomain, StringComparison.OrdinalIgnoreCase)
                && !context.Request.Path.StartsWithSegments("/healthz"))
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                context.Response.ContentType = "text/plain; charset=utf-8";
                await context.Response.WriteAsync(
                    $"Elsa Studio opens on an Application address, for example https://hr.{options.PlatformDomain}:{context.Request.Host.Port}/. Open it from Studio > Workflow designer.");
                return;
            }
            await next();
        });
        app.UseApplicationHost(options.PlatformDomain);
        app.UseTenants();
        app.UseAuthentication();
        app.UseAuthorization();
        app.UseAntiforgery();

        app.MapGet("/_framework/blazor.web.js", () => Results.Stream(
            typeof(StudioHostFactory).Assembly.GetManifestResourceStream("BlazorWebScript")!, "text/javascript"))
            .AllowAnonymous(); // #190 allowlist: the script loads before the session cookie exists.
        app.MapGet("/denied", () => Results.StatusCode(StatusCodes.Status403Forbidden))
            .AllowAnonymous(); // #190 allowlist: the 403 landing page must render for anyone.
        app.MapGet("/healthz", () => Results.Ok(new { status = "ok" }))
            .AllowAnonymous(); // #190 allowlist: health probes carry no credentials.
        app.MapControllers();
        app.MapWorkflowReleaseEndpoints();
        app.MapReportDesignerEndpoints();
#if TELERIK
        app.MapControllers();
#endif

        app.Services.GetRequiredService<Config>().Endpoints.Configurator = endpoint =>
        {
            if (endpoint.ReqDtoType == typeof(Elsa.Workflows.Management.Models.SaveWorkflowDefinitionRequest))
            {
                endpoint.PreProcessor<RequirePublishPermission>(Order.Before);
                endpoint.PostProcessor<SyncSavedWorkflowDraft>(Order.After);
            }
        };
        app.UseMiddleware<PluginDescriptorFilter>();
        app.UseWorkflowsApi();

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
            cookie.AccessDeniedPath = "/denied";
        });
}

/// <summary>Adds <see cref="AllowAnonymousMarker"/> to Elsa's login action, which ships in a
/// referenced package (#190). See the registration site in <see cref="StudioHostFactory"/>.</summary>
internal sealed class AllowAnonymousLoginConvention : IActionModelConvention
{
    public void Apply(ActionModel action)
    {
        if (action.Controller.ControllerType == typeof(AuthenticationController)
            && string.Equals(action.ActionName, nameof(AuthenticationController.Login), StringComparison.Ordinal))
            // Controller endpoint metadata includes action filters; the marker carries
            // IAllowAnonymous, which is what the authorization middleware looks for.
            action.Filters.Add(new AllowAnonymousMarker());
    }
}

/// <summary>A filter whose only job is to be <see cref="IAllowAnonymous"/> endpoint metadata for
/// the library's login action (Elsa's own AllowAnonymousFilter is not an <see cref="IAllowAnonymous"/>).</summary>
internal sealed class AllowAnonymousMarker : IFilterMetadata, IAllowAnonymous;
