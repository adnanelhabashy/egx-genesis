using System.Security.Claims;

namespace EgxGenesis.Modules.Access;

/// <summary>ADR-0015: Admin is platform-wide; Creator and Reviewer come from Application Membership.</summary>
public static class DesignTimeAuthorization
{
    public const string AdminGroup = "egx-admins";

    public static Guid? ActorId(ClaimsPrincipal principal) =>
        Guid.TryParse(principal.FindFirst("sub")?.Value, out var actorId) ? actorId : null;

    public static bool IsAdmin(ClaimsPrincipal principal) =>
        principal.Claims.Any(claim => claim.Type == "groups" && claim.Value == AdminGroup);

    public static async Task<bool> MayAsync(ClaimsPrincipal principal, IAccess access, Guid applicationId,
        Guid actorId, Func<Membership, bool> role, CancellationToken cancellationToken = default)
    {
        if (IsAdmin(principal))
            return true;
        var membership = await access.GetMembershipAsync(applicationId, actorId, cancellationToken);
        return membership is not null && role(membership);
    }
}
