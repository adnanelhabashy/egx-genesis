using EgxGenesis.Modules.Integrations;
using EgxGenesis.Persistence;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace EgxGenesis.Api.Tests;

/// <summary>
/// Issue #246: a Data Source stores the reference to its credential, never the value; the row is
/// isolated by Application like every shared table, and OpenBao hands the secret back by
/// reference. The module half runs against PostgreSQL with an in-memory store.
/// </summary>
[Collection("Postgres")]
public sealed class DataSourceTests : IClassFixture<SharedTablesFixture>
{
    private static readonly Guid AppA = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid AppB = Guid.Parse("22222222-2222-2222-2222-222222222222");

    private const string Settings =
        """{"host":"db.internal","port":5432,"database":"erp","username":"reader"}""";

    private readonly SharedTablesFixture db;
    private readonly InMemorySecretStore secrets = new();
    private readonly IDataSources dataSources;

    public DataSourceTests(SharedTablesFixture db)
    {
        this.db = db;
        dataSources = new ServiceCollection()
            .AddIntegrationsModule(_ => SharedTablesFixture.ConnectionStringFor("integrations"), _ => secrets)
            .BuildServiceProvider().GetRequiredService<IDataSources>();
    }

    [Fact]
    public async Task Create_stores_a_reference_not_a_secret()
    {
        await db.ResetDataAsync();
        var created = await dataSources.CreateAsync(AppA, Guid.NewGuid(), new CreateDataSourceRequest(
            "erp", "ERP", "postgres", "read_only", false, null, ["db.internal:5432"], "hunter2", Settings));

        Assert.Equal("bao://secret/data/applications/" + AppA + "/erp", await db.AdminQuerySingleAsync<string>(
            $"SELECT secret_reference FROM integrations.data_sources WHERE id = '{created.Id}'"));

        // The value lives only in the store: the row carries no copy of it.
        Assert.Equal(0L, await db.AdminQuerySingleAsync<long>(
            "SELECT count(*) FROM integrations.data_sources WHERE row_to_json(data_sources)::text LIKE '%hunter2%'"));
        Assert.Equal("hunter2", await secrets.ResolveAsync(created.SecretReference));
        Assert.Equal(created.SecretReference, Assert.Single(secrets.Writes).Reference);

        // ADR-0053: the create appends its audit row; it names the Application, key and mode only.
        var details = await db.AdminQuerySingleAsync<string>(
            $"SELECT details::text FROM audit.audit_records WHERE event_type = 'data_source.created' " +
            $"AND details->>'application' = '{AppA}' ORDER BY seq DESC LIMIT 1");
        Assert.Contains("\"key\": \"erp\"", details);
        Assert.Contains("\"mode\": \"read_only\"", details);
        Assert.DoesNotContain("hunter2", details);
        Assert.DoesNotContain("bao://", details);
    }

    [Fact]
    public async Task Data_sources_are_isolated_by_application()
    {
        await db.ResetDataAsync();
        await dataSources.CreateAsync(AppA, Guid.NewGuid(), new CreateDataSourceRequest(
            "erp", "ERP", "postgres", "read_only", false, null, [], "hunter2", Settings));

        // App B's scope sees nothing, even with the Application filter forgotten.
        var visible = await ApplicationScope.RunAsync(SharedTablesFixture.ConnectionStringFor("integrations"),
            AppB, null, PartnerScope.Internal, async conn =>
            {
                await using var cmd = new NpgsqlCommand("SELECT count(*) FROM integrations.data_sources", conn);
                return (long)(await cmd.ExecuteScalarAsync())!;
            });
        Assert.Equal(0, visible);
        Assert.Single(await dataSources.ListAsync(AppA));
    }

    // The real store against the pinned OpenBao from compose.yml's openbao profile. Suite=All
    // keeps it out of the fast suite (#151); scripts/test.sh --all and main CI start the service.
    [Fact]
    [Trait("Suite", "All")]
    public async Task OpenBao_resolves_secret()
    {
        var store = new OpenBaoSecretStore(new Uri("http://127.0.0.1:8200"), "openbao-dev-only",
            TimeProvider.System, cacheSeconds: 0);
        var applicationId = Guid.NewGuid();
        var key = "probe-" + Guid.NewGuid().ToString("N")[..8];

        var reference = await store.WriteAsync(applicationId, key, "hunter2");

        Assert.Equal(OpenBaoSecretStore.ReferenceFor(applicationId, key), reference);
        Assert.Equal("hunter2", await store.ResolveAsync(reference));
    }
}
