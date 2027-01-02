using System.Diagnostics;

namespace EgxGenesis.Api.Tests;

internal static class PostgresBootstrap
{
    /// <param name="bootstrapSql">Optional bootstrap override; the default reads bootstrap.sql.
    /// Tests simulating an older database pass a stripped copy.</param>
    public static async Task ApplyAsync(string databaseName, string? bootstrapSql = null)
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
        start.ArgumentList.Add(databaseName);
        start.ArgumentList.Add("-v");
        start.ArgumentList.Add("ON_ERROR_STOP=1");
        foreach (var module in ModuleSchemaFixture.Modules)
        {
            start.ArgumentList.Add("-v");
            start.ArgumentList.Add($"{module}_verifier=egx-{module}-dev-only");
        }
        foreach (var role in new[] { "deploy", "app", "ddl", "reporting", "audit_reader", "retention" })
        {
            start.ArgumentList.Add("-v");
            start.ArgumentList.Add($"{role}_verifier=egx-{role.Replace('_', '-')}-dev-only");
        }
        start.ArgumentList.Add("-f");
        start.ArgumentList.Add("-");

        using var process = Process.Start(start)!;
        var errors = process.StandardError.ReadToEndAsync();
        await process.StandardInput.WriteAsync(bootstrapSql ?? await File.ReadAllTextAsync("bootstrap.sql"));
        process.StandardInput.Close();
        await process.WaitForExitAsync();
        Assert.True(process.ExitCode == 0, await errors);
    }
}
