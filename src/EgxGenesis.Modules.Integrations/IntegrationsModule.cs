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
    /// <summary>Data Sources (#246): the module owns <c>integrations.data_sources</c>, resolves
    /// credentials through <see cref="ISecretStore"/>, and tests a source through
    /// <see cref="IDataSourceProbe"/>.</summary>
    public static IServiceCollection AddIntegrationsModule(
        this IServiceCollection services,
        Func<IServiceProvider, string>? connectionString = null,
        Func<IServiceProvider, ISecretStore>? secretStore = null,
        Func<IServiceProvider, IDataSourceProbe>? probe = null)
    {
        services.AddSingleton<IIntegrations, IntegrationsModule>();
        services.AddSingleton<IDnsResolver, DnsResolver>();
        services.AddSingleton<IEgressGuard, EgressGuard>();
        if (secretStore is not null) services.AddSingleton(secretStore);
        services.AddSingleton<IDataSourceProbe>(probe ?? (_ => new PostgresDataSourceProbe()));
        services.AddSingleton<IDataSources>(sp => new DataSourceModule(
            () => (connectionString ?? throw new InvalidOperationException(
                "Integrations:ConnectionString is required (Data Sources, #246)."))(sp),
            sp.GetRequiredService<ISecretStore>()));
        return services;
    }
}
