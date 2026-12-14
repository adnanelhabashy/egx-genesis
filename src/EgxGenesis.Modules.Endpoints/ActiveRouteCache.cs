using System.Collections.Concurrent;
using System.Text.Json;
using EgxGenesis.Forms;
using EgxGenesis.Modules.Applications;
using Microsoft.AspNetCore.Routing;

namespace EgxGenesis.Modules.Endpoints;

public sealed class ActiveRouteCache(IApplications applications, IInlineConstraintResolver? constraints = null)
{
    private readonly ConcurrentDictionary<Guid, CachedRoutes> active = new();

    public RouteTable? Get(Guid applicationId, int releaseNo) =>
        active.TryGetValue(applicationId, out var entry) && entry.ReleaseNo == releaseNo ? entry.Table : null;

    public async Task<RouteTable> GetOrRefreshAsync(Guid applicationId, ActiveRelease release,
        CancellationToken cancellationToken = default) =>
        Get(applicationId, release.ReleaseNo)
        ?? await RefreshAsync(applicationId, release, cancellationToken)
        ?? RouteTable.Build(applicationId, []);

    public async Task<RouteTable?> RefreshAsync(Guid applicationId, ActiveRelease release,
        CancellationToken cancellationToken = default)
    {
        var definitions = await applications.GetReleaseDefinitionsAsync(applicationId,
            release.ReleaseNo, DefinitionKind.Endpoint, cancellationToken);
        var endpoints = definitions.Select(definition =>
        {
            using var document = JsonDocument.Parse(definition.Content);
            return EndpointDefinition.Parse(definition.Key, document.RootElement);
        }).ToArray();
        var table = RouteTable.Build(applicationId, endpoints, constraints);
        active.AddOrUpdate(applicationId, new CachedRoutes(release.ReleaseNo, release.Sequence, table),
            (_, current) => release.Sequence >= current.Sequence
                ? new CachedRoutes(release.ReleaseNo, release.Sequence, table)
                : current);
        return Get(applicationId, release.ReleaseNo);
    }

    private sealed record CachedRoutes(int ReleaseNo, long Sequence, RouteTable Table);
}
