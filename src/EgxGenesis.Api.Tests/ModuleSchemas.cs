using Npgsql;

namespace EgxGenesis.Api.Tests;

/// <summary>
/// Applies the per-module schema grants (docker/postgres/module-schemas.sql) under an advisory
/// lock: the login fixture and the schema-grant fixture can initialize in parallel (xunit runs
/// test classes concurrently), and the script's DO block cannot run twice at once.
/// </summary>
internal static class ModuleSchemas
{
    public static Task ApplyAsync(params string[] migrations) =>
        ApplyToDatabaseAsync(PostgresTestSettings.AdminConnectionString, migrations);

    public static async Task ApplyToDatabaseAsync(string connectionString, params string[] migrations)
    {
        var sql = await File.ReadAllTextAsync("module-schemas.sql");
        await using var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync();
        await using var transaction = await conn.BeginTransactionAsync();
        await using (var takeLock = new NpgsqlCommand("SELECT pg_advisory_xact_lock(570001)", conn, transaction))
            await takeLock.ExecuteNonQueryAsync();
        await using var cmd = new NpgsqlCommand(sql, conn, transaction);
        await cmd.ExecuteNonQueryAsync();
        foreach (var migration in migrations)
        {
            await using var apply = new NpgsqlCommand(await File.ReadAllTextAsync(migration), conn, transaction);
            await apply.ExecuteNonQueryAsync();
        }
        await transaction.CommitAsync();
    }
}
