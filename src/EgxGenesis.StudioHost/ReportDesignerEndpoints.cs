using System.Text.Json;
using EgxGenesis.Modules.Applications;
using EgxGenesis.Reporting;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
#if TELERIK
using EgxGenesis.Modules.Access;
using EgxGenesis.Persistence;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApplicationModels;
using Telerik.Reporting;
using Telerik.Reporting.Services;
using Telerik.Reporting.Services.AspNetCore;
using Telerik.WebReportDesigner.Services;
using Telerik.WebReportDesigner.Services.Controllers;
using Telerik.WebReportDesigner.Services.Models;
#endif

namespace EgxGenesis.StudioHost;

public static class ReportDesignerEndpoints
{
    public static IEndpointRouteBuilder MapReportDesignerEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/reports/{key}/designer", async (string key, string? lang, string? mode,
            HttpContext context, IApplications applications) =>
        {
            if (ApplicationHost.ApplicationOf(context) is not { } application)
                return Results.NotFound(new { error = "unknown_application" });
            var draft = await applications.GetDraftAsync(application.Id, new DefinitionKey(DefinitionKind.Report, key),
                context.RequestAborted);
            if (draft is null && await applications.GetActiveDefinitionAsync(application.Id, DefinitionKind.Report, key,
                    context.RequestAborted) is null)
                return Results.NotFound(new { error = "report_not_found" });

            var encodedKey = Uri.EscapeDataString(key);
            var isArabic = lang == "ar";
            var direction = isArabic ? "rtl" : "ltr";
            var themeClass = mode == "dark" ? "dark" : "";
            var rtlClass = isArabic ? "k-rtl" : "";
#if TELERIK
            var serviceUrl = $"/reports/{encodedKey}/telerik/designer";
            var notice = "";
#else
            var serviceUrl = "";
            var notice = isArabic
                ? "<p role='note'>مصمم Telerik يتطلب بناءً مع مرآة الترخيص (ADR-0051).</p>"
                : "<p role='note'>The Telerik designer backend requires a build with TELERIK_MIRROR (ADR-0051).</p>";
#endif
            return Results.Content($$"""
                <!DOCTYPE html>
                <html lang="{{(isArabic ? "ar" : "en")}}" dir="{{direction}}" class="{{themeClass}}">
                <head>
                  <meta charset="utf-8" />
                  <meta name="viewport" content="width=device-width, initial-scale=1.0" />
                  <title>Report designer · {{System.Net.WebUtility.HtmlEncode(key)}}</title>
                  <link href="/_content/Telerik.WebReportDesigner.Blazor/styles/webReportDesignerTheme.min.css" rel="stylesheet" />
                  <link href="/_content/Telerik.WebReportDesigner.Blazor/styles/webReportDesigner.min.css" rel="stylesheet" />
                  <link href="/vendor/egx-report-theme.css" rel="stylesheet" />
                </head>
                <body class="egx-report-theme {{rtlClass}}" style="margin:0;background:var(--kendo-color-app-surface)">
                  {{notice}}
                  <div id="report-designer" style="height:100vh"></div>
                  <script src="/vendor/jquery.min.js"></script>
                  <script src="/_content/Telerik.WebReportDesigner.Blazor/js/webReportDesigner.kendo.min.js"></script>
                  <script src="/_content/Telerik.WebReportDesigner.Blazor/js/telerikReportViewer.min.js"></script>
                  <script src="/_content/Telerik.WebReportDesigner.Blazor/js/webReportDesigner.min.js"></script>
                  <script>
                    if ('{{serviceUrl}}') {
                      jQuery.ajaxSetup({ headers: { 'X-Requested-With': 'XMLHttpRequest' } });
                      jQuery('#report-designer').telerik_WebReportDesigner({
                        serviceUrl: '{{serviceUrl}}',
                        report: '{{encodedKey}}',
                        skipCollectingUsageDataPrompt: true,
                        useExternalTheme: true
                      });
                    }
                    window.addEventListener('message', function (event) {
                      if (event.source !== window.parent || !event.data || event.data.type !== 'egx-save-report') return;
                      var button = document.querySelector('.twd-toolbar button[title*="Save" i], .twd-toolbar [data-command="DocumentSave"]');
                      if (button) button.click();
                    });
                  </script>
                </body>
                </html>
                """, "text/html");
        }).RequireAuthorization(StudioHostFactory.DesignRolesPolicy);

        return app;
    }

#if TELERIK
    public static void AddTelerikDesigner(IServiceCollection services, string reportingConnectionString)
    {
        services.AddHttpContextAccessor();
        services.AddSingleton(sp => new ReportDesignerServiceConfiguration
        {
            DefinitionStorage = new DraftDefinitionStorage(sp, sp.GetRequiredService<IHttpContextAccessor>()),
            SettingsStorage = new ReportingSettingsStorage(reportingConnectionString),
        });
        services.AddControllers(options =>
                options.Conventions.Add(new RemoveDesignerAnonymousConvention()))
            .AddApplicationPart(typeof(StudioReportDesignerController).Assembly);
        services.AddSingleton(new ReportServiceConfiguration { HostAppId = "EgxGenesis.Studio" });
    }

    private sealed class ReportingSettingsStorage(string connectionString) : ISettingsStorage
    {
        public IEnumerable<Telerik.Reporting.Data.Schema.ConnectionInfo> GetConnections() =>
        [
            new Telerik.Reporting.Data.Schema.ConnectionInfo
            {
                Name = "Reporting",
                Provider = "Npgsql",
                ConnectionString = connectionString,
            },
        ];

        public void AddConnection(Telerik.Reporting.Data.Schema.ConnectionInfo connectionInfo) =>
            throw new NotSupportedException("Connections are managed by the platform.");
    }

    private sealed class DraftDefinitionStorage(IServiceProvider services, IHttpContextAccessor http)
        : IDefinitionStorage
    {
        public async Task<byte[]> GetAsync(string resourceName)
        {
            var (applicationId, key) = ParseUri(resourceName);
            var applications = services.GetRequiredService<IApplications>();
            var draft = await applications.GetDraftAsync(applicationId, new DefinitionKey(DefinitionKind.Report, key));
            var content = draft?.Content ?? (await applications.GetActiveDefinitionAsync(applicationId,
                DefinitionKind.Report, key))?.Content;
            var layout = content is null ? null : ReportDefinitionParser.Parse(content)?.Layout;
            return layout is null ? [] : System.Text.Encoding.UTF8.GetBytes(layout);
        }

        public Task<IEnumerable<ResourceModelBase>> GetFolderContentsAsync(string uri) =>
            Task.FromResult<IEnumerable<ResourceModelBase>>([]);
        public Task<ResourceFolderModel> GetFolderAsync(string uri) => Task.FromResult(new ResourceFolderModel { Uri = uri });
        public Task<ResourceFolderModel> CreateFolderAsync(CreateFolderModel model) =>
            throw new NotSupportedException("Reports are Definitions.");
        public Task<ResourceFolderModel> RenameFolderAsync(RenameFolderModel model) =>
            throw new NotSupportedException("Reports are Definitions.");
        public Task DeleteFolderAsync(string uri) => Task.CompletedTask;
        public Task<ResourceFileModel> GetModelAsync(string uri) => Task.FromResult(new ResourceFileModel { Uri = uri });
        public async Task<ResourceFileModel> SaveAsync(SaveResourceModel model, byte[] resource)
        {
            var (applicationId, key) = ParseUri(model.Name);
            var applications = services.GetRequiredService<IApplications>();
            var actorId = DesignTimeAuthorization.ActorId(http.HttpContext!.User)
                ?? throw new UnauthorizedAccessException();
            var layout = System.Text.Encoding.UTF8.GetString(resource);
            if (!layout.TrimStart().StartsWith("<", StringComparison.Ordinal))
                throw new ArgumentException("A Report layout must be .trdx XML.");
            if (ReportLayoutValidator.Validate(layout) is { } unsafeLayout)
                throw new ArgumentException($"The Report layout is unsafe: {unsafeLayout}");
            var existing = await applications.GetDraftAsync(applicationId, new DefinitionKey(DefinitionKind.Report, key));
            var content = existing?.Content ?? (await applications.GetActiveDefinitionAsync(applicationId,
                DefinitionKind.Report, key))?.Content;
            var parsed = content is null ? null : ReportDefinitionParser.Parse(content);
            var updated = JsonSerializer.Serialize(new
            {
                title = parsed?.Title ?? key,
                view = parsed?.View ?? "",
                parameters = parsed?.Parameters ?? [],
                layout,
            });
            var saved = await applications.SaveDraftAsync(applicationId, actorId, DefinitionKind.Report, key, updated,
                existing?.Revision ?? 0);
            return new ResourceFileModel { FileName = key, Uri = key, ModifiedOn = saved.UpdatedAt.UtcDateTime };
        }
        public Task<ResourceFileModel> RenameAsync(RenameResourceModel model) =>
            throw new NotSupportedException("Rename Report Definitions from Studio.");
        public Task DeleteAsync(string uri) =>
            throw new NotSupportedException("Delete Report Definitions from Studio.");

        private (Guid ApplicationId, string Key) ParseUri(string uri)
        {
            var parts = uri.Trim('/').Split('/');
            if (Guid.TryParse(parts[0], out var applicationId))
                return (applicationId, parts.Length > 1 ? parts[1] : parts[0]);
            var application = http.HttpContext is { } context ? ApplicationHost.ApplicationOf(context)
                : throw new UnauthorizedAccessException();
            return (application?.Id ?? throw new UnauthorizedAccessException(), uri);
        }
    }
#endif
}

#if TELERIK
file sealed class RemoveDesignerAnonymousConvention : IApplicationModelConvention
{
    public void Apply(ApplicationModel application)
    {
        foreach (var controller in application.Controllers.Where(c =>
                     c.ControllerType.IsSubclassOf(typeof(ReportDesignerControllerBase))))
            foreach (var action in controller.Actions)
            {
                foreach (var filter in action.Filters.Where(f => f is IAllowAnonymous).ToArray())
                    action.Filters.Remove(filter);
                foreach (var selector in action.Selectors)
                    for (var i = selector.EndpointMetadata.Count - 1; i >= 0; i--)
                        if (selector.EndpointMetadata[i] is IAllowAnonymous)
                            selector.EndpointMetadata.RemoveAt(i);
            }
    }
}

[Route("reports/{key}/telerik/designer")]
[Authorize(StudioHostFactory.DesignRolesPolicy)]
public sealed class StudioReportDesignerController(
    ReportDesignerServiceConfiguration designerConfiguration,
    ReportServiceConfiguration reportConfiguration)
    : ReportDesignerControllerBase(designerConfiguration, reportConfiguration);
#endif
