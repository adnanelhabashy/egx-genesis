using EgxGenesis.Modules.Records;
using Npgsql;

namespace EgxGenesis.Api.Tests;

[Collection("Postgres")]
public sealed class ManagedMigrationTests(SharedTablesFixture db) : IClassFixture<SharedTablesFixture>
{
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
