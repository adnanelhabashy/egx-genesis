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
}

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
        return await ApplicationScope.RunAsync(ConnectionString(), applicationId, delegatorId,
            PartnerScope.Internal, async conn =>
            {
                var id = Guid.NewGuid();
                await using var cmd = new NpgsqlCommand(
                    """
                    INSERT INTO access.delegations
                        (id, application_id, delegator_id, delegate_id, role_name, from_date, to_date)
                    VALUES ($1, $2, $3, $4, $5, $6, $7)
                    """, conn);
                cmd.Parameters.AddWithValue(id);
                cmd.Parameters.AddWithValue(applicationId);
                cmd.Parameters.AddWithValue(delegatorId);
                cmd.Parameters.AddWithValue(delegateId);
                cmd.Parameters.AddWithValue(roleName);
                cmd.Parameters.AddWithValue(fromDate);
                cmd.Parameters.AddWithValue(toDate);
                await cmd.ExecuteNonQueryAsync(cancellationToken);
                return new DelegationResult(201, id, null);
            });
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
                return await cmd.ExecuteNonQueryAsync(cancellationToken) > 0;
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

    private string ConnectionString() => resolved ??= connectionString();
}
