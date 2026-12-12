using EgxGenesis.Api.Tests;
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
        "egx_rules", "egx_integrations", "egx_endpoints",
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
            "egx_ddl", "egx_reporting", "egx_audit_reader",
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
    }
}
