using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.RateLimiting;
using EgxGenesis.Api;
using EgxGenesis.Api.Account;
using EgxGenesis.Api.Auth;
using EgxGenesis.Export;
using EgxGenesis.Modules.Access;
using EgxGenesis.Modules.Applications;
using EgxGenesis.Modules.Audit;
using EgxGenesis.Modules.Endpoints;
using EgxGenesis.Modules.Integrations;
using EgxGenesis.Modules.Records;
using EgxGenesis.Modules.Rules;
using EgxGenesis.Modules.Workflows;
using EgxGenesis.Observability;
using EgxGenesis.Pages;
using EgxGenesis.Persistence;
using EgxGenesis.Plugins;
using EgxGenesis.Reporting;
using PersistenceSecretStore = EgxGenesis.Persistence.ISecretStore;
using Microsoft.AspNetCore.HttpOverrides;

var builder = WebApplication.CreateBuilder(args);
// The default builder adds the Windows Event Log provider; it throws once disposed, and Elsa's
// timers can log after shutdown, which crashed the test process on Windows. Nothing reads it.
if (OperatingSystem.IsWindows())
    builder.Logging.AddFilter<Microsoft.Extensions.Logging.EventLog.EventLogLoggerProvider>(_ => false);
// T24/#138: ASP.NET's Hosting.Diagnostics logs the raw request path (including /sign/{token}
// and /sign/enroll/{code}); suppress those lines and log a redacted request line instead.
builder.Logging.AddFilter("Microsoft.AspNetCore.Hosting.Diagnostics", LogLevel.Warning);
builder.Services.AddPlatformTelemetry(builder.Configuration, "egx-api");

// Behind the load balancer (ADR-0044) the browser's scheme and client address arrive in
// X-Forwarded-* headers. They are honoured only from the proxies named in configuration: with
// none configured no header is read at all, so a caller cannot forge its own scheme.
builder.Services.AddOptions<ForwardedHeadersOptions>()
    .Configure<IConfiguration>((options, configuration) =>
    {
        string[] List(string key) => configuration[key]?
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) ?? [];

        var proxies = List("Edge:KnownProxies");
        var networks = List("Edge:KnownNetworks");
        options.KnownProxies.Clear();
        options.KnownIPNetworks.Clear();
        foreach (var proxy in proxies)
            options.KnownProxies.Add(IPAddress.Parse(proxy));
        foreach (var network in networks)
            options.KnownIPNetworks.Add(System.Net.IPNetwork.Parse(network));
        options.ForwardedHeaders = proxies.Length + networks.Length == 0
            ? ForwardedHeaders.None
            : ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    })
    .ValidateOnStart(); // a malformed proxy address fails the host, not one request

var pageComponents = ComponentRegistry.FromUrlAllowlist(builder.Configuration["Pages:UrlAllowlist"]);
builder.Services.AddSingleton(pageComponents);
builder.Services
    .AddApplicationsModule(sp => sp.GetRequiredService<IConfiguration>()["Applications:ConnectionString"]
        ?? throw new InvalidOperationException("Applications:ConnectionString is required (Application registry, ADR-0020)."),
        sp => sp.GetRequiredService<IConfiguration>()["Applications:AppConnectionString"]
            ?? throw new InvalidOperationException("Applications:AppConnectionString is required (egx_app Publish transaction, ADR-0053)."),
        pageComponents)
    .AddSingleton(sp => new EdgeGatewayPolicy(sp.GetRequiredService<IConfiguration>()))
    .AddAccessModule(sp => sp.GetRequiredService<IConfiguration>()["Access:ConnectionString"]
        ?? throw new InvalidOperationException("Access:ConnectionString is required (Membership, ADR-0015)."))
    .AddRecordsModule(sp => sp.GetRequiredService<IConfiguration>()["Records:ConnectionString"]
        ?? throw new InvalidOperationException("Records:ConnectionString is required (Business Records, ADR-0001)."))
    .AddWorkflowsModule(sp => sp.GetRequiredService<IConfiguration>()["Workflows:ConnectionString"]
        ?? throw new InvalidOperationException("Workflows:ConnectionString is required (Human Tasks, ADR-0013)."),
        sp => sp.GetRequiredService<IConfiguration>()["Applications:AppConnectionString"])
    .AddRulesModule()
    .AddIntegrationsModule(
        sp => sp.GetRequiredService<IConfiguration>()["Integrations:ConnectionString"]
            ?? throw new InvalidOperationException("Integrations:ConnectionString is required (Data Sources, #246)."),
        sp => new OpenBaoSecretStore(
            new Uri(sp.GetRequiredService<IConfiguration>()["Integrations:OpenBao:Url"]
                ?? "http://127.0.0.1:8200"),
            sp.GetRequiredService<IConfiguration>()["Integrations:OpenBao:Token"] ?? "",
            TimeProvider.System,
            int.TryParse(sp.GetRequiredService<IConfiguration>()["Integrations:SecretCacheSeconds"],
                out var cacheSeconds) ? cacheSeconds : 30))
    .AddEndpointsModule(sp => sp.GetRequiredService<IConfiguration>()["Endpoints:ConnectionString"]
        ?? throw new InvalidOperationException("Endpoints:ConnectionString is required (Endpoint idempotency, #87)."))
    .AddAuditModule(sp => sp.GetRequiredService<IConfiguration>()["Audit:ConnectionString"]
        ?? throw new InvalidOperationException("Audit:ConnectionString is required (audit trail, ADR-0023)."))
    .AddAuditSearchModule(sp => sp.GetRequiredService<IConfiguration>()["Audit:ReaderConnectionString"]
        ?? throw new InvalidOperationException("Audit:ReaderConnectionString is required (audit search, ADR-0023)."))
    .AddOutageNoticesModule(() => builder.Configuration["OutageNotices:ConnectionString"]
        ?? throw new InvalidOperationException("OutageNotices:ConnectionString is required (egx_app Outage Notice close, ADR-0033)."));
RuleFunctionAdapter.RegisterFunctions();
// T11: the Email Approval designer (AdminEmailDesigner) and the render-and-send seam T9 calls.
builder.Services.AddSingleton(sp => new EmailDesignStore(
    () => sp.GetRequiredService<IConfiguration>()["Audit:ConnectionString"]
        ?? throw new InvalidOperationException("Audit:ConnectionString is required (email designs, T11).")));
builder.Services.AddSingleton(sp => new ApprovalEmailSender(
    () => sp.GetRequiredService<IConfiguration>()["Audit:ConnectionString"]
        ?? throw new InvalidOperationException("Audit:ConnectionString is required (approval emails, T11)."),
    sp.GetRequiredService<IOutbox>(),
    sp.GetRequiredService<PersistenceSecretStore>(),
    sp.GetRequiredService<IConfiguration>()["EmailDesigner:DeliveryKeySecret"] ?? "EmailDesigner:DeliveryKey"));
// T9 (ADR-0061): hash-only approval tokens, sealed TOTP credentials and verification tickets.
builder.Services.AddSingleton(sp => new EmailApprovals(
    () => sp.GetRequiredService<IConfiguration>()["Workflows:ConnectionString"]
        ?? throw new InvalidOperationException("Workflows:ConnectionString is required (Email Approval, T9)."),
    sp.GetRequiredService<PersistenceSecretStore>(),
    sp.GetRequiredService<IConfiguration>()["EmailApproval:TotpKeySecret"] ?? "EmailApproval:TotpKey"));
// The designer's test send is immediate (a layout check, not a durable notification); the
// approval email itself stays on the outbox worker's retry-owning path.
builder.Services.AddSingleton<IRelaySender>(sp => new SmtpRelaySender(
    builder.Configuration["Outbox:RelayHost"] ?? "",
    builder.Configuration.GetValue("Outbox:RelayPort", 587),
    builder.Configuration["Outbox:FromAddress"] ?? "",
    builder.Configuration["Outbox:RelayUsername"],
    builder.Configuration["Outbox:RelayPasswordSecret"],
    sp.GetRequiredService<PersistenceSecretStore>()));
builder.Services.AddExportModule(sp => sp.GetRequiredService<IConfiguration>()["Applications:ConnectionString"]
    ?? throw new InvalidOperationException("Applications:ConnectionString is required (Application packages, #224)."));
// #235: Records re-checks Form Lookup values through this caller of IIntegrations.RunAsync.
builder.Services.AddSingleton<ILookupValidator, LookupValidator>();
// #218: a dedicated least-privileged Keycloak client manages the BFF client's redirect URIs.
builder.Services.AddKeycloakRedirects(builder.Configuration);

// Secrets arrive by reference (#166, shared with #78) and the directory service account
// resolves a manager DN to a Keycloak user during a Human Task that needs one.
builder.Services.AddSingleton<PersistenceSecretStore, ConfigurationSecretStore>();
// #79: the private, Application-scoped object store (SeaweedFS S3, ADR-0046). The settings
// are documented in docs/deployment.md; tests replace this with an in-memory store.
builder.Services.AddSingleton<IAttachmentStore>(sp =>
{
    var configuration = sp.GetRequiredService<IConfiguration>();
    return new S3AttachmentStore(new AttachmentStoreOptions(
        new Uri(configuration["Attachments:Endpoint"] ?? "http://127.0.0.1:8333"),
        configuration["Attachments:Bucket"] ?? "egx-attachments",
        configuration["Attachments:Region"] ?? "us-east-1",
        configuration["Attachments:AccessKey"] ?? "",
        configuration["Attachments:SecretKey"] ?? ""));
});
// ADR-0059: authorized Attachment reads proxy through Mayan as the service identity; the
// browser never calls Mayan. Unset Mayan:BaseUrl leaves the existing S3 behaviour unchanged.
builder.Services.AddMayanAttachments(
    sp => sp.GetRequiredService<IConfiguration>()["Records:ConnectionString"]
        ?? throw new InvalidOperationException("Records:ConnectionString is required (Business Records, ADR-0001)."),
    (sp, key) => sp.GetRequiredService<IConfiguration>()[key]);
builder.Services.AddDirectory(builder.Configuration);

// Host refresh (ADR-0045, issue #61): Publish calls every peer host's internal refresh
// Endpoint and each host tracks the active Releases it has confirmed, reloading them from
// the database on start-up and every Platform:ReleaseSyncInterval as the safety net.
if (builder.Environment.IsProduction()
    && !string.IsNullOrWhiteSpace(builder.Configuration["Platform:WorkerUrl"])
    && (builder.Configuration["Platform:Hosts"] ?? "").Split(',',
        StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Length == 0)
{
    throw new InvalidOperationException("Platform:Hosts must list the peer APIs in a production Elsa deployment (ADR-0045).");
}
builder.Services.AddSingleton<ActiveReleaseCache>();
// Registered as itself too: the safety-net pass (SyncOnceAsync) is invoked directly by tests.
builder.Services.AddSingleton<ActiveReleaseSync>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<ActiveReleaseSync>());
builder.Services.AddHttpClient(nameof(ReleaseRefreshClient), http => http.Timeout = TimeSpan.FromSeconds(5))
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false });
builder.Services.AddHttpClient(WorkflowReleaseClient.HttpClientName, http => http.Timeout = TimeSpan.FromSeconds(30))
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false });
// #98: Managed Table DDL runs in the worker; the API holds only the worker URL and
// the platform-internal Service Identity, never the DDL connection string.
builder.Services.AddHttpClient(DdlClient.HttpClientName, http => http.Timeout = TimeSpan.FromSeconds(30))
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false });
builder.Services.AddHttpClient(nameof(PlatformInternalTokens), http => http.Timeout = TimeSpan.FromSeconds(10));
builder.Services.AddSingleton(sp =>
{
    var configuration = sp.GetRequiredService<IConfiguration>();
    var workerUrl = configuration["Platform:WorkerUrl"];
    return new DdlClient(
        sp.GetRequiredService<IHttpClientFactory>().CreateClient(DdlClient.HttpClientName),
        string.IsNullOrWhiteSpace(workerUrl) ? null : new Uri(workerUrl),
        sp.GetRequiredService<PlatformInternalTokens>().GetAsync);
});
// #225: the Applications module plans and applies an imported Managed Table through this seam.
builder.Services.AddSingleton<IManagedTableDdl>(sp => sp.GetRequiredService<DdlClient>());
builder.Services.AddSingleton<PlatformInternalTokens>();
// #225: an import's Workflow Definition Versions are saved by the worker; the Api host holds
// only the worker URL and the platform-internal Service Identity.
builder.Services.AddHttpClient(WorkflowImportClient.HttpClientName, http => http.Timeout = TimeSpan.FromSeconds(30))
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false });
builder.Services.AddSingleton<IWorkflowImportClient>(sp => new WorkflowImportClient(
    sp.GetRequiredService<IHttpClientFactory>().CreateClient(WorkflowImportClient.HttpClientName),
    sp.GetRequiredService<IConfiguration>(), sp.GetRequiredService<PlatformInternalTokens>().GetAsync));
builder.Services.AddSingleton<ApplicationPackageImport>();
// #100: a Storage Mode switch runs its DDL through the same worker client.
builder.Services.AddSingleton<IStorageSwitches>(sp =>
{
    var configuration = sp.GetRequiredService<IConfiguration>();
    var ddl = sp.GetRequiredService<DdlClient>();
    return new StorageSwitch(
        () => configuration["Records:ConnectionString"]
            ?? throw new InvalidOperationException("Records:ConnectionString is required (Storage Mode switch, #100)."),
        async (request, ct) =>
        {
            var result = await ddl.ApplyAsync(request.ApplicationId, request.Entity, request.DataModelVersion,
                request.Definition, ct);
            return new StorageSwitchDdlResult(result.Success, result.Message ?? result.Error);
        });
});
// #117: Reporting Views run DDL through the worker, never from the API process.
builder.Services.AddSingleton<IReportingViews>(sp =>
{
    var configuration = sp.GetRequiredService<IConfiguration>();
    return new ReportingViews(
        () => configuration["Records:ConnectionString"]
            ?? throw new InvalidOperationException("Records:ConnectionString is required (Reporting Views, #117)."),
        sp.GetRequiredService<IAccess>(),
        sp.GetRequiredService<DdlClient>().CreateViewAsync);
});
builder.Services.AddSingleton<TelerikReportingAdapter>(sp =>
{
    var configuration = sp.GetRequiredService<IConfiguration>();
    return new TelerikReportingAdapter(
        sp.GetRequiredService<IApplications>(),
        sp.GetRequiredService<IReportingViews>(),
        () => configuration["Reporting:ConnectionString"]
            ?? throw new InvalidOperationException("Reporting:ConnectionString is required (Reports, #118)."),
        sp.GetRequiredService<IPartnerScope>());
});
builder.Services.AddSingleton<IReports>(sp => sp.GetRequiredService<TelerikReportingAdapter>());
#if TELERIK
ReportEndpoints.AddTelerikControllers(builder.Services);
builder.Services.AddHttpContextAccessor();
#endif
builder.Services.AddSingleton(sp => new WorkflowReleaseClient(
    sp.GetRequiredService<IHttpClientFactory>().CreateClient(WorkflowReleaseClient.HttpClientName),
    builder.Configuration["Platform:StudioUrl"], sp.GetRequiredService<PlatformInternalTokens>().GetAsync));
builder.Services.AddSingleton(sp =>
{
    var configuration = sp.GetRequiredService<IConfiguration>();
    var hosts = (configuration["Platform:Hosts"] ?? "")
        .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Select(host => new Uri(host))
        .ToArray();
    var workerUrl = configuration["Platform:WorkerUrl"];
    return new ReleaseRefreshClient(
        sp.GetRequiredService<IHttpClientFactory>().CreateClient(nameof(ReleaseRefreshClient)), hosts,
        sp.GetRequiredService<PlatformInternalTokens>().GetAsync,
        string.IsNullOrWhiteSpace(workerUrl) ? null : new Uri(workerUrl));
});

// The Api is the BFF (ADR-0025): OIDC to Keycloak (ADR-0014), cookie session backed by the
// Access module's server-side store, so the browser holds only a host-only session cookie.
builder.Services.AddBffAuthentication(builder.Configuration);
builder.Services.AddPersonalTokenAuthentication();
builder.Services.AddServiceIdentityAuthentication(builder.Configuration);
// #86: bearer-only dispatcher; cookie sessions are never forwarded to it.
builder.Services.AddRuntimeBearer();
builder.Services.AddPartnerGateway(builder.Configuration);
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    // #79: 60 uploads per minute per user; the code is part of the contract, so the
    // rejection answers the same shape as the other Attachment refusals.
    // #96: /api/runtime rejections are the Partner quota and answer { error }, Retry-After and
    // one Warning per 429 without ever logging the Authorization header or token text.
    options.OnRejected = async (context, cancellationToken) =>
    {
        context.HttpContext.Response.StatusCode = StatusCodes.Status429TooManyRequests;
        if (context.HttpContext.Request.Path.StartsWithSegments("/api/runtime"))
        {
            context.HttpContext.Response.Headers["Retry-After"] =
                PartnerGateway.WindowSeconds(builder.Configuration).ToString(CultureInfo.InvariantCulture);
            var partnerId = context.HttpContext.Items.TryGetValue(PartnerGateway.PartnerIdItemKey, out var value)
                ? value?.ToString() ?? ""
                : "";
            context.HttpContext.RequestServices.GetRequiredService<ILoggerFactory>()
                .CreateLogger(PartnerGateway.LogCategory)
                .LogWarning("Partner {PartnerId} rate limited on {Method} {Path}",
                    partnerId, context.HttpContext.Request.Method, context.HttpContext.Request.Path.Value);
            await context.HttpContext.Response.WriteAsJsonAsync(new { error = "rate_limited" }, cancellationToken);
            return;
        }
        if (context.HttpContext.Request.Path.StartsWithSegments("/api/lookups"))
        {
            context.HttpContext.Response.StatusCode = StatusCodes.Status429TooManyRequests;
            context.HttpContext.Response.Headers["Retry-After"] =
                LookupEndpoints.SearchWindowSeconds.ToString(CultureInfo.InvariantCulture);
            await context.HttpContext.Response.WriteAsJsonAsync(new { error = "rate_limited" }, cancellationToken);
            return;
        }
        await context.HttpContext.Response.WriteAsJsonAsync(new { code = "rate_limited" }, cancellationToken);
    };
    options.AddPolicy(AttachmentEndpoints.UploadPolicy, httpContext =>
        RateLimitPartition.GetFixedWindowLimiter(
            DesignTimeAuthorization.ActorId(httpContext.User)?.ToString() ?? "anonymous",
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = builder.Configuration.GetValue("Attachments:UploadsPerMinute", 60),
                Window = TimeSpan.FromMinutes(1),
            }));
    // T9: the public confirm page verify endpoint is rate limited per client and token hash.
    options.AddPolicy(EmailApprovalEndpoints.VerifyPolicy, httpContext =>
        RateLimitPartition.GetFixedWindowLimiter(
            EmailApprovalEndpoints.VerifyPartitionKey(httpContext),
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = builder.Configuration.GetValue("EmailApproval:VerifyAttemptsPerMinute", 20),
                Window = TimeSpan.FromMinutes(1),
            }));
    options.AddPolicy("bff-backchannel", httpContext =>
        RateLimitPartition.GetFixedWindowLimiter(
            httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 10,
                Window = TimeSpan.FromMinutes(1),
            }));
    // #160: 20 type-ahead searches per minute per user per Application; plain option loads,
    // cascades on form open and /resolve calls are never limited.
    options.AddPolicy(LookupEndpoints.SearchPolicy, httpContext =>
    {
        var isResolve = httpContext.Request.Path.Value?.EndsWith("/resolve", StringComparison.Ordinal) == true;
        var query = httpContext.Request.Query["q"].ToString();
        if (isResolve || string.IsNullOrWhiteSpace(query))
            return RateLimitPartition.GetNoLimiter("lookup");
        if (ApplicationHost.ApplicationOf(httpContext) is not { } application
            || ActorAuthorization.ActorId(httpContext) is not { } actorId)
            return RateLimitPartition.GetNoLimiter("lookup");
        return RateLimitPartition.GetFixedWindowLimiter(
            $"lookup:{application.Id}:{actorId}",
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 20,
                Window = TimeSpan.FromSeconds(LookupEndpoints.SearchWindowSeconds),
            });
    });
});
// Deny by default (#190): an endpoint that forgets its policy answers 401, not 200.
builder.Services.AddPlatformAuthorization();
builder.Services.AddAuthorization(options => options.AddPolicy(AdminEndpoints.PlatformAdminPolicy, policy =>
    policy.AddAuthenticationSchemes(Microsoft.AspNetCore.Authentication.Cookies.CookieAuthenticationDefaults.AuthenticationScheme)
        .RequireAuthenticatedUser()
        .RequireClaim("groups", AdminEndpoints.PlatformAdminGroup)));
builder.Services.AddRazorPages(options => options.Conventions.AuthorizePage("/Index"));

var app = builder.Build();

// ADR-0027 / #76: the internet gateway is recognised by the address the connection arrived from.
// Captured here, before UseForwardedHeaders replaces RemoteIpAddress with the forwarded client.
app.Use((context, next) =>
{
    EdgeGatewayPolicy.CapturePeer(context);
    return next(context);
});
// Before anything reads the scheme or the client address (the CSRF origin check, the audit).
app.UseForwardedHeaders();
app.UseMiddleware<SanitizedRequestLogging>();
app.UseMiddleware<SecurityHeaders>();

var platformDomain = builder.Configuration["Platform:Domain"]
    ?? throw new InvalidOperationException("Platform:Domain is required (ADR-0020).");
app.UseApplicationHost(platformDomain);
// ADR-0020 / #358: the Studio, Review and platform Admin live only on the platform domain; an
// Application host redirects their pages and answers their APIs 404, before authentication.
app.UsePlatformOnly(platformDomain);

app.UseRequestLocalization("en", "ar");

// The Runtime routes on location.pathname (#177), so a direct read or reload of one of its
// client routes must return the shell, not the API's 404. Only the shell's own routes (keep in
// sync with RuntimeApp.tsx) are rewritten; /api, /bff and static assets keep their normal
// answers. Before static files, so the dev bundle (web/dist) serves the rewritten path with
// its normal headers.
var runtimeShellRoute = new Regex(
    @"^/(tasks(/[^/]+)?|disclosures|privacy|(?:runtime/)?pages/[^/]+|runtime/entry-points/[^/]+|admin(/offboard|/audit|/email-designer|/partners(/[^/]+)?|/applications/[^/]+/(releases|data-sources|incidents))?|delegations|account/(tokens|totp)|records/[^/]+/[^/]+|reports/[^/]+)$",
    RegexOptions.CultureInvariant);
app.Use(async (context, next) =>
{
    var isExternalApp = ApplicationHost.ApplicationOf(context)?.External == true;
    if (HttpMethods.IsGet(context.Request.Method)
        && (runtimeShellRoute.IsMatch(context.Request.Path.Value ?? "")
            || (context.Request.Path == "/" && isExternalApp)))
    {
        context.Request.Path = "/runtime.html";
        // WebApplication's implicit UseRouting already matched /Index on "/"; clear it so
        // StaticFileMiddleware serves runtime.html instead of falling through to Razor Pages.
        context.SetEndpoint(null);
    }
    await next(context);
});

// T9: the public Email Approval confirm/sign/receipt page (/sign/{token} and clean /sign)
// is a separate shell outside the authenticated Runtime app; GET/HEAD only, never touches state.
var signShellRoute = new Regex(@"^/sign(/[^/]+|/enroll/[^/]+)?$", RegexOptions.CultureInvariant);
app.Use(async (context, next) =>
{
    if ((HttpMethods.IsGet(context.Request.Method) || HttpMethods.IsHead(context.Request.Method))
        && signShellRoute.IsMatch(context.Request.Path.Value ?? ""))
    {
        context.Request.Path = "/sign.html";
        context.SetEndpoint(null);
    }
    await next(context);
});

// The Studio routes on location.pathname too (#216 review screen), so a direct read or
// reload of one of its client routes must return its shell. Only the routes StudioShell's
// readRoute handles are rewritten: /studio[/{slug}[/{kind}[/{key...}]]] and /review.
// GET only, and not a catch-all: the API surface and unknown paths keep their normal answers.
var studioShellRoute = new Regex(
    @"^/(studio(/|\.html)?|studio/[^/]+(/[^/]+)?(/.*)?|review(\.html)?)$",
    RegexOptions.CultureInvariant);
app.Use(async (context, next) =>
{
    if (HttpMethods.IsGet(context.Request.Method)
        && studioShellRoute.IsMatch(context.Request.Path.Value ?? ""))
        context.Request.Path = "/studio.html";
    await next(context);
});

// #214: the Studio shell links a Workflow to /workflows/... on the Elsa Studio host. Dev and test
// run that host on its own port of the same Application host name; deployments leave this unset.
var elsaStudioPort = builder.Configuration["Platform:ElsaStudioPort"];
if (int.TryParse(elsaStudioPort, out var studioPort))
    app.Use(async (context, next) =>
    {
        // Before authentication: the Studio host signs the Creator in itself.
        if (HttpMethods.IsGet(context.Request.Method) && context.Request.Path.StartsWithSegments("/workflows"))
        {
            context.Response.Redirect(
                $"https://{context.Request.Host.Host}:{studioPort}{context.Request.Path}{context.Request.QueryString}");
            return;
        }
        await next(context);
    });

// Dev only: serve the built Studio and Runtime bundles (web/dist) on the BFF's own origin, so
// their cookie and CSRF calls work. Deployments serve the bundles from the edge (ADR-0025).
var webDist = Path.GetFullPath(Path.Combine(app.Environment.ContentRootPath, "..", "..", "web", "dist"));
if (app.Environment.IsDevelopment() && Directory.Exists(webDist))
    app.UseStaticFiles(new StaticFileOptions
    {
        FileProvider = new Microsoft.Extensions.FileProviders.PhysicalFileProvider(webDist),
    });

// Production, when this host serves the bundle itself (the all-in-one container, and the
// production guard test): Web:DistPath names the built bundle, which holds the Runtime entry
// alone (#219). Only the shell routes above are rewritten to runtime.html; /api, /bff,
// /studio and /elsa keep their own answers.
var productionDist = builder.Configuration["Web:DistPath"];
if (!app.Environment.IsDevelopment() && !string.IsNullOrWhiteSpace(productionDist)
    && Directory.Exists(productionDist))
    app.UseStaticFiles(new StaticFileOptions
    {
        FileProvider = new Microsoft.Extensions.FileProviders.PhysicalFileProvider(
            Path.GetFullPath(productionDist)),
    });
app.UseAuthentication();
app.UseRuntimeProblems();
app.UseAuthorization();
// ADR-0019 / #96: the partner gateway check resolves the Partner before the rate limiter
// partitions on it; internal /api/runtime callers keep #86's behaviour.
app.UsePartnerGateway();
// ADR-0053 / #181: an audit.append failure rolls the action back; answer 500 RFC 9457 naming
// the audit without leaking the exception message or SQL.
app.Use(async (context, next) =>
{
    try
    {
        await next(context);
    }
    catch (AuditUnavailableException exception)
    {
        app.Logger.LogError(exception, "Audit append failed; the action was rolled back (ADR-0053).");
        context.Response.StatusCode = StatusCodes.Status500InternalServerError;
        await context.Response.WriteAsJsonAsync(
            new { title = "audit_unavailable", status = StatusCodes.Status500InternalServerError },
            new JsonSerializerOptions(JsonSerializerDefaults.Web),
            contentType: "application/problem+json");
    }
});
app.UseRateLimiter();
app.UseMiddleware<CsrfMiddleware>();

app.MapBffEndpoints();
app.MapPersonalTokenEndpoints();
app.MapAdminEndpoints();
app.MapEmailDesignerEndpoints();
app.MapAdminOutageEndpoints();
app.MapExportEndpoints();
app.MapPackageImportEndpoints();
AdminDataModel.MapEndpoints(app);
app.MapIncidentEndpoints();
app.MapAdminPlugins();
app.MapAdminServiceIdentities();
app.MapDataSourcesEndpoints();
app.MapDataOperationEndpoints();
app.MapPartnerEndpoints();
app.MapReleaseEndpoints();
app.MapRecordsEndpoints();
app.MapLookupsEndpoints();
app.MapStorageSwitchEndpoints();
app.MapReportingEndpoints();
app.MapReportEndpoints();
app.MapReportAuthoringEndpoints();
#if TELERIK
app.MapControllers();
#endif
app.MapAttachmentEndpoints();
app.MapSignatureEndpoints();
app.MapEmailApprovalEndpoints();
app.MapHistoryEndpoints();
app.MapFormEndpoints();
app.MapPageEndpoints();
app.MapDashboardEndpoints();
app.MapNavigationEndpoints();
app.MapTaskInboxEndpoints();
app.MapEntryPointEndpoints();
app.MapRuntimeEndpoints();
app.MapExecutionEndpoints();
app.UseRuntimeSwaggerAssets();
app.MapNotificationEndpoints();
app.MapDelegationEndpoints();
app.MapRazorPages();
app.MapCspReportEndpoints();
app.MapGet("/healthz", () => Results.Ok(new { status = "ok" })).AllowAnonymous(); // #190 allowlist: health probes carry no credentials

app.Run();

public partial class Program;
