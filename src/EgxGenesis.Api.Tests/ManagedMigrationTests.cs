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
}
