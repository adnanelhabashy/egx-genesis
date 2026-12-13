using EgxGenesis.Modules.Applications;
using Elsa.Common.Multitenancy;

namespace EgxGenesis.Modules.Workflows;

/// <summary>One Elsa tenant per Application (ADR-0020, ADR-0045): every Runtime host resolves
/// the tenant from the server-resolved Application host, never from a request header. The
/// provider reads the registry on every call, so a new Application resolves without a restart.</summary>
public sealed class ApplicationTenantsProvider(IApplications applications) : ITenantsProvider
{
    public async Task<IEnumerable<Tenant>> ListAsync(CancellationToken cancellationToken = default) =>
        (await applications.ListAsync(cancellationToken))
        .Select(application => new Tenant { Id = application.Id.ToString(), Name = application.Name })
        .ToArray();

    public async Task<Tenant?> FindAsync(TenantFilter filter, CancellationToken cancellationToken = default) =>
        (await ListAsync(cancellationToken)).FirstOrDefault(tenant =>
            tenant.Id == filter.Id.NormalizeTenantId());
}
