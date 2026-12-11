using System.Security.Cryptography;
using System.Text;
using EgxGenesis.Api.Auth;
using EgxGenesis.Modules.Access;
using EgxGenesis.Modules.Applications;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;

namespace EgxGenesis.Api;

/// <summary>
/// Design-time Release operations (ADR-0006, issue #61). A Creator saves Drafts; a Reviewer
/// (or the platform-wide Admin, ADR-0015) Publishes them and rolls Releases back. Every
/// Publish and Rollback refreshes the hosts (ADR-0045) and lands in the tamper-evident audit
/// (ADR-0023). Authorization is deny by default: the Membership's per-Application design-time
/// roles, checked server-side on every call.
/// </summary>
public static class ReleaseEndpoints
{
    public sealed record DraftRequest(string Content);
    public sealed record RollbackRequest(int ReleaseNo);
    public sealed record RefreshRequest(Guid ApplicationId, int ReleaseNo);

    public static IEndpointRouteBuilder MapReleaseEndpoints(this IEndpointRouteBuilder app)
    {
        var sessionRequired = new AuthorizationPolicyBuilder(CookieAuthenticationDefaults.AuthenticationScheme)
            .RequireAuthenticatedUser().Build();
        var design = app.MapGroup("/api/design/applications/{slug}").RequireAuthorization(sessionRequired);

        design.MapPut("/draft", async (string slug, DraftRequest body, HttpContext context,
            IApplications applications, IAccess access) =>
        {
            if (string.IsNullOrWhiteSpace(body.Content))
                return Results.BadRequest(new { error = "empty_draft", message = "A Draft needs content." });
            if (ActorAuthorization.ActorId(context) is not { } actorId)
                return Results.Forbid();
            var application = await applications.FindBySlugAsync(slug, context.RequestAborted);
            if (application is null)
                return Results.NotFound(new { error = "unknown_application" });
            if (!await ActorAuthorization.MayAsync(context, access, application.Id, actorId, m => m.Creator))
                return Results.Forbid();

            await applications.SaveDraftAsync(application.Id, actorId, body.Content, context.RequestAborted);
            return Results.NoContent();
        });

        design.MapGet("/draft", async (string slug, HttpContext context,
            IApplications applications, IAccess access) =>
        {
            if (ActorAuthorization.ActorId(context) is not { } actorId)
                return Results.Forbid();
            var application = await applications.FindBySlugAsync(slug, context.RequestAborted);
            if (application is null)
                return Results.NotFound(new { error = "unknown_application" });
            if (!await ActorAuthorization.MayAsync(context, access, application.Id, actorId,
                    m => m.Creator || m.Reviewer))
                return Results.Forbid();

            var content = await applications.GetDraftAsync(application.Id, context.RequestAborted);
            return content is null
                ? Results.NotFound(new { error = "no_draft" })
                : Results.Ok(new { content });
        });

        design.MapPost("/publish", async (string slug, HttpContext context,
            IApplications applications, IAccess access, ActiveReleaseCache cache, ReleaseRefreshClient refresh,
            WorkflowReleaseClient workflowReleases) =>
        {
            if (ActorAuthorization.ActorId(context) is not { } actorId)
                return Results.Forbid();
            var application = await applications.FindBySlugAsync(slug, context.RequestAborted);
            if (application is null)
                return Results.NotFound(new { error = "unknown_application" });
            if (!await ActorAuthorization.MayAsync(context, access, application.Id, actorId, m => m.Reviewer))
                return Results.Forbid();

            int? releaseNo;
            IReadOnlyList<WorkflowReleasePin> workflows;
            try
            {
                // shortcut: Elsa versions are published before Form validation; an invalid Form leaves them published but unpinned. Validate first if unpinned published versions ever matter.
                workflows = await workflowReleases.PublishAsync(application.Id, context.RequestAborted);
                releaseNo = await applications.PublishAsync(application.Id, actorId, workflows,
                    context.RequestAborted);
            }
            catch (WorkflowReleaseClient.InvalidWorkflowException exception)
            {
                return Results.BadRequest(new { error = "invalid_workflow", errors = exception.Errors });
            }
            catch (EgxGenesis.Forms.InvalidFormSchemaException exception)
            {
                // ADR-0017: the unsupported Form stays a Draft; nothing was released.
                return Results.BadRequest(new { error = "invalid_form", errors = exception.Errors });
            }
            catch (HttpRequestException exception)
            {
                return Results.Json(new { error = "workflow_publish_failed", message = exception.Message },
                    statusCode: StatusCodes.Status502BadGateway);
            }
            catch (TaskCanceledException) when (!context.RequestAborted.IsCancellationRequested)
            {
                return Results.Json(new { error = "workflow_publish_failed", message = "Studio Publish timed out." },
                    statusCode: StatusCodes.Status502BadGateway);
            }
            if (releaseNo is null)
                return Results.Conflict(new { error = "no_draft", message = "Save a Draft before Publishing." });

            // ADR-0023 / ADR-0015: every Publish is audited with the acting user.
            await BffEndpoints.RecordAuditAsync(context, context.User, "release.published",
                new Dictionary<string, string?>
                {
                    ["application"] = application.Slug,
                    ["release"] = releaseNo.Value.ToString(),
                });
            return await RefreshHostsAsync(application.Id, releaseNo.Value, applications, cache, refresh,
                context.RequestAborted)
                ?? Results.Ok(new { release = releaseNo.Value });
        });

        design.MapPost("/rollback", async (string slug, RollbackRequest body, HttpContext context,
            IApplications applications, IAccess access, ActiveReleaseCache cache, ReleaseRefreshClient refresh) =>
        {
            if (ActorAuthorization.ActorId(context) is not { } actorId)
                return Results.Forbid();
            var application = await applications.FindBySlugAsync(slug, context.RequestAborted);
            if (application is null)
                return Results.NotFound(new { error = "unknown_application" });
            if (!await ActorAuthorization.MayAsync(context, access, application.Id, actorId, m => m.Reviewer))
                return Results.Forbid();

            var previous = await applications.GetActiveReleaseNoAsync(application.Id, context.RequestAborted);
            if (!await applications.RollbackAsync(application.Id, body.ReleaseNo, context.RequestAborted))
                return Results.NotFound(new { error = "unknown_release" });

            await BffEndpoints.RecordAuditAsync(context, context.User, "release.rolled_back",
                new Dictionary<string, string?>
                {
                    ["application"] = application.Slug,
                    ["release"] = body.ReleaseNo.ToString(),
                    ["previous"] = previous?.ToString(),
                });
            return await RefreshHostsAsync(application.Id, body.ReleaseNo, applications, cache, refresh,
                context.RequestAborted)
                ?? Results.Ok(new { release = body.ReleaseNo });
        });

        // ADR-0045 / ADR-0032: hosts refresh each other through this internal Endpoint,
        // authenticated with the platform's internal token (Service Identity skeleton). It
        // sits outside the Application host middleware — peers call it by private address,
        // not by an Application subdomain.
        app.MapPost("/internal/releases/refresh", async (
            RefreshRequest body, HttpContext context, ActiveReleaseCache cache, IConfiguration configuration,
            ReleaseRefreshClient refresh, IApplications applications) =>
        {
            var expected = configuration["Platform:InternalToken"];
            // Fail closed on an empty configured token: a missing header reads as "" too.
            if (string.IsNullOrEmpty(expected) || !CryptographicOperations.FixedTimeEquals(
                    Encoding.UTF8.GetBytes(context.Request.Headers["X-Internal-Token"].ToString()),
                    Encoding.UTF8.GetBytes(expected)))
                return Results.Unauthorized();
            var failure = await ConfirmLocalAsync(body.ApplicationId, body.ReleaseNo, applications, cache, refresh,
                context.RequestAborted);
            return failure is null ? Results.NoContent() : Results.StatusCode(StatusCodes.Status502BadGateway);
        }).AllowAnonymous(); // #190 allowlist: the X-Internal-Token check above is the guard (ADR-0045).

        return app;
    }

    // This host confirms itself; every configured peer must confirm too, or the operation
    // reports 502 naming the hosts that did not (the Release is active regardless — ADR-0045).
    private static async Task<IResult?> RefreshHostsAsync(Guid applicationId, int releaseNo,
        IApplications applications, ActiveReleaseCache cache, ReleaseRefreshClient refresh, CancellationToken cancellationToken)
    {
        var local = ConfirmLocalAsync(applicationId, releaseNo, applications, cache, refresh, cancellationToken);
        var peers = refresh.RefreshAllAsync(applicationId, releaseNo, cancellationToken);
        await Task.WhenAll(local, peers);
        var failures = (await peers).ToList();
        if (await local is { } failure)
            failures.Add(failure);
        return failures.Count == 0
            ? null
            : Results.Json(
                new { error = "host_refresh_failed", hosts = failures, release = releaseNo },
                statusCode: StatusCodes.Status502BadGateway);
    }

    private static async Task<string?> ConfirmLocalAsync(Guid applicationId, int releaseNo,
        IApplications applications, ActiveReleaseCache cache, ReleaseRefreshClient refresh,
        CancellationToken cancellationToken)
    {
        // #152: the database, not the request, says which Release is active, and the cache
        // keeps the highest activation sequence, so overlapping Publish/Rollback refreshes
        // converge on the newest activation in any arrival order.
        if (await applications.GetActiveReleaseAsync(applicationId, cancellationToken) is { } active)
            cache.Set(applicationId, active);
        return await refresh.RefreshWorkerAsync(applicationId, releaseNo, cancellationToken);
    }
}
