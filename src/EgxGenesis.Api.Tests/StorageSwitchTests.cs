using EgxGenesis.Modules.Access;
using EgxGenesis.Modules.Records;
using EgxGenesis.Persistence;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace EgxGenesis.Api.Tests;

[Collection("Postgres")]
public sealed class StorageSwitchTests(SharedTablesFixture db) : IClassFixture<SharedTablesFixture>
{
    private static readonly Guid AppA = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid UserU = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
    private static readonly Guid AdminId = Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");

    private const string RecordStoreModel =
        """{"fields":[{"name":"amount","type":"number","required":true},{"name":"reason","type":"string","required":true,"maxLength":20}]}""";

    [Fact]
    public async Task Readers_never_see_a_gap()
    {
        await db.ResetDataAsync();
        var (records, switches) = await SeedApprovedSwitchWithOneDisclosureAsync();
        var reader = Task.Run(() => records.QueryAsync(AppA, UserU, [], "Disclosure", 1, new RecordQuery()));
        await switches.StartAsync(AppA, AdminId, "Disclosure");
        await switches.CutOverAsync(AppA, AdminId, "Disclosure");
        var result = await reader;
        Assert.Equal(RecordOutcome.Ok, result.Outcome);
        Assert.Single(result.Records!);
    }

    private async Task<(IRecords Records, IStorageSwitches Switches)> SeedApprovedSwitchWithOneDisclosureAsync()
    {
        await using var scope = await ApplicationScope.BeginAsync(
            SharedTablesFixture.ConnectionStringFor("records"), "egx_records", AppA, null, PartnerScope.Internal);
        var records = BuildRecords();
        await records.SaveDataModelVersionAsync(AppA, AdminId, "Disclosure", 1, RecordStoreModel, scope);
        await scope.Transaction.CommitAsync();

        var access = new ServiceCollection()
            .AddAccessModule(_ => SharedTablesFixture.ConnectionStringFor("access"))
            .BuildServiceProvider()
            .GetRequiredService<IAccess>();
        await access.GrantMembershipAsync(AppA, UserU, creator: false, reviewer: true);
        await access.DefineRoleAsync(AppA, "clerk");
        await access.GrantPermissionAsync(AppA, "clerk", "create", "Disclosure");
        await access.GrantPermissionAsync(AppA, "clerk", "read", "Disclosure");
        await access.GrantPermissionAsync(AppA, "clerk", "write", "Disclosure");
        foreach (var field in new[] { "amount", "reason" })
        {
            await access.GrantPermissionAsync(AppA, "clerk", "read", "Disclosure", field);
            await access.GrantPermissionAsync(AppA, "clerk", "write", "Disclosure", field);
        }
        await access.GrantRoleToUserAsync(AppA, "clerk", UserU);
        await access.GrantMembershipAsync(AppA, AdminId, creator: false, reviewer: false);

        var created = await records.CreateAsync(AppA, UserU, [], "Disclosure", 1, """{"amount":10,"reason":"ok"}""");
        Assert.Equal(RecordOutcome.Ok, created.Outcome);

        var switches = BuildSwitches();
        await switches.RequestAsync(AppA, UserU, "Disclosure");
        await switches.ApproveAsync(AppA, AdminId, "Disclosure");
        return (records, switches);
    }

    private IRecords BuildRecords()
    {
        var services = new ServiceCollection();
        var accessProvider = new ServiceCollection()
            .AddAccessModule(_ => SharedTablesFixture.ConnectionStringFor("access"))
            .BuildServiceProvider();
        services.AddSingleton(accessProvider.GetRequiredService<IAccess>());
        services.AddSingleton(accessProvider.GetRequiredService<IPartnerScope>());
        services.AddRecordsModule(_ => SharedTablesFixture.ConnectionStringFor("records"));
        return services.BuildServiceProvider().GetRequiredService<IRecords>();
    }

    private IStorageSwitches BuildSwitches() =>
        new StorageSwitch(
            () => SharedTablesFixture.ConnectionStringFor("records"),
            async (request, ct) =>
            {
                await using var ddl = new NpgsqlConnection(PostgresTestSettings.DdlConnectionString);
                await ddl.OpenAsync(ct);
                await ManagedTables.CreateAsync(ddl, request.ApplicationId, "alpha", request.Entity,
                    request.DataModelVersion, request.Definition, ct);
                return new StorageSwitchDdlResult(true);
            });
}
