using Npgsql;

// Applies the per-module schemas (#55) and the shared tables with their RLS policies
// (ADR-0005, issue #56) to the real PostgreSQL from compose.yml. Both scripts are
// idempotent, so re-runs are safe.
public sealed class SharedTablesFixture : IAsyncLifetime
{
    public static readonly string[] Modules =
        ["applications", "access", "records", "workflows", "rules", "integrations", "endpoints", "audit"];

    public static string ConnectionStringFor(string module) => ModuleSchemaFixture.ConnectionStringFor(module);

    public async Task InitializeAsync()
    {
        await using var conn = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await conn.OpenAsync();
        foreach (var script in new[] { "module-schemas.sql", "shared-tables.sql" })
        {
            await using var cmd = new NpgsqlCommand(await File.ReadAllTextAsync(script), conn);
            await cmd.ExecuteNonQueryAsync();
        }
    }

    public Task DisposeAsync() => Task.CompletedTask;

    // Tests share one database and xunit does not guarantee their order; each test
    // starts from empty tables and seeds exactly what it asserts on.
    public async Task ResetDataAsync()
    {
        await using var conn = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(
            "TRUNCATE records.business_records, workflows.human_tasks, access.application_memberships", conn);
        await cmd.ExecuteNonQueryAsync();
    }

    public async Task<IReadOnlyList<T>> AdminQueryAsync<T>(string sql, Func<NpgsqlDataReader, T> read)
    {
        await using var conn = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        var rows = new List<T>();
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync()) rows.Add(read(reader));
        return rows;
    }

    public async Task<T> AdminQuerySingleAsync<T>(string sql)
    {
        await using var conn = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        var result = await cmd.ExecuteScalarAsync();
        return result is null ? default! : (T)result;
    }
}