using Npgsql;

namespace EgxGenesis.Api.Tests;

internal sealed class ThrowawayDatabase : IAsyncDisposable
{
    private readonly string name;

    private ThrowawayDatabase(string name)
    {
        this.name = name;
        AdminConnectionString = new NpgsqlConnectionStringBuilder(PostgresTestSettings.AdminConnectionString)
        {
            Database = name,
        }.ConnectionString;
        DeployConnectionString = new NpgsqlConnectionStringBuilder(PostgresTestSettings.DeployConnectionString)
        {
            Database = name,
        }.ConnectionString;
        DdlConnectionString = new NpgsqlConnectionStringBuilder(PostgresTestSettings.DdlConnectionString)
        {
            Database = name,
        }.ConnectionString;
    }

    public string AdminConnectionString { get; }
    public string DeployConnectionString { get; }
    public string DdlConnectionString { get; }

    public static async Task<ThrowawayDatabase> CreateAsync(string? bootstrapSql = null)
    {
        var db = new ThrowawayDatabase($"egx_migration_{Guid.NewGuid():N}");
        await using (var admin = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString))
        {
            await admin.OpenAsync();
            await using var create = new NpgsqlCommand($"CREATE DATABASE {db.name}", admin);
            await create.ExecuteNonQueryAsync();
        }

        try
        {
            await PostgresBootstrap.ApplyAsync(db.name, bootstrapSql);
            return db;
        }
        catch
        {
            await db.DisposeAsync();
            throw;
        }
    }

    public async Task<T> ScalarAsync<T>(string sql)
    {
        await using var conn = new NpgsqlConnection(AdminConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        var result = await cmd.ExecuteScalarAsync();
        return result is null or DBNull ? default! : (T)result;
    }

    public async ValueTask DisposeAsync()
    {
        await using var admin = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await admin.OpenAsync();
        await using (var terminate = new NpgsqlCommand(
            $"SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE datname = '{name}' AND pid <> pg_backend_pid()",
            admin))
            await terminate.ExecuteNonQueryAsync();
        await using var drop = new NpgsqlCommand($"DROP DATABASE IF EXISTS {name} WITH (FORCE)", admin);
        await drop.ExecuteNonQueryAsync();
    }
}
