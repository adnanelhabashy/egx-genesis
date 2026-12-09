using System.Security.Cryptography;
using System.Text;
using EgxGenesis.Modules.Workflows;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace EgxGenesis.StudioHost;

internal static class WorkflowReleaseEndpoints
{
    internal sealed record PublishRequest(Guid ApplicationId);

    internal static void MapWorkflowReleaseEndpoints(this WebApplication app, string internalToken) =>
        app.MapPost("/internal/workflows/publish", async (PublishRequest body, HttpContext context,
            IWorkflowReleasePublisher workflows) =>
        {
            var expected = internalToken;
            if (string.IsNullOrEmpty(expected) || !CryptographicOperations.FixedTimeEquals(
                    Encoding.UTF8.GetBytes(context.Request.Headers["X-Internal-Token"].ToString()),
                    Encoding.UTF8.GetBytes(expected)))
                return Results.Unauthorized();

            return Results.Ok(await workflows.PublishAsync(body.ApplicationId, context.RequestAborted));
        });
}
