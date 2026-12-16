using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using EgxGenesis.Modules.Access;
using EgxGenesis.Modules.Applications;
using EgxGenesis.Modules.Endpoints;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Options;

namespace EgxGenesis.Api;

public static class EndpointRouting
{
    public const string RuntimeBearerScheme = "RuntimeBearer";
    public const string RuntimeBearerFallbackScheme = "RuntimeBearerFallback";
    public const string PersonalTokenScheme = "PersonalToken";

    public static IServiceCollection AddRuntimeBearer(this IServiceCollection services)
    {
        services.AddAuthentication()
            .AddScheme<AuthenticationSchemeOptions, RejectBearerHandler>(RuntimeBearerFallbackScheme, _ => { })
            .AddPolicyScheme(RuntimeBearerScheme, "Runtime Endpoint bearer", options =>
            {
                options.ForwardDefaultSelector = context =>
                {
                    var authorization = context.Request.Headers.Authorization.ToString();
                    if (!authorization.StartsWith("Bearer ", StringComparison.Ordinal))
                        return RuntimeBearerFallbackScheme;
                    var provider = context.RequestServices
                        .GetRequiredService<IAuthenticationSchemeProvider>();
                    var token = authorization["Bearer ".Length..].Trim();
                    // #89: a Service Identity token is a JWT; #244's Personal API Token is opaque.
                    if (token.Count(character => character == '.') == 2
                        && provider.GetSchemeAsync(ServiceIdentityAuthentication.Scheme)
                            .GetAwaiter().GetResult() is not null)
                        return ServiceIdentityAuthentication.Scheme;
                    return provider.GetSchemeAsync(PersonalTokenScheme).GetAwaiter().GetResult() is not null
                        ? PersonalTokenScheme
                        : RuntimeBearerFallbackScheme;
                };
            });
        return services;
    }

    private sealed class RejectBearerHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync() =>
            Task.FromResult(AuthenticateResult.NoResult());
    }

    private const string DocsInitScript =
        """
        (function () {
            var el = document.getElementById('swagger-ui');
            SwaggerUIBundle({
                url: el.dataset.url,
                dom_id: '#swagger-ui',
                deepLinking: true,
                persistAuthorization: true,
                presets: [SwaggerUIBundle.presets.apis, SwaggerUIStandalonePreset],
                layout: 'StandaloneLayout'
            });
        })();
        """;

    public static IEndpointRouteBuilder MapRuntimeEndpoints(this IEndpointRouteBuilder app)
    {
        var runtimePolicy = new AuthorizationPolicyBuilder(RuntimeBearerScheme).RequireAuthenticatedUser().Build();
        app.MapGet("/api/runtime/{appSlug}/v{major:int}/openapi.json", ServeOpenApiAsync)
            .RequireAuthorization(runtimePolicy);
        app.MapGet("/api/runtime/{appSlug}/v{major:int}/docs", ServeDocsAsync)
            .RequireAuthorization(runtimePolicy);
        app.MapMethods("/api/runtime/{appSlug}/v{major:int}/{**path}",
            ["GET", "POST", "PUT", "PATCH", "DELETE", "HEAD"],
            DispatchAsync).RequireAuthorization(runtimePolicy);
        return app;
    }

    public static IApplicationBuilder UseRuntimeProblems(this IApplicationBuilder app) =>
        app.Use(async (context, next) =>
        {
            await next(context);
            if (context.Response.HasStarted || !context.Request.Path.StartsWithSegments("/api/runtime"))
                return;
            if (context.Response.StatusCode is StatusCodes.Status401Unauthorized or StatusCodes.Status403Forbidden)
            {
                var unauthorized = context.Response.StatusCode == StatusCodes.Status401Unauthorized;
                await EndpointProblems.Write(context, context.Response.StatusCode,
                    unauthorized ? "unauthorized" : "forbidden",
                    unauthorized ? "Unauthorized" : "Forbidden",
                    unauthorized ? "A valid bearer token is required." : "The caller is not permitted.")
                    .ExecuteAsync(context);
            }
        });

    public static IApplicationBuilder UseRuntimeSwaggerAssets(this IApplicationBuilder app)
    {
        app.Map("/swagger-ui/runtime-docs.js", branch => branch.Run(async context =>
        {
            context.Response.ContentType = "text/javascript; charset=utf-8";
            await context.Response.WriteAsync(DocsInitScript);
        }));
        app.UseSwaggerUI(options =>
        {
            options.RoutePrefix = "swagger-ui";
            options.SwaggerEndpoint("/api/runtime/{appSlug}/v{major}/openapi.json", "Runtime Endpoints");
        });
        return app;
    }

    private static async Task<IResult> DispatchAsync(HttpContext context, string appSlug, int major,
        IApplications applications, ActiveRouteCache routes, IEndpointDispatcher dispatcher)
    {
        if (await applications.FindBySlugAsync(appSlug, context.RequestAborted) is not { } application
            || application.ApiMajor != major)
            return EndpointProblems.Write(context, StatusCodes.Status404NotFound, "route_not_found",
                "Not found", $"No Endpoint matches {context.Request.Method} {context.Request.Path}.");
        if (await applications.GetActiveReleaseAsync(application.Id, context.RequestAborted) is not { } active)
            return EndpointProblems.Write(context, StatusCodes.Status404NotFound, "release_not_active",
                "No active Release", $"Application \"{appSlug}\" has no active Release.");
        var table = await routes.GetOrRefreshAsync(application.Id, active, context.RequestAborted);
        return await dispatcher.DispatchAsync(context, table, context.RequestAborted);
    }

    private static async Task<IResult> ServeOpenApiAsync(HttpContext context, string appSlug, int major,
        IApplications applications, ActiveRouteCache routes, IAccess access)
    {
        if (await ResolveAsync(context, appSlug, major, applications, routes, access) is not { } resolved)
            return NotFoundOrForbidden(context);
        var (application, active, table, allowed) = resolved;
        if (allowed.Count == 0)
            return EndpointProblems.Write(context, StatusCodes.Status403Forbidden, "forbidden",
                "Forbidden", "The caller holds no invoke grant on this Application's Endpoints.");
        if (await applications.GetReleaseOpenApiAsync(application.Id, active.ReleaseNo, context.RequestAborted)
            is not { } json)
            return NotFoundOrForbidden(context);

        var allowedOperations = table.Entries
            .Where(entry => allowed.Contains(entry.EndpointKey))
            .Select(OpenApiDocument.OperationIdFor)
            .ToHashSet(StringComparer.Ordinal);
        var root = JsonNode.Parse(json)!.AsObject();
        if (root["paths"] is JsonObject paths)
        {
            foreach (var path in paths.ToList())
            {
                if (path.Value is not JsonObject pathItem)
                    continue;
                foreach (var operation in pathItem.ToList())
                {
                    if (operation.Value is not JsonObject operationObject
                        || operationObject["operationId"]?.GetValue<string>() is not { } key
                        || !allowedOperations.Contains(key))
                        pathItem.Remove(operation.Key);
                }
                if (pathItem.Count == 0)
                    paths.Remove(path.Key);
            }
        }
        return Results.Content(root.ToJsonString(), "application/vnd.oai.openapi+json;version=3.1");
    }

    private static async Task<IResult> ServeDocsAsync(HttpContext context, string appSlug, int major,
        IApplications applications, ActiveRouteCache routes, IAccess access)
    {
        if (await ResolveAsync(context, appSlug, major, applications, routes, access) is not { } resolved)
            return NotFoundOrForbidden(context);
        if (resolved.Allowed.Count == 0)
            return EndpointProblems.Write(context, StatusCodes.Status403Forbidden, "forbidden",
                "Forbidden", "The caller holds no invoke grant on this Application's Endpoints.");
        var html = $$"""
            <!DOCTYPE html>
            <html lang="en">
            <head>
                <meta charset="utf-8" />
                <title>{{appSlug}} v{{major}} — Endpoints</title>
                <link rel="stylesheet" href="/swagger-ui/swagger-ui.css" />
            </head>
            <body>
                <div id="swagger-ui" data-url="/api/runtime/{{appSlug}}/v{{major}}/openapi.json"></div>
                <script src="/swagger-ui/swagger-ui-bundle.js"></script>
                <script src="/swagger-ui/swagger-ui-standalone-preset.js"></script>
                <script src="/swagger-ui/runtime-docs.js"></script>
            </body>
            </html>
            """;
        return Results.Content(html, "text/html; charset=utf-8");
    }

    private static async Task<(ApplicationInfo Application, ActiveRelease Active, RouteTable Table,
        HashSet<string> Allowed)?> ResolveAsync(HttpContext context, string appSlug, int major,
        IApplications applications, ActiveRouteCache routes, IAccess access)
    {
        if (DesignTimeAuthorization.ActorId(context.User) is not { } actorId)
            return null;
        if (await applications.FindBySlugAsync(appSlug, context.RequestAborted) is not { } application
            || application.ApiMajor != major
            || await applications.GetActiveReleaseAsync(application.Id, context.RequestAborted) is not { } active)
            return null;
        var table = await routes.GetOrRefreshAsync(application.Id, active, context.RequestAborted);
        var groups = context.User.FindAll("groups").Select(claim => claim.Value).ToArray();
        var allowed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in table.Entries)
            if (await access.CanEndpointAsync(application.Id, actorId, groups, entry.EndpointKey, context.RequestAborted))
                allowed.Add(entry.EndpointKey);
        return (application, active, table, allowed);
    }

    private static IResult NotFoundOrForbidden(HttpContext context) =>
        EndpointProblems.Write(context, StatusCodes.Status404NotFound, "route_not_found",
            "Not found", "No active Release or OpenAPI document exists for this Application version.");
}
