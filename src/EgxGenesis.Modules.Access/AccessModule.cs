using EgxGenesis.Modules.Audit;
using EgxGenesis.Persistence;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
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

    /// <summary>True when the actor holds action <c>invoke</c> on an Endpoint key (#86). Unlike
    /// <see cref="CanAsync"/>, the key is matched verbatim so dotted keys never split as Entity.Field.</summary>
    Task<bool> CanEndpointAsync(Guid applicationId, Guid actorId, IReadOnlyCollection<string> groups,
        string endpointKey, CancellationToken cancellationToken = default);

    /// <summary>True when the actor — directly or through one of their directory groups —
    /// holds Application Role <paramref name="roleName"/> and has Membership in the Application (#117).</summary>
    Task<bool> HasRoleAsync(Guid applicationId, Guid actorId, IReadOnlyCollection<string> groups,
        string roleName, CancellationToken cancellationToken = default);

    /// <summary>Field names of <paramref name="entity"/> that <paramref name="roleName"/> holds
    /// an explicit action <c>read</c> grant for; an entity-level grant alone opens no field (#117).</summary>
    Task<IReadOnlyList<string>> ReadableFieldsAsync(Guid applicationId, string roleName,
        string entity, CancellationToken cancellationToken = default);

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

    /// <summary>One egx_access transaction under the Application's scope (ADR-0053): the
    /// caller writes through the methods below, appends the audit row and commits.</summary>
    Task<ApplicationTransaction> BeginAsync(Guid applicationId, CancellationToken cancellationToken = default);

    Task GrantMembershipAsync(ApplicationTransaction tx, Guid applicationId, Guid userId,
        bool creator, bool reviewer, CancellationToken cancellationToken = default);

    /// <summary>Admits a directory group to an Application (issue #174). Idempotent.</summary>
    Task GrantGroupMembershipAsync(ApplicationTransaction tx, Guid applicationId, string groupName,
        bool creator, bool reviewer, CancellationToken cancellationToken = default);

    Task RevokeGroupMembershipAsync(ApplicationTransaction tx, Guid applicationId, string groupName,
        CancellationToken cancellationToken = default);

    Task RemoveMembershipAsync(ApplicationTransaction tx, Guid applicationId, Guid userId,
        CancellationToken cancellationToken = default);

    /// <summary>Grants a defined Application Role in the caller's transaction; false when the
    /// role has no <c>access.application_roles</c> row (issue #174). Idempotent.</summary>
    Task<bool> GrantRoleToUserAsync(ApplicationTransaction tx, Guid applicationId, string roleName,
        Guid userId, CancellationToken cancellationToken = default);

    Task<bool> GrantRoleToGroupAsync(ApplicationTransaction tx, Guid applicationId, string roleName,
        string group, CancellationToken cancellationToken = default);

    Task<bool> RevokeRoleFromUserAsync(ApplicationTransaction tx, Guid applicationId, string roleName,
        Guid userId, CancellationToken cancellationToken = default);

    Task<bool> RevokeRoleFromGroupAsync(ApplicationTransaction tx, Guid applicationId, string roleName,
        string group, CancellationToken cancellationToken = default);

    /// <summary>Marks a defined Application Role cross-Partner (#446); false when the role
    /// has no <c>access.application_roles</c> row.</summary>
    Task<bool> SetRoleCrossPartnerAsync(ApplicationTransaction tx, Guid applicationId, string roleName,
        bool crossPartner, CancellationToken cancellationToken = default);

    /// <summary>Every role of one Application with the permissions it holds (issue #174) and
    /// the users and groups it is granted to (#319).</summary>
    Task<IReadOnlyList<RoleSummary>> ListRolesAsync(Guid applicationId,
        CancellationToken cancellationToken = default);

    /// <summary>User and group Memberships of one Application (issue #174).</summary>
    Task<MembershipList> ListMembershipsAsync(Guid applicationId,
        CancellationToken cancellationToken = default);
}

public sealed record Membership(bool Creator, bool Reviewer);

/// <summary>One permission of an Application Role: an action on an Entity, or on one field of
/// it when <paramref name="Field"/> is non-empty (ADR-0047).</summary>
public sealed record RolePermission(string Action, string Entity, string Field);

/// <summary>One user or directory group that holds an Application Role;
/// <paramref name="GranteeType"/> is <c>user</c> (a user id) or <c>group</c> (a name).</summary>
public sealed record RoleGrant(string GranteeType, string Grantee);

public sealed record RoleSummary(string Name, IReadOnlyList<RolePermission> Permissions,
    IReadOnlyList<RoleGrant> Grants, bool CrossPartner = false);

public sealed record MembershipSummary(Guid UserId, bool Creator, bool Reviewer);

public sealed record GroupMembershipSummary(string Group, bool Creator, bool Reviewer);

public sealed record MembershipList(IReadOnlyList<MembershipSummary> Memberships,
    IReadOnlyList<GroupMembershipSummary> Groups);

// Runs as egx_access under the target Application's scope, so the RLS isolation policies
// (001_shared_tables.sql) see exactly the Application being read or granted into.
// The connection string is read lazily so composing the host never requires database
// configuration.
internal sealed class AccessModule(Func<string> connectionString, IUserStatusCache userStatusCache) : IAccess
{
    private string? resolved;

    public string ScopeFilter(Guid actorId, string entity) => throw new NotImplementedException();

    public async Task<Membership?> GetMembershipAsync(Guid applicationId, Guid actorId,
        CancellationToken cancellationToken = default)
        => await ApplicationScope.RunAsync(ConnectionString(), applicationId, null, PartnerScope.Internal, async conn =>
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
        return await ApplicationScope.RunAsync(ConnectionString(), applicationId, null, PartnerScope.Internal, async conn =>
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
                        OR (g.grantee_type = 'group' AND g.grantee = ANY($5)))
                    -- GLOSSARY: Membership is a prerequisite for any role in an Application.
                    AND (EXISTS (
                            SELECT 1 FROM access.application_memberships m
                            WHERE m.application_id = $6 AND m.user_id = $7)
                         OR EXISTS (
                            SELECT 1 FROM access.group_memberships gm
                            WHERE gm.application_id = $6 AND gm.group_name = ANY($5))))
                -- #89: a non-internal Service Identity acts through its granted Endpoints;
                -- Records and its callers see that identity as permitted for the granted work.
                OR EXISTS (
                    SELECT 1 FROM access.service_identities s
                    JOIN access.service_grants sg ON sg.service_id = s.id
                    WHERE s.id = $7 AND NOT s.internal AND sg.application_id = $6)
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

    public async Task<bool> CanEndpointAsync(Guid applicationId, Guid actorId,
        IReadOnlyCollection<string> groups, string endpointKey, CancellationToken cancellationToken = default) =>
        await ApplicationScope.RunAsync(ConnectionString(), applicationId, null, PartnerScope.Internal, async conn =>
        {
            await using var cmd = new NpgsqlCommand(
                """
                SELECT EXISTS (
                    SELECT 1
                    FROM access.role_grants g
                    JOIN access.role_permissions p
                      ON p.application_id = g.application_id AND p.role_name = g.role_name
                    WHERE p.action = 'invoke' AND p.entity = $1 AND p.field = ''
                      AND ((g.grantee_type = 'user' AND g.grantee = $2)
                        OR (g.grantee_type = 'group' AND g.grantee = ANY($3))))
                -- GLOSSARY: Membership is a prerequisite for any role in an Application.
                AND (EXISTS (
                        SELECT 1 FROM access.application_memberships m
                        WHERE m.application_id = $4 AND m.user_id = $5)
                     OR EXISTS (
                        SELECT 1 FROM access.group_memberships gm
                        WHERE gm.application_id = $4 AND gm.group_name = ANY($3)))
                """,
                conn);
            cmd.Parameters.AddWithValue(endpointKey);
            cmd.Parameters.AddWithValue(actorId.ToString());
            cmd.Parameters.AddWithValue(groups.ToArray());
            cmd.Parameters.AddWithValue(applicationId);
            cmd.Parameters.AddWithValue(actorId);
            return (bool)(await cmd.ExecuteScalarAsync(cancellationToken))!;
        });

    public async Task<bool> HasRoleAsync(Guid applicationId, Guid actorId,
        IReadOnlyCollection<string> groups, string roleName, CancellationToken cancellationToken = default) =>
        await ApplicationScope.RunAsync(ConnectionString(), applicationId, null, PartnerScope.Internal, async conn =>
        {
            await using var cmd = new NpgsqlCommand(
                """
                SELECT EXISTS (
                    SELECT 1 FROM access.role_grants g
                    WHERE g.application_id = $1 AND g.role_name = $2
                      AND ((g.grantee_type = 'user' AND g.grantee = $3)
                        OR (g.grantee_type = 'group' AND g.grantee = ANY($4)))
                      AND (EXISTS (
                              SELECT 1 FROM access.application_memberships m
                              WHERE m.application_id = $1 AND m.user_id = $5)
                           OR EXISTS (
                              SELECT 1 FROM access.group_memberships gm
                              WHERE gm.application_id = $1 AND gm.group_name = ANY($4))))
                """,
                conn);
            cmd.Parameters.AddWithValue(applicationId);
            cmd.Parameters.AddWithValue(roleName);
            cmd.Parameters.AddWithValue(actorId.ToString());
            cmd.Parameters.AddWithValue(groups.ToArray());
            cmd.Parameters.AddWithValue(actorId);
            return (bool)(await cmd.ExecuteScalarAsync(cancellationToken))!;
        });

    public async Task<IReadOnlyList<string>> ReadableFieldsAsync(Guid applicationId, string roleName,
        string entity, CancellationToken cancellationToken = default) =>
        await ApplicationScope.RunAsync<IReadOnlyList<string>>(ConnectionString(), applicationId, null,
            PartnerScope.Internal, async conn =>
            {
                var fields = new List<string>();
                await using var cmd = new NpgsqlCommand(
                    """
                    SELECT field FROM access.role_permissions
                    WHERE application_id = $1 AND role_name = $2 AND action = 'read'
                      AND entity = $3 AND field <> ''
                    ORDER BY field
                    """,
                    conn);
                cmd.Parameters.AddWithValue(applicationId);
                cmd.Parameters.AddWithValue(roleName);
                cmd.Parameters.AddWithValue(entity);
                await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                    fields.Add(reader.GetString(0));
                return fields;
            });

    // "Entity", "Entity.Field" or "Entity.List.SubField" (ADR-0057); anything else is denied.
    private static bool TryParseResource(string resource, out string entity, out string field)
    {
        entity = resource;
        field = "";
        var dot = resource.IndexOf('.');
        if (dot < 0) return resource.Length > 0;
        entity = resource[..dot];
        field = resource[(dot + 1)..];
        var nested = field.IndexOf('.');
        if (nested < 0)
            return entity.Length > 0 && field.Length > 0;
        return entity.Length > 0 && nested > 0 && nested == field.LastIndexOf('.')
            && nested < field.Length - 1;
    }

    public async Task<IReadOnlyList<string>> ListRoleNamesAsync(Guid applicationId,
        CancellationToken cancellationToken = default)
        => await ApplicationScope.RunAsync<IReadOnlyList<string>>(ConnectionString(), applicationId, null, PartnerScope.Internal, async conn =>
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
        await ApplicationScope.RunAsync(ConnectionString(), applicationId, null, PartnerScope.Internal, async conn =>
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
        await ApplicationScope.RunAsync(ConnectionString(), applicationId, null, PartnerScope.Internal, async conn =>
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

    public Task<ApplicationTransaction> BeginAsync(Guid applicationId,
        CancellationToken cancellationToken = default) =>
        ApplicationScope.BeginAsync(ConnectionString(), "egx_access", applicationId, null, PartnerScope.Internal, cancellationToken);

    public async Task GrantMembershipAsync(ApplicationTransaction tx, Guid applicationId, Guid userId,
        bool creator, bool reviewer, CancellationToken cancellationToken = default)
    {
        tx.SetRole("egx_access");
        await using var cmd = new NpgsqlCommand(
            """
            INSERT INTO access.application_memberships (application_id, user_id, creator, reviewer)
            VALUES ($1, $2, $3, $4)
            ON CONFLICT (application_id, user_id)
            DO UPDATE SET creator = EXCLUDED.creator, reviewer = EXCLUDED.reviewer
            """,
            tx.Connection, tx.Transaction);
        cmd.Parameters.AddWithValue(applicationId);
        cmd.Parameters.AddWithValue(userId);
        cmd.Parameters.AddWithValue(creator);
        cmd.Parameters.AddWithValue(reviewer);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task GrantGroupMembershipAsync(ApplicationTransaction tx, Guid applicationId, string groupName,
        bool creator, bool reviewer, CancellationToken cancellationToken = default)
    {
        tx.SetRole("egx_access");
        await using var cmd = new NpgsqlCommand(
            """
            INSERT INTO access.group_memberships (application_id, group_name, creator, reviewer)
            VALUES ($1, $2, $3, $4)
            ON CONFLICT (application_id, group_name)
            DO UPDATE SET creator = EXCLUDED.creator, reviewer = EXCLUDED.reviewer
            """,
            tx.Connection, tx.Transaction);
        cmd.Parameters.AddWithValue(applicationId);
        cmd.Parameters.AddWithValue(groupName);
        cmd.Parameters.AddWithValue(creator);
        cmd.Parameters.AddWithValue(reviewer);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    public Task RevokeGroupMembershipAsync(ApplicationTransaction tx, Guid applicationId, string groupName,
        CancellationToken cancellationToken = default) =>
        DeleteAsync(tx, cancellationToken,
            "DELETE FROM access.group_memberships WHERE application_id = $1 AND group_name = $2",
            applicationId, groupName);

    public Task RemoveMembershipAsync(ApplicationTransaction tx, Guid applicationId, Guid userId,
        CancellationToken cancellationToken = default) =>
        DeleteAsync(tx, cancellationToken,
            "DELETE FROM access.application_memberships WHERE application_id = $1 AND user_id = $2",
            applicationId, userId);

    public Task<bool> GrantRoleToUserAsync(ApplicationTransaction tx, Guid applicationId, string roleName,
        Guid userId, CancellationToken cancellationToken = default) =>
        GrantRoleAsync(tx, applicationId, roleName, "user", userId.ToString(), cancellationToken);

    public Task<bool> GrantRoleToGroupAsync(ApplicationTransaction tx, Guid applicationId, string roleName,
        string group, CancellationToken cancellationToken = default) =>
        GrantRoleAsync(tx, applicationId, roleName, "group", group, cancellationToken);

    public async Task<bool> RevokeRoleFromUserAsync(ApplicationTransaction tx, Guid applicationId, string roleName,
        Guid userId, CancellationToken cancellationToken = default)
    {
        if (!await RevokeRoleAsync(tx, applicationId, roleName, "user", userId.ToString(), cancellationToken))
            return false;
        await userStatusCache.EvictAsync(tx, userId, cancellationToken);
        return true;
    }

    public async Task<bool> RevokeRoleFromGroupAsync(ApplicationTransaction tx, Guid applicationId, string roleName,
        string group, CancellationToken cancellationToken = default)
    {
        if (!await RevokeRoleAsync(tx, applicationId, roleName, "group", group, cancellationToken))
            return false;
        await userStatusCache.EvictAllAsync(tx, cancellationToken);
        return true;
    }

    public async Task<bool> SetRoleCrossPartnerAsync(ApplicationTransaction tx, Guid applicationId,
        string roleName, bool crossPartner, CancellationToken cancellationToken = default)
    {
        tx.SetRole("egx_access");
        if (!await RoleExistsAsync(tx, applicationId, roleName, cancellationToken))
            return false;
        await using var cmd = new NpgsqlCommand(
            """
            UPDATE access.application_roles SET cross_partner = $3
            WHERE application_id = $1 AND role_name = $2
            """, tx.Connection, tx.Transaction);
        cmd.Parameters.AddWithValue(applicationId);
        cmd.Parameters.AddWithValue(roleName);
        cmd.Parameters.AddWithValue(crossPartner);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
        return true;
    }

    // A grant on an undefined role is refused, not created: the routes answer 404 unknown_role.
    private async Task<bool> GrantRoleAsync(ApplicationTransaction tx, Guid applicationId, string roleName,
        string granteeType, string grantee, CancellationToken cancellationToken)
    {
        tx.SetRole("egx_access");
        if (!await RoleExistsAsync(tx, applicationId, roleName, cancellationToken))
            return false;
        await using var cmd = new NpgsqlCommand(
            """
            INSERT INTO access.role_grants (application_id, role_name, grantee_type, grantee)
            VALUES ($1, $2, $3, $4) ON CONFLICT DO NOTHING
            """,
            tx.Connection, tx.Transaction);
        cmd.Parameters.AddWithValue(applicationId);
        cmd.Parameters.AddWithValue(roleName);
        cmd.Parameters.AddWithValue(granteeType);
        cmd.Parameters.AddWithValue(grantee);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
        return true;
    }

    private async Task<bool> RevokeRoleAsync(ApplicationTransaction tx, Guid applicationId, string roleName,
        string granteeType, string grantee, CancellationToken cancellationToken)
    {
        tx.SetRole("egx_access");
        if (!await RoleExistsAsync(tx, applicationId, roleName, cancellationToken))
            return false;
        await using var cmd = new NpgsqlCommand(
            """
            DELETE FROM access.role_grants
            WHERE application_id = $1 AND role_name = $2 AND grantee_type = $3 AND grantee = $4
            """,
            tx.Connection, tx.Transaction);
        cmd.Parameters.AddWithValue(applicationId);
        cmd.Parameters.AddWithValue(roleName);
        cmd.Parameters.AddWithValue(granteeType);
        cmd.Parameters.AddWithValue(grantee);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
        return true;
    }

    private static async Task<bool> RoleExistsAsync(ApplicationTransaction tx, Guid applicationId,
        string roleName, CancellationToken cancellationToken)
    {
        await using var cmd = new NpgsqlCommand(
            "SELECT 1 FROM access.application_roles WHERE application_id = $1 AND role_name = $2",
            tx.Connection, tx.Transaction);
        cmd.Parameters.AddWithValue(applicationId);
        cmd.Parameters.AddWithValue(roleName);
        return await cmd.ExecuteScalarAsync(cancellationToken) is not null;
    }

    private static async Task DeleteAsync(ApplicationTransaction tx, CancellationToken cancellationToken,
        string sql, Guid applicationId, object key)
    {
        tx.SetRole("egx_access");
        await using var cmd = new NpgsqlCommand(sql, tx.Connection, tx.Transaction);
        cmd.Parameters.AddWithValue(applicationId);
        cmd.Parameters.AddWithValue(key);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    public Task<IReadOnlyList<RoleSummary>> ListRolesAsync(Guid applicationId,
        CancellationToken cancellationToken = default) =>
        ApplicationScope.RunAsync<IReadOnlyList<RoleSummary>>(ConnectionString(), applicationId, null,
            PartnerScope.Internal, async conn =>
            {
                var grants = new Dictionary<string, List<RoleGrant>>(StringComparer.Ordinal);
                await using (var grantRows = new NpgsqlCommand(
                    """
                    SELECT role_name, grantee_type, grantee FROM access.role_grants
                    WHERE application_id = $1 ORDER BY role_name, grantee_type, grantee
                    """, conn))
                {
                    grantRows.Parameters.AddWithValue(applicationId);
                    await using var grantReader = await grantRows.ExecuteReaderAsync(cancellationToken);
                    while (await grantReader.ReadAsync(cancellationToken))
                    {
                        var role = grantReader.GetString(0);
                        if (!grants.TryGetValue(role, out var held))
                            grants[role] = held = [];
                        held.Add(new RoleGrant(grantReader.GetString(1), grantReader.GetString(2)));
                    }
                }

                await using var cmd = new NpgsqlCommand(
                    """
                    SELECT r.role_name, r.cross_partner, p.action, p.entity, p.field
                    FROM access.application_roles r
                    LEFT JOIN access.role_permissions p
                      ON p.application_id = r.application_id AND p.role_name = r.role_name
                    WHERE r.application_id = $1
                    ORDER BY r.role_name, p.action, p.entity, p.field
                    """, conn);
                cmd.Parameters.AddWithValue(applicationId);
                var roles = new List<RoleSummary>();
                await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                {
                    var name = reader.GetString(0);
                    var crossPartner = reader.GetBoolean(1);
                    var permission = reader.IsDBNull(2)
                        ? null
                        : new RolePermission(reader.GetString(2), reader.GetString(3), reader.GetString(4));
                    if (roles.Count == 0 || roles[^1].Name != name)
                        roles.Add(new RoleSummary(name, new List<RolePermission>(),
                            grants.GetValueOrDefault(name) ?? [], crossPartner));
                    if (permission is not null)
                        ((List<RolePermission>)roles[^1].Permissions).Add(permission);
                }
                return roles;
            });

    public Task<MembershipList> ListMembershipsAsync(Guid applicationId,
        CancellationToken cancellationToken = default) =>
        ApplicationScope.RunAsync(ConnectionString(), applicationId, null, PartnerScope.Internal, async conn =>
        {
            var memberships = new List<MembershipSummary>();
            await using (var users = new NpgsqlCommand(
                """
                SELECT user_id, creator, reviewer FROM access.application_memberships
                WHERE application_id = $1 ORDER BY user_id
                """, conn))
            {
                users.Parameters.AddWithValue(applicationId);
                await using var reader = await users.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                    memberships.Add(new MembershipSummary(reader.GetGuid(0), reader.GetBoolean(1),
                        reader.GetBoolean(2)));
            }

            var groups = new List<GroupMembershipSummary>();
            await using (var groupRows = new NpgsqlCommand(
                """
                SELECT group_name, creator, reviewer FROM access.group_memberships
                WHERE application_id = $1 ORDER BY group_name
                """, conn))
            {
                groupRows.Parameters.AddWithValue(applicationId);
                await using var reader = await groupRows.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                    groups.Add(new GroupMembershipSummary(reader.GetString(0), reader.GetBoolean(1),
                        reader.GetBoolean(2)));
            }
            return new MembershipList(memberships, groups);
        });
}

public static class AccessModuleRegistration
{
    public static IServiceCollection AddAccessModule(
        this IServiceCollection services, Func<IServiceProvider, string> connectionString)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.AddHttpClient(KeycloakAdmin.HttpClientName, http => http.Timeout = TimeSpan.FromSeconds(10));
        return services
            .AddSingleton<IKeycloakAdmin>(sp => new KeycloakAdmin(
                sp.GetRequiredService<IHttpClientFactory>(),
                sp.GetService<IConfiguration>()))
            .AddSingleton<IUserStatusCache>(sp => new UserStatusCache(
                () => connectionString(sp),
                sp.GetRequiredService<IKeycloakAdmin>(),
                sp.GetRequiredService<TimeProvider>(),
                sp.GetService<ILogger<UserStatusCache>>()))
            .AddSingleton<KeycloakStatusPoller>()
            .AddSingleton<IAccess>(sp => new AccessModule(
                () => connectionString(sp), sp.GetRequiredService<IUserStatusCache>()))
            .AddSingleton<IPersonalTokens>(sp => new PersonalTokens(
                () => connectionString(sp), sp.GetRequiredService<IAudit>(), sp.GetRequiredService<TimeProvider>()))
            .AddSingleton<IPartnerScope>(sp => new PartnerScopeResolver(() => connectionString(sp)))
            .AddSingleton<IDelegations>(sp => new DelegationModule(() => connectionString(sp)))
            .AddServiceIdentities(connectionString)
            .AddKeycloakUsers()
            .AddKeycloakServiceClients()
            .AddSingleton<IPartnerAdministration>(sp => new PartnerAdministration(
                () => connectionString(sp), sp.GetRequiredService<IKeycloakUsers>(),
                sp.GetRequiredService<IAudit>(), sp.GetRequiredService<IOutbox>(),
                sp.GetService<ILogger<PartnerAdministration>>()));
    }
}
