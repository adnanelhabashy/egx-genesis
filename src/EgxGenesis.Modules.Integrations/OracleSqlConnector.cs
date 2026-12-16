using Oracle.ManagedDataAccess.Client;

namespace EgxGenesis.Modules.Integrations;

/// <summary>The Oracle SQL kind (#93 step 3b): bound <c>:name</c> parameters only, through the
/// ADR-0050 recorded exception <c>Oracle.ManagedDataAccess.Core</c>. The PostgreSQL kind is the
/// tested one in this phase; no Oracle container runs in the test suite.</summary>
public sealed class OracleSqlConnector(IEgressGuard egressGuard, IDataSources dataSources, ISecretStore secrets)
    : IDataSourceConnector
{
    public async Task<OperationResult> ExecuteAsync(Guid applicationId, DataOperation operation,
        IReadOnlyDictionary<string, object?> input, CancellationToken ct)
    {
        var sqlErrors = DataOperationValidator.ValidateSql(operation.Sql, operation.Inputs);
        if (sqlErrors.Count > 0)
            return OperationResult.Refused(sqlErrors[0].Code);

        var source = await dataSources.FindAsync(applicationId, operation.DataSource, ct);
        if (source is null)
            return OperationResult.Refused("unknown_data_source");
        var errors = DataOperationValidator.Validate(operation,
            source.IsProduction ? "production" : "test", source.Mode == "read_write");
        if (errors.Count > 0)
            return OperationResult.Refused(errors[0].Code);
        if (!SourceSettings.TryParse(source.Settings, out var settings, out var settingsError))
            return OperationResult.InvalidResult(settingsError!);
        if (SqlConnector.EgressUri(settings.Host, settings.Port) is not { } egressUri)
            return OperationResult.InvalidResult("Data Source host or port is invalid.");

        var check = await egressGuard.CheckAsync(source, egressUri, ct);
        if (!check.Allowed || check.Address is null)
            return OperationResult.Refused(check.Reason ?? "egress_refused");

        string secret;
        try
        {
            secret = await secrets.ResolveAsync(source.SecretReference, ct);
        }
        catch (SecretStoreUnavailableException)
        {
            return OperationResult.Refused("secret_store_unavailable");
        }

        var parameters = SqlTokenizer.Scan(operation.Sql, output: null).Parameters;
        var bound = new List<(string Name, object? Value)>(parameters.Count);
        foreach (var parameter in parameters)
        {
            if (input is null || !input.TryGetValue(parameter, out var raw))
                return OperationResult.Refused("missing_input");
            var declared = operation.Inputs.FirstOrDefault(item => item.Name == parameter)?.Type ?? "string";
            if (!DataOperationValues.TryBind(declared, raw, out var value, out _))
                return OperationResult.Refused("invalid_input");
            bound.Add((parameter, value));
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(operation.TimeoutSeconds));
        try
        {
            var dataSourceName =
                $"(DESCRIPTION=(ADDRESS=(PROTOCOL=TCP)(HOST={check.Address})(PORT={settings.Port}))" +
                $"(CONNECT_DATA=(SERVICE_NAME={settings.Database})))";
            var connectionString = new OracleConnectionStringBuilder
            {
                DataSource = dataSourceName,
                UserID = settings.Username,
                Password = secret,
            }.ConnectionString;
            using var connection = new OracleConnection(connectionString);
            await connection.OpenAsync(timeoutCts.Token);
            using var transaction = connection.BeginTransaction();
            using var command = new OracleCommand(operation.Sql, connection)
            {
                Transaction = transaction,
                BindByName = true,
                CommandTimeout = operation.TimeoutSeconds,
            };
            foreach (var (name, value) in bound)
                command.Parameters.Add(new OracleParameter { ParameterName = name, Value = value ?? DBNull.Value });

            var rows = new List<IReadOnlyDictionary<string, object?>>();
            using (var reader = command.ExecuteReader())
            {
                int[]? ordinals = null;
                if (operation.Outputs is { Count: > 0 })
                {
                    ordinals = new int[operation.Outputs.Count];
                    for (var index = 0; index < operation.Outputs.Count; index++)
                    {
                        var output = operation.Outputs[index];
                        ordinals[index] = FindOrdinal(reader, output.Column);
                        if (ordinals[index] < 0)
                            return OperationResult.InvalidResult(
                                $"""result column "{output.Column}" is missing.""");
                    }
                }
                while (rows.Count < operation.MaxRows + 1 && reader.Read())
                {
                    var row = new Dictionary<string, object?>(StringComparer.Ordinal);
                    if (operation.Outputs is { Count: > 0 } && ordinals is not null)
                    {
                        for (var index = 0; index < operation.Outputs.Count; index++)
                            row[operation.Outputs[index].Name] = reader.IsDBNull(ordinals[index])
                                ? null
                                : reader.GetValue(ordinals[index]);
                    }
                    else
                    {
                        for (var index = 0; index < reader.FieldCount; index++)
                            row[reader.GetName(index)] = reader.IsDBNull(index) ? null : reader.GetValue(index);
                    }
                    rows.Add(row);
                }
            }
            transaction.Commit();
            return OperationResult.Ok(rows);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return OperationResult.Timeout();
        }
        catch (TimeoutException)
        {
            return OperationResult.Timeout();
        }
        catch (OracleException exception) when (exception.Number == 1013
            || exception.Message.Contains("timeout", StringComparison.OrdinalIgnoreCase))
        {
            return OperationResult.Timeout();
        }
        catch (OracleException exception)
        {
            return OperationResult.SourceError(exception.Message);
        }
    }

    private static int FindOrdinal(OracleDataReader reader, string column)
    {
        for (var index = 0; index < reader.FieldCount; index++)
        {
            if (string.Equals(reader.GetName(index), column, StringComparison.OrdinalIgnoreCase))
                return index;
        }
        return -1;
    }
}
