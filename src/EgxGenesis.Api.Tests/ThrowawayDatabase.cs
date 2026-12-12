using System.Diagnostics;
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
    }

    public string AdminConnectionString { get; }
    public string DeployConnectionString { get; }

    public static async Task<ThrowawayDatabase> CreateAsync()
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
            await db.BootstrapAsync();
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

    private async Task BootstrapAsync()
    {
        var start = new ProcessStartInfo("docker")
        {
            RedirectStandardInput = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
        };
        start.ArgumentList.Add("compose");
        start.ArgumentList.Add("exec");
        start.ArgumentList.Add("-T");
        start.ArgumentList.Add("postgres");
        start.ArgumentList.Add("psql");
        start.ArgumentList.Add("-U");
        start.ArgumentList.Add("egx");
        start.ArgumentList.Add("-d");
        start.ArgumentList.Add(name);
        start.ArgumentList.Add("-v");
        start.ArgumentList.Add("ON_ERROR_STOP=1");
        foreach (var module in ModuleSchemaFixture.Modules)
        {
            start.ArgumentList.Add("-v");
            start.ArgumentList.Add($"{module}_verifier=egx-{module}-dev-only");
        }
        foreach (var role in new[] { "deploy", "app", "ddl", "reporting", "audit_reader" })
        {
            start.ArgumentList.Add("-v");
            start.ArgumentList.Add($"{role}_verifier=egx-{role.Replace('_', '-')}-dev-only");
        }
        start.ArgumentList.Add("-f");
        start.ArgumentList.Add("-");

        using var process = Process.Start(start)!;
        var errors = process.StandardError.ReadToEndAsync();
        await process.StandardInput.WriteAsync(await File.ReadAllTextAsync("bootstrap.sql"));
        process.StandardInput.Close();
        await process.WaitForExitAsync();
        Assert.True(process.ExitCode == 0, await errors);
    }
}
