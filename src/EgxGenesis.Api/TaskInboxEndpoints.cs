using EgxGenesis.Api.Auth;
using EgxGenesis.Modules.Access;
using EgxGenesis.Modules.Workflows;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;

namespace EgxGenesis.Api;

public static class TaskInboxEndpoints
{
    public static IEndpointRouteBuilder MapTaskInboxEndpoints(this IEndpointRouteBuilder app)
    {
        var sessionRequired = new AuthorizationPolicyBuilder(CookieAuthenticationDefaults.AuthenticationScheme)
            .RequireAuthenticatedUser().Build();

        app.MapGet("/api/tasks", async (HttpContext context, IWorkflows workflows) =>
        {
            if (ActorAuthorization.ActorId(context) is not { } actorId)
                return Results.Forbid();
            return Results.Ok(await workflows.Inbox(actorId, Groups(context), context.RequestAborted));
        }).RequireAuthorization(sessionRequired);

        // One role holder wins the claim; the module does the authorization and the state
        // change in the same UPDATE (issue #67).
        app.MapPost("/api/tasks/{id:guid}/claim", async (Guid id, TaskRevisionRequest request,
            HttpContext context, IWorkflows workflows) =>
        {
            if (ActorAuthorization.ActorId(context) is not { } actorId)
                return Results.Forbid();

            var result = await workflows.ClaimTask(request.ApplicationId, id, actorId,
                Groups(context), request.Revision, context.RequestAborted);
            if (result.Status == TaskActionStatus.Excluded)
            {
                await BffEndpoints.RecordAuditAsync(context, context.User, "human_task.claim_refused",
                    RefusalDetails(id, request.ApplicationId));
                return DistinctActorRefusal();
            }
            if (result.Status != TaskActionStatus.Applied)
                return ActionFailure(result);

            await BffEndpoints.RecordAuditAsync(context, context.User, "human_task.claimed",
                Details(id, request.ApplicationId, result.Revision));
            return Results.Ok(new { id, revision = result.Revision, state = "Claimed" });
        }).RequireAuthorization(sessionRequired);

        app.MapPost("/api/tasks/{id:guid}/release", async (Guid id, TaskRevisionRequest request,
            HttpContext context, IWorkflows workflows) =>
        {
            if (ActorAuthorization.ActorId(context) is not { } actorId)
                return Results.Forbid();

            var result = await workflows.ReleaseTask(request.ApplicationId, id, actorId,
                request.Revision, context.RequestAborted);
            if (result.Status != TaskActionStatus.Applied)
                return ActionFailure(result);

            await BffEndpoints.RecordAuditAsync(context, context.User, "human_task.released",
                Details(id, request.ApplicationId, result.Revision));
            return Results.Ok(new { id, revision = result.Revision, state = "Queued" });
        }).RequireAuthorization(sessionRequired);

        // Reassignment is explicit (ADR-0016), so it needs the platform Admin or the
        // Application's 'reassign' permission on HumanTask; every change is audited.
        app.MapPost("/api/tasks/{id:guid}/reassign", async (Guid id, ReassignHumanTaskRequest request,
            HttpContext context, IWorkflows workflows, IAccess access) =>
        {
            if (ActorAuthorization.ActorId(context) is not { } actorId)
                return Results.Forbid();

            var groups = Groups(context);
            var admin = context.User.Claims.Any(claim =>
                claim.Type == "groups" && claim.Value == AdminEndpoints.PlatformAdminGroup);
            if (!admin && !await access.CanAsync(request.ApplicationId, actorId, groups, "reassign", "HumanTask",
                    context.RequestAborted))
                return Results.Forbid();

            var role = string.IsNullOrWhiteSpace(request.AssignmentRole) ? null : request.AssignmentRole;
            if ((request.AssigneeId is null) == (role is null))
                return Results.BadRequest(new
                {
                    error = "invalid_assignment",
                    message = "Exactly one Assignment target (user or Application Role) is required.",
                });
            var rule = string.IsNullOrWhiteSpace(request.AssignmentRule) ? (role is null ? "user" : "role")
                : request.AssignmentRule;

            HumanTaskActionResult result;
            try
            {
                result = await workflows.ReassignTask(request.ApplicationId, id, actorId, request.AssigneeId,
                    role, rule, request.Revision, context.RequestAborted);
            }
            catch (ArgumentException error)
            {
                return Results.BadRequest(new { error = "invalid_assignment", message = error.Message });
            }

            if (result.Status != TaskActionStatus.Applied)
                return ActionFailure(result);

            await BffEndpoints.RecordAuditAsync(context, context.User, "human_task.reassigned",
                new Dictionary<string, string?>
                {
                    ["applicationId"] = request.ApplicationId.ToString(),
                    ["humanTaskId"] = id.ToString(),
                    ["revision"] = result.Revision.ToString(),
                    ["assigneeId"] = request.AssigneeId?.ToString(),
                    ["assignmentRole"] = role,
                    ["assignmentRule"] = rule,
                });
            return Results.Ok(new
            {
                id,
                revision = result.Revision,
                state = role is null ? "Pending" : "Queued",
                assignmentRule = rule,
            });
        }).RequireAuthorization(sessionRequired);

        app.MapPost("/api/tasks/{id:guid}/complete", async (Guid id, CompleteHumanTaskRequest request,
            HttpContext context, IWorkflows workflows) =>
        {
            if (ActorAuthorization.ActorId(context) is not { } actorId)
                return Results.Forbid();

            HumanTaskCompletion completion;
            try
            {
                completion = await workflows.CompleteTask(request.ApplicationId, id, actorId,
                    Groups(context), request.Revision, request.Outcome, context.RequestAborted);
            }
            catch (ArgumentException error)
            {
                return Results.BadRequest(new { error = "invalid_completion", message = error.Message });
            }

            if (completion.Status == TaskCompletionStatus.Excluded)
            {
                await BffEndpoints.RecordAuditAsync(context, context.User, "human_task.completion_refused",
                    RefusalDetails(id, request.ApplicationId));
                return DistinctActorRefusal();
            }
            if (completion.Status != TaskCompletionStatus.Completed)
                return completion.Status switch
                {
                    TaskCompletionStatus.NotFound => Results.NotFound(new { error = "task_not_found" }),
                    TaskCompletionStatus.Denied => Results.Forbid(),
                    _ => Results.Conflict(new { error = "stale_revision", revision = completion.Revision }),
                };

            await BffEndpoints.RecordAuditAsync(context, context.User, "human_task.completed",
                new Dictionary<string, string?>
                {
                    ["applicationId"] = request.ApplicationId.ToString(),
                    ["humanTaskId"] = id.ToString(),
                    ["revision"] = completion.Revision.ToString(),
                    ["outcome"] = completion.Outcome,
                });
            return Results.Ok(new
            {
                id,
                revision = completion.Revision,
                outcome = completion.Outcome,
                state = "Completed",
                processing = true,
            });
        }).RequireAuthorization(sessionRequired);

        return app;
    }

    private static IResult ActionFailure(HumanTaskActionResult result) =>
        result.Status switch
        {
            TaskActionStatus.NotFound => Results.NotFound(new { error = "task_not_found" }),
            TaskActionStatus.StaleRevision => Results.Conflict(new { error = "stale_revision", revision = result.Revision }),
            TaskActionStatus.Invalid => Results.BadRequest(new { error = "invalid_assignment" }),
            TaskActionStatus.Excluded => DistinctActorRefusal(),
            _ => Results.Forbid(),
        };

    private static IResult DistinctActorRefusal() =>
        Results.Json(new
        {
            error = "distinct_actor",
            message = "The Distinct-Actor Rule excludes this person from the task.",
        }, statusCode: StatusCodes.Status403Forbidden);

    private static IReadOnlyDictionary<string, string?> RefusalDetails(Guid id, Guid applicationId) =>
        new Dictionary<string, string?>
        {
            ["applicationId"] = applicationId.ToString(),
            ["humanTaskId"] = id.ToString(),
            ["reason"] = "distinct_actor",
        };

    private static IReadOnlyDictionary<string, string?> Details(Guid id, Guid applicationId, int revision) =>
        new Dictionary<string, string?>
        {
            ["applicationId"] = applicationId.ToString(),
            ["humanTaskId"] = id.ToString(),
            ["revision"] = revision.ToString(),
        };

    private static string[] Groups(HttpContext context) =>
        context.User.FindAll("groups").Select(claim => claim.Value).ToArray();
}

public sealed record TaskRevisionRequest(Guid ApplicationId, int Revision);
public sealed record CompleteHumanTaskRequest(Guid ApplicationId, int Revision, string Outcome);
public sealed record ReassignHumanTaskRequest(Guid ApplicationId, int Revision, Guid? AssigneeId,
    string? AssignmentRole, string? AssignmentRule = null);
