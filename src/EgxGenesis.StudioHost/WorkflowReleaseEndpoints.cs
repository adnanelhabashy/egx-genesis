using EgxGenesis.Modules.Access;
using EgxGenesis.Modules.Workflows;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace EgxGenesis.StudioHost;

internal static class WorkflowReleaseEndpoints
{
    internal sealed record PublishRequest(Guid ApplicationId);

    internal static void MapWorkflowReleaseEndpoints(this WebApplication app)
    {
        // #527: what Review shows, since Workflow Drafts live only in Elsa. Reads, never publishes.
        app.MapPost("/internal/workflows/review", async (PublishRequest body, HttpContext context,
            IWorkflowReviewReader workflows) =>
            ServiceIdentityAuthenticationExtensions.RefuseNonInternal(context)
                ?? Results.Ok(await workflows.ReadAsync(body.ApplicationId, context.RequestAborted)))
            .RequireAuthorization(ServiceIdentityAuthentication.Policy);

        app.MapPost("/internal/workflows/publish", async (PublishRequest body, HttpContext context,
            IWorkflowReleasePublisher workflows) =>
        {
            if (ServiceIdentityAuthenticationExtensions.RefuseNonInternal(context) is { } refused)
                return refused;
            try
            {
                return Results.Ok(await workflows.PublishAsync(body.ApplicationId, context.RequestAborted));
            }
            catch (WorkflowTimerTriggerException exception)
            {
                return Results.BadRequest(new { error = "workflow_timer_trigger_not_allowed", errors = new[] { exception.Message } });
            }
            catch (WorkflowStartStepException exception)
            {
                return Results.BadRequest(new
                {
                    error = "workflow_start_step_unclear",
                    workflow = exception.Workflow,
                    errors = new[] { exception.Message },
                });
            }
            catch (InvalidOperationException exception)
            {
                return Results.BadRequest(new { error = "invalid_workflow", errors = new[] { exception.Message } });
            }
        }).RequireAuthorization(ServiceIdentityAuthentication.Policy);
    }
}
