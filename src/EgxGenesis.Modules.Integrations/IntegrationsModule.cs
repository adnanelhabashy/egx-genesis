using EgxGenesis.Modules.Applications;
using Microsoft.Extensions.DependencyInjection;

namespace EgxGenesis.Modules.Integrations;

// Indicative interface (ADR-0001); signatures are refined on the module's own ticket.
public interface IIntegrations
{
    Task<OperationResult> RunAsync(
        Guid applicationId, string key, IReadOnlyDictionary<string, object?> input,
        Guid actorId, IReadOnlyCollection<string> groups, CancellationToken ct);
}

internal sealed class IntegrationsModule(IServiceProvider services) : IIntegrations
{
    public async Task<OperationResult> RunAsync(Guid applicationId, string key,
        IReadOnlyDictionary<string, object?> input, Guid actorId, IReadOnlyCollection<string> groups,
        CancellationToken cancellationToken)
    {
        _ = actorId;
        _ = groups;
        var applications = services.GetRequiredService<IApplications>();
        var definition = await applications.GetActiveDefinitionAsync(applicationId,
            DefinitionKind.DataOperation, key, cancellationToken);
        if (definition is null)
            return OperationResult.Refused("unknown_data_operation");
        if (!DataOperationDefinition.TryParse(definition.Content, out var operation, out var error))
            return OperationResult.InvalidResult(error ?? "Data Operation is invalid.");

        var dataSources = services.GetRequiredService<IDataSources>();
        var source = await dataSources.FindAsync(applicationId, operation!.DataSource, cancellationToken);
        if (source is null)
            return OperationResult.Refused("unknown_data_source");
        var errors = DataOperationValidator.Validate(operation,
            source.IsProduction ? "production" : "test", source.Mode == "read_write");
        if (errors.Count > 0)
            return OperationResult.Refused(errors[0].Code);

        var connector = services.GetRequiredKeyedService<IDataSourceConnector>(operation.Kind);
        var result = await connector.ExecuteAsync(applicationId, operation, input, cancellationToken);
        if (result.Outcome == OperationOutcome.Ok && result.Rows.Count > operation.MaxRows)
            return result with { Rows = result.Rows.Take(operation.MaxRows).ToArray() };
        return result;
    }
}

public static class IntegrationsModuleRegistration
{
    /// <summary>Data Sources (#246), Data Operations (#93) and their connectors: the module owns
    /// <c>integrations.data_sources</c>, resolves credentials through <see cref="ISecretStore"/>,
    /// and tests a source through <see cref="IDataSourceProbe"/>.</summary>
    public static IServiceCollection AddIntegrationsModule(
        this IServiceCollection services,
        Func<IServiceProvider, string>? connectionString = null,
        Func<IServiceProvider, ISecretStore>? secretStore = null,
        Func<IServiceProvider, IDataSourceProbe>? probe = null)
    {
        services.AddSingleton<IIntegrations>(sp => new IntegrationsModule(sp));
        services.AddSingleton<IDnsResolver, DnsResolver>();
        services.AddSingleton<IEgressGuard, EgressGuard>();
        if (secretStore is not null) services.AddSingleton(secretStore);
        services.AddSingleton<IDataSourceProbe>(probe ?? (_ => new PostgresDataSourceProbe()));
        services.AddSingleton<IDataSources>(sp => new DataSourceModule(
            () => (connectionString ?? throw new InvalidOperationException(
                "Integrations:ConnectionString is required (Data Sources, #246)."))(sp),
            sp.GetRequiredService<ISecretStore>()));
        // #93: the Applications Publish seam; implemented here so Applications never references
        // Integrations.
        services.AddSingleton<IDataOperationValidator>(sp =>
            new DataOperationPublishValidator(sp.GetRequiredService<IDataSources>()));
        // #93 step 3b: register the oracle-sql driver row before the sql row. Connectors resolve
        // their dependencies lazily, so a host without a connector configured can still build.
        services.AddKeyedSingleton<IDataSourceConnector>(DataOperationKind.OracleSql, (sp, _) =>
            new OracleSqlConnector(sp.GetRequiredService<IEgressGuard>(),
                sp.GetRequiredService<IDataSources>(), sp.GetRequiredService<ISecretStore>()));
        services.AddKeyedSingleton<IDataSourceConnector>(DataOperationKind.Sql, (sp, _) =>
            new SqlConnector(sp.GetRequiredService<IEgressGuard>(),
                sp.GetRequiredService<IDataSources>(), sp.GetRequiredService<ISecretStore>()));
        return services;
    }
}
