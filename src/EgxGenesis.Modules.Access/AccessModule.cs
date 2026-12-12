using EgxGenesis.Persistence;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace EgxGenesis.Modules.Access;

// Indicative interface (ADR-0001); signatures are refined on the module's own ticket.
public interface IAccess
{
    /// <summary>The actor's design-time roles in one Application (ADR-0015), or null when
    /// they hold no Membership there. Design-time authorization (issue #61) reads this.</summary>
    Task<Membership?> GetMembershipAsync(Guid applicationId, Guid actorId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Deny by default (ADR-0047, issue #60): true only when the actor — directly or
    /// through one of their directory groups — holds an Application Role with an
    /// explicit permission for <paramref name="action"/> on <paramref name="resource"/>
    /// ("Entity" or "Entity.Field"). Entity-level and field-level permissions are
    /// distinct grants: an entity-level grant never opens a field.
    /// </summary>
    Task<bool> CanAsync(Guid applicationId, Guid actorId, IReadOnlyCollection<string> groups,
        string action, string resource, CancellationToken cancellationToken = default);

    string ScopeFilter(Guid actorId, string entity);

    /// <summary>The Application Role names defined in one Application, sorted (GLOSSARY).</summary>
    Task<IReadOnlyList<string>> ListRoleNamesAsync(Guid applicationId,
        CancellationToken cancellationToken = default);

    /// <summary>Defines an Application Role (GLOSSARY) inside one Application. Idempotent.</summary>
    Task DefineRoleAsync(Guid applicationId, string roleName, CancellationToken cancellationToken = default);

    /// <summary>Grants a defined Application Role to a directory user. Idempotent.</summary>
    Task GrantRoleToUserAsync(Guid applicationId, string roleName, Guid userId,
        CancellationToken cancellationToken = default);

    /// <summary>Grants a defined Application Role to a directory group. Idempotent.</summary>
    Task GrantRoleToGroupAsync(Guid applicationId, string roleName, string group,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Grants a defined Application Role a permission: an action on an Entity, or on one
    /// field of it when <paramref name="field"/> is given. Idempotent.
    /// </summary>
    Task GrantPermissionAsync(Guid applicationId, string roleName, string action, string entity,
        string? field = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Admits a user to an Application and sets their design-time roles (ADR-0015, issue #59).
    /// Idempotent: re-granting overwrites the role flags.
    /// </summary>
    Task GrantMembershipAsync(Guid applicationId, Guid userId, bool creator, bool reviewer,
        CancellationToken cancellationToken = default);
}

public sealed record Membership(bool Creator, bool Reviewer);

// Runs as egx_access under the target Application's scope, so the RLS isolation policies
// (001_shared_tables.sql) see exactly the Application being read or granted into.
// The connection string is read lazily so composing the host never requires database
// configuration.
internal sealed class AccessModule(Func<string> connectionString) : IAccess
{
    private string? resolved;

    public string ScopeFilter(Guid actorId, string entity) => throw new NotImplementedException();

    public async Task<Membership?> GetMembershipAsync(Guid applicationId, Guid actorId,
        CancellationToken cancellationToken = default)
        => await ApplicationScope.RunAsync(ConnectionString(), applicationId, null, async conn =>
        {
            await using var cmd = new NpgsqlCommand(
                """
                SELECT creator, reviewer FROM access.application_memberships
                WHERE application_id = $1 AND user_id = $2
                """,
                conn);
            cmd.Parameters.AddWithValue(applicationId);
            cmd.Parameters.AddWithValue(actorId);
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            return await reader.ReadAsync(cancellationToken)
                ? new Membership(reader.GetBoolean(0), reader.GetBoolean(1))
                : null;
        });

    public async Task<bool> CanAsync(Guid applicationId, Guid actorId, IReadOnlyCollection<string> groups,
        string action, string resource, CancellationToken cancellationToken = default)
    {
        if (!TryParseResource(resource, out var entity, out var field)) return false;
        return await ApplicationScope.RunAsync(ConnectionString(), applicationId, null, async conn =>
        {
            await using var cmd = new NpgsqlCommand(
                """
                SELECT EXISTS (
                    SELECT 1
                    FROM access.role_grants g
                    JOIN access.role_permissions p
                      ON p.application_id = g.application_id AND p.role_name = g.role_name
                    WHERE p.action = $1 AND p.entity = $2 AND p.field = $3
                      AND ((g.grantee_type = 'user' AND g.grantee = $4)
                        OR (g.grantee_type = 'group' AND g.grantee = ANY($5))))
                -- GLOSSARY: Membership is a prerequisite for any role in an Application.
                -- shortcut: only user Membership exists; group admission (GLOSSARY allows it)
                -- needs a grantee column on application_memberships when it is required.
                AND EXISTS (
                    SELECT 1 FROM access.application_memberships m
                    WHERE m.application_id = $6 AND m.user_id = $7)
                """,
                conn);
            cmd.Parameters.AddWithValue(action);
            cmd.Parameters.AddWithValue(entity);
            cmd.Parameters.AddWithValue(field);
            cmd.Parameters.AddWithValue(actorId.ToString());
            cmd.Parameters.AddWithValue(groups.ToArray());
            cmd.Parameters.AddWithValue(applicationId);
            cmd.Parameters.AddWithValue(actorId);
            return (bool)(await cmd.ExecuteScalarAsync(cancellationToken))!;
        });
    }

    // "Entity" or "Entity.Field"; anything else is denied, never an error.
    private static bool TryParseResource(string resource, out string entity, out string field)
    {
        entity = resource;
        field = "";
        var dot = resource.IndexOf('.');
        if (dot < 0) return resource.Length > 0;
        entity = resource[..dot];
        field = resource[(dot + 1)..];
        return entity.Length > 0 && field.Length > 0 && !field.Contains('.');
    }

    public async Task<IReadOnlyList<string>> ListRoleNamesAsync(Guid applicationId,
        CancellationToken cancellationToken = default)
        => await ApplicationScope.RunAsync<IReadOnlyList<string>>(ConnectionString(), applicationId, null, async conn =>
        {
            await using var cmd = new NpgsqlCommand(
                "SELECT role_name FROM access.application_roles WHERE application_id = $1 ORDER BY role_name",
                conn);
            cmd.Parameters.AddWithValue(applicationId);
            var roles = new List<string>();
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                roles.Add(reader.GetString(0));
            return roles;
        });

    public Task DefineRoleAsync(Guid applicationId, string roleName, CancellationToken cancellationToken = default)
        => ExecuteAsync(applicationId, cancellationToken,
            "INSERT INTO access.application_roles (application_id, role_name) VALUES ($1, $2) ON CONFLICT DO NOTHING",
            applicationId, roleName);

    public Task GrantRoleToUserAsync(Guid applicationId, string roleName, Guid userId,
        CancellationToken cancellationToken = default)
        => GrantRoleAsync(applicationId, roleName, "user", userId.ToString(), cancellationToken);

    public Task GrantRoleToGroupAsync(Guid applicationId, string roleName, string group,
        CancellationToken cancellationToken = default)
        => GrantRoleAsync(applicationId, roleName, "group", group, cancellationToken);

    private Task GrantRoleAsync(Guid applicationId, string roleName, string granteeType, string grantee,
        CancellationToken cancellationToken)
        => ExecuteAsync(applicationId, cancellationToken,
            """
            INSERT INTO access.role_grants (application_id, role_name, grantee_type, grantee)
            VALUES ($1, $2, $3, $4) ON CONFLICT DO NOTHING
            """,
            applicationId, roleName, granteeType, grantee);

    public Task GrantPermissionAsync(Guid applicationId, string roleName, string action, string entity,
        string? field = null, CancellationToken cancellationToken = default)
        => ExecuteAsync(applicationId, cancellationToken,
            """
            INSERT INTO access.role_permissions (application_id, role_name, action, entity, field)
            VALUES ($1, $2, $3, $4, $5) ON CONFLICT DO NOTHING
            """,
            applicationId, roleName, action, entity, field ?? "");

    private async Task ExecuteAsync(Guid applicationId, CancellationToken cancellationToken,
        string sql, params object[] args)
    {
        await ApplicationScope.RunAsync(ConnectionString(), applicationId, null, async conn =>
        {
            await using var cmd = new NpgsqlCommand(sql, conn);
            foreach (var arg in args) cmd.Parameters.AddWithValue(arg);
            await cmd.ExecuteNonQueryAsync(cancellationToken);
            return 0;
        });
    }

    private string ConnectionString() => resolved ??= connectionString();

    public async Task GrantMembershipAsync(Guid applicationId, Guid userId, bool creator, bool reviewer,
        CancellationToken cancellationToken = default)
    {
        await ApplicationScope.RunAsync(ConnectionString(), applicationId, null, async conn =>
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
