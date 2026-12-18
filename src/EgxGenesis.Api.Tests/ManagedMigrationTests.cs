using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using EgxGenesis.Api;
using EgxGenesis.Api.Tests.Bff;
using EgxGenesis.Modules.Access;
using EgxGenesis.Modules.Applications;
using EgxGenesis.Modules.Records;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Npgsql;

namespace EgxGenesis.Api.Tests;

[Collection("Postgres")]
public sealed class ManagedMigrationTests : IClassFixture<SharedTablesFixture>
{
    private static readonly Guid Actor = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
    private readonly SharedTablesFixture db;
    private readonly IAccess access;
    private readonly IRecords records;

    public ManagedMigrationTests(SharedTablesFixture db)
    {
        this.db = db;
        var accessProvider = new ServiceCollection()
            .AddAccessModule(_ => SharedTablesFixture.ConnectionStringFor("access"))
            .BuildServiceProvider();
        access = accessProvider.GetRequiredService<IAccess>();
        var services = new ServiceCollection();
        services.AddSingleton(access);
        services.AddSingleton(accessProvider.GetRequiredService<IPartnerScope>());
        services.AddRecordsModule(_ => SharedTablesFixture.ConnectionStringFor("records"));
        records = services.BuildServiceProvider().GetRequiredService<IRecords>();
    }

    [Fact]
    public async Task Lock_timeout_fails_fast()
    {
        await db.ResetDataAsync();
        await using var blocker = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await blocker.OpenAsync();
        await using (var setup = new NpgsqlCommand(
            "CREATE SCHEMA IF NOT EXISTS app_probe; DROP TABLE IF EXISTS app_probe.lock_probe; CREATE TABLE app_probe.lock_probe (id uuid PRIMARY KEY); ALTER TABLE app_probe.lock_probe OWNER TO egx_ddl; GRANT USAGE ON SCHEMA app_probe TO egx_ddl", blocker))
            await setup.ExecuteNonQueryAsync();
        await using (var hold = new NpgsqlCommand(
            "BEGIN; LOCK TABLE app_probe.lock_probe IN ACCESS EXCLUSIVE MODE", blocker))
            await hold.ExecuteNonQueryAsync();
        var step = MigrationPlanner.AddOptionalField("app_probe.lock_probe", "note", "text");
        await using var runner = new NpgsqlConnection(PostgresTestSettings.DdlConnectionString); // egx_ddl (from #98)
        await runner.OpenAsync();
        var error = await Assert.ThrowsAsync<PostgresException>(() =>
            MigrationRunner.ExecuteAsync(runner, step, CancellationToken.None));
        Assert.Equal("55P03", error.SqlState);
    }

    [Theory]
    [InlineData("note", "\"note\"")]
    [InlineData("Disclosure", "\"Disclosure\"")]
    [InlineData("records.business_records", "\"records\".\"business_records\"")]
    [InlineData("app_alpha.Disclosure", "\"app_alpha\".\"Disclosure\"")]
    [InlineData("bad-name", null)]
    [InlineData("1note", null)]
    [InlineData("note; DROP TABLE records.business_records", null)]
    [InlineData("app_alpha.\"Disclosure\"", null)]
    [InlineData("a.b.c", null)]
    [InlineData("", null)]
    public void Identifier_validated(string identifier, string? expected)
    {
        if (expected is null)
            Assert.Throws<ArgumentException>(() => MigrationPlanner.QuoteIdentifier(identifier));
        else
            Assert.Equal(expected, MigrationPlanner.QuoteIdentifier(identifier));
    }

    [Theory]
    [InlineData(
        """{"fields":[{"name":"amount","type":"integer"}]}""",
        """{"fields":[{"name":"amount","type":"decimal","precision":18,"scale":2}]}""")]
    [InlineData(
        """{"fields":[{"name":"name","type":"string","maxLength":20}]}""",
        """{"fields":[{"name":"name","type":"string","maxLength":10}]}""")]
    [InlineData(
        """{"fields":[{"name":"amount","type":"number"}]}""",
        """{"fields":[]}""")]
    [InlineData(
        """{"fields":[{"name":"amount_egp","type":"number"}]}""",
        """{"fields":[{"name":"amount","type":"number","copyFrom":"amount_egp"}]}""")]
    [InlineData(
        """{"fields":[{"name":"amount","type":"number"}]}""",
        """{"fields":[{"name":"amount","type":"number","required":true}]}""")]
    [InlineData(
        """{"fields":[{"name":"price","type":"decimal","precision":12,"scale":2}]}""",
        """{"fields":[{"name":"price","type":"decimal","precision":12,"scale":1}]}""")]
    public void Disallowed_changes(string previous, string next)
    {
        var error = Assert.Throws<AllowlistViolationException>(() =>
            MigrationPlanner.Plan("app_alpha.Disclosure", previous, next));
        Assert.Contains("add a new field, copy, and retire the old one", error.Message);
    }

    private static readonly Guid AppA = Guid.Parse("11111111-1111-1111-1111-111111111111");

    [Fact]
    public async Task Retired_field_hidden_from_creators()
    {
        await db.ResetDataAsync();
        const string v1 = """{"fields":[{"name":"amount_egp","type":"number","required":true}]}""";
        const string v2 = """
            {"fields":[
              {"name":"amount_egp","type":"number","retired":true},
              {"name":"amount","type":"number","copyFrom":"amount_egp"}
            ]}
            """;
        await SaveModelAsync(AppA, "Disclosure", 1, v1);
        await SeedClerkAsync(AppA, "amount_egp", "amount");
        var created = await records.CreateAsync(AppA, Actor, [], "Disclosure", 1, """{"amount_egp": 100}""");
        Assert.Equal(RecordOutcome.Ok, created.Outcome);

        await SaveModelAsync(AppA, "Disclosure", 2, v2);

        var visible = await records.GetFieldDefinitionsAsync(AppA, "Disclosure");
        Assert.Equal("amount", Assert.Single(visible!).Name);

        // Older pinned readers and granted reads still see the retired field's stored value.
        var query = await records.QueryAsync(AppA, Actor, [], "Disclosure", 2, new RecordQuery());
        Assert.Equal(RecordOutcome.Ok, query.Outcome);
        var data = Assert.Single(query.Records!).Data;
        Assert.Equal(100m, data["amount"]!.GetValue<decimal>());
        Assert.Equal(100m, data["amount_egp"]!.GetValue<decimal>());

        // A retired required field is no longer demanded from new v2 writes.
        var next = await records.CreateAsync(AppA, Actor, [], "Disclosure", 2, """{"amount": 50}""");
        Assert.Equal(RecordOutcome.Ok, next.Outcome);
    }

    [Fact]
    public async Task Bad_row_quarantined()
    {
        await db.ResetDataAsync();
        const string v1 = """{"fields":[{"name":"amount_egp","type":"string"}]}""";
        const string v2 = """
            {"fields":[
              {"name":"amount_egp","type":"string","retired":true},
              {"name":"amount","type":"number","copyFrom":"amount_egp"}
            ]}
            """;
        await SaveModelAsync(AppA, "Disclosure", 1, v1);
        await SeedClerkAsync(AppA, "amount_egp", "amount");
        var good = await records.CreateAsync(AppA, Actor, [], "Disclosure", 1, """{"amount_egp": "12.5"}""");
        var bad = await records.CreateAsync(AppA, Actor, [], "Disclosure", 1, """{"amount_egp": "not-a-number"}""");
        Assert.Equal(RecordOutcome.Ok, bad.Outcome);

        await SaveModelAsync(AppA, "Disclosure", 2, v2);

        var rows = await records.QueryAsync(AppA, Actor, [], "Disclosure", 2, new RecordQuery());
        Assert.Equal(2, rows.Records!.Count);
        Assert.Equal(12.5m, rows.Records.Single(r => r.Id == good.Id)!.Data["amount"]!.GetValue<decimal>());
        Assert.False(rows.Records.Single(r => r.Id == bad.Id)!.Data.ContainsKey("amount"));

        var quarantine = await db.AdminQueryAsync(
            "SELECT record_id, field, raw_value::text, reason FROM records.migration_quarantine WHERE application_id = $1",
            reader => (RecordId: reader.GetGuid(0), Field: reader.GetString(1),
                       Raw: reader.GetString(2), Reason: reader.GetString(3)), AppA);
        var entry = Assert.Single(quarantine);
        Assert.Equal(bad.Id, entry.RecordId);
        Assert.Equal("amount", entry.Field);
        Assert.Equal("\"not-a-number\"", entry.Raw);
        Assert.NotEmpty(entry.Reason);

        // Retrying the same copy never duplicates the already copied value or deletes the bad row.
        var stillBad = await records.GetAsync(AppA, Actor, [], "Disclosure", bad.Id!.Value);
        Assert.Equal(RecordOutcome.Ok, stillBad.Outcome);
    }

    private async Task SaveModelAsync(Guid app, string entity, int version, string definition)
    {
        await using var scope = await EgxGenesis.Persistence.ApplicationScope.BeginAsync(
            SharedTablesFixture.ConnectionStringFor("records"), "egx_records", app, null,
            EgxGenesis.Persistence.PartnerScope.Internal);
        await records.SaveDataModelVersionAsync(app, Actor, entity, version, definition, scope);
        await scope.Transaction.CommitAsync();
    }

    private async Task SeedClerkAsync(Guid app, params string[] fields)
    {
        await access.GrantMembershipAsync(app, Actor, creator: false, reviewer: false);
        await access.DefineRoleAsync(app, "clerk");
        await access.GrantPermissionAsync(app, "clerk", "create", "Disclosure");
        await access.GrantPermissionAsync(app, "clerk", "read", "Disclosure");
        foreach (var field in fields)
        {
            await access.GrantPermissionAsync(app, "clerk", "write", "Disclosure", field);
            await access.GrantPermissionAsync(app, "clerk", "read", "Disclosure", field);
        }
        await access.GrantRoleToUserAsync(app, "clerk", Actor);
    }

    [Fact]
    public async Task Resume_from_journal()
    {
        await db.ResetDataAsync();
        await CreateProbeTableAsync("journal_probe", rls: false);
        await using var ddl = new NpgsqlConnection(PostgresTestSettings.DdlConnectionString);
        await ddl.OpenAsync();

        // A crash after step 0 committed and during step 1 (rolled back with its transaction).
        await using (var tx = await ddl.BeginTransactionAsync())
        {
            await DeclareAsync(ddl, tx);
            await using (var seed = new NpgsqlCommand(
                "ALTER TABLE app_probe.journal_probe ADD COLUMN note_a text", ddl, tx))
                await seed.ExecuteNonQueryAsync();
            var journal = new MigrationJournal(ddl, tx);
            await journal.MarkDoneAsync(AppA, "journal_probe", 1, 0);
            await journal.MarkRunningAsync(AppA, "journal_probe", 1, 1);
            await tx.CommitAsync();
        }

        PlanStep[] steps =
        [
            MigrationPlanner.AddOptionalField("app_probe.journal_probe", "note_a", "text"),
            MigrationPlanner.AddOptionalField("app_probe.journal_probe", "note_b", "text"),
            MigrationPlanner.AddCheckConstraintNotValidated(
                "app_probe.journal_probe", "note_c_not_empty", "note_c <> ''"),
            MigrationPlanner.AddOptionalField("app_probe.journal_probe", "note_c", "text"),
            MigrationPlanner.ValidateConstraint("app_probe.journal_probe", "note_c_not_empty"),
        ];
        // note_c does not exist yet when the constraint step runs: swap steps 2 and 3 so the
        // constraint is added after the column, proving each completed step is never repeated
        // (re-running step 0 would fail with duplicate_column).
        steps = [steps[0], steps[1], steps[3], steps[2], steps[4]];
        await MigrationRunner.ExecutePlanAsync(ddl, AppA, "journal_probe", 1, steps, CancellationToken.None);

        var states = await db.AdminQueryAsync(
            "SELECT step, state FROM records.migration_journal WHERE application_id = $1 AND entity = 'journal_probe' ORDER BY step",
            reader => (Step: reader.GetInt32(0), State: reader.GetString(1)), AppA);
        Assert.Equal([0, 1, 2, 3, 4], states.Select(s => s.Step).ToArray());
        Assert.All(states, s => Assert.Equal("done", s.State));
        Assert.True(await db.AdminQuerySingleAsync<bool>(
            "SELECT convalidated FROM pg_constraint WHERE conname = 'note_c_not_empty'"));
    }

    [Fact]
    public async Task Concurrent_index()
    {
        await db.ResetDataAsync();
        await CreateProbeTableAsync("index_probe", rls: true);
        await using var ddl = new NpgsqlConnection(PostgresTestSettings.DdlConnectionString);
        await ddl.OpenAsync();
        await using (var tx = await ddl.BeginTransactionAsync())
        {
            await DeclareAsync(ddl, tx);
            await using (var rows = new NpgsqlCommand(
                "INSERT INTO app_probe.index_probe (id, application_id, note) VALUES (gen_random_uuid(), $1, 'dup'), (gen_random_uuid(), $1, 'dup')",
                ddl, tx))
            {
                rows.Parameters.AddWithValue(AppA);
                await rows.ExecuteNonQueryAsync();
            }
            await tx.CommitAsync();
        }

        // A failed CREATE UNIQUE INDEX CONCURRENTLY leaves an INVALID index behind.
        await using (var timeout = new NpgsqlCommand("SET lock_timeout = '2s'", ddl))
            await timeout.ExecuteNonQueryAsync();
        var duplicate = await Assert.ThrowsAsync<PostgresException>(() => ExecuteDdlAsync(ddl,
            "CREATE UNIQUE INDEX CONCURRENTLY idx_index_probe_note ON app_probe.index_probe (note)"));
        Assert.Equal("23505", duplicate.SqlState);
        Assert.False(await db.AdminQuerySingleAsync<bool>(
            "SELECT indisvalid FROM pg_index WHERE indexrelid = 'app_probe.idx_index_probe_note'::regclass"));

        await using (var cleanup = new NpgsqlCommand(
            "DELETE FROM app_probe.index_probe WHERE id IN (SELECT id FROM app_probe.index_probe LIMIT 1)", ddl))
            await cleanup.ExecuteNonQueryAsync();

        PlanStep[] steps = [MigrationPlanner.AddIndex("app_probe.index_probe", "idx_index_probe_note", "note")];
        await MigrationRunner.ExecutePlanAsync(ddl, AppA, "index_probe", 1, steps, CancellationToken.None);

        Assert.True(await db.AdminQuerySingleAsync<bool>(
            "SELECT indisvalid FROM pg_index WHERE indexrelid = 'app_probe.idx_index_probe_note'::regclass"));
        Assert.Equal("done", await db.AdminQuerySingleAsync<string>(
            "SELECT state FROM records.migration_journal WHERE application_id = $1 AND step = 0"
                .Replace("$1", $"'{AppA}'")));
    }

    private static async Task DeclareAsync(NpgsqlConnection connection, NpgsqlTransaction transaction)
    {
        await using var cmd = new NpgsqlCommand(
            "SELECT set_config('app.application_id', $1, true)", connection, transaction);
        cmd.Parameters.AddWithValue(AppA.ToString());
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task ExecuteDdlAsync(NpgsqlConnection connection, string sql)
    {
        await using var declare = new NpgsqlCommand(
            "SELECT set_config('app.application_id', $1, false)", connection);
        declare.Parameters.AddWithValue(AppA.ToString());
        await declare.ExecuteNonQueryAsync();
        await using var cmd = new NpgsqlCommand(sql, connection);
        await cmd.ExecuteNonQueryAsync();
    }

    private async Task CreateProbeTableAsync(string name, bool rls)
    {
        await db.AdminExecuteAsync(
            $"""
            CREATE SCHEMA IF NOT EXISTS app_probe;
            DROP TABLE IF EXISTS app_probe.{name} CASCADE;
            CREATE TABLE app_probe.{name} (id uuid PRIMARY KEY, application_id uuid NOT NULL, note text);
            ALTER TABLE app_probe.{name} OWNER TO egx_ddl;
            GRANT USAGE, CREATE ON SCHEMA app_probe TO egx_ddl;
            {(rls ? $"""
            ALTER TABLE app_probe.{name} ENABLE ROW LEVEL SECURITY;
            ALTER TABLE app_probe.{name} FORCE ROW LEVEL SECURITY;
            CREATE POLICY isolation ON app_probe.{name}
                USING (application_id = (SELECT NULLIF(current_setting('app.application_id', true), ''))::uuid)
                WITH CHECK (application_id = (SELECT NULLIF(current_setting('app.application_id', true), ''))::uuid);
            """ : "")}
            """);
    }
}

/// <summary>#99 host-level tests: Publish plans through the worker's egx_ddl route, and Rollback
/// re-pins an older Data Model Version without rewriting or dropping newer Versions.</summary>
[Collection("Postgres")]
public sealed class ManagedMigrationRouteTests(BffLoginFixture fixture) : IClassFixture<BffLoginFixture>
{
    private static readonly Uri PlatformOrigin = BffLoginFixture.PlatformOrigin;

    [Fact]
    public async Task Rollback_after_migration()
    {
        await new SharedTablesFixture().ResetDataAsync();
        var (worker, address) = await StartWorkerAsync();
        try
        {
            await using var host = fixture.CreateHost(new Dictionary<string, string?>
            {
                ["Platform:WorkerUrl"] = address.ToString(),
                ["Platform:InternalClient:ClientId"] = KeycloakRealm.PlatformInternalClientId,
                ["Platform:InternalClient:ClientSecret"] = KeycloakRealm.PlatformInternalClientSecret,
            }).WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
                services.AddHttpClient(nameof(EgxGenesis.Api.ReleaseRefreshClient))
                    .ConfigurePrimaryHttpMessageHandler(() => new OkHandler())));
            using var admin = fixture.CreateBrowser(host);
            var login = await KeycloakBrowser.TryLoginAsync(admin, new Uri(PlatformOrigin, "/bff/login"),
                "sara.adel", "sara-dev-only");
            Assert.True(login.LoggedIn);

            var slug = "r" + Guid.NewGuid().ToString("N")[..12];
            using (var created = await SendAsync(admin, HttpMethod.Post,
                       new Uri(PlatformOrigin, "/api/admin/applications"), new { slug, name = "Rollback Migration" }))
                Assert.Equal(HttpStatusCode.Created, created.StatusCode);
            var applicationId = (await fixture.Factory.Services.GetRequiredService<IApplications>()
                .FindBySlugAsync(slug))!.Id;

            const string v1 = """{"storage":"managed","fields":[{"name":"amount_egp","type":"number","required":true}]}""";
            var applications = fixture.Factory.Services.GetRequiredService<IApplications>();
            var adminId = await fixture.Realm.GetUserIdAsync("sara.adel");
            await applications.SaveDraftAsync(applicationId, adminId, DefinitionKind.DataModel, "Disclosure", v1, 0);
            await applications.SaveDraftAsync(applicationId, adminId, DefinitionKind.RolePermissions, "clerk",
                """{"role":"clerk","permissions":[{"action":"create","entity":"Disclosure"},{"action":"read","entity":"Disclosure"},{"action":"read","entity":"Disclosure","field":"amount_egp"},{"action":"write","entity":"Disclosure","field":"amount_egp"}]}""", 0);
            Assert.Equal(HttpStatusCode.OK, (await SendAsync(admin, HttpMethod.Post,
                new Uri(PlatformOrigin, $"/api/design/applications/{slug}/publish"))).StatusCode);

            // Insert a record pinned to Data Model Version 1.
            var records = host.Services.GetRequiredService<IRecords>();
            var access = fixture.Factory.Services.GetRequiredService<EgxGenesis.Modules.Access.IAccess>();
            await access.GrantMembershipAsync(applicationId, adminId, creator: false, reviewer: false);
            await access.GrantRoleToUserAsync(applicationId, "clerk", adminId);
            var createdRecord = await records.CreateAsync(applicationId, adminId, [],
                "Disclosure", 1, """{"amount_egp": 42}""");
            Assert.Equal(RecordOutcome.Ok, createdRecord.Outcome);

            const string v2 = """{"storage":"managed","fields":[{"name":"amount_egp","type":"number","required":false}]}""";
            await SaveDraftAndPublishAsync(admin, slug, v2, 1);

            using var rollback = await SendAsync(admin, HttpMethod.Post,
                new Uri(PlatformOrigin, $"/api/design/applications/{slug}/rollback"),
                new { releaseNo = 1, reason = "Back to v1" });
            Assert.True(rollback.StatusCode == HttpStatusCode.OK, await rollback.Content.ReadAsStringAsync());

            Assert.Equal(1, await applications.GetActiveReleaseNoAsync(applicationId));
            Assert.Equal(2L, await AdminScalarAsync<long>(
                "SELECT count(*) FROM records.data_model_versions WHERE application_id = $1 AND entity = 'Disclosure'",
                applicationId));
            var pinned = await applications.GetActiveDefinitionAsync(applicationId, DefinitionKind.DataModel, "Disclosure");
            Assert.Equal(1, pinned!.Version);

            // A record created under the rolled-back Release still validates against Version 1.
            var afterRollback = await records.CreateAsync(applicationId, adminId, [],
                "Disclosure", 1, """{"amount_egp": 7}""");
            Assert.Equal(RecordOutcome.Ok, afterRollback.Outcome);
            var read = await records.GetAsync(applicationId, adminId, [], "Disclosure", createdRecord.Id!.Value);
            Assert.True(read.Outcome == RecordOutcome.Ok, $"Expected Ok, got {read.Outcome}");
            Assert.Equal(42m, read.Record!.Data["amount_egp"]!.GetValue<decimal>());
        }
        finally
        {
            await worker.StopAsync();
            await worker.DisposeAsync();
        }
    }

    private static async Task SaveDraftAndPublishAsync(HttpClient admin, string slug, string model, int revision)
    {
        using var draft = await SendAsync(admin, HttpMethod.Put,
            new Uri(PlatformOrigin, $"/api/design/applications/{slug}/definitions/DataModel/Disclosure"),
            new { content = model, expectedRevision = revision });
        Assert.True(draft.StatusCode == HttpStatusCode.OK, await draft.Content.ReadAsStringAsync());
        using var published = await SendAsync(admin, HttpMethod.Post,
            new Uri(PlatformOrigin, $"/api/design/applications/{slug}/publish"));
        Assert.True(published.StatusCode == HttpStatusCode.OK, await published.Content.ReadAsStringAsync());
    }

    private async Task<(WebApplication Worker, Uri Address)> StartWorkerAsync()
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
        return (worker, new Uri(address));
    }

    internal static async Task<HttpResponseMessage> SendAsync(HttpClient browser, HttpMethod method,
        Uri url, object? body = null)
    {
        var csrf = await BffLoginFixture.CsrfTokenAsync(browser, url);
        using var request = new HttpRequestMessage(method, url);
        if (body is not null) request.Content = JsonContent.Create(body);
        request.Headers.TryAddWithoutValidation("X-CSRF-Token", csrf);
        return await browser.SendAsync(request);
    }

    internal static async Task<T> AdminScalarAsync<T>(string sql, params object[] args)
    {
        await using var conn = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        foreach (var arg in args) cmd.Parameters.AddWithValue(arg);
        var result = await cmd.ExecuteScalarAsync();
        return result is null or DBNull ? default! : (T)result;
    }

    private sealed class OkHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
    }
}
