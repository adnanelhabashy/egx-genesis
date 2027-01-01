using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using EgxGenesis.Api.Tests.Bff;
using EgxGenesis.Modules.Access;
using EgxGenesis.Modules.Applications;
using EgxGenesis.Modules.Records;
using EgxGenesis.Persistence;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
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

    private const string ModelWithNote =
        """{"fields":[{"name":"amount","type":"number","required":true},{"name":"reason","type":"string","required":true,"maxLength":20},{"name":"note","type":"string"}]}""";

    // #503: the Managed Table does not follow a new Version yet (#518), so storing one would
    // break every read and write of the Entity.
    [Theory]
    [InlineData("Backfilling")]
    [InlineData("DualWrite")]
    [InlineData("CutOver")]
    [InlineData("Done")]
    public async Task New_version_refused_once_the_switch_started(string state)
    {
        await db.ResetDataAsync();
        var (records, switches) = await SeedApprovedSwitchWithOneDisclosureAsync();
        await switches.StartAsync(AppA, AdminId, "Disclosure");
        if (state == "Done")
            await switches.CutOverAsync(AppA, AdminId, "Disclosure");
        else
            await db.AdminExecuteAsync($"UPDATE records.storage_switches SET state = '{state}'");

        var refused = await Assert.ThrowsAsync<StorageSwitchStartedException>(() => SaveVersion2Async(records));

        Assert.Equal("Disclosure", refused.Entity);
        Assert.Equal(1L, await ScalarAsync<long>(
            "SELECT count(*) FROM records.data_model_versions WHERE application_id = $1", AppA));
        var id = (await records.QueryAsync(AppA, UserU, [], "Disclosure", 1, new RecordQuery())).Records!.Single().Id;
        Assert.Equal(RecordOutcome.Ok, (await records.GetAsync(AppA, UserU, [], "Disclosure", id)).Outcome);
        Assert.Equal(RecordOutcome.Ok, (await records.UpdateAsync(AppA, UserU, [], "Disclosure", id, 1,
            """{"amount":15}""", 1)).Outcome);
        Assert.Equal(RecordOutcome.Ok, (await records.CreateAsync(AppA, UserU, [], "Disclosure", 1,
            """{"amount":50,"reason":"new"}""")).Outcome);
    }

    // Discarding a Draft change saves the published fields as a new Draft revision, which Publish
    // stores as a new Version. It has the same columns, so it must not block the Application.
    [Theory]
    [InlineData("Backfilling")]
    [InlineData("DualWrite")]
    [InlineData("CutOver")]
    [InlineData("Done")]
    public async Task Version_with_the_same_fields_is_stored_and_works(string state)
    {
        await db.ResetDataAsync();
        var (records, switches) = await SeedApprovedSwitchWithOneDisclosureAsync();
        await switches.StartAsync(AppA, AdminId, "Disclosure");
        if (state == "Done")
            await switches.CutOverAsync(AppA, AdminId, "Disclosure");
        else
            await db.AdminExecuteAsync($"UPDATE records.storage_switches SET state = '{state}'");

        await SaveVersion2Async(records, RecordStoreModel);

        var old = (await records.QueryAsync(AppA, UserU, [], "Disclosure", 1, new RecordQuery())).Records!.Single().Id;
        Assert.Equal(RecordOutcome.Ok, (await records.UpdateAsync(AppA, UserU, [], "Disclosure", old, 1,
            """{"amount":15}""", 2)).Outcome);
        Assert.Equal(RecordOutcome.Ok, (await records.CreateAsync(AppA, UserU, [], "Disclosure", 2,
            """{"amount":50,"reason":"new"}""")).Outcome);
        Assert.Equal(2, (await records.QueryAsync(AppA, UserU, [], "Disclosure", 2, new RecordQuery())).Records!.Count);
        if (state == "Backfilling")
            await switches.ResumeAsync(AppA, AdminId, "Disclosure");
        if (state is "Backfilling" or "DualWrite")
        {
            Assert.Equal(StorageSwitchState.Done, (await switches.CutOverAsync(AppA, AdminId, "Disclosure")).State);
            Assert.Equal(2, (await records.QueryAsync(AppA, UserU, [], "Disclosure", 2, new RecordQuery())).Records!.Count);
        }
    }

    [Theory]
    [InlineData("Requested")]
    [InlineData("Approved")]
    public async Task New_version_allowed_before_the_start(string state)
    {
        await db.ResetDataAsync();
        var (records, switches) = await SeedApprovedSwitchWithOneDisclosureAsync();
        await db.AdminExecuteAsync($"UPDATE records.storage_switches SET state = '{state}'");

        await SaveVersion2Async(records);

        await db.AdminExecuteAsync("UPDATE records.storage_switches SET state = 'Approved'");
        await switches.StartAsync(AppA, AdminId, "Disclosure");
        await switches.CutOverAsync(AppA, AdminId, "Disclosure");
        Assert.Equal(RecordOutcome.Ok, (await records.CreateAsync(AppA, UserU, [], "Disclosure", 2,
            """{"amount":50,"reason":"new"}""")).Outcome);
    }

    // The Publish holds the switch row while Start, which already created the table from the old
    // Version, waits for it: Start must see the new Version and stop, not copy into a table
    // without its column.
    [Fact]
    public async Task Start_refuses_a_version_published_meanwhile()
    {
        await db.ResetDataAsync();
        var (records, approved) = await SeedApprovedSwitchWithOneDisclosureAsync();
        var publish = await ApplicationScope.BeginAsync(
            SharedTablesFixture.ConnectionStringFor("records"), "egx_records", AppA, null, PartnerScope.Internal);
        await using (publish)
        {
            await records.SaveDataModelVersionAsync(AppA, AdminId, "Disclosure", 2, ModelWithNote, publish);
            var starting = Task.Run(() => approved.StartAsync(AppA, AdminId, "Disclosure"));
            while (await ScalarAsync<long>("SELECT count(*) FROM pg_locks WHERE NOT granted") == 0)
            {
                Assert.False(starting.IsCompleted, "Start did not wait for the Publish.");
                await Task.Delay(20);
            }
            await publish.Transaction.CommitAsync();
            var refused = await Assert.ThrowsAsync<StorageSwitchException>(() => starting);
            Assert.Equal("data_model_changed", refused.Code);
        }
        Assert.Equal(StorageSwitchState.Approved, (await approved.GetAsync(AppA, "Disclosure"))!.State);

        Assert.Equal(StorageSwitchState.DualWrite, (await approved.StartAsync(AppA, AdminId, "Disclosure")).State);
        Assert.Equal(RecordOutcome.Ok, (await records.CreateAsync(AppA, UserU, [], "Disclosure", 2,
            """{"amount":50,"reason":"new"}""")).Outcome);
    }

    private static async Task SaveVersion2Async(IRecords records, string model = ModelWithNote)
    {
        await using var scope = await ApplicationScope.BeginAsync(
            SharedTablesFixture.ConnectionStringFor("records"), "egx_records", AppA, null, PartnerScope.Internal);
        await records.SaveDataModelVersionAsync(AppA, AdminId, "Disclosure", 2, model, scope);
        await scope.Transaction.CommitAsync();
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


[Collection("Postgres")]
public sealed class StorageSwitchRouteTests(BffLoginFixture fixture) : IClassFixture<BffLoginFixture>
{
    private static readonly Uri PlatformOrigin = new($"https://{BffLoginFixture.PlatformDomain}");
    private const string AdminUsername = "sara.adel";
    private const string AdminPassword = "sara-dev-only";
    private const string RecordStoreModel =
        """{"fields":[{"name":"amount","type":"number","required":true}]}""";
    private const string ManagedModel =
        """{"storage":"managed","fields":[{"name":"amount","type":"number","required":true}]}""";

    [Fact]
    public async Task Unapproved_switch_409()
    {
        await new SharedTablesFixture().ResetDataAsync();
        var (worker, host, admin) = await StartHostAndWorkerAsync();
        try
        {
            var (slug, appId) = await SeedAppAsync(admin, RecordStoreModel);
            using (var requested = await SendAsync(admin, HttpMethod.Post,
                       new Uri(PlatformOrigin, $"/api/design/applications/{slug}/entities/Disclosure/storage-switch")))
            {
                Assert.Equal(HttpStatusCode.Created, requested.StatusCode);
                var body = JsonDocument.Parse(await requested.Content.ReadAsStringAsync()).RootElement;
                Assert.Equal("Requested", body.GetProperty("state").GetString());
                Assert.Equal("Disclosure", body.GetProperty("entity").GetString());
            }
            using var start = await SendAsync(admin, HttpMethod.Post,
                new Uri(PlatformOrigin, $"/api/admin/storage-switches/{appId}/Disclosure/start"));
            Assert.Equal(HttpStatusCode.Conflict, start.StatusCode);
            Assert.Equal("switch_not_approved",
                JsonDocument.Parse(await start.Content.ReadAsStringAsync()).RootElement.GetProperty("error").GetString());
        }
        finally
        {
            await host.DisposeAsync();
            await worker.StopAsync();
            await worker.DisposeAsync();
        }
    }

    [Fact]
    public async Task Creator_cannot_approve()
    {
        await new SharedTablesFixture().ResetDataAsync();
        var (worker, host, admin) = await StartHostAndWorkerAsync();
        try
        {
            var (slug, appId) = await SeedAppAsync(admin, RecordStoreModel);
            var memberId = await fixture.Realm.GetUserIdAsync(KeycloakRealm.Username);
            await fixture.Factory.Services.GetRequiredService<IAccess>()
                .GrantMembershipAsync(appId, memberId, creator: true, reviewer: false);
            using var member = fixture.CreateBrowser(host);
            var login = await KeycloakBrowser.TryLoginAsync(member, new Uri(PlatformOrigin, "/bff/login"),
                KeycloakRealm.Username, KeycloakRealm.UserPassword);
            Assert.True(login.LoggedIn);

            using (var deniedRequest = await SendAsync(member, HttpMethod.Post,
                       new Uri(PlatformOrigin, $"/api/design/applications/{slug}/entities/Disclosure/storage-switch")))
                Assert.Equal(HttpStatusCode.Forbidden, deniedRequest.StatusCode);

            using (var requested = await SendAsync(admin, HttpMethod.Post,
                       new Uri(PlatformOrigin, $"/api/design/applications/{slug}/entities/Disclosure/storage-switch")))
                Assert.Equal(HttpStatusCode.Created, requested.StatusCode);

            using (var deniedApprove = await SendAsync(member, HttpMethod.Post,
                       new Uri(PlatformOrigin, $"/api/admin/storage-switches/{appId}/Disclosure/approve")))
                Assert.Equal(HttpStatusCode.Forbidden, deniedApprove.StatusCode);

            await fixture.Factory.Services.GetRequiredService<IAccess>()
                .GrantMembershipAsync(appId, memberId, creator: true, reviewer: true);
            using (var approved = await SendAsync(member, HttpMethod.Post,
                       new Uri(PlatformOrigin, $"/api/admin/storage-switches/{appId}/Disclosure/approve")))
            {
                Assert.Equal(HttpStatusCode.OK, approved.StatusCode);
                Assert.Equal("Approved",
                    JsonDocument.Parse(await approved.Content.ReadAsStringAsync()).RootElement.GetProperty("state").GetString());
            }
            using (var deniedStart = await SendAsync(member, HttpMethod.Post,
                       new Uri(PlatformOrigin, $"/api/admin/storage-switches/{appId}/Disclosure/start")))
                Assert.Equal(HttpStatusCode.Forbidden, deniedStart.StatusCode);
        }
        finally
        {
            await host.DisposeAsync();
            await worker.StopAsync();
            await worker.DisposeAsync();
        }
    }

    [Fact]
    public async Task Reverse_switch_refused()
    {
        await new SharedTablesFixture().ResetDataAsync();
        var (worker, host, admin) = await StartHostAndWorkerAsync();
        try
        {
            var (slug, appId) = await SeedAppAsync(admin, ManagedModel);
            using var requested = await SendAsync(admin, HttpMethod.Post,
                new Uri(PlatformOrigin, $"/api/design/applications/{slug}/entities/Disclosure/storage-switch"));
            Assert.Equal(HttpStatusCode.BadRequest, requested.StatusCode);
            Assert.Equal("reverse_switch_not_supported",
                JsonDocument.Parse(await requested.Content.ReadAsStringAsync()).RootElement.GetProperty("error").GetString());

            var adminId = await fixture.Realm.GetUserIdAsync(AdminUsername);
            await using var conn = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
            await conn.OpenAsync();
            await using (var seed = new NpgsqlCommand(
                "INSERT INTO records.storage_switches (application_id, entity, state, requested_by) VALUES ($1, 'Disclosure', 'Requested', $2)",
                conn))
            {
                seed.Parameters.AddWithValue(appId);
                seed.Parameters.AddWithValue(adminId);
                await seed.ExecuteNonQueryAsync();
            }
            using var approve = await SendAsync(admin, HttpMethod.Post,
                new Uri(PlatformOrigin, $"/api/admin/storage-switches/{appId}/Disclosure/approve"));
            Assert.Equal(HttpStatusCode.BadRequest, approve.StatusCode);
            Assert.Equal("reverse_switch_not_supported",
                JsonDocument.Parse(await approve.Content.ReadAsStringAsync()).RootElement.GetProperty("error").GetString());
        }
        finally
        {
            await host.DisposeAsync();
            await worker.StopAsync();
            await worker.DisposeAsync();
        }
    }

    [Fact]
    public async Task Admin_runs_switch_through_worker_ddl()
    {
        await new SharedTablesFixture().ResetDataAsync();
        var (worker, host, admin) = await StartHostAndWorkerAsync();
        try
        {
            var (slug, appId) = await SeedAppAsync(admin, RecordStoreModel);
            await ScalarExecuteAsync(
                "INSERT INTO records.business_records (id, application_id, entity, data_model_version, data) VALUES (gen_random_uuid(), $1, 'Disclosure', 1, '{\"amount\":5}'::jsonb)",
                appId);
            using (var requested = await SendAsync(admin, HttpMethod.Post,
                       new Uri(PlatformOrigin, $"/api/design/applications/{slug}/entities/Disclosure/storage-switch")))
                Assert.Equal(HttpStatusCode.Created, requested.StatusCode);
            using (var approved = await SendAsync(admin, HttpMethod.Post,
                       new Uri(PlatformOrigin, $"/api/admin/storage-switches/{appId}/Disclosure/approve")))
                Assert.Equal(HttpStatusCode.OK, approved.StatusCode);
            using (var started = await SendAsync(admin, HttpMethod.Post,
                       new Uri(PlatformOrigin, $"/api/admin/storage-switches/{appId}/Disclosure/start")))
                Assert.True(started.StatusCode == HttpStatusCode.OK, await started.Content.ReadAsStringAsync());
            using (var status = await SendAsync(admin, HttpMethod.Get,
                       new Uri(PlatformOrigin, $"/api/admin/storage-switches/{appId}/Disclosure")))
            {
                var body = JsonDocument.Parse(await status.Content.ReadAsStringAsync()).RootElement;
                Assert.Equal("DualWrite", body.GetProperty("state").GetString());
                Assert.Empty(body.GetProperty("mismatchedIds").EnumerateArray());
            }
            using (var cutOver = await SendAsync(admin, HttpMethod.Post,
                       new Uri(PlatformOrigin, $"/api/admin/storage-switches/{appId}/Disclosure/cut-over")))
            {
                Assert.Equal(HttpStatusCode.OK, cutOver.StatusCode);
                Assert.Equal("Done",
                    JsonDocument.Parse(await cutOver.Content.ReadAsStringAsync()).RootElement.GetProperty("state").GetString());
            }
            Assert.NotNull(await ScalarAsync<string?>(
                "SELECT to_regclass($1)::text", $"app_{slug}.\"Disclosure\""));
        }
        finally
        {
            await host.DisposeAsync();
            await worker.StopAsync();
            await worker.DisposeAsync();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Request_without_published_model_404(bool draftOnly)
    {
        await new SharedTablesFixture().ResetDataAsync();
        var (worker, host, admin) = await StartHostAndWorkerAsync();
        try
        {
            var (slug, appId) = await SeedAppAsync(admin, RecordStoreModel);
            if (draftOnly)
                using (var draft = await SendAsync(admin, HttpMethod.Put,
                           new Uri(PlatformOrigin, $"/api/design/applications/{slug}/definitions/DataModel/Notice"),
                           new { content = RecordStoreModel, expectedRevision = 0 }))
                    Assert.Equal(HttpStatusCode.OK, draft.StatusCode);

            // Audit rows are append-only and outlive the reset, so only new ones count.
            const string auditCount = "SELECT count(*) FROM audit.audit_records WHERE event_type LIKE 'storage_switch.%'";
            var auditedBefore = await ScalarAsync<long>(auditCount);

            using var requested = await SendAsync(admin, HttpMethod.Post,
                new Uri(PlatformOrigin, $"/api/design/applications/{slug}/entities/Notice/storage-switch"));

            Assert.Equal(HttpStatusCode.NotFound, requested.StatusCode);
            Assert.Equal("unknown_entity",
                JsonDocument.Parse(await requested.Content.ReadAsStringAsync()).RootElement.GetProperty("error").GetString());
            Assert.Equal(0L, await ScalarAsync<long>(
                "SELECT count(*) FROM records.storage_switches WHERE application_id = $1", appId));
            Assert.Equal(0L, await ScalarAsync<long>(
                "SELECT count(*) FROM records.storage_switch_journal WHERE application_id = $1", appId));
            Assert.Equal(auditedBefore, await ScalarAsync<long>(auditCount));
        }
        finally
        {
            await host.DisposeAsync();
            await worker.StopAsync();
            await worker.DisposeAsync();
        }
    }

    [Fact]
    public async Task Admin_lists_only_this_applications_switches()
    {
        await new SharedTablesFixture().ResetDataAsync();
        var (worker, host, admin) = await StartHostAndWorkerAsync();
        try
        {
            var (slug, appId) = await SeedAppAsync(admin, RecordStoreModel);
            var (otherSlug, otherId) = await SeedAppAsync(admin, RecordStoreModel);
            var (_, emptyId) = await SeedAppAsync(admin, RecordStoreModel);
            foreach (var target in new[] { slug, otherSlug })
                using (var requested = await SendAsync(admin, HttpMethod.Post,
                           new Uri(PlatformOrigin, $"/api/design/applications/{target}/entities/Disclosure/storage-switch")))
                    Assert.Equal(HttpStatusCode.Created, requested.StatusCode);
            using (var approved = await SendAsync(admin, HttpMethod.Post,
                       new Uri(PlatformOrigin, $"/api/admin/storage-switches/{otherId}/Disclosure/approve")))
                Assert.Equal(HttpStatusCode.OK, approved.StatusCode);

            Assert.Equal([("Disclosure", "Requested")], await ListAsync(appId));
            Assert.Equal([("Disclosure", "Approved")], await ListAsync(otherId));
            Assert.Empty(await ListAsync(emptyId));
            using var unknown = await admin.GetAsync(new Uri(PlatformOrigin, $"/api/admin/storage-switches/{Guid.NewGuid()}"));
            Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        }
        finally
        {
            await host.DisposeAsync();
            await worker.StopAsync();
            await worker.DisposeAsync();
        }

        async Task<(string?, string?)[]> ListAsync(Guid applicationId)
        {
            using var response = await admin.GetAsync(new Uri(PlatformOrigin, $"/api/admin/storage-switches/{applicationId}"));
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("items")
                .EnumerateArray()
                .Select(item => (item.GetProperty("entity").GetString(), item.GetProperty("state").GetString()))
                .ToArray();
        }
    }

    [Fact]
    public async Task Creator_and_other_applications_reviewer_refused()
    {
        await new SharedTablesFixture().ResetDataAsync();
        var (worker, host, admin) = await StartHostAndWorkerAsync();
        try
        {
            var (slug, appId) = await SeedAppAsync(admin, RecordStoreModel);
            var (_, otherId) = await SeedAppAsync(admin, RecordStoreModel);
            var access = fixture.Factory.Services.GetRequiredService<IAccess>();
            var memberId = await fixture.Realm.GetUserIdAsync(KeycloakRealm.Username);
            await access.GrantMembershipAsync(appId, memberId, creator: true, reviewer: false);
            await access.GrantMembershipAsync(otherId, memberId, creator: true, reviewer: true);
            using var member = fixture.CreateBrowser(host);
            var login = await KeycloakBrowser.TryLoginAsync(member, new Uri(PlatformOrigin, "/bff/login"),
                KeycloakRealm.Username, KeycloakRealm.UserPassword);
            Assert.True(login.LoggedIn);

            // Creator here, Reviewer only in the other Application: nothing about this one is open.
            var request = new Uri(PlatformOrigin, $"/api/design/applications/{slug}/entities/Disclosure/storage-switch");
            var single = new Uri(PlatformOrigin, $"/api/admin/storage-switches/{appId}/Disclosure");
            using (var denied = await SendAsync(member, HttpMethod.Post, request))
                Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
            using (var requested = await SendAsync(admin, HttpMethod.Post, request))
                Assert.Equal(HttpStatusCode.Created, requested.StatusCode);
            using (var denied = await SendAsync(member, HttpMethod.Post, new Uri($"{single}/approve")))
                Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
            using (var denied = await member.GetAsync(single))
                Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
            Assert.Equal("Requested", await ScalarAsync<string>(
                "SELECT state FROM records.storage_switches WHERE application_id = $1", appId));

            // The list is Admin only: a Reviewer is refused even in their own Application.
            foreach (var application in new[] { appId, otherId })
                using (var denied = await member.GetAsync(
                           new Uri(PlatformOrigin, $"/api/admin/storage-switches/{application}")))
                    Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        }
        finally
        {
            await host.DisposeAsync();
            await worker.StopAsync();
            await worker.DisposeAsync();
        }
    }

    [Fact]
    public async Task Publish_of_a_switched_entity_is_refused_and_other_publishes_work()
    {
        await new SharedTablesFixture().ResetDataAsync();
        var (worker, host, admin) = await StartHostAndWorkerAsync();
        try
        {
            var (slug, appId) = await SeedAppAsync(admin, RecordStoreModel);
            await ScalarExecuteAsync(
                "INSERT INTO records.storage_switches (application_id, entity, state, requested_by) VALUES ($1, 'Disclosure', 'Done', $1)",
                appId);
            const string changed =
                """{"fields":[{"name":"amount","type":"number","required":true},{"name":"note","type":"string"}]}""";
            const string rows =
                """
                SELECT (SELECT count(*) FROM applications.definition_versions WHERE application_id = $1)
                     + (SELECT count(*) FROM applications.releases WHERE application_id = $1)
                     + (SELECT count(*) FROM records.data_model_versions WHERE application_id = $1)
                """;
            await SaveAsync("DataModel/Disclosure", changed, 1);
            await SaveAsync("Form/main", """{"display":"form","components":[]}""", 0);
            var before = await ScalarAsync<long>(rows, appId);

            using (var refused = await SendAsync(admin, HttpMethod.Post, Design("publish")))
            {
                Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
                var body = JsonDocument.Parse(await refused.Content.ReadAsStringAsync()).RootElement;
                Assert.Equal("storage_switch_started", body.GetProperty("error").GetString());
                Assert.Equal("DataModel", body.GetProperty("kind").GetString());
                Assert.Equal("Disclosure", body.GetProperty("key").GetString());
                Assert.Contains("Disclosure", Assert.Single(body.GetProperty("errors").EnumerateArray()).GetString());
            }
            Assert.Equal(before, await ScalarAsync<long>(rows, appId));

            // With the Data Model as published, the Form alone is published and rolled back.
            await SaveAsync("DataModel/Disclosure", RecordStoreModel, 2);
            using (var published = await SendAsync(admin, HttpMethod.Post, Design("publish")))
                Assert.True(published.StatusCode == HttpStatusCode.OK, await published.Content.ReadAsStringAsync());
            using (var rolledBack = await SendAsync(admin, HttpMethod.Post, Design("rollback"),
                       new { releaseNo = 1, reason = "Not agreed" }))
                Assert.True(rolledBack.StatusCode == HttpStatusCode.OK, await rolledBack.Content.ReadAsStringAsync());
            Assert.Equal(1L, await ScalarAsync<long>(
                "SELECT count(DISTINCT definition) FROM records.data_model_versions WHERE application_id = $1", appId));

            Uri Design(string path) => new(PlatformOrigin, $"/api/design/applications/{slug}/{path}");
            async Task SaveAsync(string definition, string content, int expectedRevision)
            {
                using var saved = await SendAsync(admin, HttpMethod.Put, Design($"definitions/{definition}"),
                    new { content, expectedRevision });
                Assert.True(saved.StatusCode == HttpStatusCode.OK, await saved.Content.ReadAsStringAsync());
            }
        }
        finally
        {
            await host.DisposeAsync();
            await worker.StopAsync();
            await worker.DisposeAsync();
        }
    }

    private async Task<(string Slug, Guid AppId)> SeedAppAsync(HttpClient admin, string model)
    {
        var slug = "s" + Guid.NewGuid().ToString("N")[..12];
        using (var created = await SendAsync(admin, HttpMethod.Post,
                   new Uri(PlatformOrigin, "/api/admin/applications"), new { slug, name = "Switch Target" }))
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        using (var draft = await SendAsync(admin, HttpMethod.Put,
                   new Uri(PlatformOrigin, $"/api/design/applications/{slug}/definitions/DataModel/Disclosure"),
                   new { content = model, expectedRevision = 0 }))
            Assert.Equal(HttpStatusCode.OK, draft.StatusCode);
        using (var published = await SendAsync(admin, HttpMethod.Post,
                   new Uri(PlatformOrigin, $"/api/design/applications/{slug}/publish")))
            Assert.True(published.StatusCode == HttpStatusCode.OK, await published.Content.ReadAsStringAsync());
        var appId = await ScalarAsync<Guid>("SELECT id FROM applications.applications WHERE slug = $1", slug);
        return (slug, appId);
    }

    private async Task<(Microsoft.AspNetCore.Builder.WebApplication Worker, WebApplicationFactory<Program> Host, HttpClient Admin)>
        StartHostAndWorkerAsync()
    {
        var worker = EgxGenesis.Worker.WorkerHost.Build(
        [
            $"--Applications:ConnectionString={ModuleSchemaFixture.ConnectionStringFor("applications")}",
            $"--Access:ConnectionString={ModuleSchemaFixture.ConnectionStringFor("access")}",
            $"--Records:ConnectionString={ModuleSchemaFixture.ConnectionStringFor("records")}",
            $"--Endpoints:ConnectionString={ModuleSchemaFixture.ConnectionStringFor("app")}",
            $"--Audit:ConnectionString={ModuleSchemaFixture.ConnectionStringFor("audit")}",
            $"--Auth:Authority={fixture.Realm.Authority}",
            "--Auth:RequireHttpsMetadata=false",
            "--Platform:RuntimeAudience=egx-api",
            $"--Platform:DdlConnectionString={PostgresTestSettings.DdlConnectionString}",
        ], services => services.RemoveAll<IHostedService>());
        await worker.StartAsync();
        var address = worker.Services.GetRequiredService<IServer>().Features
            .Get<IServerAddressesFeature>()!.Addresses.Single();
        var host = fixture.CreateHost(new Dictionary<string, string?>
        {
            ["Platform:WorkerUrl"] = new Uri(address).ToString(),
            ["Platform:InternalClient:ClientId"] = KeycloakRealm.PlatformInternalClientId,
            ["Platform:InternalClient:ClientSecret"] = KeycloakRealm.PlatformInternalClientSecret,
        }).WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.AddHttpClient(nameof(EgxGenesis.Api.ReleaseRefreshClient))
                .ConfigurePrimaryHttpMessageHandler(() => new OkHandler())));
        var admin = fixture.CreateBrowser(host);
        var login = await KeycloakBrowser.TryLoginAsync(admin, new Uri(PlatformOrigin, "/bff/login"),
            AdminUsername, AdminPassword);
        Assert.True(login.LoggedIn);
        return (worker, host, admin);
    }

    private static async Task<HttpResponseMessage> SendAsync(HttpClient browser, HttpMethod method, Uri url,
        object? body = null)
    {
        using var csrf = await browser.GetAsync(new Uri(url, "/bff/csrf"));
        csrf.EnsureSuccessStatusCode();
        var token = JsonDocument.Parse(await csrf.Content.ReadAsStringAsync())
            .RootElement.GetProperty("token").GetString()!;
        using var request = new HttpRequestMessage(method, url);
        if (body is not null) request.Content = JsonContent.Create(body);
        request.Headers.TryAddWithoutValidation("X-CSRF-Token", token);
        return await browser.SendAsync(request);
    }

    private static async Task<T> ScalarAsync<T>(string sql, params object[] args)
    {
        await using var conn = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        foreach (var arg in args) cmd.Parameters.AddWithValue(arg);
        var value = await cmd.ExecuteScalarAsync();
        return value is null or DBNull ? default! : (T)value;
    }

    private static async Task ScalarExecuteAsync(string sql, params object[] args)
    {
        await using var conn = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        foreach (var arg in args) cmd.Parameters.AddWithValue(arg);
        await cmd.ExecuteNonQueryAsync();
    }

    private sealed class OkHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
    }
}
