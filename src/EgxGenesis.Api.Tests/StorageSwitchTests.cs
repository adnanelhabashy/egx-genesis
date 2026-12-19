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

    [Fact]
    public async Task Backfill_batches()
    {
        await db.ResetDataAsync();
        var (records, switches) = await SeedApprovedSwitchWithOneDisclosureAsync();
        await SeedRowsAsync(2499);

        var status = await switches.StartAsync(AppA, AdminId, "Disclosure");
        Assert.Equal(StorageSwitchState.DualWrite, status.State);

        var batches = await db.AdminQueryAsync(
            """
            SELECT batch_no, batched, quarantined FROM records.storage_switch_journal
            WHERE application_id = $1 AND entity = 'Disclosure' AND step = 'backfill'
            ORDER BY batch_no
            """,
            reader => (Batch: reader.GetInt32(0), Batched: reader.GetInt32(1), Quarantined: reader.GetInt32(2)),
            AppA);
        Assert.Equal([(1, 1000, 0), (2, 1000, 0), (3, 500, 0)], batches);
        Assert.Equal(2500L, await CountManagedRowsAsync());
        var auditTypes = await db.AdminQueryAsync(
            "SELECT DISTINCT event_type FROM audit.audit_records WHERE event_type LIKE 'storage_switch.%'",
            reader => reader.GetString(0));
        Assert.Equal(
            ["storage_switch.approved", "storage_switch.requested", "storage_switch.state_changed"],
            auditTypes.Order().ToArray());
    }

    [Fact]
    public async Task Backfill_quarantines_bad_rows()
    {
        await db.ResetDataAsync();
        var (_, switches) = await SeedApprovedSwitchWithOneDisclosureAsync();
        await SeedRowsAsync(1, reason: new string('x', 30));

        await switches.StartAsync(AppA, AdminId, "Disclosure");

        Assert.Equal(1L, await ScalarAsync<long>(
            "SELECT count(*) FROM records.migration_quarantine WHERE application_id = $1", AppA));
        Assert.Equal(1, await ScalarAsync<int>(
            "SELECT quarantined FROM records.storage_switch_journal WHERE application_id = $1 AND step = 'backfill'", AppA));
        Assert.Equal(1L, await CountManagedRowsAsync());
    }

    [Fact]
    public async Task Concurrency_token_carried_over()
    {
        await db.ResetDataAsync();
        var (records, switches) = await SeedApprovedSwitchWithOneDisclosureAsync();
        var id = (await records.QueryAsync(AppA, UserU, [], "Disclosure", 1, new RecordQuery())).Records!.Single().Id;
        Assert.Equal(RecordOutcome.Ok, (await records.UpdateAsync(AppA, UserU, [], "Disclosure", id, 1,
            """{"amount":20}""", 1)).Outcome);
        Assert.Equal(RecordOutcome.Ok, (await records.UpdateAsync(AppA, UserU, [], "Disclosure", id, 2,
            """{"amount":30}""", 1)).Outcome);

        await switches.StartAsync(AppA, AdminId, "Disclosure");
        await switches.CutOverAsync(AppA, AdminId, "Disclosure");

        Assert.Equal(3, await ScalarAsync<int>(
            "SELECT revision FROM app_alpha.\"Disclosure\" WHERE id = $1", id));
        var stale = await records.UpdateAsync(AppA, UserU, [], "Disclosure", id, 3, """{"amount":99}""", 1);
        Assert.Equal(RecordOutcome.Ok, stale.Outcome);
        Assert.Equal(4, stale.Record!.Revision);
        Assert.Equal(RecordOutcome.StaleRevision,
            (await records.UpdateAsync(AppA, UserU, [], "Disclosure", id, 3, """{"amount":100}""", 1)).Outcome);
    }

    [Fact]
    public async Task Resume_backfill()
    {
        await db.ResetDataAsync();
        var (_, approved) = await SeedApprovedSwitchWithOneDisclosureAsync();
        await SeedRowsAsync(2499);

        var crashing = new StorageSwitch(
            () => SharedTablesFixture.ConnectionStringFor("records"), CreateTableAsync)
        {
            AfterBatchAsync = (batch, _) => batch == 2
                ? throw new InvalidOperationException("Simulated crash after batch 2.")
                : Task.CompletedTask,
        };
        await Assert.ThrowsAsync<InvalidOperationException>(() => crashing.StartAsync(AppA, AdminId, "Disclosure"));
        Assert.Equal(StorageSwitchState.Backfilling, (await approved.GetAsync(AppA, "Disclosure"))!.State);

        var resumed = await BuildSwitches().ResumeAsync(AppA, AdminId, "Disclosure");
        Assert.Equal(StorageSwitchState.DualWrite, resumed.State);
        Assert.Equal(3L, await ScalarAsync<long>(
            "SELECT count(*) FROM records.storage_switch_journal WHERE application_id = $1 AND step = 'backfill'", AppA));
        Assert.Equal(2500L, await CountManagedRowsAsync());
    }

    [Fact]
    public async Task Dual_write_mismatch_reported()
    {
        await db.ResetDataAsync();
        var (records, switches) = await SeedApprovedSwitchWithOneDisclosureAsync();
        var id = (await records.QueryAsync(AppA, UserU, [], "Disclosure", 1, new RecordQuery())).Records!.Single().Id;
        await switches.StartAsync(AppA, AdminId, "Disclosure");

        var created = await records.CreateAsync(AppA, UserU, [], "Disclosure", 1, """{"amount":50,"reason":"new"}""");
        Assert.Equal(RecordOutcome.Ok, created.Outcome);
        Assert.Equal(1L, await CountManagedRowsAsync(where: $"id = '{created.Id}'"));

        // Out-of-band drift on the Managed Table copy is reported on the next dual-write and at cut-over.
        await db.AdminExecuteAsync($"UPDATE app_alpha.\"Disclosure\" SET revision = 9 WHERE id = '{id}'");
        Assert.Equal(RecordOutcome.Ok, (await records.UpdateAsync(AppA, UserU, [], "Disclosure", id, 1,
            """{"amount":15}""", 1)).Outcome);
        await switches.CutOverAsync(AppA, AdminId, "Disclosure");

        Assert.Equal([id], await switches.GetMismatchedIdsAsync(AppA, "Disclosure"));
        Assert.Equal(1L, await ScalarAsync<long>(
            "SELECT count(*) FROM records.storage_switch_journal WHERE application_id = $1 AND step = 'mismatch'", AppA));
    }

    [Fact]
    public async Task Pinned_instance_reads_through_switch()
    {
        await db.ResetDataAsync();
        var (records, switches) = await SeedApprovedSwitchWithOneDisclosureAsync();
        await using (var scope = await ApplicationScope.BeginAsync(
            SharedTablesFixture.ConnectionStringFor("records"), "egx_records", AppA, null, PartnerScope.Internal))
        {
            await records.SaveDataModelVersionAsync(AppA, AdminId, "Disclosure", 2,
                """{"fields":[{"name":"amount","type":"number","required":true},{"name":"reason","type":"string","required":true,"maxLength":20},{"name":"note","type":"string"}]}""",
                scope);
            await scope.Transaction.CommitAsync();
        }
        var pinned = await records.QueryAsync(AppA, UserU, [], "Disclosure", 1, new RecordQuery());
        var id = pinned.Records!.Single().Id;

        await switches.StartAsync(AppA, AdminId, "Disclosure");
        var during = await records.QueryAsync(AppA, UserU, [], "Disclosure", 1, new RecordQuery());
        await switches.CutOverAsync(AppA, AdminId, "Disclosure");
        var after = await records.QueryAsync(AppA, UserU, [], "Disclosure", 1, new RecordQuery());
        var updatedByPinned = await records.UpdateAsync(AppA, UserU, [], "Disclosure", id, 1,
            """{"amount":25}""", 1);

        Assert.Equal(RecordOutcome.Ok, during.Outcome);
        Assert.Equal(RecordOutcome.Ok, after.Outcome);
        Assert.Equal(pinned.Records!.Single().Data["amount"]!.ToJsonString(), during.Records!.Single().Data["amount"]!.ToJsonString());
        Assert.Equal(pinned.Records!.Single().Data["amount"]!.ToJsonString(), after.Records!.Single().Data["amount"]!.ToJsonString());
        Assert.Equal(RecordOutcome.Ok, updatedByPinned.Outcome);
        Assert.Equal(2L, await ScalarAsync<long>(
            "SELECT count(*) FROM records.data_model_versions WHERE application_id = $1 AND entity = 'Disclosure'", AppA));
        Assert.Equal(1, await ScalarAsync<int>(
            "SELECT data_model_version FROM app_alpha.\"Disclosure\" WHERE id = $1", id));
    }

    private static async Task<T> ScalarAsync<T>(string sql, params object[] args)
    {
        await using var conn = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        foreach (var arg in args) cmd.Parameters.AddWithValue(arg);
        return (T)(await cmd.ExecuteScalarAsync())!;
    }

    private async Task SeedRowsAsync(int count, string reason = "ok") =>
        await ApplicationScope.RunAsync(SharedTablesFixture.ConnectionStringFor("records"), AppA, null,
            PartnerScope.Internal, async conn =>
            {
                await using var cmd = new NpgsqlCommand(
                    """
                    INSERT INTO records.business_records (id, application_id, entity, data_model_version, data)
                    SELECT gen_random_uuid(), $1, 'Disclosure', 1,
                           jsonb_build_object('amount', g, 'reason', $2::text)
                    FROM generate_series(1, $3) g
                    """, conn);
                cmd.Parameters.AddWithValue(AppA);
                cmd.Parameters.AddWithValue(reason);
                cmd.Parameters.AddWithValue(count);
                return await cmd.ExecuteNonQueryAsync();
            });

    private Task<long> CountManagedRowsAsync(string where = "true") =>
        ApplicationScope.RunAsync(SharedTablesFixture.ConnectionStringFor("records"), AppA, null,
            PartnerScope.Internal, async conn =>
            {
                await using var cmd = new NpgsqlCommand($"SELECT count(*) FROM app_alpha.\"Disclosure\" WHERE {where}", conn);
                return (long)(await cmd.ExecuteScalarAsync())!;
            });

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

    private static async Task<StorageSwitchDdlResult> CreateTableAsync(StorageSwitchDdlRequest request, CancellationToken ct)
    {
        await using var ddl = new NpgsqlConnection(PostgresTestSettings.DdlConnectionString);
        await ddl.OpenAsync(ct);
        await ManagedTables.CreateAsync(ddl, request.ApplicationId, "alpha", request.Entity,
            request.DataModelVersion, request.Definition, ct);
        return new StorageSwitchDdlResult(true);
    }

    private IStorageSwitches BuildSwitches() =>
        new StorageSwitch(() => SharedTablesFixture.ConnectionStringFor("records"), CreateTableAsync);
}
