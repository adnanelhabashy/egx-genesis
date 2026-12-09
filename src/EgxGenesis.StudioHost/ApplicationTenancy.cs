using Elsa.Common.Multitenancy;
using Elsa.Studio.Contracts;
using Elsa.Studio.Models;
using EgxGenesis.Modules.Applications;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Http;

namespace EgxGenesis.StudioHost;

internal sealed class ApplicationTenantsProvider(IApplications applications) : ITenantsProvider
{
    public async Task<IEnumerable<Tenant>> ListAsync(CancellationToken cancellationToken = default) =>
        (await applications.ListAsync(cancellationToken))
        .Select(application => new Tenant { Id = application.Id.ToString(), Name = application.Name })
        .ToArray();

    public async Task<Tenant?> FindAsync(TenantFilter filter, CancellationToken cancellationToken = default) =>
        (await ListAsync(cancellationToken)).FirstOrDefault(tenant =>
            tenant.Id == filter.Id.NormalizeTenantId());
}

/// <summary>Only the server-resolved Application host selects a tenant; request headers are ignored.</summary>
internal sealed class ApplicationTenantResolver(IHttpContextAccessor http) : TenantResolverBase
{
    protected override TenantResolverResult Resolve(TenantResolverContext context) =>
        http.HttpContext is { } httpContext && ApplicationHost.ApplicationOf(httpContext) is { } application
            ? AutoResolve(application.Id.ToString())
            : Unresolved();
}

/// <summary>Studio calls the Elsa API on the same Application host, never a client-selected backend.</summary>
internal sealed class ApplicationRemoteBackend(NavigationManager navigation) : IRemoteBackendAccessor
{
    public RemoteBackend RemoteBackend => new(new Uri(new Uri(navigation.BaseUri), "/elsa/api"));
}
