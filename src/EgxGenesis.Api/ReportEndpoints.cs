using System.Text.Json;
using EgxGenesis.Modules.Applications;
using EgxGenesis.Reporting;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
#if TELERIK
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApplicationModels;
using Telerik.Reporting.Cache.File;
using Telerik.Reporting.Services;
using Telerik.Reporting.Services.AspNetCore;
#endif

namespace EgxGenesis.Api;

public static class ReportEndpoints
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static IEndpointRouteBuilder MapReportEndpoints(this IEndpointRouteBuilder app)
    {
        var sessionRequired = new AuthorizationPolicyBuilder(CookieAuthenticationDefaults.AuthenticationScheme)
            .RequireAuthenticatedUser().Build();

        app.MapGet("/api/runtime/reports/{key}", async (string key, string? lang, HttpContext context,
            IApplications applications, IReports reports, CancellationToken cancellationToken) =>
        {
            var application = await FindApplicationAsync(context, applications, cancellationToken);
            if (application is null) return Results.NotFound(new { error = "unknown_application" });
            if (ActorAuthorization.ActorId(context) is not { } actorId) return Results.Forbid();
            var groups = context.User.FindAll("groups").Select(claim => claim.Value).ToArray();
            var metadata = await reports.FindAsync(application.Id, actorId, groups, key, cancellationToken);
            if (metadata is null) return Results.NotFound(new { error = "report_not_found" });
            var language = lang == "ar" ? "ar" : "en";
            return Results.Ok(new
            {
                key = metadata.Key,
                title = metadata.Title,
                parameters = metadata.Parameters.Select(p => new { name = p.Name, type = p.Type, required = p.Required }),
                viewer = new
                {
                    serviceUrl = $"/api/runtime/reports/{Uri.EscapeDataString(key)}/telerik",
                    language,
                },
            });
        }).RequireAuthorization(sessionRequired);

        app.MapPost("/api/runtime/reports/{key}/run", async (string key, HttpContext context,
            IApplications applications, IReports reports, CancellationToken cancellationToken) =>
        {
            var application = await FindApplicationAsync(context, applications, cancellationToken);
            if (application is null) return Results.NotFound(new { error = "unknown_application" });
            if (ActorAuthorization.ActorId(context) is not { } actorId) return Results.Forbid();
            var body = await JsonSerializer.DeserializeAsync<RunReportRequest>(context.Request.Body, JsonOptions,
                cancellationToken);
            if (body?.Format is not ("pdf" or "xlsx" or "viewer"))
                return Results.BadRequest(new { error = "report_format_invalid" });
            var groups = context.User.FindAll("groups").Select(claim => claim.Value).ToArray();
            var result = await reports.RunAsync(application.Id, actorId, groups, key,
                body.Parameters ?? new Dictionary<string, string?>(),
                Enum.Parse<ReportFormat>(body.Format, ignoreCase: true), cancellationToken);
            return result.Outcome switch
            {
                ReportRunOutcome.Ok when body.Format == "pdf" => Results.File(result.Content!, "application/pdf",
                    $"{key}.pdf"),
                ReportRunOutcome.Ok when body.Format == "xlsx" => Results.File(result.Content!,
                    "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", $"{key}.xlsx"),
                ReportRunOutcome.Ok => Results.Ok(new
                {
                    runId = Guid.NewGuid(),
                    serviceUrl = $"/api/runtime/reports/{Uri.EscapeDataString(key)}/telerik",
                    language = body.Lang == "ar" ? "ar" : "en",
                }),
                ReportRunOutcome.NotFound => Results.NotFound(new { error = "report_not_found" }),
                ReportRunOutcome.InvalidParameter => Results.BadRequest(
                    new { error = "report_parameter_invalid", field = result.Field }),
                ReportRunOutcome.InvalidSource when result.Error == "telerik_mirror_unavailable" =>
                    Results.Json(new { error = result.Error }, statusCode: StatusCodes.Status503ServiceUnavailable),
                _ => Results.BadRequest(new { error = result.Error }),
            };
        }).RequireAuthorization(sessionRequired);

        return app;
    }

    private static Task<ApplicationInfo?> FindApplicationAsync(HttpContext context,
        IApplications applications, CancellationToken cancellationToken) =>
        ApplicationHost.SlugOf(context) is { } slug
            ? applications.FindBySlugAsync(slug, cancellationToken)
            : Task.FromResult<ApplicationInfo?>(null);

    private sealed record RunReportRequest(string? Lang, string? Format, Dictionary<string, string?>? Parameters);

#if TELERIK
    public static void AddTelerikControllers(IServiceCollection services) =>
        services.AddControllers(options => options.Conventions.Add(new RemoveTelerikAnonymousConvention()))
            .AddApplicationPart(typeof(RuntimeReportTelerikController).Assembly);
#endif
}

#if TELERIK
file sealed class RemoveTelerikAnonymousConvention : IApplicationModelConvention
{
    public void Apply(ApplicationModel application)
    {
        foreach (var controller in application.Controllers.Where(c =>
                     c.ControllerType.IsSubclassOf(typeof(ReportsControllerBase))))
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

[Route("api/runtime/reports/{key}/telerik")]
[Authorize]
public sealed class RuntimeReportTelerikController(IServiceProvider services, IHttpContextAccessor http)
    : ReportsControllerBase(new ReportServiceConfiguration
    {
        HostAppId = "EgxGenesis",
        Storage = new FileStorage(Path.Combine(Path.GetTempPath(), "egx-telerik-reports")),
        ReportSourceResolver = new SessionReportResolver(services, http),
    });

file sealed class SessionReportResolver(IServiceProvider services, IHttpContextAccessor http)
    : IReportSourceResolver
{
    public Telerik.Reporting.ReportSource Resolve(string reportId, OperationOrigin operationOrigin,
        IDictionary<string, object> parameters)
    {
        var context = http.HttpContext
            ?? throw new UnauthorizedAccessException("A session is required.");
        if (context.Request.RouteValues["key"] is not string key
            || ActorAuthorization.ActorId(context) is not { } actorId
            || ApplicationHost.SlugOf(context) is not { } slug)
            throw new UnauthorizedAccessException("A session is required.");
        var applications = services.GetRequiredService<IApplications>();
        var application = applications.FindBySlugAsync(slug, context.RequestAborted).GetAwaiter().GetResult()
            ?? throw new UnauthorizedAccessException("Unknown Application.");
        var groups = context.User.FindAll("groups").Select(claim => claim.Value).ToArray();
        var reports = services.GetRequiredService<TelerikReportingAdapter>();
        return reports.ResolveReportSourceAsync(application.Id, actorId, groups, key, parameters,
                context.RequestAborted)
            .GetAwaiter().GetResult();
    }
}
#endif
