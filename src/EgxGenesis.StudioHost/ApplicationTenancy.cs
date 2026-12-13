using Elsa.Common.Multitenancy;
using Elsa.Studio.Contracts;
using Elsa.Studio.Models;
using EgxGenesis.Modules.Applications;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Http;

namespace EgxGenesis.StudioHost;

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
