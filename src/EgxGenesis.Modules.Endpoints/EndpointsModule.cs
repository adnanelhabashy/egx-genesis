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
        => services.AddSingleton<IEndpoints, EndpointsModule>();
}
