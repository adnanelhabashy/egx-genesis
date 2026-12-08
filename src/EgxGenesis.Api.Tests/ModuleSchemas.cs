using Npgsql;

namespace EgxGenesis.Api.Tests;

/// <summary>
/// Applies the per-module schema grants (docker/postgres/module-schemas.sql) under an advisory
/// lock: the login fixture and the schema-grant fixture can initialize in parallel (xunit runs
/// test classes concurrently), and the script's DO block cannot run twice at once.
/// </summary>
internal static class ModuleSchemas
{
    private const string ConnectionString =
        "Host=localhost;Port=5432;Username=egx;Password=egx-dev-only;Database=egx_genesis";

    public static async Task ApplyAsync()
    {
        var sql = await File.ReadAllTextAsync("module-schemas.sql");
        await using var conn = new NpgsqlConnection(ConnectionString);
        await conn.OpenAsync();
        await using var transaction = await conn.BeginTransactionAsync();
        await using (var takeLock = new NpgsqlCommand("SELECT pg_advisory_xact_lock(570001)", conn, transaction))
            await takeLock.ExecuteNonQueryAsync();
        await using var cmd = new NpgsqlCommand(sql, conn, transaction);
        await cmd.ExecuteNonQueryAsync();
        await transaction.CommitAsync();
    }
}
