using System.Text.RegularExpressions;
using EgxGenesis.Worker;
using Microsoft.Extensions.Configuration;

namespace EgxGenesis.Api.Tests;

[Collection("Postgres")]
public sealed class MigrationsTests
{
    [Fact]
    public async Task Fresh_database_converges_in_one_run()
    {
        await using var db = await ThrowawayDatabase.CreateAsync();
        await MigrationRunner.ApplyAsync(db.DeployConnectionString);
        var first = await db.ScalarAsync<DateTime>("SELECT min(applied_at) FROM platform.schema_migrations");
        await MigrationRunner.ApplyAsync(db.DeployConnectionString);
        Assert.Equal(first, await db.ScalarAsync<DateTime>("SELECT min(applied_at) FROM platform.schema_migrations"));
        Assert.Equal("audit.audit_records", await db.ScalarAsync<string>("SELECT to_regclass('audit.audit_records')::text"));
        Assert.Equal("endpoints.idempotency", await db.ScalarAsync<string>("SELECT to_regclass('endpoints.idempotency')::text"));
    }

    [Fact]
    public async Task Outbox_migration_is_idempotent()
    {
        await using var db = await ThrowawayDatabase.CreateAsync();
        await MigrationRunner.ApplyAsync(db.DeployConnectionString);
        var sql = await File.ReadAllTextAsync(Path.Combine("migrations", "018_outbox_and_notifications.sql"));

        await using var conn = new Npgsql.NpgsqlConnection(db.DeployConnectionString);
        await conn.OpenAsync();
        await using (var role = new Npgsql.NpgsqlCommand("SET ROLE egx_migrator", conn))
            await role.ExecuteNonQueryAsync();
        // The runner applied it once; the file itself must stay safe to run again.
        for (var pass = 0; pass < 2; pass++)
        {
            await using var again = new Npgsql.NpgsqlCommand(sql, conn);
            await again.ExecuteNonQueryAsync();
        }

        Assert.Equal(1L, await db.ScalarAsync<long>(
            "SELECT count(*) FROM platform.schema_migrations WHERE version = 18"));
        Assert.Equal("audit.outbox_messages", await db.ScalarAsync<string>(
            "SELECT to_regclass('audit.outbox_messages')::text"));
        Assert.Equal("audit.notifications", await db.ScalarAsync<string>(
            "SELECT to_regclass('audit.notifications')::text"));
    }

    [Fact]
    public async Task Email_designer_upgrade_works_on_a_main_state_database()
    {
        // A database "at main": bootstrap as it was before T11 (no email schema), then the
        // normal deploy path: `worker migrate` ensures the module schema with the Platform DDL
        // login (the only deploy-path identity that can create schemas on an existing
        // database) and the migration runner converges — no manual step anywhere.
        var current = await File.ReadAllTextAsync("bootstrap.sql");
        // T24/#136: the fixed bootstrap owns email by egx_migrator and grants runtime USAGE;
        // simulate a pre-T24 database by dropping those new lines.
        var mainBootstrap = current
            .Replace("CREATE SCHEMA IF NOT EXISTS email AUTHORIZATION egx_migrator;", "")
            .Replace("ALTER SCHEMA email OWNER TO egx_migrator;", "")
            .Replace("GRANT USAGE ON SCHEMA email TO egx_audit, egx_workflows;", "");
        Assert.NotEqual(current, mainBootstrap);

        await using var db = await ThrowawayDatabase.CreateAsync(mainBootstrap);
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["Platform:DdlConnectionString"] = db.DdlConnectionString })
            .Build();
        await WorkerHost.EnsureModuleSchemasAsync(configuration);
        await MigrationRunner.ApplyAsync(db.DeployConnectionString);

        Assert.Equal("egx_ddl", await db.ScalarAsync<string>(
            "SELECT schema_owner FROM information_schema.schemata WHERE schema_name = 'email'"));
        Assert.Equal("email.email_designs", await db.ScalarAsync<string>(
            "SELECT to_regclass('email.email_designs')::text"));
        Assert.Equal("email.email_deliveries", await db.ScalarAsync<string>(
            "SELECT to_regclass('email.email_deliveries')::text"));
        Assert.True(await db.ScalarAsync<bool>(
            "SELECT has_schema_privilege('egx_audit', 'email', 'usage')"));
        Assert.True(await db.ScalarAsync<bool>(
            "SELECT has_schema_privilege('egx_workflows', 'email', 'usage')"));
    }

    [Theory]
    [InlineData("CREATE ROLE mallory", "CREATE ROLE")]
    [InlineData("ALTER ROLE mallory LOGIN", "ALTER ROLE")]
    [InlineData("DROP ROLE mallory", "DROP ROLE")]
    [InlineData("-- comment\nCREATE DATABASE other", "CREATE DATABASE")]
    [InlineData("/* comment */ ALTER DATABASE other OWNER TO egx", "ALTER DATABASE")]
    [InlineData("DROP DATABASE other", "DROP DATABASE")]
    [InlineData("CREATE EXTENSION vector", "CREATE EXTENSION")]
    [InlineData("DROP EXTENSION vector", "DROP EXTENSION")]
    [InlineData("CREATE SCHEMA private", "CREATE SCHEMA")]
    [InlineData("ALTER SCHEMA private OWNER TO egx", "ALTER SCHEMA")]
    [InlineData("DROP SCHEMA private", "DROP SCHEMA")]
    [InlineData("set role egx", "set role")]
    [InlineData("RESET ROLE", "RESET ROLE")]
    public void Migration_statements_are_restricted(string sql, string statement)
    {
        var error = Assert.Throws<InvalidOperationException>(() => MigrationGuard.Reject("001_forbidden.sql", sql));

        Assert.Contains("001_forbidden.sql", error.Message);
        Assert.Contains(statement, error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void No_literal_passwords()
    {
        var literal = new Regex(@"PASSWORD\s+'[^']+'", RegexOptions.CultureInvariant);
        var offenders = new[] { "bootstrap.sql", "dev-seeds.sql" }
            .Concat(Directory.EnumerateFiles("migrations", "*.sql"))
            .Where(path => literal.IsMatch(File.ReadAllText(path)))
            .ToArray();

        Assert.Empty(offenders);
    }

    [Fact]
    public async Task Runner_cannot_create_roles()
    {
        await using var db = await ThrowawayDatabase.CreateAsync();
        var role = $"egx_migration_{Guid.NewGuid():N}";
        var directory = Path.Combine(Path.GetTempPath(), $"egx-migrations-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            await File.WriteAllTextAsync(Path.Combine(directory, "001_forbidden.sql"),
                $"-- must not execute\nCREATE ROLE {role}");

            await Assert.ThrowsAsync<InvalidOperationException>(
                () => MigrationRunner.ApplyAsync(db.DeployConnectionString, directory));

            Assert.Equal(0L, await db.ScalarAsync<long>(
                $"SELECT count(*) FROM pg_roles WHERE rolname = '{role}'"));
        }
        finally
        {
            Directory.Delete(directory, true);
            await using var admin = new Npgsql.NpgsqlConnection(db.AdminConnectionString);
            await admin.OpenAsync();
            await using var cleanup = new Npgsql.NpgsqlCommand($"DROP ROLE IF EXISTS {role}", admin);
            await cleanup.ExecuteNonQueryAsync();
        }
    }

    [Fact]
    public async Task Crlf_and_lf_copies_of_a_migration_have_the_same_checksum()
    {
        await using var db = await ThrowawayDatabase.CreateAsync();
        var root = Path.Combine(Path.GetTempPath(), $"egx-migrations-{Guid.NewGuid():N}");
        var lfDir = Path.Combine(root, "lf");
        var crlfDir = Path.Combine(root, "crlf");
        Directory.CreateDirectory(lfDir);
        Directory.CreateDirectory(crlfDir);
        try
        {
            const string lfSql = "-- comment\nCREATE TABLE platform.line_ending_probe (id integer)\n";
            await File.WriteAllTextAsync(Path.Combine(lfDir, "001_probe.sql"), lfSql);
            await File.WriteAllTextAsync(
                Path.Combine(crlfDir, "001_probe.sql"), lfSql.Replace("\n", "\r\n"));

            await MigrationRunner.ApplyAsync(db.DeployConnectionString, lfDir);
            await MigrationRunner.ApplyAsync(db.DeployConnectionString, crlfDir);

            var expected = Convert.ToHexString(
                System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(lfSql)));
            Assert.Equal(expected, await db.ScalarAsync<string>(
                "SELECT checksum FROM platform.schema_migrations WHERE version = 1"));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task Document_store_rename_keeps_what_was_stored_before_it()
    {
        await using var db = await ThrowawayDatabase.CreateAsync();
        var directory = Path.Combine(Path.GetTempPath(), $"egx-migrations-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            foreach (var source in Directory.GetFiles("migrations", "*.sql"))
                if (string.CompareOrdinal(Path.GetFileName(source), "062") < 0)
                    File.Copy(source, Path.Combine(directory, Path.GetFileName(source)));
            await MigrationRunner.ApplyAsync(db.DeployConnectionString, directory);
            await using (var admin = new Npgsql.NpgsqlConnection(db.AdminConnectionString))
            {
                await admin.OpenAsync();
                await using var seed = new Npgsql.NpgsqlCommand(
                    """
                    INSERT INTO records.attachments (id, application_id, field, file_name, stored_content_type,
                        size_bytes, sha256, scan_state, storage_key, uploaded_by,
                        mayan_document_id, mayan_file_id, mayan_state)
                    VALUES
                        ('00000000-0000-0000-0000-0000000000a1', gen_random_uuid(), 'f', 'stored.pdf',
                         'application/pdf', 1, repeat('a', 64), 'Clean', 'k1', gen_random_uuid(), 41, 42, 'Stored'),
                        ('00000000-0000-0000-0000-0000000000a2', gen_random_uuid(), 'f', 'before-mayan.pdf',
                         'application/pdf', 1, repeat('a', 64), 'Clean', 'k2', gen_random_uuid(), NULL, NULL, 'None');
                    INSERT INTO integrations.incidents (application_id, kind, source_key)
                    VALUES (gen_random_uuid(), 'attachment_mayan', 'attachment:1');
                    """, admin);
                await seed.ExecuteNonQueryAsync();
            }

            await MigrationRunner.ApplyAsync(db.DeployConnectionString);

            Assert.Equal("41:42:Stored:false", await db.ScalarAsync<string>(
                "SELECT document_id || ':' || document_file_id || ':' || document_state || ':' || legacy_clean FROM records.attachments WHERE file_name = 'stored.pdf'"));
            // A clean file nothing was ever pushed for stays readable until the backfill stores it.
            Assert.Equal("None:true", await db.ScalarAsync<string>(
                "SELECT document_state || ':' || legacy_clean FROM records.attachments WHERE file_name = 'before-mayan.pdf'"));
            Assert.Equal("attachment_document", await db.ScalarAsync<string>("SELECT kind FROM integrations.incidents"));
            Assert.Equal(2L, await db.ScalarAsync<long>(
                "SELECT count(*) FROM pg_class WHERE oid IN ('records.attachments'::regclass, 'integrations.incidents'::regclass) AND relrowsecurity AND relforcerowsecurity"));
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task Checksum_mismatch_fails()
    {
        await using var db = await ThrowawayDatabase.CreateAsync();
        var directory = Path.Combine(Path.GetTempPath(), $"egx-migrations-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            foreach (var source in Directory.GetFiles("migrations", "*.sql"))
                File.Copy(source, Path.Combine(directory, Path.GetFileName(source)));
            await MigrationRunner.ApplyAsync(db.DeployConnectionString, directory);
            var appliedAt = await db.ScalarAsync<DateTime>(
                "SELECT min(applied_at) FROM platform.schema_migrations");
            await File.AppendAllTextAsync(Path.Combine(directory, "002_bff_sessions.sql"), "\n-- changed\n");
            await File.WriteAllTextAsync(Path.Combine(directory, "999_pending.sql"),
                "CREATE TABLE platform.must_not_be_created (id integer)");

            var error = await Assert.ThrowsAsync<InvalidOperationException>(
                () => MigrationRunner.ApplyAsync(db.DeployConnectionString, directory));

            Assert.Contains("002_bff_sessions.sql", error.Message);
            Assert.Null(await db.ScalarAsync<string>("SELECT to_regclass('platform.must_not_be_created')::text"));
            // Every real migration applied, the pending one after the mismatch did not.
            Assert.Equal((long)Directory.GetFiles("migrations", "*.sql").Length,
                await db.ScalarAsync<long>("SELECT count(*) FROM platform.schema_migrations"));
            Assert.Equal(appliedAt, await db.ScalarAsync<DateTime>(
                "SELECT min(applied_at) FROM platform.schema_migrations"));
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }
}
