using System.Data;
using System.Data.Common;
using System.Net.Sockets;
using System.Text.Json;
using Microsoft.Data.SqlClient;

namespace EgxGenesis.Modules.Integrations.Connectors;

/// <summary>The Data Source <c>settings</c> keys for the SQL Server kind (#94):
/// <c>server</c>, <c>port</c>, <c>database</c> and <c>username</c>; the password is resolved
/// by secret reference.</summary>
internal sealed record SqlServerSourceSettings(string Host, int Port, string Database, string Username)
{
    public static bool TryParse(string json, out SqlServerSourceSettings? settings, out string? error)
    {
        settings = null;
        error = null;
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                error = "Data Source settings must be a JSON object.";
                return false;
            }
            string? String(string property) =>
                root.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
                    ? value.GetString()
                    : null;
            var server = String("server");
            var database = String("database");
            var username = String("username");
            if (string.IsNullOrWhiteSpace(server) || string.IsNullOrWhiteSpace(database)
                || string.IsNullOrWhiteSpace(username)
                || !root.TryGetProperty("port", out var portElement)
                || portElement.ValueKind != JsonValueKind.Number || !portElement.TryGetInt32(out var port) || port is < 1 or > 65535)
            {
                error = "Data Source settings must contain server, port, database and username.";
                return false;
            }
            settings = new SqlServerSourceSettings(server.Trim(), port, database.Trim(), username.Trim());
            return true;
        }
        catch (JsonException)
        {
            error = "Data Source settings must be a JSON object.";
            return false;
        }
    }
}

// Microsoft.Data.SqlClient cannot accept an externally opened stream, so the connector calls
// IEgressGuard.CheckAsync and dials the checked address itself (#94). Tests substitute this
// seam with a fake DbConnection instead of a SQL Server container.
internal interface ISqlServerConnectionFactory
{
    DbConnection Create(string connectionString);
}

internal sealed class SqlServerConnectionFactory : ISqlServerConnectionFactory
{
    public DbConnection Create(string connectionString) => new SqlConnection(connectionString);
}

/// <summary>The SQL Server kind (#94, ADR-0024): bound <c>@name</c> parameters only, a
/// read-only source refuses every write keyword, and the connection goes to the address the
/// egress guard checked with <c>HostNameInCertificate</c> fixed to the Data Source host.</summary>
public sealed class SqlServerConnector : IDataSourceConnector
{
    private readonly IEgressGuard egressGuard;
    private readonly IDataSources dataSources;
    private readonly ISecretStore secrets;
    private readonly ISqlServerConnectionFactory connections;

    // The factory seam stays internal (#94): public callers resolve the connector through DI.
    internal SqlServerConnector(IEgressGuard egressGuard, IDataSources dataSources,
        ISecretStore secrets, ISqlServerConnectionFactory connections)
    {
        this.egressGuard = egressGuard;
        this.dataSources = dataSources;
        this.secrets = secrets;
        this.connections = connections;
    }

    public async Task<OperationResult> ExecuteAsync(Guid applicationId, DataOperation operation,
        IReadOnlyDictionary<string, object?> input, CancellationToken ct)
    {
        var sqlErrors = DataOperationValidator.ValidateSql(operation.Sql, operation.Inputs, parameterMarker: '@');
        if (sqlErrors.Count > 0)
            return OperationResult.Refused(sqlErrors[0].Code);

        var source = await dataSources.FindAsync(applicationId, operation.DataSource, ct);
        if (source is null)
            return OperationResult.Refused("unknown_data_source");
        var errors = DataOperationValidator.Validate(operation,
            source.IsProduction ? "production" : "test", source.Mode == "read_write");
        if (errors.Count > 0)
            return OperationResult.Refused(errors[0].Code);
        if (!SqlServerSourceSettings.TryParse(source.Settings, out var settings, out var settingsError))
            return OperationResult.InvalidResult(settingsError!);
        if (SqlConnector.EgressUri(settings!.Host, settings.Port) is not { } egressUri)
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

        var parameters = SqlTokenizer.Scan(operation.Sql, output: null, parameterMarker: '@').Parameters;
        var bound = new List<(string Name, object? Value, SqlDbType? Type)>(parameters.Count);
        foreach (var parameter in parameters)
        {
            if (input is null || !input.TryGetValue(parameter, out var raw))
                return OperationResult.Refused("missing_input");
            var declared = operation.Inputs.FirstOrDefault(item => item.Name == parameter)?.Type ?? "string";
            if (!SqlServerValues.TryBind(declared, raw, out var value, out var type))
                return OperationResult.Refused("invalid_input");
            bound.Add((parameter, value, type));
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(operation.TimeoutSeconds));
        try
        {
            var address = check.Address;
            var dataSource = address.AddressFamily == AddressFamily.InterNetworkV6
                ? $"tcp:[{address}],{settings.Port}"
                : $"tcp:{address},{settings.Port}";
            var connectionString = new SqlConnectionStringBuilder
            {
                DataSource = dataSource,
                InitialCatalog = settings.Database,
                UserID = settings.Username,
                Password = secret,
                HostNameInCertificate = settings.Host,
                ConnectTimeout = operation.TimeoutSeconds,
            }.ConnectionString;
            await using var connection = connections.Create(connectionString);
            await connection.OpenAsync(timeoutCts.Token);
            await using var transaction = await connection.BeginTransactionAsync(timeoutCts.Token);
            await using var command = connection.CreateCommand();
            command.CommandText = operation.Sql;
            command.Transaction = transaction;
            command.CommandTimeout = operation.TimeoutSeconds;
            foreach (var (name, value, type) in bound)
                command.Parameters.Add(new SqlParameter($"@{name}", type ?? SqlDbType.NVarChar)
                {
                    Value = value ?? DBNull.Value,
                });

            var rows = new List<IReadOnlyDictionary<string, object?>>();
            await using (var reader = await command.ExecuteReaderAsync(timeoutCts.Token))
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
                // Read one row past the cap: callers can trim and report truncation without
                // materialising the rest of the result.
                while (rows.Count < operation.MaxRows + 1 && await reader.ReadAsync(timeoutCts.Token))
                {
                    var row = new Dictionary<string, object?>(StringComparer.Ordinal);
                    if (operation.Outputs is { Count: > 0 } && ordinals is not null)
                    {
                        for (var index = 0; index < operation.Outputs.Count; index++)
                            row[operation.Outputs[index].Name] = Value(reader, ordinals[index]);
                    }
                    else
                    {
                        for (var index = 0; index < reader.FieldCount; index++)
                            row[reader.GetName(index)] = Value(reader, index);
                    }
                    rows.Add(row);
                }
            }
            await transaction.CommitAsync(timeoutCts.Token);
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
        catch (DbException exception)
        {
            return OperationResult.SourceError(exception.Message);
        }
        catch (SocketException exception)
        {
            return OperationResult.SourceError(exception.Message);
        }
    }

    internal static int FindOrdinal(DbDataReader reader, string column)
    {
        for (var index = 0; index < reader.FieldCount; index++)
        {
            if (string.Equals(reader.GetName(index), column, StringComparison.OrdinalIgnoreCase))
                return index;
        }
        return -1;
    }

    internal static object? Value(DbDataReader reader, int ordinal)
    {
        var value = reader.GetValue(ordinal);
        return value is DBNull ? null : value;
    }
}

/// <summary>Maps a declared input type to a T-SQL parameter type on top of the shared
/// conversion (#94).</summary>
internal static class SqlServerValues
{
    public static bool TryBind(string declaredType, object? raw, out object? value, out SqlDbType? type)
    {
        value = null;
        var lower = (declaredType ?? "").Trim().ToLowerInvariant();
        type = lower switch
        {
            "integer" or "int" or "long" => SqlDbType.BigInt,
            "number" or "decimal" or "float" or "double" => SqlDbType.Decimal,
            "boolean" or "bool" => SqlDbType.Bit,
            "date" => SqlDbType.Date,
            "datetime" or "timestamp" => SqlDbType.DateTime2,
            _ => SqlDbType.NVarChar,
        };
        return DataOperationValues.TryConvert(lower, raw, out value);
    }
}
