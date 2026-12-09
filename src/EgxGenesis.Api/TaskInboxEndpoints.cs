using EgxGenesis.Api.Auth;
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
            return Results.Ok(await workflows.Inbox(actorId, context.RequestAborted));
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
                    request.Revision, request.Outcome, context.RequestAborted);
            }
            catch (ArgumentException error)
            {
                return Results.BadRequest(new { error = "invalid_completion", message = error.Message });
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
}

public sealed record CompleteHumanTaskRequest(Guid ApplicationId, int Revision, string Outcome);
