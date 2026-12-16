using EgxGenesis.Persistence;
using Npgsql;

namespace EgxGenesis.Modules.Access;

// Out-of-office delegation (ADR-0048, issue #84): a person hands their named Human Tasks to
// a colleague for a date range, only while the colleague holds the same Application Role.
// The delegator is always the authenticated caller, never a request field.
public interface IDelegations
{
    Task<DelegationResult> CreateAsync(Guid applicationId, Guid delegatorId, Guid delegateId,
        string roleName, DateOnly fromDate, DateOnly toDate,
        CancellationToken cancellationToken = default);

    Task<bool> RevokeAsync(Guid applicationId, Guid delegatorId, Guid delegationId,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<DelegationInfo>> ListAsync(Guid applicationId, Guid delegatorId,
        CancellationToken cancellationToken = default);

    // What the caller may delegate: each Application Role they hold by direct grant, with the
    // other members who hold it the same way (the exact preconditions CreateAsync enforces).
    Task<IReadOnlyList<DelegationChoice>> ListChoicesAsync(Guid applicationId, Guid delegatorId,
        CancellationToken cancellationToken = default);
}

public sealed record DelegationChoice(string RoleName, IReadOnlyList<Guid> Colleagues);

public sealed record DelegationResult(int StatusCode, Guid? Id, string? Error);

public sealed record DelegationInfo(Guid Id, Guid DelegateId, string RoleName,
    DateOnly FromDate, DateOnly ToDate, DateTimeOffset? RevokedAt);

// Runs as egx_access under the target Application's scope, so the isolation policy
// (019_access_delegations.sql) sees exactly the Application being written or read.
internal sealed class DelegationModule(Func<string> connectionString) : IDelegations
{
    private string? resolved;

    public async Task<DelegationResult> CreateAsync(Guid applicationId, Guid delegatorId, Guid delegateId,
        string roleName, DateOnly fromDate, DateOnly toDate, CancellationToken cancellationToken = default)
    {
        // own_user shows each person only their own access.partner_users row, so the
        // delegate's Partner is read under the delegate's scope before the write's scope.
        var delegatePartner = await PartnerOfAsync(applicationId, delegateId, cancellationToken);
        return await ApplicationScope.RunAsync(ConnectionString(), applicationId, delegatorId,
            PartnerScope.Internal, async conn =>
            {
                if (!await IsMemberAsync(conn, applicationId, delegatorId, cancellationToken))
                    return new DelegationResult(403, null, "not_a_member");
                if (!await IsMemberAsync(conn, applicationId, delegateId, cancellationToken))
                    return new DelegationResult(403, null, "not_a_member");
                if (toDate < fromDate)
                    return new DelegationResult(400, null, "invalid_date_range");
                if (!await HasDirectRoleAsync(conn, applicationId, roleName, delegatorId, cancellationToken))
                    return new DelegationResult(400, null, "delegator_without_role");
                if (!await HasDirectRoleAsync(conn, applicationId, roleName, delegateId, cancellationToken))
                    return new DelegationResult(400, null, "delegate_without_role");
                var partnerOwner = await PartnerOfAsync(conn, delegatorId, cancellationToken);
                if (partnerOwner != delegatePartner)
                    return new DelegationResult(400, null, "cross_partner");

                var id = Guid.NewGuid();
                await using var cmd = new NpgsqlCommand(
                    """
                    INSERT INTO access.delegations
                        (id, application_id, delegator_id, delegate_id, role_name, from_date, to_date,
                         partner_owner_id)
                    VALUES ($1, $2, $3, $4, $5, $6, $7, $8)
                    """, conn);
                cmd.Parameters.AddWithValue(id);
                cmd.Parameters.AddWithValue(applicationId);
                cmd.Parameters.AddWithValue(delegatorId);
                cmd.Parameters.AddWithValue(delegateId);
                cmd.Parameters.AddWithValue(roleName);
                cmd.Parameters.AddWithValue(fromDate);
                cmd.Parameters.AddWithValue(toDate);
                cmd.Parameters.AddWithValue(partnerOwner is { } partner ? partner : DBNull.Value);
                await cmd.ExecuteNonQueryAsync(cancellationToken);
                // ADR-0048: the delegation itself is audited in the same transaction as the row.
                await using var audit = new NpgsqlCommand(
                    """
                    SELECT audit.append('delegation.created', $1, jsonb_build_object(
                        'application', $2::text, 'delegation', $3::text, 'delegate', $4::text,
                        'role', $5, 'from', $6::text, 'to', $7::text, 'partner', $8::text))
                    """, conn);
                audit.Parameters.AddWithValue(delegatorId.ToString());
                audit.Parameters.AddWithValue(applicationId);
                audit.Parameters.AddWithValue(id);
                audit.Parameters.AddWithValue(delegateId);
                audit.Parameters.AddWithValue(roleName);
                audit.Parameters.AddWithValue(fromDate);
                audit.Parameters.AddWithValue(toDate);
                audit.Parameters.AddWithValue(partnerOwner is { } auditedPartner
                    ? auditedPartner.ToString() : DBNull.Value);
                await audit.ExecuteScalarAsync(cancellationToken);
                return new DelegationResult(201, id, null);
            });
    }

    private Task<Guid?> PartnerOfAsync(Guid applicationId, Guid userId, CancellationToken cancellationToken) =>
        ApplicationScope.RunAsync<Guid?>(ConnectionString(), applicationId, userId, PartnerScope.Internal,
            conn => PartnerOfAsync(conn, userId, cancellationToken));

    private static async Task<Guid?> PartnerOfAsync(NpgsqlConnection conn, Guid userId,
        CancellationToken cancellationToken)
    {
        await using var cmd = new NpgsqlCommand(
            "SELECT partner_id FROM access.partner_users WHERE user_id = $1", conn);
        cmd.Parameters.AddWithValue(userId);
        return await cmd.ExecuteScalarAsync(cancellationToken) is Guid partnerId ? partnerId : null;
    }

    private static async Task<bool> IsMemberAsync(NpgsqlConnection conn, Guid applicationId, Guid userId,
        CancellationToken cancellationToken)
    {
        await using var cmd = new NpgsqlCommand(
            """
            SELECT EXISTS (SELECT 1 FROM access.application_memberships
                           WHERE application_id = $1 AND user_id = $2)
            """, conn);
        cmd.Parameters.AddWithValue(applicationId);
        cmd.Parameters.AddWithValue(userId);
        return (bool)(await cmd.ExecuteScalarAsync(cancellationToken))!;
    }

    // "Holds the role" is a direct user grant (ADR-0048): a group grant would delegate a
    // role the delegate holds only through directory membership the platform does not store.
    private static async Task<bool> HasDirectRoleAsync(NpgsqlConnection conn, Guid applicationId,
        string roleName, Guid userId, CancellationToken cancellationToken)
    {
        await using var cmd = new NpgsqlCommand(
            """
            SELECT EXISTS (SELECT 1 FROM access.role_grants
                           WHERE application_id = $1 AND role_name = $2
                             AND grantee_type = 'user' AND grantee = $3)
            """, conn);
        cmd.Parameters.AddWithValue(applicationId);
        cmd.Parameters.AddWithValue(roleName);
        cmd.Parameters.AddWithValue(userId.ToString());
        return (bool)(await cmd.ExecuteScalarAsync(cancellationToken))!;
    }

    public Task<bool> RevokeAsync(Guid applicationId, Guid delegatorId, Guid delegationId,
        CancellationToken cancellationToken = default) =>
        ApplicationScope.RunAsync(ConnectionString(), applicationId, delegatorId, PartnerScope.Internal,
            async conn =>
            {
                await using var cmd = new NpgsqlCommand(
                    """
                    UPDATE access.delegations SET revoked_at = now()
                    WHERE application_id = $1 AND id = $2 AND delegator_id = $3 AND revoked_at IS NULL
                    """, conn);
                cmd.Parameters.AddWithValue(applicationId);
                cmd.Parameters.AddWithValue(delegationId);
                cmd.Parameters.AddWithValue(delegatorId);
                if (await cmd.ExecuteNonQueryAsync(cancellationToken) == 0)
                    return false;
                await using var audit = new NpgsqlCommand(
                    """
                    SELECT audit.append('delegation.revoked', $1, jsonb_build_object(
                        'application', $2::text, 'delegation', $3::text))
                    """, conn);
                audit.Parameters.AddWithValue(delegatorId.ToString());
                audit.Parameters.AddWithValue(applicationId);
                audit.Parameters.AddWithValue(delegationId);
                await audit.ExecuteScalarAsync(cancellationToken);
                return true;
            });

    public Task<IReadOnlyList<DelegationInfo>> ListAsync(Guid applicationId, Guid delegatorId,
        CancellationToken cancellationToken = default) =>
        ApplicationScope.RunAsync<IReadOnlyList<DelegationInfo>>(ConnectionString(), applicationId,
            delegatorId, PartnerScope.Internal, async conn =>
            {
                await using var cmd = new NpgsqlCommand(
                    """
                    SELECT id, delegate_id, role_name, from_date, to_date, revoked_at
                    FROM access.delegations
                    WHERE application_id = $1 AND delegator_id = $2
                    ORDER BY created_at DESC, id
                    """, conn);
                cmd.Parameters.AddWithValue(applicationId);
                cmd.Parameters.AddWithValue(delegatorId);
                var rows = new List<DelegationInfo>();
                await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                    rows.Add(new DelegationInfo(reader.GetGuid(0), reader.GetGuid(1), reader.GetString(2),
                        reader.GetFieldValue<DateOnly>(3), reader.GetFieldValue<DateOnly>(4),
                        reader.IsDBNull(5) ? null : reader.GetFieldValue<DateTimeOffset>(5)));
                return rows;
            });

    public Task<IReadOnlyList<DelegationChoice>> ListChoicesAsync(Guid applicationId, Guid delegatorId,
        CancellationToken cancellationToken = default) =>
        ApplicationScope.RunAsync<IReadOnlyList<DelegationChoice>>(ConnectionString(), applicationId,
            delegatorId, PartnerScope.Internal, async conn =>
            {
                if (!await IsMemberAsync(conn, applicationId, delegatorId, cancellationToken))
                    return [];
                await using var cmd = new NpgsqlCommand(
                    """
                    SELECT g.role_name, g.grantee
                    FROM access.role_grants g
                    JOIN access.application_memberships m
                      ON m.application_id = g.application_id AND m.user_id::text = g.grantee
                    WHERE g.application_id = $1 AND g.grantee_type = 'user'
                      AND g.role_name IN (SELECT role_name FROM access.role_grants
                                          WHERE application_id = $1 AND grantee_type = 'user' AND grantee = $2)
                    ORDER BY g.role_name
                    """, conn);
                cmd.Parameters.AddWithValue(applicationId);
                cmd.Parameters.AddWithValue(delegatorId.ToString());
                var byRole = new SortedDictionary<string, List<Guid>>(StringComparer.Ordinal);
                await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                {
                    var role = reader.GetString(0);
                    if (!byRole.TryGetValue(role, out var people)) byRole[role] = people = [];
                    if (Guid.TryParse(reader.GetString(1), out var user) && user != delegatorId)
                        people.Add(user);
                }
                return byRole.Select(pair => new DelegationChoice(pair.Key, pair.Value)).ToList();
            });

    private string ConnectionString() => resolved ??= connectionString();
}
