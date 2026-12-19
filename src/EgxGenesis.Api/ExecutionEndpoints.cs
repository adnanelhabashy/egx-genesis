using EgxGenesis.Modules.Access;
using EgxGenesis.Modules.Applications;
using EgxGenesis.Modules.Endpoints;
using Microsoft.AspNetCore.Authorization;

namespace EgxGenesis.Api;

/// <summary>
/// Asynchronous Endpoint status (ADR-0008, issue #91): the caller reads its own Execution,
/// or a platform Admin reads any Execution of the Application resolved from the request
/// subdomain. A foreign caller is told the Execution does not exist (404). Every read is
/// audited as execution.read.
/// </summary>
public static class ExecutionEndpoints
{
    public static IEndpointRouteBuilder MapExecutionEndpoints(this IEndpointRouteBuilder app)
    {
        var policy = new AuthorizationPolicyBuilder(EndpointRouting.RuntimeDocsScheme)
            .RequireAuthenticatedUser().Build();
        app.MapGet("/api/runtime/executions/{id}", async (string id, HttpContext context,
            IExecutions executions) =>
        {
            if (ApplicationHost.ApplicationOf(context) is not { } application
                || !Guid.TryParse(id, out var executionId))
                return NotFound();
            string callerKind;
            string callerId;
            if (ServiceIdentityAuthentication.IdentityOf(context.User) is { } service)
            {
                callerKind = "service";
                callerId = service.Id.ToString();
            }
            else if (DesignTimeAuthorization.ActorId(context.User) is { } actor)
            {
                callerKind = "user";
                callerId = actor.ToString();
            }
            else
            {
                return NotFound();
            }
            // The Admin branch uses the cookie session; a Personal API Token carries no groups
            // claim, so a bearer identity never becomes a platform Admin here.
            var canAdminister = callerKind == "user"
                && context.User.FindFirst("token_id") is null
                && DesignTimeAuthorization.IsAdmin(context.User);
            var status = await executions.GetAsync(application.Id, callerKind, callerId, executionId,
                canAdminister, context.RequestAborted);
            if (status is null)
                return NotFound();
            return Results.Ok(new
            {
                id = status.Id,
                state = status.State,
                result = status.ResultStatus is { } resultStatus
                    ? new { status = resultStatus, body = status.ResultBody }
                    : null,
                error = status.Error,
            });
        }).RequireAuthorization(policy);
        return app;
    }

    private static IResult NotFound() => Results.Json(new
    {
        type = "about:blank",
        title = "Execution not found",
        status = StatusCodes.Status404NotFound,
        code = "execution_not_found",
    }, statusCode: StatusCodes.Status404NotFound, contentType: "application/problem+json");
}
