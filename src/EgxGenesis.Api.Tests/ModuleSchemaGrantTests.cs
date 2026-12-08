using Npgsql;

// Applies the per-module schema grants (ADR-0001) to the real PostgreSQL from compose.yml
// and proves the isolation they exist for. The script is idempotent, so re-runs are safe.
public sealed class ModuleSchemaFixture : IAsyncLifetime
{
    public static readonly string[] Modules =
        ["applications", "access", "records", "workflows", "rules", "integrations", "endpoints", "audit"];

    public static string ConnectionStringFor(string module) =>
        $"Host=localhost;Port=5432;Username=egx_{module};Password=egx-{module}-dev-only;Database=egx_genesis";

    public async Task InitializeAsync()
    {
        var sql = await File.ReadAllTextAsync("module-schemas.sql");
        await using var conn = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        await cmd.ExecuteNonQueryAsync();
    }

    public Task DisposeAsync() => Task.CompletedTask;
}

// The fixture is injected only so xUnit applies the grants first. Serialized with the
// other Postgres suites: SharedTablesFixture applies the same idempotent script.
[Collection("Postgres")]
public class ModuleSchemaGrantTests(ModuleSchemaFixture _) : IClassFixture<ModuleSchemaFixture>
{
    [Fact]
    public async Task Every_module_role_can_use_its_own_schema()
    {
        await Task.WhenAll(ModuleSchemaFixture.Modules.Select(async module =>
        {
            await using var conn = new NpgsqlConnection(ModuleSchemaFixture.ConnectionStringFor(module));
            await conn.OpenAsync();
            await using var cmd = new NpgsqlCommand(
                $"CREATE TABLE {module}.grant_probe (id int); INSERT INTO {module}.grant_probe VALUES (1); DROP TABLE {module}.grant_probe;",
                conn);
            await cmd.ExecuteNonQueryAsync();
        }));
    }

    [Fact]
    public async Task No_module_role_can_touch_another_modules_schema()
    {
        // One connection per role (8, not 56) so the suite never nears max_connections.
        await Task.WhenAll(ModuleSchemaFixture.Modules.Select(async module =>
        {
            await using var conn = new NpgsqlConnection(ModuleSchemaFixture.ConnectionStringFor(module));
            await conn.OpenAsync();
            foreach (var other in ModuleSchemaFixture.Modules.Where(other => other != module))
            {
                await using var cmd = new NpgsqlCommand($"CREATE TABLE {other}.grant_probe (id int)", conn);
                var denied = await Assert.ThrowsAsync<PostgresException>(() => cmd.ExecuteNonQueryAsync());
                Assert.Equal("42501", denied.SqlState);
            }
        }));
    }
}
