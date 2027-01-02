using Npgsql;

namespace EgxGenesis.Api.Tests;

/// <summary>#566: a finished test class must not keep its connections, or a later one finds
/// the shared PostgreSQL full.</summary>
[Collection("Postgres")]
public sealed class PostgresTestSettingsTests
{
    public static TheoryData<string> ConnectionStrings => new()
    {
        PostgresTestSettings.AdminConnectionString,
        PostgresTestSettings.DeployConnectionString,
        PostgresTestSettings.DdlConnectionString,
        ModuleSchemaFixture.ConnectionStringFor("records"),
        AuditFixture.ReaderConnectionString,
    };

    [Theory]
    [MemberData(nameof(ConnectionStrings))]
    public void Every_test_connection_string_drops_idle_connections(string connectionString) =>
        Assert.InRange(new NpgsqlConnectionStringBuilder(connectionString).ConnectionIdleLifetime, 1, 10);

    [Fact]
    public async Task Idle_connections_are_closed_within_seconds()
    {
        var name = $"idle-{Guid.NewGuid():N}";
        var pooled = new NpgsqlConnectionStringBuilder(PostgresTestSettings.AdminConnectionString)
            { ApplicationName = name }.ConnectionString;
        var connections = Enumerable.Range(0, 5).Select(_ => new NpgsqlConnection(pooled)).ToList();
        foreach (var connection in connections) await connection.OpenAsync();
        Assert.Equal(5, await OpenAsync(name));
        foreach (var connection in connections) await connection.DisposeAsync();

        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (await OpenAsync(name) > 0 && DateTime.UtcNow < deadline)
            await Task.Delay(200);
        Assert.Equal(0, await OpenAsync(name));
    }

    private static async Task<long> OpenAsync(string applicationName)
    {
        await using var admin = new NpgsqlConnection(PostgresTestSettings.AdminConnectionString);
        await admin.OpenAsync();
        await using var count = new NpgsqlCommand(
            "SELECT count(*) FROM pg_stat_activity WHERE application_name = $1", admin);
        count.Parameters.AddWithValue(applicationName);
        return (long)(await count.ExecuteScalarAsync())!;
    }
}
