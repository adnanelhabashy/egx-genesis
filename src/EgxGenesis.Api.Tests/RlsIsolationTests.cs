using Npgsql;

// P6 and P7 both reset PostgreSQL roles and grants, which touch shared catalog rows; a named
// collection serializes them so their fixtures never race. Other test classes run in parallel
// as usual.
[CollectionDefinition("Postgres", DisableParallelization = true)]
public sealed class PostgresCollection;

// P6 (spec §7, ADR-0005): prove that one Application can never read or write another's
// rows, even with a forgotten filter. Runs against the real PostgreSQL from compose.yml.
[Collection("Postgres")]
public sealed class RlsIsolationTests : IClassFixture<RlsFixture>
{
    private readonly RlsFixture _db;

    public RlsIsolationTests(RlsFixture db) => _db = db;

    [Fact]
    public async Task ForgottenFilter_CrossApplicationRead_ReturnsNothing()
    {
        await _db.ResetDataAsync();
        var aRow = await _db.SeedRecordAsync(RlsFixture.AppA, "record-of-A");
        await _db.SeedRecordAsync(RlsFixture.AppB, "record-of-B");

        var visible = await _db.QueryAsync(
            RlsFixture.AppA,
            "SELECT data FROM platform.records ORDER BY data",
            async cmd =>
            {
                var rows = new List<string>();
                await using var reader = await cmd.ExecuteReaderAsync();
                while (await reader.ReadAsync()) rows.Add(reader.GetString(0));
                return rows;
            });

        Assert.Equal([aRow.Data], visible);
    }

    [Fact]
    public async Task ForgottenFilter_CrossApplicationWrite_ChangesNothing()
    {
        await _db.ResetDataAsync();
        var bRow = await _db.SeedRecordAsync(RlsFixture.AppB, "record-of-B");

        // UPDATE/DELETE without a filter must not touch the other Application's rows.
        var updated = await _db.ExecuteAsync(
            RlsFixture.AppA, "UPDATE platform.records SET data = 'hacked'");
        var deleted = await _db.ExecuteAsync(
            RlsFixture.AppA, "DELETE FROM platform.records");

        Assert.Equal(0, updated);
        Assert.Equal(0, deleted);
        var untouched = await _db.QuerySingleAsync<string?>(
            RlsFixture.AppB,
            "SELECT data FROM platform.records WHERE id = $1",
            bRow.Id);
        Assert.Equal("record-of-B", untouched);
    }

    [Fact]
    public async Task CrossApplicationInsert_IsRejected()
    {
        await _db.ResetDataAsync();
        // A write carrying another Application's application_id violates WITH CHECK.
        var ex = await Assert.ThrowsAsync<PostgresException>(() =>
            _db.ExecuteAsync(
                RlsFixture.AppA,
                "INSERT INTO platform.records (id, application_id, data) VALUES ($1, $2, 'forged')",
                RlsFixture.NewId(), RlsFixture.AppB));
        Assert.Equal("42501", ex.SqlState); // row-level security policy violation
    }

    [Fact]
    public async Task ManagedTable_WrongSchemaQuery_ReturnsNothing()
    {
        await _db.ResetDataAsync();
        await _db.SeedManagedAsync("app_a", RlsFixture.AppA, 100m);
        await _db.SeedManagedAsync("app_b", RlsFixture.AppB, 200m);

        // Code that "forgets" which schema it is in and queries app_a while running
        // as Application B sees nothing, because RLS filters on application_id.
        var wrongSchema = await _db.QueryAsync(
            RlsFixture.AppB,
            "SELECT amount_egp FROM app_a.purchase_request",
            ReadAmountsAsync);
        Assert.Empty(wrongSchema);

        var ownSchema = await _db.QueryAsync(
            RlsFixture.AppB,
            "SELECT amount_egp FROM app_b.purchase_request",
            ReadAmountsAsync);
        Assert.Equal([200m], ownSchema);
    }

    [Fact]
    public async Task ManagedTable_CrossApplicationWrite_IsRejected()
    {
        await _db.ResetDataAsync();
        await _db.SeedManagedAsync("app_a", RlsFixture.AppA, 100m);

        var updated = await _db.ExecuteAsync(
            RlsFixture.AppB, "UPDATE app_a.purchase_request SET amount_egp = 999");
        Assert.Equal(0, updated);

        var ex = await Assert.ThrowsAsync<PostgresException>(() =>
            _db.ExecuteAsync(
                RlsFixture.AppB,
                "INSERT INTO app_a.purchase_request (id, application_id, amount_egp) VALUES ($1, $2, 999)",
                RlsFixture.NewId(), RlsFixture.AppA));
        Assert.Equal("42501", ex.SqlState);
    }

    [Fact]
    public async Task MissingApplicationSetting_DeniesEverything()
    {
        await _db.ResetDataAsync();
        await _db.SeedRecordAsync(RlsFixture.AppA, "record-of-A");

        // No SET LOCAL: fail-closed policies return nothing and reject writes.
        var read = await _db.QueryAsync(
            null, "SELECT data FROM platform.records", ReadStringsAsync);
        Assert.Empty(read);

        var updated = await _db.ExecuteAsync(null, "UPDATE platform.records SET data = 'hacked'");
        var deleted = await _db.ExecuteAsync(null, "DELETE FROM platform.records");
        Assert.Equal(0, updated);
        Assert.Equal(0, deleted);

        await Assert.ThrowsAsync<PostgresException>(() =>
            _db.ExecuteAsync(
                null,
                "INSERT INTO platform.records (id, application_id, data) VALUES ($1, $2, 'orphan')",
                RlsFixture.NewId(), RlsFixture.AppA));
    }

    [Fact]
    public async Task RuntimeRole_HasNoBypassRls_AndOwnsNothing()
    {
        await _db.ResetDataAsync();
        Assert.False(await _db.AdminQuerySingleAsync<bool>(
            "SELECT rolbypassrls FROM pg_roles WHERE rolname = 'egx_runtime'"));

        var ownedTables = await _db.AdminQuerySingleAsync<long>(
            "SELECT count(*) FROM pg_tables WHERE tableowner = 'egx_runtime'");
        Assert.Equal(0L, ownedTables);

        // Schemas and their tables belong to the migration role, not the runtime.
        var schemaOwners = await _db.AdminQuerySingleAsync<long>(
            """
            SELECT count(*) FROM pg_namespace
            WHERE nspname IN ('app_a', 'app_b')
              AND nspowner <> (SELECT oid FROM pg_roles WHERE rolname = 'egx_migrator')
            """);
        Assert.Equal(0L, schemaOwners);
    }

    [Fact]
    public async Task ForceRowSecurity_IsEnabledOnEveryTable()
    {
        await _db.ResetDataAsync();
        var forced = await _db.AdminQuerySingleAsync<long>(
            """
            SELECT count(*) FROM pg_class
            WHERE oid IN ('platform.records'::regclass, 'app_a.purchase_request'::regclass,
                          'app_b.purchase_request'::regclass)
              AND NOT relforcerowsecurity
            """);
        Assert.Equal(0L, forced);
    }

    private static async Task<List<T>> ReadColumnAsync<T>(NpgsqlCommand cmd, Func<NpgsqlDataReader, T> read)
    {
        var rows = new List<T>();
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync()) rows.Add(read(reader));
        return rows;
    }

    private static Task<List<string>> ReadStringsAsync(NpgsqlCommand cmd) =>
        ReadColumnAsync(cmd, reader => reader.GetString(0));

    private static Task<List<decimal>> ReadAmountsAsync(NpgsqlCommand cmd) =>
        ReadColumnAsync(cmd, reader => reader.GetDecimal(0));

    // Reproduces the hazard behind the NULLIF in every policy: after a transaction that
    // set app.application_id commits, the same session sees '' (not NULL), so a plain
    // current_setting(...)::uuid cast would throw 22P02 instead of denying (docs/research/rls-isolation.md §3).
    [Fact]
    public async Task SetLocal_LeavesEmptyStringResidue_AfterCommit()
    {
        await _db.ResetDataAsync();
        await using var conn = new NpgsqlConnection(RlsFixture.RuntimeConnectionString);
        await conn.OpenAsync();
        await using (var tx = await conn.BeginTransactionAsync())
        {
            await using var set = new NpgsqlCommand(
                "SELECT set_config('app.application_id', $1, true)", conn, tx);
            set.Parameters.AddWithValue(RlsFixture.AppA.ToString());
            await set.ExecuteNonQueryAsync();
            await tx.CommitAsync();
        }

        await using var check = new NpgsqlCommand(
            "SELECT current_setting('app.application_id', true)", conn);
        Assert.Equal("", await check.ExecuteScalarAsync());
    }
}
