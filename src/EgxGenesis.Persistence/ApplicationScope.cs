using Npgsql;

namespace EgxGenesis.Persistence;

public sealed record PartnerScope(string Mode, Guid? PartnerId)
{
    public static PartnerScope Internal { get; } = new("internal", null);
    public static PartnerScope ForPartner(Guid partnerId) => new("partner", partnerId);
}

// The only way runtime code reaches PostgreSQL (ADR-0005): every call runs inside an
// explicit transaction that first declares its Application, user and Partner scope with
// SET LOCAL, so the row-level security policies always see a scope. SET LOCAL outside a
// transaction is a silent no-op, which is why this wrapper is the single entry point;
// a call without an Application or Partner mode is denied by the policies.
public static class ApplicationScope
{
    // The ambient transaction is a mutable slot, not the transaction itself: BeginAsync sets
    // the slot in the caller's execution context synchronously, before its first await, so
    // the caller sees Current after awaiting. The asynchronous setup then fills the slot.
    private static readonly AsyncLocal<ScopeSlot?> ambient = new();

    internal sealed class ScopeSlot
    {
        public ApplicationTransaction? Scope { get; set; }
    }

    /// <summary>The transaction the current async flow opened, for a module that must write
    /// through another module in the caller's transaction without being handed it (#82:
    /// <c>IOutbox.Enqueue</c>). Null outside a scope.</summary>
    public static ApplicationTransaction? Current => ambient.Value?.Scope;

    internal static ScopeSlot? Enter(ApplicationTransaction scope)
    {
        var previous = ambient.Value;
        ambient.Value = new ScopeSlot { Scope = scope };
        return previous;
    }

    internal static void Exit(ApplicationTransaction scope, ScopeSlot? previous)
    {
        if (ReferenceEquals(ambient.Value?.Scope, scope))
            ambient.Value = previous;
    }

    public static async Task<T> RunAsync<T>(
        string connectionString,
        Guid? applicationId,
        Guid? userId,
        PartnerScope partner,
        Func<NpgsqlConnection, Task<T>> work,
        IReadOnlyCollection<string>? groups = null)
    {
        await using var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync();
        await using var tx = await conn.BeginTransactionAsync();
        await DeclareAsync(conn, "app.partner_mode", partner.Mode);
        await DeclareAsync(conn, "app.partner_id", partner.PartnerId?.ToString() ?? "");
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
        var scope = new ApplicationTransaction(conn, tx, applicationId);
        var previous = Enter(scope);
        try
        {
            var result = await work(conn);
            await tx.CommitAsync();
            return result;
        }
        finally
        {
            Exit(scope, previous);
        }
    }

    /// <summary>The scan worker's named cross-Application scope (#79): no Application is
    /// declared; only 025_attachments.sql's scan_worker policy admits rows, so the worker can
    /// claim quarantined Attachments of every Application without seeing anything else.</summary>
    public static async Task<T> RunAsScanWorkerAsync<T>(string connectionString,
        Func<NpgsqlConnection, NpgsqlTransaction, Task<T>> work,
        CancellationToken cancellationToken = default)
    {
        await using var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync(cancellationToken);
        await using var tx = await conn.BeginTransactionAsync(cancellationToken);
        await DeclareAsync(conn, "app.partner_mode", PartnerScope.Internal.Mode);
        await DeclareAsync(conn, "app.scan_worker", "on");
        var result = await work(conn, tx);
        await tx.CommitAsync(cancellationToken);
        return result;
    }

    /// <summary>The Mayan push worker's named cross-Application scope (ADR-0059): no
    /// Application is declared; only 052_attachments_mayan.sql's mayan_worker policy admits
    /// Attachment and operation rows for the clean-only push and backfill.</summary>
    public static async Task<T> RunAsMayanWorkerAsync<T>(string connectionString,
        Func<NpgsqlConnection, NpgsqlTransaction, Task<T>> work,
        CancellationToken cancellationToken = default)
    {
        await using var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync(cancellationToken);
        await using var tx = await conn.BeginTransactionAsync(cancellationToken);
        await DeclareAsync(conn, "app.partner_mode", PartnerScope.Internal.Mode);
        await DeclareAsync(conn, "app.mayan_worker", "on");
        var result = await work(conn, tx);
        await tx.CommitAsync(cancellationToken);
        return result;
    }

    public static Task<ApplicationTransaction> BeginAsync(
        string connectionString,
        string role,
        Guid? applicationId,
        Guid? userId,
        PartnerScope partner,
        CancellationToken cancellationToken = default,
        IReadOnlyCollection<string>? groups = null)
    {
        ApplicationTransaction.EnsureModuleRole(role);
        // Runs before the first await, in the caller's context: the caller must see
        // ApplicationScope.Current once its own await resumes.
        var previous = ambient.Value;
        var slot = new ScopeSlot();
        ambient.Value = slot;
        return BeginCoreAsync(connectionString, role, applicationId, userId, partner, slot, previous,
            cancellationToken, groups);
    }

    private static async Task<ApplicationTransaction> BeginCoreAsync(
        string connectionString,
        string role,
        Guid? applicationId,
        Guid? userId,
        PartnerScope partner,
        ScopeSlot slot,
        ScopeSlot? previous,
        CancellationToken cancellationToken,
        IReadOnlyCollection<string>? groups)
    {
        var conn = new NpgsqlConnection(connectionString);
        try
        {
            await conn.OpenAsync(cancellationToken);
            var tx = await conn.BeginTransactionAsync(cancellationToken);
            try
            {
                await DeclareAsync(conn, "app.partner_mode", partner.Mode);
                await DeclareAsync(conn, "app.partner_id", partner.PartnerId?.ToString() ?? "");
                if (applicationId is not null)
                    await DeclareAsync(conn, "app.application_id", applicationId.Value);
                if (userId is not null)
                    await DeclareAsync(conn, "app.user_id", userId.Value);
                if (groups is not null)
                    await DeclareGroupsAsync(conn, groups);
                var scope = new ApplicationTransaction(conn, tx, applicationId) { AmbientPrevious = previous };
                scope.SetRole(role);
                slot.Scope = scope;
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

    private static async Task DeclareAsync(NpgsqlConnection conn, string setting, Guid value) =>
        await DeclareAsync(conn, setting, value.ToString());

    private static async Task DeclareAsync(NpgsqlConnection conn, string setting, string value)
    {
        await using var cmd = new NpgsqlCommand("SELECT set_config($1, $2, true)", conn);
        cmd.Parameters.AddWithValue(setting);
        cmd.Parameters.AddWithValue(value);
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
