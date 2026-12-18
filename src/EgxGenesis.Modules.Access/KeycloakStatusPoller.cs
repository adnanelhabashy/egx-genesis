namespace EgxGenesis.Modules.Access;

/// <summary>
/// Polls Keycloak admin events since the last cursor and evicts affected users from
/// <see cref="IUserStatusCache"/> so disables and role changes take effect within seconds (ADR-0031, #245).
/// </summary>
public sealed class KeycloakStatusPoller(IKeycloakAdmin keycloak, IUserStatusCache cache)
{
    public async Task<int> PollOnceAsync(DateTimeOffset since, CancellationToken cancellationToken = default)
    {
        var changed = await keycloak.GetChangedUserIdsAsync(since, cancellationToken);
        foreach (var userId in changed)
            await cache.EvictAsync(userId, cancellationToken);
        return changed.Count;
    }
}
