using Npgsql;

// Builds the ADR-0005 role split against the real PostgreSQL from compose.yml, then hands
// the tests a runtime connection that always runs inside a transaction declaring its
// Application with SET LOCAL (spec §7 gate P6). Objects are recreated per run so the
// tests are re-runnable. Connection strings use the throwaway dev credentials from
// compose.yml as-is; overriding them via .env will break these tests (docs/dev-setup.md).
public sealed class RlsFixture : IAsyncLifetime
{
    public static readonly Guid AppA = Guid.Parse("11111111-1111-1111-1111-111111111111");
    public static readonly Guid AppB = Guid.Parse("22222222-2222-2222-2222-222222222222");

    private const string RuntimePassword = "egx-runtime-dev-only";

    private const string AdminConnectionString =
        "Host=localhost;Port=5432;Username=egx;Password=egx-dev-only;Database=egx_genesis";

    public static readonly string RuntimeConnectionString =
        $"Host=localhost;Port=5432;Username=egx_runtime;Password={RuntimePassword};Database=egx_genesis";

    // Every table under test: the shared Record Store stand-in and the per-Application
    // Managed Tables. All get the same RLS treatment.
    private static readonly string[] IsolatedTables =
        ["platform.records", "app_a.purchase_request", "app_b.purchase_request"];

    public static Guid NewId() => Guid.NewGuid();

    public async Task InitializeAsync()
    {
        await using var conn = new NpgsqlConnection(AdminConnectionString);
        await conn.OpenAsync();
        await using (var reset = new NpgsqlCommand(
            $"""
            DROP SCHEMA IF EXISTS app_a CASCADE;
            DROP SCHEMA IF EXISTS app_b CASCADE;
            DROP SCHEMA IF EXISTS platform CASCADE;
            -- Database-level grants to a role block DROP ROLE, so revoke before drop.
            -- CREATE SCHEMA needs CREATE on the database; SET ROLE drops superuser rights.
            DO $$
            BEGIN
                IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'egx_migrator') THEN
                    REVOKE CREATE ON DATABASE egx_genesis FROM egx_migrator;
                END IF;
                IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'egx_runtime') THEN
                    REVOKE CONNECT ON DATABASE egx_genesis FROM egx_runtime;
                    DROP ROLE egx_runtime;
                END IF;
            END $$;
            DROP ROLE IF EXISTS egx_migrator;
            CREATE ROLE egx_migrator NOLOGIN;
            CREATE ROLE egx_runtime LOGIN PASSWORD '{RuntimePassword}' NOBYPASSRLS;
            GRANT CREATE ON DATABASE egx_genesis TO egx_migrator;
            GRANT CONNECT ON DATABASE egx_genesis TO egx_runtime;
            """, conn))
        {
            await reset.ExecuteNonQueryAsync();
        }

        // The migration role owns every table and schema; the runtime role owns nothing.
        // Platform tables live in their own schema (module schemas in Phase 1), because
        // PG 15+ withholds CREATE on the public schema from non-owners.
        var rls = string.Join('\n', IsolatedTables.Select(table =>
            $"""
            ALTER TABLE {table} ENABLE ROW LEVEL SECURITY;
            ALTER TABLE {table} FORCE ROW LEVEL SECURITY;
            CREATE POLICY isolation ON {table}
                USING (application_id = (SELECT NULLIF(current_setting('app.application_id', true), ''))::uuid)
                WITH CHECK (application_id = (SELECT NULLIF(current_setting('app.application_id', true), ''))::uuid);
            """));
        await using (var ddl = new NpgsqlCommand(
            $"""
            SET ROLE egx_migrator;
            CREATE SCHEMA platform;
            CREATE TABLE platform.records (
                id uuid PRIMARY KEY,
                application_id uuid NOT NULL,
                data text NOT NULL
            );
            CREATE SCHEMA app_a;
            CREATE TABLE app_a.purchase_request (
                id uuid PRIMARY KEY,
                application_id uuid NOT NULL,
                amount_egp numeric NOT NULL
            );
            CREATE SCHEMA app_b;
            CREATE TABLE app_b.purchase_request (
                id uuid PRIMARY KEY,
                application_id uuid NOT NULL,
                amount_egp numeric NOT NULL
            );

            -- Deny-when-missing: no app.application_id (or the empty-string residue SET
            -- LOCAL leaves on a pooled session, docs/research/rls-isolation.md §3) makes
            -- the NULLIF yield NULL, and the comparison matches no rows.
            {rls}
            GRANT USAGE ON SCHEMA platform, app_a, app_b TO egx_runtime;
            GRANT SELECT, INSERT, UPDATE, DELETE ON {string.Join(", ", IsolatedTables)} TO egx_runtime;
            RESET ROLE;
            """, conn))
        {
            await ddl.ExecuteNonQueryAsync();
        }
    }

    public Task DisposeAsync() => Task.CompletedTask;

    // Tests share one database and xunit does not guarantee their order; each test
    // starts from empty tables and seeds exactly what it asserts on.
    public async Task ResetDataAsync()
    {
        await using var conn = new NpgsqlConnection(AdminConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(
            $"TRUNCATE {string.Join(", ", IsolatedTables)}", conn);
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task<(Guid Id, string Data)> SeedRecordAsync(Guid applicationId, string data)
    {
        var id = NewId();
        await ExecuteAsync(
            applicationId,
            "INSERT INTO platform.records (id, application_id, data) VALUES ($1, $2, $3)",
            id, applicationId, data);
        return (id, data);
    }

    public async Task SeedManagedAsync(string schema, Guid applicationId, decimal amountEgp)
    {
        await ExecuteAsync(
            applicationId,
            $"INSERT INTO {schema}.purchase_request (id, application_id, amount_egp) VALUES ($1, $2, $3)",
            NewId(), applicationId, amountEgp);
    }

    // The only way runtime code talks to the database: an explicit transaction that
    // declares the Application with SET LOCAL first (ADR-0005).
    public async Task<T> QueryAsync<T>(Guid? applicationId, string sql, Func<NpgsqlCommand, Task<T>> read,
        params object[] args)
    {
        await using var conn = new NpgsqlConnection(RuntimeConnectionString);
        await conn.OpenAsync();
        await using var tx = await conn.BeginTransactionAsync();
        await DeclareApplicationAsync(conn, tx, applicationId);
        await using var cmd = new NpgsqlCommand(sql, conn, tx);
        AddParameters(cmd, args);
        var result = await read(cmd);
        await tx.CommitAsync();
        return result;
    }

    public async Task<T> QuerySingleAsync<T>(Guid? applicationId, string sql, params object[] args)
    {
        return await QueryAsync(applicationId, sql, async cmd =>
        {
            var result = await cmd.ExecuteScalarAsync();
            return result is null ? default! : (T)result;
        }, args);
    }

    public async Task<int> ExecuteAsync(Guid? applicationId, string sql, params object[] args)
    {
        return await QueryAsync(applicationId, sql, cmd => cmd.ExecuteNonQueryAsync(), args);
    }

    public async Task<T> AdminQuerySingleAsync<T>(string sql)
    {
        await using var conn = new NpgsqlConnection(AdminConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        var result = await cmd.ExecuteScalarAsync();
        return result is null ? default! : (T)result;
    }

    private static async Task DeclareApplicationAsync(NpgsqlConnection conn, NpgsqlTransaction tx, Guid? applicationId)
    {
        if (applicationId is null) return;
        await using var cmd = new NpgsqlCommand(
            "SELECT set_config('app.application_id', $1, true)", conn, tx);
        cmd.Parameters.AddWithValue(applicationId.Value.ToString());
        await cmd.ExecuteNonQueryAsync();
    }

    private static void AddParameters(NpgsqlCommand cmd, object[] args)
    {
        foreach (var arg in args)
        {
            cmd.Parameters.AddWithValue(arg);
        }
    }
}
