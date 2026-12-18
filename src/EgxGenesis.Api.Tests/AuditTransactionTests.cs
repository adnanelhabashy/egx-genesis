using EgxGenesis.Api.Tests;
using EgxGenesis.Modules.Audit;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

public sealed class AuditTransactionFixture : IAsyncLifetime
{
    public string DatabaseName { get; } = $"egx_p220_{Guid.NewGuid():N}";

    public string AdminConnectionString => WithDatabase(PostgresTestSettings.AdminConnectionString);
    public string DeployConnectionString => WithDatabase(PostgresTestSettings.DeployConnectionString);
    public string AppConnectionString => WithDatabase(ModuleSchemaFixture.ConnectionStringFor("app"));
    public string ReaderConnectionString => WithDatabase(AuditFixture.ReaderConnectionString);

    public string ConnectionStringFor(string module) =>
        WithDatabase(ModuleSchemaFixture.ConnectionStringFor(module));

    private string WithDatabase(string connectionString) =>
        new NpgsqlConnectionStringBuilder(connectionString) { Database = DatabaseName }.ConnectionString;

    public async Task InitializeAsync()
    {
        await using (var admin = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString))
        {
            await admin.OpenAsync();
            await using var create = new NpgsqlCommand($"CREATE DATABASE {DatabaseName}", admin);
            await create.ExecuteNonQueryAsync();
        }

        try
        {
            await PostgresBootstrap.ApplyAsync(DatabaseName);
            await EgxGenesis.Worker.MigrationRunner.ApplyAsync(DeployConnectionString);
        }
        catch
        {
            await DisposeAsync();
            throw;
        }
    }

    public async Task DisposeAsync()
    {
        await using var admin = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await admin.OpenAsync();
        await using var drop = new NpgsqlCommand(
            $"DROP DATABASE IF EXISTS {DatabaseName} WITH (FORCE)", admin);
        await drop.ExecuteNonQueryAsync();
    }
}

[Collection("Postgres")]
public sealed class AuditTransactionTests(AuditTransactionFixture db) : IClassFixture<AuditTransactionFixture>
{
    private static readonly string[] AppendingRoles =
    [
        "egx_applications", "egx_access", "egx_records", "egx_workflows",
        "egx_rules", "egx_integrations", "egx_endpoints", "egx_reporting",
        // #99: the worker's retired-field cleanup drops the column and appends its audit row in one transaction.
        "egx_ddl",
    ];

    [Fact]
    public async Task App_login_cannot_reach_the_audit_table()
    {
        await using var conn = new NpgsqlConnection(db.AppConnectionString);
        await conn.OpenAsync();
        foreach (var sql in new[]
        {
            "SET ROLE egx_audit",
            "INSERT INTO audit.audit_records (event_type, actor, details) VALUES ('probe', 'probe', '{}'::jsonb)",
            "SELECT count(*) FROM audit.audit_records",
            "SELECT audit.append('probe', 'probe', '{}'::jsonb)",
        })
        {
            var denied = await Assert.ThrowsAsync<PostgresException>(
                () => new NpgsqlCommand(sql, conn).ExecuteNonQueryAsync());
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, denied.SqlState);
        }
    }

    [Fact]
    public async Task Only_granted_roles_can_append()
    {
        await using var conn = new NpgsqlConnection(db.AdminConnectionString);
        await conn.OpenAsync();
        foreach (var role in AppendingRoles)
        {
            await using var cmd = new NpgsqlCommand(
                "SELECT has_function_privilege($1, 'audit.append(text,text,jsonb)', 'EXECUTE')", conn);
            cmd.Parameters.AddWithValue(role);
            Assert.True((bool)(await cmd.ExecuteScalarAsync())!, role);
        }

        foreach (var role in new[]
        {
            "egx_audit", "egx_deploy", "egx_app",
            "egx_audit_reader",
        })
        {
            await using var cmd = new NpgsqlCommand(
                "SELECT has_function_privilege($1, 'audit.append(text,text,jsonb)', 'EXECUTE')", conn);
            cmd.Parameters.AddWithValue(role);
            Assert.False((bool)(await cmd.ExecuteScalarAsync())!, role);
        }

        await using var grants = new NpgsqlCommand(
            """
            SELECT pg_get_userbyid(acl.grantee)
            FROM pg_proc p
            JOIN pg_roles owner ON owner.oid = p.proowner
            CROSS JOIN LATERAL aclexplode(p.proacl) acl
            WHERE p.oid = 'audit.append(text,text,jsonb)'::regprocedure
              AND acl.grantee <> p.proowner
              AND acl.privilege_type = 'EXECUTE'
            """, conn);
        var grantees = new List<string>();
        await using (var reader = await grants.ExecuteReaderAsync())
            while (await reader.ReadAsync())
                grantees.Add(reader.GetString(0));

        Assert.Equal(AppendingRoles.Order(), grantees.Order());

        await using var definition = new NpgsqlCommand(
            """
            SELECT pg_get_userbyid(p.proowner), p.prosecdef, p.proconfig::text
            FROM pg_proc p
            WHERE p.oid = 'audit.append(text,text,jsonb)'::regprocedure
            """, conn);
        await using var defReader = await definition.ExecuteReaderAsync();
        Assert.True(await defReader.ReadAsync());
        Assert.Equal("egx_migrator", defReader.GetString(0));
        Assert.True(defReader.GetBoolean(1));
        Assert.Contains("search_path=pg_catalog", defReader.GetString(2));
    }

    [Fact]
    public async Task Append_invisible_before_commit()
    {
        await using var conn = new NpgsqlConnection(db.AppConnectionString);
        await conn.OpenAsync();
        await using var tx = await conn.BeginTransactionAsync();
        await using (var role = new NpgsqlCommand("SET LOCAL ROLE egx_records", conn, tx))
            await role.ExecuteNonQueryAsync();

        var seq = await Audit(db.ConnectionStringFor("app")).RecordAsync(
            conn, tx, new AuditEvent("task.completed", "user-1", Details(("application", "hr"))));
        Assert.True(seq > 0);

        Assert.Equal(1L, await ScalarAsync<long>(conn, tx,
            """
            SELECT count(*) FROM pg_locks
            WHERE locktype = 'advisory' AND classid = 0 AND objid = 580001
              AND granted AND pid = pg_backend_pid()
            """));
        Assert.Equal(0L, await AdminScalarAsync<long>(
            "SELECT count(*) FROM audit.audit_records WHERE seq = $1", seq));

        await tx.CommitAsync();
        Assert.Equal(1L, await AdminScalarAsync<long>(
            "SELECT count(*) FROM audit.audit_records WHERE seq = $1", seq));
    }

    [Fact]
    public async Task Occurred_at_follows_the_lock()
    {
        await using var conn = new NpgsqlConnection(db.AppConnectionString);
        await conn.OpenAsync();
        await using var tx = await conn.BeginTransactionAsync();
        await using (var role = new NpgsqlCommand("SET LOCAL ROLE egx_workflows", conn, tx))
            await role.ExecuteNonQueryAsync();
        await using (var delay = new NpgsqlCommand("SELECT pg_sleep(0.05)", conn, tx))
            await delay.ExecuteNonQueryAsync();

        var before = await ScalarAsync<DateTime>(conn, tx, "SELECT clock_timestamp()");
        var txStartedAt = await ScalarAsync<DateTime>(conn, tx, "SELECT now()");
        var seq = await Audit(db.ConnectionStringFor("app")).RecordAsync(
            conn, tx, new AuditEvent("task.resumed", "user-2", Details(("application", "hr"))));
        await tx.CommitAsync();

        var occurredAt = await AdminScalarAsync<DateTime>(
            "SELECT occurred_at FROM audit.audit_records WHERE seq = $1", seq);
        Assert.True(occurredAt >= before, $"occurred_at {occurredAt:o} precedes lock acquisition {before:o}");
        Assert.True(occurredAt > txStartedAt);
        Assert.Empty(await AuditChainVerifier.VerifyAsync(db.ReaderConnectionString));
    }

    [Fact]
    public async Task Failed_action_rolls_back_the_append()
    {
        await using var isolated = new AuditTransactionFixture();
        await isolated.InitializeAsync();
        var applicationId = Guid.NewGuid();
        var recordId = Guid.NewGuid();
        await using (var admin = new NpgsqlConnection(isolated.AdminConnectionString))
        {
            await admin.OpenAsync();
            await using var seed = new NpgsqlCommand(
                "INSERT INTO records.business_records (id, application_id, data) VALUES ($1, $2, '{}'::jsonb)",
                admin);
            seed.Parameters.AddWithValue(recordId);
            seed.Parameters.AddWithValue(applicationId);
            await seed.ExecuteNonQueryAsync();
        }

        await using (var conn = new NpgsqlConnection(isolated.AppConnectionString))
        {
            await conn.OpenAsync();
            await using var tx = await conn.BeginTransactionAsync();
            await using (var scope = new NpgsqlCommand(
                "SELECT set_config('app.application_id', $1, true), set_config('app.partner_mode', 'internal', true)",
                conn, tx))
            {
                scope.Parameters.AddWithValue(applicationId.ToString());
                await scope.ExecuteNonQueryAsync();
            }
            await using (var role = new NpgsqlCommand("SET LOCAL ROLE egx_records", conn, tx))
                await role.ExecuteNonQueryAsync();

            var seq = await Audit(isolated.ConnectionStringFor("app")).RecordAsync(
                conn, tx, new AuditEvent("record.updated", "user-1", Details(("application", "hr"))));
            var duplicate = await Assert.ThrowsAsync<PostgresException>(() => InsertDuplicateAsync());
            Assert.Equal(PostgresErrorCodes.UniqueViolation, duplicate.SqlState);
            await tx.RollbackAsync();
            Assert.Equal(0L, await CountInAsync(isolated, "SELECT count(*) FROM audit.audit_records WHERE seq = $1", seq));

            async Task InsertDuplicateAsync()
            {
                await using var insert = new NpgsqlCommand(
                    "INSERT INTO records.business_records (id, application_id, data) VALUES ($1, $2, '{}'::jsonb)",
                    conn, tx);
                insert.Parameters.AddWithValue(recordId);
                insert.Parameters.AddWithValue(applicationId);
                await insert.ExecuteNonQueryAsync();
            }
        }

        Assert.Equal(1L, await CountInAsync(isolated, "SELECT count(*) FROM records.business_records WHERE id = $1", recordId));
    }

    private static IAudit Audit(string connectionString) => new ServiceCollection()
        .AddAuditModule(_ => connectionString)
        .BuildServiceProvider()
        .GetRequiredService<IAudit>();

    private static IReadOnlyDictionary<string, string?> Details(params (string Key, string Value)[] pairs) =>
        pairs.ToDictionary(pair => pair.Key, pair => (string?)pair.Value);

    private static async Task<T> ScalarAsync<T>(NpgsqlConnection conn, NpgsqlTransaction tx, string sql)
    {
        await using var cmd = new NpgsqlCommand(sql, conn, tx);
        return (T)(await cmd.ExecuteScalarAsync())!;
    }

    private static async Task<long> CountInAsync(AuditTransactionFixture fixture, string sql, object id)
    {
        await using var conn = new NpgsqlConnection(fixture.AdminConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue(id);
        return (long)(await cmd.ExecuteScalarAsync())!;
    }

    private async Task<T> AdminScalarAsync<T>(string sql, params object[] parameters)
    {
        await using var conn = new NpgsqlConnection(db.AdminConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        foreach (var parameter in parameters) cmd.Parameters.AddWithValue(parameter);
        return (T)(await cmd.ExecuteScalarAsync())!;
    }
}
