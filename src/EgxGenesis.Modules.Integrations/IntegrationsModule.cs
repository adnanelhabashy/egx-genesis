using EgxGenesis.Modules.Applications;
using EgxGenesis.Modules.Integrations.Connectors;
using EgxGenesis.Plugins;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace EgxGenesis.Modules.Integrations;

// Indicative interface (ADR-0001); signatures are refined on the module's own ticket.
public interface IIntegrations
{
    /// <summary>Runs the Data Operation. When <paramref name="releaseNo"/> is set, the
    /// pinned Release's exact Definition Version runs (ADR-0006): a newer Publish never
    /// changes the SQL under a running instance. Null runs the active definition (Test
    /// route; Lookups #158).</summary>
    Task<OperationResult> RunAsync(
        Guid applicationId, string key, IReadOnlyDictionary<string, object?> input,
        Guid actorId, IReadOnlyCollection<string> groups, CancellationToken ct,
        int? releaseNo = null, OperationIncidentContext? incident = null);
}

internal sealed class IntegrationsModule(IServiceProvider services) : IIntegrations
{
    public async Task<OperationResult> RunAsync(Guid applicationId, string key,
        IReadOnlyDictionary<string, object?> input, Guid actorId, IReadOnlyCollection<string> groups,
        CancellationToken cancellationToken, int? releaseNo = null, OperationIncidentContext? incident = null)
    {
        _ = actorId;
        _ = groups;
        var applications = services.GetRequiredService<IApplications>();
        // The Release pins each Definition's Version (ADR-0006): a running instance runs the
        // exact Version its Release pinned, even though every Definition counts its own
        // versions — Release 5 may pin Data Operation Version 2. Null (Test route, Lookups
        // #158) runs the active definition.
        var definition = releaseNo is { } release
            ? await applications.GetReleaseDefinitionAsync(applicationId, release,
                DefinitionKind.DataOperation, key, cancellationToken)
            : await applications.GetActiveDefinitionAsync(applicationId, DefinitionKind.DataOperation,
                key, cancellationToken);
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
        if (await services.GetRequiredService<IConnectorPlugins>()
                .CheckOperationAsync(source, operation, cancellationToken) is { } refused)
            return OperationResult.Refused(refused.Code);

        var connector = services.GetRequiredKeyedService<IDataSourceConnector>(operation.Kind);
        var result = incident is null
            ? await connector.ExecuteAsync(applicationId, operation, input, cancellationToken)
            : await new RetryPolicy(connector, services.GetRequiredService<IIncidents>(),
                services.GetService<TimeProvider>()).ExecuteAsync(operation, input, incident, cancellationToken);
        if (result.Outcome != OperationOutcome.Ok)
            return result;
        // The outputs the Activity maps are the pinned Version's declared outputs, resolved
        // here in the same read as the Definition (#93 review).
        var trimmed = result.Rows.Count > operation.MaxRows
            ? result with { Rows = result.Rows.Take(operation.MaxRows).ToArray() }
            : result;
        return trimmed with { DeclaredOutputs = operation.Outputs };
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
        services.AddMemoryCache();
        services.AddSingleton<ILookups>(sp => new LookupsModule(sp));
        services.AddSingleton<IIntegrations>(sp => new IntegrationsModule(sp));
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<IIncidents>(sp => new Incidents(
            () => (connectionString ?? throw new InvalidOperationException(
                "Integrations:ConnectionString is required (Data Sources, #246)."))(sp),
            sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton<IIncidentResumes>(sp => (IIncidentResumes)sp.GetRequiredService<IIncidents>());
        services.AddSingleton<EgxGenesis.Modules.Records.IDocumentIncidentSink>(sp =>
            new DocumentIncidentSink(sp.GetRequiredService<IIncidents>()));
        services.AddSingleton<IDnsResolver, DnsResolver>();
        services.AddSingleton<IEgressGuard, EgressGuard>();
        if (secretStore is not null) services.AddSingleton(secretStore);
        services.AddSingleton<IDataSourceProbe>(probe ?? (sp =>
            new PostgresDataSourceProbe(sp.GetRequiredService<IEgressGuard>())));
        services.AddSingleton<IDataSources>(sp => new DataSourceModule(
            () => (connectionString ?? throw new InvalidOperationException(
                "Integrations:ConnectionString is required (Data Sources, #246)."))(sp),
            sp.GetRequiredService<ISecretStore>(), sp.GetRequiredService<IConnectorPlugins>()));
        // #236: connector plugin kinds are enabled per Application in applications.enabled_plugins.
        services.TryAddSingleton(PluginRegistry.Discover(Path.Combine(AppContext.BaseDirectory, "plugins")));
        services.AddSingleton<IConnectorPlugins>(sp => new ConnectorPluginCatalog(
            sp.GetRequiredService<PluginRegistry>(), sp.GetRequiredService<IPluginRegistry>));
        // #93: the Applications Publish seam; implemented here so Applications never references
        // Integrations.
        services.AddSingleton<IDataOperationValidator>(sp =>
            new DataOperationPublishValidator(sp.GetRequiredService<IDataSources>(),
                sp.GetRequiredService<IConnectorPlugins>()));
        // #93 step 3b: register the oracle-sql driver row before the sql row. Connectors resolve
        // their dependencies lazily, so a host without a connector configured can still build.
        services.AddKeyedSingleton<IDataSourceConnector>(DataOperationKind.OracleSql, (sp, _) =>
            new OracleSqlConnector(sp.GetRequiredService<IEgressGuard>(),
                sp.GetRequiredService<IDataSources>(), sp.GetRequiredService<ISecretStore>()));
        services.AddKeyedSingleton<IDataSourceConnector>(DataOperationKind.Sql, (sp, _) =>
            new SqlConnector(sp.GetRequiredService<IEgressGuard>(),
                sp.GetRequiredService<IDataSources>(), sp.GetRequiredService<ISecretStore>()));
        // #94: REST, SQL Server and SMTP, resolved by the Operation's kind.
        services.AddSingleton<ISqlServerConnectionFactory>(new SqlServerConnectionFactory());
        services.AddKeyedSingleton<IDataSourceConnector>(DataOperationKind.Rest, (sp, _) =>
            new RestConnector(sp.GetRequiredService<IEgressGuard>(),
                sp.GetRequiredService<IDataSources>(), sp.GetRequiredService<ISecretStore>()));
        services.AddKeyedSingleton<IDataSourceConnector>(DataOperationKind.SqlServer, (sp, _) =>
            new SqlServerConnector(sp.GetRequiredService<IEgressGuard>(),
                sp.GetRequiredService<IDataSources>(), sp.GetRequiredService<ISecretStore>(),
                sp.GetRequiredService<ISqlServerConnectionFactory>()));
        services.AddKeyedSingleton<IDataSourceConnector>(DataOperationKind.Smtp, (sp, _) =>
            new SmtpConnector(sp.GetRequiredService<IEgressGuard>(),
                sp.GetRequiredService<IDataSources>(), sp.GetRequiredService<ISecretStore>()));
        // #468: the connector plugin the Data Source names.
        services.AddKeyedSingleton<IDataSourceConnector>(DataOperationKind.Plugin, (sp, _) =>
            new PluginConnector(sp.GetRequiredService<IDataSources>(),
                sp.GetRequiredService<IConnectorPlugins>(), sp.GetRequiredService<PluginRegistry>(),
                sp.GetRequiredService<ISecretStore>()));
        return services;
    }
}
