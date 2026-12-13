using EgxGenesis.Persistence;

namespace EgxGenesis.Modules.Audit;

/// <summary>One break in the audit hash chain (ADR-0023): <c>hash-mismatch</c> means the
/// row was edited, <c>chain-link</c> means a predecessor row was deleted.</summary>
public sealed record AuditChainBreak(long Seq, string Reason);

/// <summary>
/// The verification half of the audit job (ADR-0023, issue #58): recomputes the hash
/// chain in the database (audit.verify_chain(), the single hash recipe) and reports
/// every break. Connects as the SELECT-only egx_audit_reader role.
/// </summary>
public static class AuditChainVerifier
{
    public static async Task<IReadOnlyList<AuditChainBreak>> VerifyAsync(
        string readerConnectionString, CancellationToken cancellationToken = default)
    {
        return await ApplicationScope.RunAsync(readerConnectionString, null, null, PartnerScope.Internal, async conn =>
        {
            var breaks = new List<AuditChainBreak>();
            await using var cmd = new Npgsql.NpgsqlCommand(
                "SELECT broken_seq, reason FROM audit.verify_chain()", conn);
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                breaks.Add(new AuditChainBreak(reader.GetInt64(0), reader.GetString(1)));
            return (IReadOnlyList<AuditChainBreak>)breaks;
        });
    }
}
