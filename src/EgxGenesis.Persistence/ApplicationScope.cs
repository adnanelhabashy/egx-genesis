using Npgsql;

namespace EgxGenesis.Persistence;

// The only way runtime code reaches PostgreSQL (ADR-0005): every call runs inside an
// explicit transaction that first declares its Application (and, for the Task Inbox,
// its user) with SET LOCAL, so the row-level security policies always see a scope.
// SET LOCAL outside a transaction is a silent no-op, which is why this wrapper is the
// single entry point; a call without an Application is denied by every policy.
public static class ApplicationScope
{
    public static async Task<T> RunAsync<T>(
        string connectionString,
        Guid? applicationId,
        Guid? userId,
        Func<NpgsqlConnection, Task<T>> work)
    {
        await using var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync();
        await using var tx = await conn.BeginTransactionAsync();
        if (applicationId is not null)
        {
            await DeclareAsync(conn, "app.application_id", applicationId.Value);
        }
        if (userId is not null)
        {
            await DeclareAsync(conn, "app.user_id", userId.Value);
        }
        var result = await work(conn);
        await tx.CommitAsync();
        return result;
    }

    private static async Task DeclareAsync(NpgsqlConnection conn, string setting, Guid value)
    {
        await using var cmd = new NpgsqlCommand("SELECT set_config($1, $2, true)", conn);
        cmd.Parameters.AddWithValue(setting);
        cmd.Parameters.AddWithValue(value.ToString());
        await cmd.ExecuteNonQueryAsync();
    }
}
