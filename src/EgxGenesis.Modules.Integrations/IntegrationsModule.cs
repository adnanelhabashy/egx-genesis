using Microsoft.Extensions.DependencyInjection;

namespace EgxGenesis.Modules.Integrations;

// Indicative interface (ADR-0001); signatures are refined on the module's own ticket.
public interface IIntegrations
{
    Task<string> Invoke(string dataOperation, string input);
}

internal sealed class IntegrationsModule : IIntegrations
{
    public Task<string> Invoke(string dataOperation, string input) => throw new NotImplementedException();
}

public static class IntegrationsModuleRegistration
{
    public static IServiceCollection AddIntegrationsModule(this IServiceCollection services)
        => services.AddSingleton<IIntegrations, IntegrationsModule>();
}
