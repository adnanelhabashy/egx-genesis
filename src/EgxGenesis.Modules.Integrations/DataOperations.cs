using System.Text;
using System.Text.Json;
using EgxGenesis.Modules.Applications;

namespace EgxGenesis.Modules.Integrations;

/// <summary>The SQL dialect a Data Operation targets (#93, ADR-0024).</summary>
public enum DataOperationKind
{
    Sql,
    OracleSql,
}

public sealed record DataOperationInput(string Name, string Type);

/// <summary>One typed output: <paramref name="Column"/> is read from the source result and
/// exposed as a Workflow variable named <paramref name="Name"/>.</summary>
public sealed record DataOperationOutput(string Name, string Type, string Column);

public sealed record DataOperation(
    string DataSource, DataOperationKind Kind, string Sql,
    IReadOnlyList<DataOperationInput> Inputs, IReadOnlyList<DataOperationOutput> Outputs,
    bool ReadOnly, bool Idempotent, int TimeoutSeconds, int MaxRows);

public sealed record DataOperationError(string Code, string Field, string Message);

/// <summary>The JSON kind names a Data Operation Definition uses (#93).</summary>
public static class DataOperationKinds
{
    public static bool TryParse(string? value, out DataOperationKind kind)
    {
        // The Oracle row is checked first: the connector registry and the published DSL name it
        // before the PostgreSQL kind (#93 step 3b).
        switch (value)
        {
            case "oracle-sql":
                kind = DataOperationKind.OracleSql;
                return true;
            case "sql":
                kind = DataOperationKind.Sql;
                return true;
            default:
                kind = default;
                return false;
        }
    }

    public static string Name(DataOperationKind kind) => kind switch
    {
        DataOperationKind.OracleSql => "oracle-sql",
        DataOperationKind.Sql => "sql",
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };
}

/// <summary>A Data Operation Draft's JSON shape (#93, ADR-0024): one parameterized SQL statement
/// against a Data Source, with typed inputs and output columns.</summary>
public static class DataOperationDefinition
{
    public static DataOperation Parse(string content) =>
        TryParse(content, out var operation, out var error)
            ? operation!
            : throw new ArgumentException(error, nameof(content));

    public static bool TryParse(string content, out DataOperation? operation, out string? error)
    {
        operation = null;
        error = null;
        JsonElement root;
        try
        {
            using var document = JsonDocument.Parse(content);
            root = document.RootElement.Clone();
        }
        catch (JsonException)
        {
            error = "Data Operation is a JSON object.";
            return false;
        }
        if (root.ValueKind != JsonValueKind.Object)
        {
            error = "Data Operation is a JSON object.";
            return false;
        }

        var dataSource = String(root, "dataSource");
        if (string.IsNullOrWhiteSpace(dataSource))
        {
            error = "dataSource is required.";
            return false;
        }
        var kindName = String(root, "kind");
        if (!DataOperationKinds.TryParse(kindName, out var kind))
        {
            error = """kind must be "sql" or "oracle-sql".""";
            return false;
        }
        var sql = String(root, "sql") ?? "";

        var inputs = new List<DataOperationInput>();
        if (root.TryGetProperty("inputs", out var inputArray))
        {
            if (inputArray.ValueKind != JsonValueKind.Array)
            {
                error = "inputs must be an array.";
                return false;
            }
            foreach (var item in inputArray.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object || string.IsNullOrWhiteSpace(String(item, "name")))
                {
                    error = "Every input needs a name and a type.";
                    return false;
                }
                inputs.Add(new DataOperationInput(String(item, "name")!.Trim(),
                    String(item, "type") ?? "string"));
            }
        }

        var outputs = new List<DataOperationOutput>();
        if (root.TryGetProperty("outputs", out var outputArray))
        {
            if (outputArray.ValueKind != JsonValueKind.Array)
            {
                error = "outputs must be an array.";
                return false;
            }
            foreach (var item in outputArray.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                {
                    error = "Every output needs a name, a type and a column.";
                    return false;
                }
                // A missing column is left blank so Publish reports output_column_missing.
                outputs.Add(new DataOperationOutput(String(item, "name") ?? "",
                    String(item, "type") ?? "string", String(item, "column") ?? ""));
            }
        }

        if (!TryInt(root, "timeoutSeconds", 30, out var timeoutSeconds, out error))
            return false;
        if (!TryInt(root, "maxRows", 100, out var maxRows, out error))
            return false;
        if (!TryBool(root, "readOnly", true, out var readOnly, out error))
            return false;
        if (!TryBool(root, "idempotent", false, out var idempotent, out error))
            return false;

        operation = new DataOperation(
            dataSource.Trim(), kind, sql, inputs, outputs,
            readOnly, idempotent, timeoutSeconds, maxRows);
        return true;
    }

    private static string? String(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static bool TryBool(JsonElement element, string property, bool fallback, out bool value,
        out string? error)
    {
        error = null;
        value = fallback;
        if (!element.TryGetProperty(property, out var raw)) return true;
        if (raw.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            value = raw.GetBoolean();
            return true;
        }
        error = $"{property} must be a boolean.";
        return false;
    }

    private static bool TryInt(JsonElement element, string property, int fallback, out int value,
        out string? error)
    {
        error = null;
        value = fallback;
        if (!element.TryGetProperty(property, out var raw)) return true;
        if (raw.ValueKind == JsonValueKind.Number && raw.TryGetInt32(out var number))
        {
            value = number;
            return true;
        }
        error = $"{property} must be an integer.";
        return false;
    }
}

/// <summary>Publish and runtime rules for Data Operations (#93, ADR-0024): the same validator
/// both paths call, so a Draft that cannot be published cannot be run either.</summary>
public static class DataOperationValidator
{
    public const int MaxTimeoutSeconds = 60;
    public const int MaxRows = 5000;

    public static IReadOnlyList<DataOperationError> Validate(
        DataOperation operation, string sourceMode, bool sourceWritable)
    {
        _ = sourceMode;
        var errors = ValidateSql(operation.Sql, operation.Inputs).ToList();
        foreach (var output in operation.Outputs ?? [])
        {
            if (string.IsNullOrWhiteSpace(output.Column))
                errors.Add(new DataOperationError("output_column_missing", "outputs",
                    $"output \"{output.Name}\" needs a column."));
        }
        if (operation.TimeoutSeconds is < 1 or > MaxTimeoutSeconds)
            errors.Add(new DataOperationError("timeout_too_large", "timeoutSeconds",
                $"timeoutSeconds must be between 1 and {MaxTimeoutSeconds}."));
        if (operation.MaxRows is < 1 or > MaxRows)
            errors.Add(new DataOperationError("rows_too_large", "maxRows",
                $"maxRows must be between 1 and {MaxRows}."));
        if (operation.ReadOnly && sourceWritable)
            errors.Add(new DataOperationError("read_only_mismatch", "readOnly",
                "A readOnly Operation requires a SELECT-only Data Source."));
        else if (!operation.ReadOnly && !sourceWritable)
            errors.Add(new DataOperationError("write_on_select_only", "readOnly",
                "A write Operation requires a writable Data Source."));
        return errors;
    }

    public static IReadOnlyList<DataOperationError> ValidateSql(
        string sql, IReadOnlyList<DataOperationInput> inputs)
    {
        if (string.IsNullOrWhiteSpace(sql))
            return [new DataOperationError("sql_required", "sql", "SQL is required.")];

        var scan = SqlTokenizer.Scan(sql, output: null);
        // One refusal is returned for a structurally unsafe statement (the regression's
        // concatenated SQL names that single failure rather than its secondary consequences).
        if (scan.Concatenated)
            return [new DataOperationError("concatenated_sql", "sql",
                "SQL string concatenation with || is not allowed; use a parameter.")];
        if (scan.MultipleStatements)
            return [new DataOperationError("multiple_statements", "sql",
                "SQL must be a single statement.")];

        var declared = (inputs ?? [])
            .Where(input => !string.IsNullOrWhiteSpace(input.Name))
            .Select(input => input.Name)
            .ToHashSet(StringComparer.Ordinal);
        var errors = new List<DataOperationError>();
        foreach (var parameter in scan.Parameters)
        {
            if (!declared.Contains(parameter))
                errors.Add(new DataOperationError("unbound_parameter", "sql",
                    $"parameter :{parameter} has no input"));
        }
        foreach (var input in inputs ?? [])
        {
            if (!string.IsNullOrWhiteSpace(input.Name)
                && !scan.Parameters.Contains(input.Name, StringComparer.Ordinal))
                errors.Add(new DataOperationError("unknown_input", "inputs",
                    $"input \"{input.Name}\" is not used in the SQL"));
        }
        return errors;
    }
}

internal sealed record SqlScanResult(
    bool Concatenated, bool MultipleStatements, IReadOnlyList<string> Parameters);

/// <summary>Scans SQL while skipping quoted strings, quoted identifiers, comments and
/// dollar-quoted bodies (#93). Only top-level <c>:name</c>, <c>;</c> and <c>||</c> count.</summary>
internal static class SqlTokenizer
{
    public static SqlScanResult Scan(string sql, StringBuilder? output)
    {
        var parameters = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var concatenated = false;
        var multiple = false;
        var index = 0;
        while (index < sql.Length)
        {
            var current = sql[index];
            if (current == '\'')
            {
                // PostgreSQL escape string E'…' / e'…' honours backslash pairs; a plain
                // string does not (#93 review): E'\'' closes at the fourth character.
                var end = SkipQuoted(sql, index, '\'', IsEscapeString(sql, index));
                Copy(sql, index, end, output);
                index = end;
                continue;
            }
            if (current == '"')
            {
                var end = SkipQuoted(sql, index, '"');
                Copy(sql, index, end, output);
                index = end;
                continue;
            }
            if (current == '-' && index + 1 < sql.Length && sql[index + 1] == '-')
            {
                var newline = sql.IndexOf('\n', index + 2);
                var end = newline < 0 ? sql.Length : newline + 1;
                Copy(sql, index, end, output);
                index = end;
                continue;
            }
            if (current == '/' && index + 1 < sql.Length && sql[index + 1] == '*')
            {
                var end = SkipBlockComment(sql, index);
                Copy(sql, index, end, output);
                index = end;
                continue;
            }
            if (current == '$' && TryDollarTag(sql, index, out var tag))
            {
                var closing = sql.IndexOf(tag, index + tag.Length, StringComparison.Ordinal);
                var end = closing < 0 ? sql.Length : closing + tag.Length;
                Copy(sql, index, end, output);
                index = end;
                continue;
            }
            if (current == ':')
            {
                // PostgreSQL's :: cast is not a parameter marker.
                if (index + 1 < sql.Length && sql[index + 1] == ':')
                {
                    output?.Append("::");
                    index += 2;
                    continue;
                }
                if (index + 1 < sql.Length && IsIdentifierStart(sql[index + 1]))
                {
                    var start = index + 1;
                    var end = start + 1;
                    while (end < sql.Length && IsIdentifierPart(sql[end])) end++;
                    var name = sql[start..end];
                    if (seen.Add(name)) parameters.Add(name);
                    output?.Append('@').Append(name);
                    index = end;
                    continue;
                }
            }
            if (current == '|' && index + 1 < sql.Length && sql[index + 1] == '|')
            {
                concatenated = true;
                output?.Append("||");
                index += 2;
                continue;
            }
            if (current == ';')
            {
                multiple = true;
                output?.Append(current);
                index++;
                continue;
            }
            output?.Append(current);
            index++;
        }
        return new SqlScanResult(concatenated, multiple, parameters);
    }

    public static string Rewrite(string sql, out IReadOnlyList<string> parameters)
    {
        var output = new StringBuilder(sql.Length);
        var scan = Scan(sql, output);
        parameters = scan.Parameters;
        return output.ToString();
    }

    private static int SkipQuoted(string sql, int start, char quote, bool escape = false)
    {
        var index = start + 1;
        while (index < sql.Length)
        {
            if (escape && sql[index] == '\\' && index + 1 < sql.Length)
            {
                index += 2;
                continue;
            }
            if (sql[index] == quote)
            {
                if (index + 1 < sql.Length && sql[index + 1] == quote)
                {
                    index += 2;
                    continue;
                }
                return index + 1;
            }
            index++;
        }
        return sql.Length;
    }

    /// <summary>The quote opens a PostgreSQL escape string when the character before it is a
    /// lone E or e, not the tail of a longer identifier (<c>abE'…'</c> is not one).</summary>
    private static bool IsEscapeString(string sql, int quoteIndex) =>
        quoteIndex > 0
        && sql[quoteIndex - 1] is 'E' or 'e'
        && (quoteIndex < 2 || !IsIdentifierPart(sql[quoteIndex - 2]));

    private static int SkipBlockComment(string sql, int start)
    {
        var depth = 1;
        var index = start + 2;
        while (index < sql.Length && depth > 0)
        {
            if (sql[index] == '/' && index + 1 < sql.Length && sql[index + 1] == '*')
            {
                depth++;
                index += 2;
            }
            else if (sql[index] == '*' && index + 1 < sql.Length && sql[index + 1] == '/')
            {
                depth--;
                index += 2;
            }
            else
            {
                index++;
            }
        }
        return index;
    }

    private static bool TryDollarTag(string sql, int start, out string tag)
    {
        tag = "";
        var index = start + 1;
        if (index < sql.Length && sql[index] == '$')
        {
            tag = "$$";
            return true;
        }
        if (index >= sql.Length || !IsIdentifierStart(sql[index])) return false;
        index++;
        while (index < sql.Length && IsIdentifierPart(sql[index])) index++;
        if (index >= sql.Length || sql[index] != '$') return false;
        tag = sql[start..(index + 1)];
        return true;
    }

    private static void Copy(string sql, int start, int end, StringBuilder? output) =>
        output?.Append(sql, start, end - start);

    private static bool IsIdentifierStart(char value) => char.IsAsciiLetter(value) || value == '_';

    private static bool IsIdentifierPart(char value) => IsIdentifierStart(value) || char.IsAsciiDigit(value);
}

/// <summary>The seam between the engine and a Data Source kind (#93): #94 adds REST, SQL Server
/// and SMTP. Each connector validates its operation and returns one typed outcome.</summary>
public enum OperationOutcome
{
    Ok,
    Timeout,
    Refused,
    SourceError,
    InvalidResult,
}

public sealed record OperationResult(
    OperationOutcome Outcome,
    IReadOnlyList<IReadOnlyDictionary<string, object?>> Rows,
    string? ErrorCode = null,
    string? Message = null,
    IReadOnlyList<DataOperationOutput>? DeclaredOutputs = null)
{
    public static OperationResult Ok(IReadOnlyList<IReadOnlyDictionary<string, object?>> rows) =>
        new(OperationOutcome.Ok, rows);
    public static OperationResult Timeout() => new(OperationOutcome.Timeout, []);
    public static OperationResult Refused(string errorCode) => new(OperationOutcome.Refused, [], errorCode);
    public static OperationResult SourceError(string message) =>
        new(OperationOutcome.SourceError, [], Message: message);
    public static OperationResult InvalidResult(string message) =>
        new(OperationOutcome.InvalidResult, [], Message: message);
}

public interface IDataSourceConnector
{
    Task<OperationResult> ExecuteAsync(Guid applicationId, DataOperation operation,
        IReadOnlyDictionary<string, object?> input, CancellationToken ct);
}

/// <summary>Validates a Data Operation Draft at Publish (#93): resolves its Data Source through
/// <see cref="IDataSources"/> and applies the shared validator. Registered in DI by
/// <c>AddIntegrationsModule</c> as the Applications seam.</summary>
internal sealed class DataOperationPublishValidator(IDataSources dataSources) : IDataOperationValidator
{
    public async Task<IReadOnlyList<string>> ValidateAsync(Guid applicationId, string content,
        CancellationToken cancellationToken = default)
    {
        if (!DataOperationDefinition.TryParse(content, out var operation, out var parseError))
            return [parseError ?? "Data Operation is invalid."];
        var source = await dataSources.FindAsync(applicationId, operation!.DataSource, cancellationToken);
        if (source is null)
            return [$"""dataSource "{operation.DataSource}" does not exist."""];
        return DataOperationValidator.Validate(operation, source.IsProduction ? "production" : "test",
                source.Mode == "read_write")
            .Select(error => $"{error.Code}: {error.Message}")
            .ToArray();
    }
}
