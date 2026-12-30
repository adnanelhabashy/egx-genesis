using EgxGenesis.Modules.Access;

namespace EgxGenesis.Modules.Records;

/// <summary>The one field read check (ADR-0047): Records strips data with it and the Page
/// surface strips the Definition with it (#107), so the two cannot disagree.</summary>
public static class RecordFieldAccess
{
    public static Task<bool> CanReadFieldAsync(this IAccess access, Guid applicationId, Guid actorId,
        IReadOnlyCollection<string> groups, string entity, string field,
        CancellationToken cancellationToken = default) =>
        access.CanAsync(applicationId, actorId, groups, "read", $"{entity}.{field}", cancellationToken);
}
