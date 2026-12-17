using EgxGenesis.Modules.Access;
using EgxGenesis.Modules.Applications;
using EgxGenesis.Modules.Integrations;
using EgxGenesis.Modules.Workflows;
using EgxGenesis.Persistence;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Npgsql;

namespace EgxGenesis.Api;

/// <summary>
/// Incidents (#95, ADR-0040): the Admin or an Application Role holding
/// <c>handle incident</c> lists them oldest first and applies Retry, Cancel or Resolve with
/// a reason. Every action writes the Incident, its action log and <c>incident.*</c> audit
/// in one transaction; the chosen role bypasses the platform Admin group, so these routes
/// carry the cookie session policy rather than <see cref="AdminEndpoints.PlatformAdminPolicy"/>.
/// </summary>
public static class IncidentEndpoints
{
    public sealed record IncidentActionRequest(string? Action, string? Reason);

    public static IEndpointRouteBuilder MapIncidentEndpoints(this IEndpointRouteBuilder app)
    {
        var sessionRequired = new AuthorizationPolicyBuilder(CookieAuthenticationDefaults.AuthenticationScheme)
            .RequireAuthenticatedUser().Build();

        app.MapGet("/api/admin/applications/{slug}/incidents", async (string slug, int? take,
            Guid? after, HttpContext context, IApplications applications, IAccess access,
            IIncidents incidents) =>
        {
            if (ActorAuthorization.ActorId(context) is not { } actorId) return Results.Forbid();
            var application = await applications.FindBySlugAsync(slug, context.RequestAborted);
            if (application is null) return Results.NotFound(new { error = "unknown_application" });
            if (!await MayHandleAsync(context, access, application.Id, actorId))
                return Forbidden();
            var pageSize = take ?? 50;
            if (pageSize is < 1 or > 100)
                return Results.BadRequest(new { error = "invalid_query" });
            var rows = await incidents.ListAsync(application.Id, pageSize, after, context.RequestAborted);
            return Results.Ok(new
            {
                items = rows.Select(Item),
                nextAfter = rows.Count == pageSize ? rows[^1].Id : (Guid?)null,
            });
        }).RequireAuthorization(sessionRequired);

        app.MapPost("/api/admin/applications/{slug}/incidents/{incidentId:guid}/actions",
            async (string slug, Guid incidentId, IncidentActionRequest? body, HttpContext context,
                IApplications applications, IAccess access, IIncidents incidents, IWorkflows workflows) =>
            {
                if (ActorAuthorization.ActorId(context) is not { } actorId) return Results.Forbid();
                var application = await applications.FindBySlugAsync(slug, context.RequestAborted);
                if (application is null) return Results.NotFound(new { error = "unknown_application" });
                if (!await MayHandleAsync(context, access, application.Id, actorId))
                    return Forbidden();

                var action = body?.Action?.Trim().ToLowerInvariant() switch
                {
                    "retry" => IncidentAction.Retry,
                    "cancel" => IncidentAction.Cancel,
                    "resolve" => IncidentAction.Resolve,
                    _ => (IncidentAction?)null,
                };
                if (action is null) return Results.BadRequest(new { error = "invalid_action" });
                var reason = (body?.Reason ?? "").Trim();
                if (reason.Length is < 1 or > 2000)
                    return Results.BadRequest(new { error = "reason_required" });

                Incident incident;
                string? instanceId = null;
                await using (var scope = await applications.BeginAsync(application.Id, context.RequestAborted))
                {
                    try
                    {
                        incident = await incidents.ActAsync(application.Id, incidentId, action.Value, reason,
                            actorId, context.RequestAborted);
                        if (action == IncidentAction.Cancel)
                            instanceId = await ResolveInstanceIdAsync(scope, application.Id, incident,
                                context.RequestAborted);
                        else
                            await RequeueAsync(scope, application.Id, incident, action.Value,
                                context.RequestAborted);
                    }
                    catch (IncidentReasonRequiredException)
                    {
                        return Results.BadRequest(new { error = "reason_required" });
                    }
                    catch (IncidentNotFoundException)
                    {
                        return Results.NotFound(new { error = "incident_not_found" });
                    }
                    catch (IncidentClosedException)
                    {
                        return Results.Json(new { error = "incident_closed" },
                            statusCode: StatusCodes.Status409Conflict);
                    }
                    await scope.Transaction.CommitAsync(context.RequestAborted);
                }

                // #74's cancel path writes workflow.instance.cancelled itself; #95 writes only
                // incident.cancel. Running instances finish on archived Applications (ADR-0055).
                if (action == IncidentAction.Cancel && !string.IsNullOrWhiteSpace(instanceId))
                    await workflows.CancelInstancesAsync(application.Id, actorId, [instanceId], reason,
                        context.RequestAborted);

                return Results.Ok(new
                {
                    incidentId = incident.Id,
                    state = incident.State,
                    closedAt = incident.ClosedAt,
                });
            }).RequireAuthorization(sessionRequired);

        return app;
    }

    private static async Task<bool> MayHandleAsync(HttpContext context, IAccess access, Guid applicationId,
        Guid actorId)
    {
        if (DesignTimeAuthorization.IsAdmin(context.User)) return true;
        var groups = context.User.FindAll("groups").Select(claim => claim.Value).ToArray();
        return await access.CanAsync(applicationId, actorId, groups, "handle", "incident",
            context.RequestAborted);
    }

    private static IResult Forbidden() =>
        Results.Json(new { error = "forbidden" }, statusCode: StatusCodes.Status403Forbidden);

    private static object Item(Incident incident) => new
    {
        id = incident.Id,
        kind = incident.Kind,
        state = incident.State,
        attempt = incident.Attempt,
        workflowInstanceId = incident.WorkflowInstanceId,
        dataOperationKey = incident.DataOperationKey,
        openedAt = incident.OpenedAt,
        closedAt = incident.ClosedAt,
        detail = incident.Detail.RootElement.Clone(),
    };

    // Retry of resume_failed/start_failed resets the source row so the existing worker
    // re-queues it; Resolve of resume_failed does the same with the outbox row's original
    // outcome untouched. data_operation resumes are requested by ActAsync itself.
    private static async Task RequeueAsync(ApplicationTransaction scope, Guid applicationId,
        Incident incident, IncidentAction action, CancellationToken cancellationToken)
    {
        if (incident.Kind == "resume_failed" && action is IncidentAction.Retry or IncidentAction.Resolve)
        {
            var taskId = SourceSegment(incident.SourceKey, "resume", 0);
            if (!Guid.TryParse(taskId, out var humanTaskId)) return;
            scope.SetRole("egx_workflows");
            await using var cmd = new NpgsqlCommand(
                """
                UPDATE workflows.resume_outbox
                SET state = 'Pending', failed_attempts = 0, claimed_at = NULL
                WHERE application_id = $1 AND human_task_id = $2
                """, scope.Connection, scope.Transaction);
            cmd.Parameters.AddWithValue(applicationId);
            cmd.Parameters.AddWithValue(humanTaskId);
            await cmd.ExecuteNonQueryAsync(cancellationToken);
            return;
        }
        if (incident.Kind == "start_failed" && action == IncidentAction.Retry)
        {
            var startId = SourceSegment(incident.SourceKey, "start", 0);
            if (!Guid.TryParse(startId, out var start)) return;
            scope.SetRole("egx_workflows");
            await using var cmd = new NpgsqlCommand(
                """
                UPDATE workflows.workflow_starts
                SET state = 'Reserved', claimed_at = NULL
                WHERE application_id = $1 AND start_id = $2
                """, scope.Connection, scope.Transaction);
            cmd.Parameters.AddWithValue(applicationId);
            cmd.Parameters.AddWithValue(start);
            await cmd.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    private static async Task<string?> ResolveInstanceIdAsync(ApplicationTransaction scope, Guid applicationId,
        Incident incident, CancellationToken cancellationToken)
    {
        switch (incident.Kind)
        {
            case "data_operation":
            case "activity_faulted":
                return SourceSegment(incident.SourceKey, incident.Kind, 0)
                    ?? incident.WorkflowInstanceId?.ToString();
            case "resume_failed":
            {
                var taskId = SourceSegment(incident.SourceKey, "resume", 0);
                if (!Guid.TryParse(taskId, out var humanTaskId))
                    return incident.WorkflowInstanceId?.ToString();
                scope.SetRole("egx_workflows");
                await using var cmd = new NpgsqlCommand(
                    """
                    SELECT workflow_instance_id FROM workflows.human_tasks
                    WHERE application_id = $1 AND id = $2
                    """, scope.Connection, scope.Transaction);
                cmd.Parameters.AddWithValue(applicationId);
                cmd.Parameters.AddWithValue(humanTaskId);
                return await cmd.ExecuteScalarAsync(cancellationToken) as string
                    ?? incident.WorkflowInstanceId?.ToString();
            }
            case "start_failed":
            {
                var startId = SourceSegment(incident.SourceKey, "start", 0);
                if (!Guid.TryParse(startId, out var start)) return null;
                scope.SetRole("egx_workflows");
                await using var cmd = new NpgsqlCommand(
                    """
                    SELECT instance_id FROM workflows.workflow_starts
                    WHERE application_id = $1 AND start_id = $2 AND instance_id IS NOT NULL
                    LIMIT 1
                    """, scope.Connection, scope.Transaction);
                cmd.Parameters.AddWithValue(applicationId);
                cmd.Parameters.AddWithValue(start);
                return await cmd.ExecuteScalarAsync(cancellationToken) as string;
            }
            default:
                return incident.WorkflowInstanceId?.ToString();
        }
    }

    private static string? SourceSegment(string? sourceKey, string kind, int index)
    {
        if (sourceKey is null) return null;
        var prefix = kind + ":";
        if (!sourceKey.StartsWith(prefix, StringComparison.Ordinal)) return null;
        var parts = sourceKey[prefix.Length..].Split(':', 3);
        return index < parts.Length && parts[index].Length > 0 ? parts[index] : null;
    }
}
