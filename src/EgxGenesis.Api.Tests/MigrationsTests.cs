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
}
