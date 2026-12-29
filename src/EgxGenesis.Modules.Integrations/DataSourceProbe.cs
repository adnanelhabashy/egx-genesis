using System.Net.Sockets;
using Npgsql;

namespace EgxGenesis.Modules.Integrations;

public enum ProbeOutcome { Ok, WritesRefused, WritableAccount, Unreachable, Refused, InvalidSettings }
public sealed record ProbeResult(ProbeOutcome Outcome);

/// <summary>Proves a Data Source works before it is used (#246): reachable, and for a
/// read-only source that its account cannot write.</summary>
public interface IDataSourceProbe
{
    Task<ProbeResult> TestAsync(DataSource source, string secret, CancellationToken cancellationToken = default);
}

internal sealed class PostgresDataSourceProbe(IEgressGuard egressGuard) : IDataSourceProbe
{
    public async Task<ProbeResult> TestAsync(DataSource source, string secret,
        CancellationToken cancellationToken = default)
    {
        if (!SourceSettings.TryParse(source.Settings, out var settings, out _)
            || SqlConnector.EgressUri(settings!.Host, settings.Port) is not { } egressUri)
            return new ProbeResult(ProbeOutcome.InvalidSettings);

        try
        {
            var check = await egressGuard.CheckAsync(source, egressUri, cancellationToken);
            if (!check.Allowed || check.Address is null) return new ProbeResult(ProbeOutcome.Refused);

            var target = SqlConnector.ConnectionString(settings, check.Address, secret, timeoutSeconds: 15);
            // A pooled session would hide a changed password or account from the Test run.
            target.Pooling = false;
            await using var connection = new NpgsqlConnection(target.ConnectionString);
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
