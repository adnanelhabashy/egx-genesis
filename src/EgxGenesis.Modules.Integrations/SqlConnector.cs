using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using Npgsql;
using NpgsqlTypes;

namespace EgxGenesis.Modules.Integrations;

/// <summary>The PostgreSQL kind (#93, ADR-0024): parameterized SQL only, against a Data Source
/// whose host passed the egress guard and whose credential comes from the secret store.</summary>
public sealed class SqlConnector(IEgressGuard egressGuard, IDataSources dataSources, ISecretStore secrets)
    : IDataSourceConnector
{
    public async Task<OperationResult> ExecuteAsync(Guid applicationId, DataOperation operation,
        IReadOnlyDictionary<string, object?> input, CancellationToken ct)
    {
        // Runtime refuses unsafe SQL before it resolves a secret or opens any connection.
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
        if (EgressUri(settings.Host, settings.Port) is not { } egressUri)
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

        var rewritten = SqlTokenizer.Rewrite(operation.Sql, out var parameters);
        var bound = new List<(string Name, object? Value, NpgsqlDbType? Type)>(parameters.Count);
        foreach (var parameter in parameters)
        {
            if (input is null || !input.TryGetValue(parameter, out var raw))
                return OperationResult.Refused("missing_input");
            var declared = operation.Inputs.FirstOrDefault(item => item.Name == parameter)?.Type ?? "string";
            if (!DataOperationValues.TryBind(declared, raw, out var value, out var providerType))
                return OperationResult.Refused("invalid_input");
            bound.Add((parameter, value, providerType));
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(operation.TimeoutSeconds));
        try
        {
            var connectionString = ConnectionString(settings, check.Address, secret, operation.TimeoutSeconds)
                .ConnectionString;
            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync(timeoutCts.Token);
            await using var transaction = await connection.BeginTransactionAsync(timeoutCts.Token);
            await using var command = new NpgsqlCommand(rewritten, connection, transaction)
            {
                CommandTimeout = operation.TimeoutSeconds,
            };
            foreach (var (name, value, providerType) in bound)
            {
                if (providerType is { } type)
                    command.Parameters.Add(new NpgsqlParameter(name, type) { Value = value ?? DBNull.Value });
                else
                    command.Parameters.AddWithValue(name, value ?? DBNull.Value);
            }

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
                // materialising the rest of the result. The reader closes before COMMIT (Npgsql 10).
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
        catch (PostgresException exception) when (exception.SqlState == "57014")
        {
            return OperationResult.Timeout();
        }
        catch (PostgresException exception)
        {
            return OperationResult.SourceError(exception.MessageText);
        }
        catch (NpgsqlException exception)
            when (timeoutCts.IsCancellationRequested || exception.InnerException is TimeoutException)
        {
            return OperationResult.Timeout();
        }
        catch (NpgsqlException exception)
        {
            return OperationResult.SourceError(exception.Message);
        }
        catch (SocketException exception)
        {
            return OperationResult.SourceError(exception.Message);
        }
    }

    internal static int FindOrdinal(NpgsqlDataReader reader, string column)
    {
        for (var index = 0; index < reader.FieldCount; index++)
        {
            if (string.Equals(reader.GetName(index), column, StringComparison.OrdinalIgnoreCase))
                return index;
        }
        return -1;
    }

    internal static object? Value(NpgsqlDataReader reader, int ordinal)
    {
        var value = reader.GetValue(ordinal);
        return value is DBNull ? null : value;
    }

    /// <summary>Shared with the Test run (#485): the address the egress guard returned, the
    /// target from the settings, and the secret as the password.</summary>
    internal static NpgsqlConnectionStringBuilder ConnectionString(SourceSettings settings, IPAddress address,
        string password, int timeoutSeconds) => new()
    {
        Host = address.ToString(),
        Port = settings.Port,
        Database = settings.Database,
        Username = settings.Username,
        Password = password,
        Timeout = timeoutSeconds,
    };

    internal static Uri? EgressUri(string host, int port)
    {
        var formatted = host.Contains(':') && !host.StartsWith('[') ? $"[{host}]" : host;
        return Uri.TryCreate($"tcp://{formatted}:{port}", UriKind.Absolute, out var uri) ? uri : null;
    }
}

/// <summary>The Data Source <c>settings</c> keys for a SQL kind (#93): <c>host</c>, <c>port</c>,
/// <c>database</c> and <c>username</c>; the password is resolved by secret reference.</summary>
internal sealed record SourceSettings(string Host, int Port, string Database, string Username)
{
    public static bool TryParse(string json, out SourceSettings? settings, out string? error)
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
            var host = String("host");
            var database = String("database");
            var username = String("username");
            if (string.IsNullOrWhiteSpace(host) || string.IsNullOrWhiteSpace(database)
                || string.IsNullOrWhiteSpace(username)
                || !root.TryGetProperty("port", out var portElement)
                || portElement.ValueKind != JsonValueKind.Number || !portElement.TryGetInt32(out var port) || port is < 1 or > 65535)
            {
                error = "Data Source settings must contain host, port, database and username.";
                return false;
            }
            settings = new SourceSettings(host.Trim(), port, database.Trim(), username.Trim());
            return true;
        }
        catch (JsonException)
        {
            error = "Data Source settings must be a JSON object.";
            return false;
        }
    }
}

internal static class DataOperationValues
{
    public static bool TryBind(string declaredType, object? raw, out object? value, out NpgsqlDbType? type)
    {
        value = null;
        type = null;
        var plain = Unwrap(raw);
        switch ((declaredType ?? "").Trim().ToLowerInvariant())
        {
            case "integer":
            case "int":
            case "long":
                type = NpgsqlDbType.Bigint;
                if (plain is null) return true;
                if (plain is long longValue) { value = longValue; return true; }
                if (plain is int intValue) { value = (long)intValue; return true; }
                if (plain is string integerText
                    && long.TryParse(integerText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedLong))
                {
                    value = parsedLong;
                    return true;
                }
                return false;
            case "number":
            case "decimal":
            case "float":
            case "double":
                type = NpgsqlDbType.Numeric;
                if (plain is null) return true;
                if (plain is decimal decimalValue) { value = decimalValue; return true; }
                if (plain is long longNumber) { value = (decimal)longNumber; return true; }
                if (plain is double doubleNumber) { value = (decimal)doubleNumber; return true; }
                if (plain is string numberText
                    && decimal.TryParse(numberText, NumberStyles.Number, CultureInfo.InvariantCulture,
                        out var parsedDecimal))
                {
                    value = parsedDecimal;
                    return true;
                }
                return false;
            case "boolean":
            case "bool":
                type = NpgsqlDbType.Boolean;
                if (plain is null) return true;
                if (plain is bool boolValue) { value = boolValue; return true; }
                if (plain is string boolText && bool.TryParse(boolText, out var parsedBool))
                {
                    value = parsedBool;
                    return true;
                }
                return false;
            case "date":
                type = NpgsqlDbType.Date;
                if (plain is null) return true;
                if (plain is DateOnly date) { value = date; return true; }
                if (plain is DateTime dateTime) { value = DateOnly.FromDateTime(dateTime); return true; }
                if (plain is string dateText && DateOnly.TryParse(dateText, CultureInfo.InvariantCulture,
                        DateTimeStyles.None, out var parsedDate))
                {
                    value = parsedDate;
                    return true;
                }
                return false;
            case "datetime":
            case "timestamp":
                type = NpgsqlDbType.TimestampTz;
                if (plain is null) return true;
                if (plain is DateTimeOffset offset) { value = offset; return true; }
                if (plain is string timestampText
                    && DateTimeOffset.TryParse(timestampText, CultureInfo.InvariantCulture,
                        DateTimeStyles.AssumeUniversal, out var parsedOffset))
                {
                    value = parsedOffset;
                    return true;
                }
                return false;
            default:
                value = plain switch
                {
                    null => null,
                    string text => text,
                    _ => Convert.ToString(plain, CultureInfo.InvariantCulture),
                };
                return true;
        }
    }

    /// <summary>Converts a declared input type to a CLR value, driver-agnostic (#94): the
    /// SQL Server kind maps its own SqlDbType on top of the shared conversion.</summary>
    public static bool TryConvert(string declaredType, object? raw, out object? value) =>
        TryBind(declaredType, raw, out value, out _);

    private static object? Unwrap(object? raw)
    {
        if (raw is JsonElement element) return FromElement(element);
        if (raw is JsonNode node) return FromElement(JsonSerializer.SerializeToElement(node));
        return raw is DBNull ? null : raw;
    }

    private static object? FromElement(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.Null or JsonValueKind.Undefined => null,
        JsonValueKind.String => element.GetString(),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.Number when element.TryGetInt64(out var integer) => integer,
        JsonValueKind.Number when element.TryGetDecimal(out var number) => number,
        _ => element.GetRawText(),
    };
}
