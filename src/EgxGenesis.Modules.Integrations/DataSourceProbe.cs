using System.Net.Sockets;
using Npgsql;

namespace EgxGenesis.Modules.Integrations;

public enum ProbeOutcome { Ok, WritesRefused, WritableAccount, Unreachable, Refused }
public sealed record ProbeResult(ProbeOutcome Outcome);

/// <summary>Proves a Data Source works before it is used (#246): reachable, and for a
/// read-only source that its account cannot write.</summary>
public interface IDataSourceProbe
{
    Task<ProbeResult> TestAsync(DataSource source, string secret, CancellationToken cancellationToken = default);
}

internal sealed class PostgresDataSourceProbe : IDataSourceProbe
{
    public async Task<ProbeResult> TestAsync(DataSource source, string secret,
        CancellationToken cancellationToken = default)
    {
        NpgsqlConnectionStringBuilder builder;
        try
        {
            builder = new NpgsqlConnectionStringBuilder(secret);
        }
        catch (ArgumentException)
        {
            return new ProbeResult(ProbeOutcome.Unreachable);
        }

        // The egress guard (#247) is out of scope: the Test run itself never dials a host the
        // Admin did not list for this Data Source.
        if (!source.AllowedHosts.Any(entry => string.Equals(entry.Trim(),
                $"{builder.Host}:{builder.Port}", StringComparison.OrdinalIgnoreCase)))
            return new ProbeResult(ProbeOutcome.Refused);

        try
        {
            await using var connection = new NpgsqlConnection(secret);
            await connection.OpenAsync(cancellationToken);
            await using (var select = new NpgsqlCommand("SELECT 1", connection))
                await select.ExecuteScalarAsync(cancellationToken);
            if (source.Mode == "read_write") return new ProbeResult(ProbeOutcome.Ok);

            await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
            try
            {
                // TEMP keeps the write attempt off every real table; it is always rolled back.
                await using (var create = new NpgsqlCommand(
                    "CREATE TEMP TABLE egx_write_probe (value int)", connection, transaction))
                    await create.ExecuteNonQueryAsync(cancellationToken);
                await using (var insert = new NpgsqlCommand(
                    "INSERT INTO egx_write_probe VALUES (1)", connection, transaction))
                    await insert.ExecuteNonQueryAsync(cancellationToken);
                return new ProbeResult(ProbeOutcome.WritableAccount);
            }
            catch (PostgresException exception)
                // 42501 insufficient_privilege, 25006 read_only_sql_transaction.
                when (exception.SqlState is "42501" or "25006")
            {
                return new ProbeResult(ProbeOutcome.WritesRefused);
            }
            finally
            {
                await transaction.RollbackAsync(cancellationToken);
            }
        }
        catch (Exception exception) when (exception is NpgsqlException or SocketException or TimeoutException)
        {
            return new ProbeResult(ProbeOutcome.Unreachable);
        }
    }
}
