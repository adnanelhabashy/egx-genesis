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
        Func<NpgsqlConnection, Task<T>> work,
        IReadOnlyCollection<string>? groups = null)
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
        if (groups is not null)
        {
            await DeclareGroupsAsync(conn, groups);
        }
        var result = await work(conn);
        await tx.CommitAsync();
        return result;
    }

    public static async Task<ApplicationTransaction> BeginAsync(
        string connectionString,
        string role,
        Guid? applicationId,
        Guid? userId,
        CancellationToken cancellationToken = default,
        IReadOnlyCollection<string>? groups = null)
    {
        ApplicationTransaction.EnsureModuleRole(role);
        var conn = new NpgsqlConnection(connectionString);
        try
        {
            await conn.OpenAsync(cancellationToken);
            var tx = await conn.BeginTransactionAsync(cancellationToken);
            try
            {
                if (applicationId is not null)
                    await DeclareAsync(conn, "app.application_id", applicationId.Value);
                if (userId is not null)
                    await DeclareAsync(conn, "app.user_id", userId.Value);
                if (groups is not null)
                    await DeclareGroupsAsync(conn, groups);
                var scope = new ApplicationTransaction(conn, tx);
                scope.SetRole(role);
                return scope;
            }
            catch
            {
                await tx.DisposeAsync();
                throw;
            }
        }
        catch
        {
            await conn.DisposeAsync();
            throw;
        }
    }

    private static async Task DeclareAsync(NpgsqlConnection conn, string setting, Guid value)
    {
        await using var cmd = new NpgsqlCommand("SELECT set_config($1, $2, true)", conn);
        cmd.Parameters.AddWithValue(setting);
        cmd.Parameters.AddWithValue(value.ToString());
        await cmd.ExecuteNonQueryAsync();
    }

    // PostgreSQL formats the array literal, so group names need no escaping here; policies
    // read it back as text[] (issue #174).
    private static async Task DeclareGroupsAsync(NpgsqlConnection conn, IReadOnlyCollection<string> groups)
    {
        await using var cmd = new NpgsqlCommand(
            """
            SELECT set_config('app.groups',
                (SELECT coalesce(array_agg(g)::text, '{}') FROM unnest($1::text[]) g), true)
            """, conn);
        cmd.Parameters.AddWithValue(groups.ToArray());
        await cmd.ExecuteNonQueryAsync();
    }
}
