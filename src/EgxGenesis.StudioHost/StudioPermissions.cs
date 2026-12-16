using System.Security.Claims;
using Elsa.Workflows.Management.Models;
using EgxGenesis.Modules.Access;
using EgxGenesis.Modules.Applications;
using FastEndpoints;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;

namespace EgxGenesis.StudioHost;

internal static class StudioPermissions
{
    internal const string ReadDefinitions = "read:workflow-definitions";
    internal const string WriteDefinitions = "write:workflow-definitions";
    internal const string PublishDefinitions = "publish:workflow-definitions";

    internal static readonly string[] ReadDrafts =
    [
        ReadDefinitions,
        "read:activity-descriptors",
        "read:activity-descriptors-options",
        "read:commit-strategies",
        "read:expression-descriptors",
        "read:incident-strategies",
        "read:installed-features",
        "read:log-persistence-strategies",
        "read:storage-drivers",
        "read:variable-descriptors",
        "read:workflow-activation-strategies",
    ];

    // Running instances carry live variable values: Admin and Creator only, never Reviewer.
    internal static readonly string[] ReadInstances = ["read:workflow-instances", "read:activity-execution"];

    internal static readonly string[] EditDrafts = [.. ReadDrafts, WriteDefinitions, .. ReadInstances];
}

/// <summary>Maps the same Admin group and Application Membership as the BFF to Draft-only Elsa permissions.</summary>
internal sealed class StudioPermissionClaims(IHttpContextAccessor http, IAccess access) : IClaimsTransformation
{
    public async Task<ClaimsPrincipal> TransformAsync(ClaimsPrincipal principal)
    {
        if (principal.Identity is not ClaimsIdentity { IsAuthenticated: true } identity)
            return principal;
        foreach (var claim in identity.FindAll("permissions").ToArray())
            identity.RemoveClaim(claim);
        if (http.HttpContext is not { } context
            || ApplicationHost.ApplicationOf(context) is not { } application
            || DesignTimeAuthorization.ActorId(principal) is not { } actorId)
            return principal;

        string[] permissions = [];
        if (DesignTimeAuthorization.IsAdmin(principal))
            permissions = StudioPermissions.EditDrafts;
        else if (await access.GetMembershipAsync(application.Id, actorId, context.RequestAborted) is { } membership)
        {
            if (membership.Creator)
                permissions = StudioPermissions.EditDrafts;
            else if (membership.Reviewer)
                permissions = StudioPermissions.ReadDrafts;
        }

        foreach (var permission in permissions)
            if (!identity.HasClaim("permissions", permission))
                identity.AddClaim(new Claim("permissions", permission));
        return principal;
    }
}

/// <summary>Elsa's save endpoint also publishes when publish=true; check that bound request before its handler.</summary>
internal sealed class RequirePublishPermission : IGlobalPreProcessor
{
    public Task PreProcessAsync(IPreProcessorContext context, CancellationToken cancellationToken)
    {
        if (context.Request is SaveWorkflowDefinitionRequest { Publish: true }
            && !context.HttpContext.User.HasClaim("permissions", StudioPermissions.PublishDefinitions))
            return context.HttpContext.Response.SendForbiddenAsync(cancellationToken);
        return Task.CompletedTask;
    }
}
