using System.Text.Json;
using EgxGenesis.Api.Auth;
using EgxGenesis.Export;
using EgxGenesis.Modules.Access;
using EgxGenesis.Modules.Applications;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;

namespace EgxGenesis.Api;

/// <summary>
/// Imports an Application Package (#225, ADR-0035). Deliberately not under
/// <see cref="AdminEndpoints.PlatformAdminPolicy"/>: a cookie session with the antiforgery pair
/// (CsrfMiddleware) plus the platform Admin or the Application's Reviewer. Import never
/// activates; Publish on import runs the full validation path against the target's own model.
/// </summary>
public static class PackageImportEndpoints
{
    public static IEndpointRouteBuilder MapPackageImportEndpoints(this IEndpointRouteBuilder app)
    {
        var sessionRequired = new AuthorizationPolicyBuilder(CookieAuthenticationDefaults.AuthenticationScheme)
            .RequireAuthenticatedUser().Build();

        app.MapPost("/api/admin/applications/{applicationId:guid}/packages/import",
            async (Guid applicationId, HttpContext context, IApplications applications, IAccess access,
                ApplicationPackageImport imports) =>
            {
                // Deny by default: the acting user needs Reviewer (or platform Admin) in this
                // Application, checked server-side on every call (ADR-0015).
                if (ActorAuthorization.ActorId(context) is not { } actorId)
                    return Results.Forbid();
                if (!await ActorAuthorization.MayAsync(context, access, applicationId, actorId,
                        membership => membership.Reviewer))
                    return Results.Forbid();
                if (await applications.GetAsync(applicationId, context.RequestAborted) is null)
                    return Results.NotFound(new { error = "unknown_application" });

                if (!context.Request.HasFormContentType)
                    return Results.BadRequest(new { error = "invalid_package" });
                var form = await context.Request.ReadFormAsync(context.RequestAborted);
                if (form.Files.GetFile("package") is not { } package)
                    return Results.BadRequest(new { error = "invalid_package" });

                var mapping = new Dictionary<string, string>(StringComparer.Ordinal);
                var mappingJson = form["dataSources"].ToString();
                if (!string.IsNullOrWhiteSpace(mappingJson))
                {
                    Dictionary<string, string>? parsed;
                    try
                    {
                        parsed = JsonSerializer.Deserialize<Dictionary<string, string>>(mappingJson,
                            new JsonSerializerOptions(JsonSerializerDefaults.Web));
                    }
                    catch (JsonException)
                    {
                        return Results.BadRequest(new { error = "invalid_request" });
                    }
                    if (parsed is null || parsed.Values.Any(value => value is null))
                        return Results.BadRequest(new { error = "invalid_request" });
                    mapping = parsed;
                }

                var publishText = form["publish"].ToString();
                var publish = false;
                if (!string.IsNullOrWhiteSpace(publishText) && !bool.TryParse(publishText, out publish))
                    return Results.BadRequest(new { error = "invalid_request" });

                try
                {
                    await using var stream = package.OpenReadStream();
                    var result = await imports.ImportAsync(applicationId, actorId, stream, mapping, publish,
                        context.RequestAborted);
                    var body = new
                    {
                        releaseNo = result.ReleaseNo,
                        active = result.Active,
                        packageHash = result.PackageHash,
                        workflowPins = result.WorkflowPins,
                    };
                    // 201 for a new inactive import; 200 once it is activated, and for the same
                    // package again (idempotent).
                    return result.Active || result.Idempotent
                        ? Results.Ok(body)
                        : Results.Json(body, statusCode: StatusCodes.Status201Created);
                }
                catch (InvalidPackageException)
                {
                    return Results.BadRequest(new { error = "invalid_package" });
                }
                catch (UnmappedDataSourceException)
                {
                    return Results.BadRequest(new { error = "unmapped_data_source" });
                }
                catch (DataSourceNotFoundException)
                {
                    return Results.BadRequest(new { error = "data_source_not_found" });
                }
                catch (PublisherNotConfiguredException)
                {
                    return Results.BadRequest(new { error = "publisher_not_configured" });
                }
                catch (ReleaseConflictException exception)
                {
                    return Results.Conflict(new { error = "release_conflict", releaseNo = exception.ReleaseNo });
                }
                catch (ImportedReleaseInvalidException exception)
                {
                    return Results.BadRequest(new { errors = exception.Errors });
                }
                catch (ImportedViewDdlFailedException exception)
                {
                    // #117: the Release and its role permissions have committed; a view the DDL
                    // worker did not create answers as a Publish does.
                    return Results.Json(new { error = "ddl_failed", message = exception.Message },
                        statusCode: StatusCodes.Status502BadGateway);
                }
                catch (HttpRequestException)
                {
                    return Results.Json(new { error = "workflow_import_failed" },
                        statusCode: StatusCodes.Status502BadGateway);
                }
            }).RequireAuthorization(sessionRequired);

        return app;
    }
}
