using EgxGenesis.Modules.Access;

namespace EgxGenesis.Api;

/// <summary>The acting user and their design-time authority (ADR-0015), shared by the design
/// and Runtime endpoints: the platform-wide Admin can do everything, everyone else needs the
/// Membership's role in that Application. Deny by default.</summary>
internal static class ActorAuthorization
{
    internal static Guid? ActorId(HttpContext context) =>
        Guid.TryParse(context.User.FindFirst("sub")?.Value, out var actorId) ? actorId : null;

    internal static async Task<bool> MayAsync(HttpContext context, IAccess access, Guid applicationId,
        Guid actorId, Func<Membership, bool> role)
    {
        if (context.User.Claims.Any(c =>
                c.Type == "groups" && c.Value == AdminEndpoints.PlatformAdminGroup))
            return true;
        var membership = await access.GetMembershipAsync(applicationId, actorId, context.RequestAborted);
        return membership is not null && role(membership);
    }
}
