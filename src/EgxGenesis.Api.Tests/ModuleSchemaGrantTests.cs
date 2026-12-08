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

public class ModuleSchemaGrantTests : IClassFixture<ModuleSchemaFixture>
{
    // The fixture exists for its InitializeAsync; the tests only need the applied grants.
    public ModuleSchemaGrantTests(ModuleSchemaFixture fixture)
    {
    }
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
        await Task.WhenAll(ModuleSchemaFixture.Modules.SelectMany(module =>
            ModuleSchemaFixture.Modules.Where(other => other != module).Select(async other =>
            {
                await using var conn = new NpgsqlConnection(ModuleSchemaFixture.ConnectionStringFor(module));
                await conn.OpenAsync();
                await using var cmd = new NpgsqlCommand($"CREATE TABLE {other}.grant_probe (id int)", conn);
                var denied = await Assert.ThrowsAsync<PostgresException>(() => cmd.ExecuteNonQueryAsync());
                Assert.Equal("42501", denied.SqlState);
            })));
    }
}
