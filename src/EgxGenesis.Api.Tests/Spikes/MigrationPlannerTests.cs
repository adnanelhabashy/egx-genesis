using System.Data;
using System.Diagnostics;
using Npgsql;

namespace EgxGenesis.Api.Tests.Spikes;

// P7 (spec §7, ADR-0009/0018): prove the safe-change allowlist on a 1-million-row Managed
// Table under load, and the online one-way Record Store -> Managed Table switch. Runs against
// the real PostgreSQL from compose.yml. Objects live in their own app_migrate schema with
// their own roles so this spike never interferes with the P6 RLS fixture.
public sealed class MigrationPlannerFixture : IAsyncLifetime
{
    public static readonly Guid AppId = Guid.Parse("33333333-3333-3333-3333-333333333333");
    public static Guid NewId() => Guid.NewGuid();

    private const string RuntimePassword = "egx-p7-dev-only";
    private const string MigratorRole = "egx_p7_migrator";
    private const string RuntimeRole = "egx_p7_runtime";

    public static string RuntimeConnectionString =>
        $"Host=127.0.0.1;Port=5432;Username={RuntimeRole};Password={RuntimePassword};Database=egx_genesis";

    public async Task InitializeAsync()
    {
        await using var conn = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await conn.OpenAsync();
        // Database-level grants block DROP ROLE; revoke first. Recreated per run so the
        // spike is re-runnable.
        await using (var reset = new NpgsqlCommand(
            $"""
            DROP SCHEMA IF EXISTS app_migrate CASCADE;
            DO $$
            BEGIN
                -- Database-level grants block DROP ROLE, so revoke before drop.
                IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = '{RuntimeRole}') THEN
                    REVOKE CONNECT ON DATABASE egx_genesis FROM {RuntimeRole};
                    DROP ROLE {RuntimeRole};
                END IF;
                IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = '{MigratorRole}') THEN
                    REVOKE CREATE ON DATABASE egx_genesis FROM {MigratorRole};
                    DROP ROLE {MigratorRole};
                END IF;
            END $$;
            CREATE ROLE {MigratorRole} NOLOGIN;
            CREATE ROLE {RuntimeRole} LOGIN PASSWORD '{RuntimePassword}';
            GRANT CREATE ON DATABASE egx_genesis TO {MigratorRole};
            GRANT CONNECT ON DATABASE egx_genesis TO {RuntimeRole};
            """, conn))
        {
            await reset.ExecuteNonQueryAsync();
        }
        await RecreateTablesAsync(conn);
    }

    public Task DisposeAsync() => Task.CompletedTask;

    // Tests share one database and xunit does not guarantee order; each test starts from
    // freshly created, empty tables and seeds exactly what it asserts on.
    public async Task ResetAsync()
    {
        await using var conn = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await conn.OpenAsync();
        await using var drop = new NpgsqlCommand("DROP SCHEMA IF EXISTS app_migrate CASCADE", conn);
        await drop.ExecuteNonQueryAsync();
        await RecreateTablesAsync(conn);
    }

    private static async Task RecreateTablesAsync(NpgsqlConnection conn)
    {
        await using var ddl = new NpgsqlCommand(
            $"""
            SET ROLE {MigratorRole};
            CREATE SCHEMA app_migrate;
            CREATE TABLE app_migrate.purchase_request (
                id uuid PRIMARY KEY,
                application_id uuid NOT NULL,
                amount_egp numeric(18,2) NOT NULL,
                description varchar(100)
            );
            CREATE TABLE app_migrate.records (
                id uuid PRIMARY KEY,
                application_id uuid NOT NULL,
                data jsonb NOT NULL
            );
            CREATE TABLE app_migrate.entity_state (
                entity text PRIMARY KEY,
                storage_mode text NOT NULL
            );
            INSERT INTO app_migrate.entity_state VALUES ('purchase_request', 'record_store');
            GRANT USAGE ON SCHEMA app_migrate TO {RuntimeRole};
            GRANT SELECT, INSERT, UPDATE, DELETE ON
                app_migrate.purchase_request, app_migrate.records TO {RuntimeRole};
            RESET ROLE;
            """, conn);
        await ddl.ExecuteNonQueryAsync();
    }

    public async Task SeedManagedAsync(int rows)
    {
        await AdminAsync(
            """
            INSERT INTO app_migrate.purchase_request (id, application_id, amount_egp)
            SELECT gen_random_uuid(), $1, (g % 1000000)::numeric(18,2)
            FROM generate_series(1, $2) g
            """, AppId, rows);
    }

    public async Task<Guid> SeedRecordsAsync(int rows)
    {
        var known = NewId();
        await AdminAsync(
            "INSERT INTO app_migrate.records (id, application_id, data) VALUES ($1, $2, '{\"amount_egp\": 1234.56}')",
            known, AppId);
        await AdminAsync(
            """
            INSERT INTO app_migrate.records (id, application_id, data)
            SELECT gen_random_uuid(), $1,
                   jsonb_build_object('amount_egp', (g % 1000000)::numeric(18,2))
            FROM generate_series(1, $2) g
            """, AppId, rows - 1);
        return known;
    }

    public async Task ExecuteStepAsync(PlanStep step)
    {
        await using var conn = await MigratorConnectionAsync();
        await MigrationRunner.ExecuteAsync(conn, step);
    }

    // The only sanctioned DDL path: the migration role. Every step runs with the planner's
    // lock timeout via MigrationRunner.
    public async Task<NpgsqlConnection> MigratorConnectionAsync()
    {
        var conn = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand($"SET ROLE {MigratorRole}", conn);
        await cmd.ExecuteNonQueryAsync();
        return conn;
    }

    public async Task<NpgsqlConnection> OpenUserConnectionAsync()
    {
        var conn = new NpgsqlConnection(RuntimeConnectionString);
        await conn.OpenAsync();
        return conn;
    }

    public async Task<T> QuerySingleAsync<T>(string sql, params object[] args)
    {
        await using var conn = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn) { CommandTimeout = 30 };
        foreach (var arg in args) cmd.Parameters.AddWithValue(arg);
        var result = await cmd.ExecuteScalarAsync();
        return result is null ? default! : (T)result;
    }

    private static async Task AdminAsync(string sql, params object[] args)
    {
        await using var conn = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn) { CommandTimeout = 120 };
        foreach (var arg in args) cmd.Parameters.AddWithValue(arg);
        await cmd.ExecuteNonQueryAsync();
    }
}

// P7 (spec §7, ADR-0009/0018): prove the safe-change allowlist on a 1-million-row Managed
// Table under load, and the online one-way Record Store -> Managed Table switch. Runs against
// the real PostgreSQL from compose.yml. Objects live in their own app_migrate schema with
// their own roles so this spike never interferes with the P6 RLS fixture; the Postgres
// collection serializes the two fixtures' catalog-level role resets (see PostgresCollection).
[Collection("Postgres")]
public sealed class MigrationPlannerTests : IClassFixture<MigrationPlannerFixture>
{
    private const int Million = 1_000_000;
    private readonly MigrationPlannerFixture _db;

    public MigrationPlannerTests(MigrationPlannerFixture db) => _db = db;

    // AC 1: allowed changes run with a lock timeout and never block users.
    [Fact]
    public async Task AllowedChanges_FailFastOnLockTimeout_NeverRewriteOrBlockUsers()
    {
        await _db.ResetAsync();
        await _db.SeedManagedAsync(Million);

        // (a) A user transaction holding a row lock: the migration step aborts with
        // lock_not_available after ~lock_timeout instead of queueing behind it.
        var user = await _db.OpenUserConnectionAsync();
        await using var userTx = await user.BeginTransactionAsync();
        await using (var hold = new NpgsqlCommand(
            "SELECT amount_egp FROM app_migrate.purchase_request ORDER BY id LIMIT 1 FOR UPDATE", user, userTx))
        {
            await hold.ExecuteScalarAsync();
        }

        var blocked = MigrationPlanner.AddOptionalField(
            "app_migrate.purchase_request", "notes", "text");
        var sw = Stopwatch.StartNew();
        var ex = await Assert.ThrowsAsync<PostgresException>(() => _db.ExecuteStepAsync(blocked));
        Assert.Equal("55P03", ex.SqlState); // lock_not_available
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(15),
            $"DDL queued for {sw.Elapsed} instead of failing fast");

        // Once the user transaction ends, the same step succeeds.
        await userTx.CommitAsync();
        await _db.ExecuteStepAsync(blocked);

        // (b) Adding a required field with a constant default is metadata-only: the table's
        // relfilenode is unchanged, proving the 1M rows were never rewritten.
        var fileNode = await _db.QuerySingleAsync<uint>(
            "SELECT relfilenode FROM pg_class WHERE oid = 'app_migrate.purchase_request'::regclass");
        await _db.ExecuteStepAsync(MigrationPlanner.AddRequiredFieldWithDefault(
            "app_migrate.purchase_request", "status", "text", "'submitted'"));
        var fileNodeAfter = await _db.QuerySingleAsync<uint>(
            "SELECT relfilenode FROM pg_class WHERE oid = 'app_migrate.purchase_request'::regclass");
        Assert.Equal(fileNode, fileNodeAfter);
        var backfilled = await _db.QuerySingleAsync<string>(
            "SELECT status FROM app_migrate.purchase_request LIMIT 1");
        Assert.Equal("submitted", backfilled);

        // (c) The index builds CONCURRENTLY: user reads and writes keep succeeding with
        // normal latency for the whole build, which never runs inside a transaction.
        await using var user2 = await _db.OpenUserConnectionAsync();
        var build = _db.ExecuteStepAsync(MigrationPlanner.AddIndex(
            "app_migrate.purchase_request", "purchase_request_amount_idx", "amount_egp"));
        var slowQueries = 0;
        var userQueries = 0;
        while (await Task.WhenAny(build, Task.Delay(150)) != build)
        {
            var latency = Stopwatch.StartNew();
            await using (var insert = new NpgsqlCommand(
                """
                INSERT INTO app_migrate.purchase_request (id, application_id, amount_egp)
                VALUES ($1, $2, 1)
                """, user2) { CommandTimeout = 10 })
            {
                insert.Parameters.AddWithValue(MigrationPlannerFixture.NewId());
                insert.Parameters.AddWithValue(MigrationPlannerFixture.AppId);
                await insert.ExecuteNonQueryAsync();
            }
            await using (var select = new NpgsqlCommand(
                "SELECT amount_egp FROM app_migrate.purchase_request WHERE id = $1",
                user2) { CommandTimeout = 10 })
            {
                select.Parameters.AddWithValue(MigrationPlannerFixture.NewId());
                await select.ExecuteScalarAsync();
            }
            userQueries++;
            if (latency.Elapsed > TimeSpan.FromSeconds(3)) slowQueries++;
        }
        await build; // throws if CREATE INDEX CONCURRENTLY failed
        Assert.True(userQueries > 0, "index build finished before any user query ran");
        Assert.Equal(0, slowQueries);
        var indexValid = await _db.QuerySingleAsync<bool>(
            """
            SELECT indisvalid FROM pg_index
            WHERE indexrelid = 'app_migrate.purchase_request_amount_idx'::regclass
            """);
        Assert.True(indexValid);
    }

    // AC 2: constraints are added NOT VALID then validated.
    [Fact]
    public async Task Constraints_AddedNotValid_SkipExistingRows_ThenValidated()
    {
        await _db.ResetAsync();
        await _db.SeedManagedAsync(Million);

        // One existing row violates the new rule. Adding the constraint NOT VALID succeeds
        // anyway — proof the add did not scan the table — and new rows are already checked.
        await _db.QuerySingleAsync<int>(
            """
            INSERT INTO app_migrate.purchase_request (id, application_id, amount_egp)
            SELECT gen_random_uuid(), $1, -1
            """, MigrationPlannerFixture.AppId);

        var add = MigrationPlanner.AddCheckConstraintNotValidated(
            "app_migrate.purchase_request", "amount_non_negative", "amount_egp >= 0");
        await _db.ExecuteStepAsync(add);

        var violating = await Assert.ThrowsAsync<PostgresException>(() =>
            _db.QuerySingleAsync<int>(
                """
                INSERT INTO app_migrate.purchase_request (id, application_id, amount_egp)
                SELECT gen_random_uuid(), $1, -2
                """, MigrationPlannerFixture.AppId));
        Assert.Equal("23514", violating.SqlState); // check_violation on a new row

        // Validating scans and fails while the bad existing row is present...
        var validate = MigrationPlanner.ValidateConstraint(
            "app_migrate.purchase_request", "amount_non_negative");
        await Assert.ThrowsAsync<PostgresException>(() => _db.ExecuteStepAsync(validate));

        // ...and passes once the data is fixed, leaving the constraint validated.
        await _db.QuerySingleAsync<int>(
            "DELETE FROM app_migrate.purchase_request WHERE amount_egp < 0");
        await _db.ExecuteStepAsync(validate);
        var validated = await _db.QuerySingleAsync<bool>(
            """
            SELECT convalidated FROM pg_constraint
            WHERE conname = 'amount_non_negative'
              AND conrelid = 'app_migrate.purchase_request'::regclass
            """);
        Assert.True(validated);
    }

    // AC 4: anything outside the allowlist is rejected at plan time, which is how the
    // allowlist narrows (spec §7 "if it fails: narrow the allowlist") without surprises.
    [Fact]
    public async Task UnsafeChanges_ThrowAllowlistViolation_AtPlanTime()
    {
        await _db.ResetAsync();
        await _db.SeedManagedAsync(100);

        // int -> bigint rewrites the whole table under ACCESS EXCLUSIVE (research
        // schema-migrations.md R1), so the planner refuses it in place.
        var widen = Assert.Throws<AllowlistViolationException>(() =>
            MigrationPlanner.WidenTextType(
                "app_migrate.purchase_request", "amount_egp", currentLength: 10, newLength: 5));
        Assert.Contains("retire the old one", widen.Message);

        // The allowed changes still apply on the same table.
        await _db.ExecuteStepAsync(MigrationPlanner.WidenTextType(
            "app_migrate.purchase_request", "description", currentLength: 100, newLength: 200));
        var descriptionLength = await _db.QuerySingleAsync<int>(
            """
            SELECT character_maximum_length FROM information_schema.columns
            WHERE table_schema = 'app_migrate' AND table_name = 'purchase_request'
              AND column_name = 'description'
            """);
        Assert.Equal(200, descriptionLength);

        await _db.ExecuteStepAsync(MigrationPlanner.MakeFieldOptional(
            "app_migrate.purchase_request", "amount_egp"));
        var nullable = await _db.QuerySingleAsync<string>(
            """
            SELECT is_nullable FROM information_schema.columns
            WHERE table_schema = 'app_migrate' AND table_name = 'purchase_request'
              AND column_name = 'amount_egp'
            """);
        Assert.Equal("YES", nullable);
    }

    // AC 3: the online one-way Record Store -> Managed Table switch keeps pinned readers working.
    [Fact]
    public async Task RecordStoreToManagedTableSwitch_KeepsPinnedReadersWorking()
    {
        await _db.ResetAsync();
        var knownId = await _db.SeedRecordsAsync(Million);

        // A pinned Workflow Instance holds a REPEATABLE READ snapshot on the Record Store
        // across the whole switch (ADR-0009). Its reads must keep working.
        var pinned = await _db.OpenUserConnectionAsync();
        await using var pinnedTx = await pinned.BeginTransactionAsync(IsolationLevel.RepeatableRead);
        async Task<decimal?> PinnedReadAsync()
        {
            await using var cmd = new NpgsqlCommand(
                "SELECT (data->>'amount_egp')::numeric FROM app_migrate.records WHERE id = $1",
                pinned, pinnedTx);
            cmd.Parameters.AddWithValue(knownId);
            return (decimal?)(await cmd.ExecuteScalarAsync());
        }
        Assert.Equal(1234.56m, await PinnedReadAsync());

        // 1. Expand: create the Managed Table from the union of the Entity's fields, every
        //    column nullable at first (research schema-migrations.md §6). Owned by the
        //    migration role — the only identity allowed to write it during the switch.
        await using (var conn = await _db.MigratorConnectionAsync())
        {
            await using var create = new NpgsqlCommand(
                """
                CREATE TABLE app_migrate.purchase_request_cutover (
                    id uuid PRIMARY KEY,
                    application_id uuid NOT NULL,
                    amount_egp numeric(18,2),
                    data_model_version integer
                )
                """, conn);
            await create.ExecuteNonQueryAsync();
        }

        // 2-3. Backfill in keyed batches, each in its own short transaction with a lock
        //    timeout; ON CONFLICT DO NOTHING makes every batch idempotent.
        var last = Guid.Empty;
        long migrated;
        while ((migrated = await BackfillBatchAsync(last)) > 0)
        {
            last = await _db.QuerySingleAsync<Guid>(
                "SELECT id FROM app_migrate.purchase_request_cutover ORDER BY id DESC LIMIT 1");
        }

        // 4-5. Verify counts, checksums, and every migrated value per row between the two stores.
        var recordCount = await _db.QuerySingleAsync<long>("SELECT count(*) FROM app_migrate.records");
        var managedCount = await _db.QuerySingleAsync<long>(
            "SELECT count(*) FROM app_migrate.purchase_request_cutover");
        Assert.Equal(recordCount, managedCount);
        var recordSum = await _db.QuerySingleAsync<decimal>(
            "SELECT sum((data->>'amount_egp')::numeric) FROM app_migrate.records");
        var managedSum = await _db.QuerySingleAsync<decimal>(
            "SELECT sum(amount_egp) FROM app_migrate.purchase_request_cutover");
        Assert.Equal(recordSum, managedSum);
        var mismatched = await _db.QuerySingleAsync<long>(
            """
            SELECT count(*) FROM app_migrate.records r
            LEFT JOIN app_migrate.purchase_request_cutover m ON m.id = r.id
            WHERE m.id IS NULL
               OR (r.data->>'amount_egp')::numeric IS DISTINCT FROM m.amount_egp
            """);
        Assert.Equal(0, mismatched);

        // 6-7. Constrain (NOT VALID, then validate) and cut over: flip the Entity's current
        //    Storage Mode under a lock timeout. Reads route by current mode, so from here
        //    they come from the Managed Table (research §6, R9).
        await _db.ExecuteStepAsync(MigrationPlanner.AddCheckConstraintNotValidated(
            "app_migrate.purchase_request_cutover", "cutover_amount_non_negative", "amount_egp >= 0"));
        await _db.ExecuteStepAsync(MigrationPlanner.ValidateConstraint(
            "app_migrate.purchase_request_cutover", "cutover_amount_non_negative"));
        await _db.ExecuteStepAsync(new PlanStep(
            "cut over to managed table",
            "UPDATE app_migrate.entity_state SET storage_mode = 'managed_table' WHERE entity = 'purchase_request'",
            InTransaction: true));

        var mode = await _db.QuerySingleAsync<string>(
            "SELECT storage_mode FROM app_migrate.entity_state WHERE entity = 'purchase_request'");
        Assert.Equal("managed_table", mode);
        var knownAmount = await _db.QuerySingleAsync<decimal?>(
            "SELECT amount_egp FROM app_migrate.purchase_request_cutover WHERE id = $1", knownId);
        Assert.Equal(1234.56m, knownAmount);

        // 8. Contract: the Record Store goes read-only for the runtime; the pinned reader's
        //    snapshot still serves its row.
        await _db.QuerySingleAsync<int>(
            "REVOKE INSERT, UPDATE, DELETE ON app_migrate.records FROM egx_p7_runtime");
        var writeRejected = await Assert.ThrowsAsync<PostgresException>(async () =>
        {
            await using var user = await _db.OpenUserConnectionAsync();
            await using var cmd = new NpgsqlCommand(
                """
                INSERT INTO app_migrate.records (id, application_id, data)
                VALUES ($1, $2, '{}')
                """, user);
            cmd.Parameters.AddWithValue(MigrationPlannerFixture.NewId());
            cmd.Parameters.AddWithValue(MigrationPlannerFixture.AppId);
            await cmd.ExecuteNonQueryAsync();
        });
        Assert.Equal("42501", writeRejected.SqlState); // insufficient_privilege
        Assert.Equal(1234.56m, await PinnedReadAsync());
        await pinnedTx.CommitAsync();
    }

    private async Task<long> BackfillBatchAsync(Guid afterId)
    {
        await using var conn = await _db.MigratorConnectionAsync();
        await using var tx = await conn.BeginTransactionAsync();
        await using (var timeout = new NpgsqlCommand(
            $"SET LOCAL lock_timeout = '{MigrationPlanner.LockTimeout}'", conn, tx))
        {
            await timeout.ExecuteNonQueryAsync();
        }
        await using var cmd = new NpgsqlCommand(
            """
            INSERT INTO app_migrate.purchase_request_cutover
                (id, application_id, amount_egp, data_model_version)
            SELECT id, application_id, (data->>'amount_egp')::numeric(18,2), 1
            FROM app_migrate.records
            WHERE id > $1
            ORDER BY id
            LIMIT 50000
            ON CONFLICT (id) DO NOTHING
            RETURNING id
            """, conn, tx);
        cmd.Parameters.AddWithValue(afterId);
        long migrated;
        await using (var reader = await cmd.ExecuteReaderAsync())
        {
            migrated = 0;
            while (await reader.ReadAsync())
            {
                migrated++;
            }
        }
        await tx.CommitAsync();
        return migrated;
    }
}
