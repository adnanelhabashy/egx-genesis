using EgxGenesis.Modules.Access;
using EgxGenesis.Modules.Applications;
using EgxGenesis.Modules.Integrations;
using EgxGenesis.Modules.Records;
using EgxGenesis.Plugins;
using Microsoft.Extensions.DependencyInjection;

namespace EgxGenesis.Api.Tests;

// Connector Code Plugins (#236, ADR-0056): a Connector kind is offered only for an
// Application where the plugin is enabled, and the plugin gets Secret References only.
[Collection("Postgres")]
public sealed class ConnectorPluginTests(SharedTablesFixture db) : IClassFixture<SharedTablesFixture>
{
    private static readonly Guid AppA = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid AppB = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly Guid UserU = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");

    [Fact]
    public async Task Disabled_connector_is_not_offered()
    {
        await db.ResetDataAsync();
        // Uses #163's exact columns (plugin_id, plugin_version); kind comes from the manifest.
        await db.AdminQuerySingleAsync<int>(
            $"INSERT INTO applications.enabled_plugins (application_id, plugin_id, plugin_version, enabled_by) " +
            $"VALUES ('{AppA}', 'sample-http', '1.0.0', '{UserU}') RETURNING 1");
        var catalog = Catalog();
        Assert.Contains(await catalog.ListAsync(AppA, UserU), k => k.Key == "sample-http");
        Assert.DoesNotContain(await catalog.ListAsync(AppB, UserU), k => k.Key == "sample-http");
        Assert.Equal(ConnectorKindState.Disabled, (await catalog.CheckAsync(AppB, UserU, "sample-http")).State);
        Assert.Equal(ConnectorKindState.Unknown, (await catalog.CheckAsync(AppA, UserU, "missing-http")).State);
    }

    [Fact]
    public async Task Connector_gets_reference_only()
    {
        var manifest = PluginManifestReader.Read(typeof(global::EgxGenesis.SampleConnector.SampleConnector).Assembly);
        Assert.Equal(PluginKind.Connector, manifest.Kind);
        Assert.Equal("sample-http", manifest.Key);
        var secrets = new RecordingSecretStore();
        var adapter = new ConnectorPluginAdapter(manifest,
            typeof(global::EgxGenesis.SampleConnector.SampleConnector).Assembly, secrets);
        var operation = new DataOperation("source", DataOperationKind.Rest, "",
            [new DataOperationInput("credentialRef", "string")], [], ReadOnly: true, Idempotent: false,
            TimeoutSeconds: 30, MaxRows: 100);

        var result = await adapter.ExecuteAsync(Guid.NewGuid(), operation,
            new Dictionary<string, object?> { ["credentialRef"] = "sample/credential" }, CancellationToken.None);
        Assert.Equal(OperationOutcome.Ok, result.Outcome);
        Assert.Equal(["sample/credential"], secrets.References);

        var refused = await adapter.ExecuteAsync(Guid.NewGuid(), operation,
            new Dictionary<string, object?>(), CancellationToken.None);
        Assert.Equal(OperationOutcome.Refused, refused.Outcome);
        Assert.Equal("missing_credential_ref", refused.ErrorCode);
        Assert.Single(secrets.References);

        var activity = PluginManifestReader.Read(typeof(global::EgxGenesis.SamplePlugin.SamplePlugin).Assembly);
        Assert.Throws<InvalidOperationException>(() =>
            new ConnectorPluginAdapter(activity, typeof(global::EgxGenesis.SamplePlugin.SamplePlugin).Assembly, secrets));
    }

    // AddApplicationsModule registers #163's IPluginRegistry; AddIntegrationsModule registers
    // the catalog and discovers the sample's plugins/sample-http/ output.
    private static IConnectorPlugins Catalog()
    {
        var services = new ServiceCollection();
        services.AddAccessModule(_ => SharedTablesFixture.ConnectionStringFor("access"));
        services.AddRecordsModule(_ => SharedTablesFixture.ConnectionStringFor("records"));
        services.AddApplicationsModule(_ => SharedTablesFixture.ConnectionStringFor("applications"),
            _ => SharedTablesFixture.ConnectionStringFor("app"));
        services.AddIntegrationsModule(_ => SharedTablesFixture.ConnectionStringFor("integrations"),
            _ => new InMemorySecretStore());
        return services.BuildServiceProvider().GetRequiredService<IConnectorPlugins>();
    }

    private sealed class RecordingSecretStore : ISecretStore
    {
        public List<string> References { get; } = [];

        public Task<string> ResolveAsync(string reference, CancellationToken cancellationToken = default)
        {
            References.Add(reference);
            return Task.FromResult("resolved");
        }

        public Task<string> WriteAsync(Guid applicationId, string key, string secret,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
