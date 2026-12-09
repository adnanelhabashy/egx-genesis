using EgxGenesis.Modules.Access;

namespace EgxGenesis.Api;

/// <summary>The acting user and their design-time authority (ADR-0015), shared by the design
/// and Runtime endpoints: the platform-wide Admin can do everything, everyone else needs the
/// Membership's role in that Application. Deny by default.</summary>
internal static class ActorAuthorization
{
    internal static Guid? ActorId(HttpContext context) => DesignTimeAuthorization.ActorId(context.User);

    internal static Task<bool> MayAsync(HttpContext context, IAccess access, Guid applicationId,
        Guid actorId, Func<Membership, bool> role) =>
        DesignTimeAuthorization.MayAsync(context.User, access, applicationId, actorId, role,
            context.RequestAborted);
}
