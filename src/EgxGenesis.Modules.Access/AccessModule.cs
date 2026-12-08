using EgxGenesis.Persistence;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace EgxGenesis.Modules.Access;

// Indicative interface (ADR-0001); signatures are refined on the module's own ticket.
public interface IAccess
{
    bool Can(Guid actorId, string action, string resource);
    string ScopeFilter(Guid actorId, string entity);

    /// <summary>
    /// Admits a user to an Application and sets their design-time roles (ADR-0015, issue #59).
    /// Idempotent: re-granting overwrites the role flags.
    /// </summary>
    Task GrantMembershipAsync(Guid applicationId, Guid userId, bool creator, bool reviewer,
        CancellationToken cancellationToken = default);
}

// Runs as egx_access under the target Application's scope, so the membership table's RLS
// isolation policy (shared-tables.sql) sees exactly the Application being granted into.
// The connection string is read lazily so composing the host never requires database
// configuration.
internal sealed class AccessModule(Func<string> connectionString) : IAccess
{
    private string? resolved;

    public bool Can(Guid actorId, string action, string resource) => throw new NotImplementedException();
    public string ScopeFilter(Guid actorId, string entity) => throw new NotImplementedException();

    public async Task GrantMembershipAsync(Guid applicationId, Guid userId, bool creator, bool reviewer,
        CancellationToken cancellationToken = default)
    {
        resolved ??= connectionString();
        await ApplicationScope.RunAsync(resolved, applicationId, null, async conn =>
        {
            await using var cmd = new NpgsqlCommand(
                """
                INSERT INTO access.application_memberships (application_id, user_id, creator, reviewer)
                VALUES ($1, $2, $3, $4)
                ON CONFLICT (application_id, user_id)
                DO UPDATE SET creator = EXCLUDED.creator, reviewer = EXCLUDED.reviewer
                """,
                conn);
            cmd.Parameters.AddWithValue(applicationId);
            cmd.Parameters.AddWithValue(userId);
            cmd.Parameters.AddWithValue(creator);
            cmd.Parameters.AddWithValue(reviewer);
            await cmd.ExecuteNonQueryAsync(cancellationToken);
            return 0;
        });
    }
}

public static class AccessModuleRegistration
{
    public static IServiceCollection AddAccessModule(
        this IServiceCollection services, Func<IServiceProvider, string> connectionString)
        => services.AddSingleton<IAccess>(sp => new AccessModule(() => connectionString(sp)));
}
