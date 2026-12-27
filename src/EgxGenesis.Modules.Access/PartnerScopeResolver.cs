using EgxGenesis.Persistence;
using Npgsql;

namespace EgxGenesis.Modules.Access;

public interface IPartnerScope
{
    Task<PartnerScope> ResolveAsync(Guid applicationId, Guid actorId,
        IReadOnlyCollection<string> groups, CancellationToken cancellationToken = default);

    /// <summary>True when the server-side <c>access.partner_users</c> has a row for this user.</summary>
    Task<bool> IsPartnerUserAsync(Guid userId, CancellationToken cancellationToken = default);
}

// Resolves the caller's Partner on the server from access.partner_users on every request
// (ADR-0022, issue #77), never from a token or claim. A partner user gets 'partner' unless
// a held Application Role grants cross_partner, which switches the request to 'internal'
// and writes partner.cross_access in the same transaction.
internal sealed class PartnerScopeResolver(Func<string> connectionString) : IPartnerScope
{
    private string? resolved;

    public async Task<bool> IsPartnerUserAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        await using var tx = await ApplicationScope.BeginAsync(
            resolved ??= connectionString(), "egx_access", null, userId, PartnerScope.Internal, cancellationToken);
        await using var cmd = new NpgsqlCommand(
            "SELECT EXISTS (SELECT 1 FROM access.partner_users WHERE user_id = $1)", tx.Connection, tx.Transaction);
        cmd.Parameters.AddWithValue(userId);
        return (bool)(await cmd.ExecuteScalarAsync(cancellationToken))!;
    }

    public async Task<PartnerScope> ResolveAsync(Guid applicationId, Guid actorId,
        IReadOnlyCollection<string> groups, CancellationToken cancellationToken = default)
    {
        // BeginAsync sets LOCAL ROLE egx_access, so this works both for the egx_access login
        // and for the shared NOINHERIT egx_app login (ADR-0053).
        await using var tx = await ApplicationScope.BeginAsync(
            resolved ??= connectionString(), "egx_access", applicationId, actorId,
            PartnerScope.Internal, cancellationToken, groups);
        var conn = tx.Connection;

        await using var user = new NpgsqlCommand(
            "SELECT partner_id FROM access.partner_users WHERE user_id = $1", conn);
        user.Parameters.AddWithValue(actorId);
        if (await user.ExecuteScalarAsync(cancellationToken) is not Guid partnerId)
            return PartnerScope.Internal;

        string? crossRole;
        await using (var role = new NpgsqlCommand(
            """
            SELECT r.role_name
            FROM access.role_grants g
            JOIN access.application_roles r
              ON r.application_id = g.application_id AND r.role_name = g.role_name
            WHERE g.application_id = $1 AND r.cross_partner
              AND ((g.grantee_type = 'user' AND g.grantee = $2)
                OR (g.grantee_type = 'group' AND g.grantee = ANY($3)))
            ORDER BY r.role_name
            LIMIT 1
            """, conn))
        {
            role.Parameters.AddWithValue(applicationId);
            role.Parameters.AddWithValue(actorId.ToString());
            role.Parameters.AddWithValue(groups.ToArray());
            crossRole = await role.ExecuteScalarAsync(cancellationToken) as string;
        }
        if (crossRole is null)
            return PartnerScope.ForPartner(partnerId);

        await using var audit = new NpgsqlCommand(
            """
            SELECT audit.append('partner.cross_access', $1, jsonb_build_object(
                'application', $2::text, 'partner', $3::text, 'role', $4))
            """, conn);
        audit.Parameters.AddWithValue(actorId.ToString());
        audit.Parameters.AddWithValue(applicationId);
        audit.Parameters.AddWithValue(partnerId);
        audit.Parameters.AddWithValue(crossRole);
        await audit.ExecuteScalarAsync(cancellationToken);
        await tx.Transaction.CommitAsync(cancellationToken);
        return PartnerScope.Internal;
    }
}
