using System.Text.Json;
using EgxGenesis.Api.Auth;
using EgxGenesis.Modules.Applications;
using EgxGenesis.Modules.Workflows;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;

namespace EgxGenesis.Api;

/// <summary>Entry Points (#178): the Runtime lists the Entry Points of the active Release the
/// caller may start, and starts one from its Form. The API only reserves the start and returns
/// 202; the worker claims the row and starts the Workflow at the Release's pinned Version.</summary>
public static class EntryPointEndpoints
{
    public static IEndpointRouteBuilder MapEntryPointEndpoints(this IEndpointRouteBuilder app)
    {
        var sessionRequired = new AuthorizationPolicyBuilder(CookieAuthenticationDefaults.AuthenticationScheme)
            .RequireAuthenticatedUser().Build();

        // Only the Entry Points whose Workflow.{workflowKey} start permission the caller holds.
        app.MapGet("/api/runtime/entry-points", async (HttpContext context, IEntryPointStarts starts) =>
        {
            if (ActorAuthorization.ActorId(context) is not { } actorId)
                return Results.Forbid();
            var application = ApplicationHost.ApplicationOf(context);
            if (application is null)
                return Results.NotFound(new { error = "not_an_application_host" });
            var items = await starts.ListAsync(application.Id, actorId, Groups(context),
                context.RequestAborted);
            return Results.Ok(new { items });
        }).RequireAuthorization(sessionRequired);

        app.MapPost("/api/runtime/entry-points/{key}/start", async (string key,
            StartEntryPointRequest request, HttpContext context, IEntryPointStarts starts) =>
        {
            if (ActorAuthorization.ActorId(context) is not { } actorId)
                return Results.Forbid();
            var application = ApplicationHost.ApplicationOf(context);
            if (application is null)
                return Results.NotFound(new { error = "not_an_application_host" });
            if (request.StartId == Guid.Empty)
                return Results.BadRequest(new { error = "invalid_data", errors = new Dictionary<string, string> { ["startId"] = "Required." } });

            try
            {
                var outcome = await starts.ReserveAsync(application.Id, actorId, Groups(context), key,
                    request.StartId, request.Data ?? default, context.RequestAborted);
                return Results.Json(new { startId = outcome.StartId, recordId = outcome.RecordId },
                    statusCode: StatusCodes.Status202Accepted);
            }
            catch (PluginDisabledException disabled)
            {
                return Results.Json(new { error = "plugin_disabled", plugin = disabled.PluginId },
                    statusCode: StatusCodes.Status409Conflict);
            }
            catch (EntryPointStartRefusedException refused)
            {
                return refused.Reason switch
                {
                    StartRefusal.NotFound => Results.NotFound(new { error = "entry_point_not_found" }),
                    StartRefusal.Denied => Results.Json(new { error = "forbidden" },
                        statusCode: StatusCodes.Status403Forbidden),
                    _ => Results.BadRequest(new
                    {
                        error = "invalid_data",
                        // The Form's own field names, so the browser can point at the field.
                        errors = refused.Errors
                            .GroupBy(error => error.Field)
                            .ToDictionary(group => group.Key, group => group.First().Message),
                    }),
                };
            }
        }).RequireAuthorization(sessionRequired);

        return app;
    }

    private static string[] Groups(HttpContext context) =>
        context.User.FindAll("groups").Select(claim => claim.Value).ToArray();
}

public sealed record StartEntryPointRequest(Guid StartId, JsonElement? Data = null);
