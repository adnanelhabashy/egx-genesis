using EgxGenesis.Modules.Applications;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace EgxGenesis.Modules.Endpoints;

// Indicative interface (ADR-0001); signatures are refined on the module's own ticket.
public interface IEndpoints
{
    Task<string> Dispatch(string request);
}

internal sealed class EndpointsModule : IEndpoints
{
    public Task<string> Dispatch(string request) => throw new NotImplementedException();
}

public static class EndpointsModuleRegistration
{
    public static IServiceCollection AddEndpointsModule(this IServiceCollection services)
        => services.AddSingleton<IEndpoints, EndpointsModule>()
            .AddSingleton<ActiveRouteCache>(sp => new ActiveRouteCache(
                sp.GetRequiredService<IApplications>(), sp.GetService<IInlineConstraintResolver>()))
            .AddSingleton<IEndpointDispatcher, EndpointDispatcher>()
            .AddSingleton<WorkflowEndpointTarget>()
            .AddSingleton<RecordsEndpointTarget>()
            .AddSingleton<IEndpointTargets, CompositeEndpointTargets>();
}
