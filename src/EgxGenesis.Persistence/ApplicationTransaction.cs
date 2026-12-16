using Npgsql;

namespace EgxGenesis.Persistence;

// One egx_app connection and transaction across module calls (ADR-0053). SET LOCAL ROLE
// lasts until COMMIT, so each module call sets its own role explicitly.
public sealed class ApplicationTransaction : IAsyncDisposable
{
    private static readonly string[] ModuleRoles =
    [
        "egx_applications", "egx_access", "egx_records", "egx_workflows",
        "egx_rules", "egx_integrations", "egx_endpoints",
    ];

    internal ApplicationTransaction(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid? applicationId = null)
    {
        Connection = connection;
        Transaction = transaction;
        ApplicationId = applicationId;
    }

    public NpgsqlConnection Connection { get; }
    public NpgsqlTransaction Transaction { get; }

    /// <summary>The Application scope's uuid, for correlated logs and traces (#220, #186).</summary>
    public Guid? ApplicationId { get; }

    internal ApplicationScope.ScopeSlot? AmbientPrevious { get; set; }

    public void SetRole(string role)
    {
        EnsureModuleRole(role);
        // Role names cannot be SQL parameters; only the fixed allowlist reaches this SQL.
        using var cmd = new NpgsqlCommand($"SET LOCAL ROLE {role}", Connection, Transaction);
        cmd.ExecuteNonQuery();
    }

    internal static void EnsureModuleRole(string role)
    {
        if (!ModuleRoles.Contains(role, StringComparer.Ordinal))
            throw new ArgumentException($"Unknown module role '{role}'.", nameof(role));
    }

    public async ValueTask DisposeAsync()
    {
        ApplicationScope.Exit(this, AmbientPrevious);
        await Transaction.DisposeAsync();
        await Connection.DisposeAsync();
    }
}
