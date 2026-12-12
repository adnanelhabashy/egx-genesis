using System.Text.RegularExpressions;
using EgxGenesis.Worker;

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
            await File.WriteAllTextAsync(Path.Combine(directory, "005_pending.sql"),
                "CREATE TABLE platform.must_not_be_created (id integer)");

            var error = await Assert.ThrowsAsync<InvalidOperationException>(
                () => MigrationRunner.ApplyAsync(db.DeployConnectionString, directory));

            Assert.Contains("002_bff_sessions.sql", error.Message);
            Assert.Null(await db.ScalarAsync<string>("SELECT to_regclass('platform.must_not_be_created')::text"));
            Assert.Equal(4L, await db.ScalarAsync<long>("SELECT count(*) FROM platform.schema_migrations"));
            Assert.Equal(appliedAt, await db.ScalarAsync<DateTime>(
                "SELECT min(applied_at) FROM platform.schema_migrations"));
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }
}
