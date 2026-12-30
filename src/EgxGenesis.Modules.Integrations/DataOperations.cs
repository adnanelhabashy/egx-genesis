using System.Globalization;
using System.Text;
using System.Text.Json;
using EgxGenesis.Modules.Applications;
using EgxGenesis.Modules.Integrations.Connectors;

namespace EgxGenesis.Modules.Integrations;

/// <summary>The SQL dialect a Data Operation targets (#93, ADR-0024); #94 adds the REST,
/// SQL Server and SMTP Connector kinds. <c>Plugin</c> (#468) runs the connector plugin its Data
/// Source names.</summary>
public enum DataOperationKind
{
    Sql,
    OracleSql,
    Rest,
    SqlServer,
    Smtp,
    Plugin,
}

public sealed record DataOperationInput(string Name, string Type);

/// <summary>One typed output: <paramref name="Column"/> is read from the source result and
/// exposed as a Workflow variable named <paramref name="Name"/>. For a REST Operation the
/// column holds a JSON pointer into the response body (#94).</summary>
public sealed record DataOperationOutput(string Name, string Type, string Column);

/// <summary>A Data Operation (#93, ADR-0024). The kind-specific fields are optional
/// properties rather than positional ones (#94): a <c>new DataOperation(...)</c> call site
/// for the SQL kinds stays valid, and each Connector kind fills only its own fields.</summary>
public sealed record DataOperation(
    string DataSource, DataOperationKind Kind, string Sql,
    IReadOnlyList<DataOperationInput> Inputs, IReadOnlyList<DataOperationOutput> Outputs,
    bool ReadOnly, bool Idempotent, int TimeoutSeconds, int MaxRows)
{
    /// <summary>REST kind (#94): the fixed HTTP method and the path template whose
    /// <c>{input}</c> placeholders every declared input fills, plus fixed query keys with
    /// literal or <c>{input}</c> values.</summary>
    public string? Method { get; init; }
    public string? Path { get; init; }
    public IReadOnlyDictionary<string, string>? Query { get; init; }

    /// <summary>SMTP kind (#94): the recipient, subject and body templates, whose
    /// <c>{input}</c> placeholders the declared typed inputs fill.</summary>
    public string? To { get; init; }
    public string? Subject { get; init; }
    public string? Body { get; init; }

    /// <summary>The raw definition JSON's top-level keys, set by
    /// <see cref="DataOperationDefinition.TryParse"/>; the kind branches of
    /// <see cref="DataOperationValidator"/> refuse any key outside the kind's list with
    /// <c>unknown_setting</c> (#94). Null on a hand-built Operation: Publish checks the
    /// parsed JSON, a hand-built runtime call is trusted to the caller.</summary>
    public IReadOnlyCollection<string>? SettingsKeys { get; init; }
}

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
            case "rest":
                kind = DataOperationKind.Rest;
                return true;
            case "sqlserver":
                kind = DataOperationKind.SqlServer;
                return true;
            case "smtp":
                kind = DataOperationKind.Smtp;
                return true;
            case "plugin":
                kind = DataOperationKind.Plugin;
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
        DataOperationKind.Rest => "rest",
        DataOperationKind.SqlServer => "sqlserver",
        DataOperationKind.Smtp => "smtp",
        DataOperationKind.Plugin => "plugin",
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
            error = """kind must be one of "sql", "oracle-sql", "rest", "sqlserver", "smtp" or "plugin".""";
            return false;
        }
        var sql = String(root, "sql") ?? "";

        // #94: the top-level keys of the raw definition JSON, so each kind branch of the
        // validator can refuse a setting that belongs to another kind.
        var settingsKeys = new List<string>();
        foreach (var property in root.EnumerateObject())
            settingsKeys.Add(property.Name);

        var method = String(root, "method");
        var path = String(root, "path");
        Dictionary<string, string>? query = null;
        if (root.TryGetProperty("query", out var queryElement))
        {
            if (queryElement.ValueKind != JsonValueKind.Object)
            {
                error = "query must be an object of fixed keys and literal or {input} values.";
                return false;
            }
            query = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var item in queryElement.EnumerateObject())
                query[item.Name] = item.Value.ValueKind == JsonValueKind.String
                    ? item.Value.GetString() ?? ""
                    : item.Value.GetRawText();
        }
        var to = String(root, "to");
        var subject = String(root, "subject");
        var body = String(root, "body");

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
                // A REST Operation names its output column as a JSON pointer (#94).
                outputs.Add(new DataOperationOutput(String(item, "name") ?? "",
                    String(item, "type") ?? "string",
                    String(item, "column") ?? String(item, "pointer") ?? ""));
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
            readOnly, idempotent, timeoutSeconds, maxRows)
        {
            Method = method,
            Path = path,
            Query = query,
            To = to,
            Subject = subject,
            Body = body,
            SettingsKeys = settingsKeys,
        };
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
/// both paths call, so a Draft that cannot be published cannot be run either. #94 adds the
/// <c>rest</c>, <c>sqlserver</c> and <c>smtp</c> kind branches; each refuses a setting that
/// belongs to another kind with <c>unknown_setting</c>, checked against the raw definition
/// JSON's top-level keys.</summary>
public static class DataOperationValidator
{
    public const int MaxTimeoutSeconds = 60;
    public const int MaxRows = 5000;

    private static readonly HashSet<string> RestSettingsKeys = new(StringComparer.Ordinal)
    { "dataSource", "kind", "method", "path", "query", "inputs", "outputs", "timeoutSeconds", "maxRows" };

    private static readonly HashSet<string> SqlServerSettingsKeys = new(StringComparer.Ordinal)
    { "dataSource", "kind", "sql", "inputs", "outputs", "readOnly", "timeoutSeconds", "maxRows" };

    private static readonly HashSet<string> SmtpSettingsKeys = new(StringComparer.Ordinal)
    { "dataSource", "kind", "to", "subject", "body", "inputs", "outputs", "timeoutSeconds", "maxRows" };

    private static readonly HashSet<string> PluginSettingsKeys = new(StringComparer.Ordinal)
    { "dataSource", "kind", "inputs", "outputs", "readOnly", "idempotent", "timeoutSeconds", "maxRows" };

    private static readonly HashSet<string> HttpMethods = new(StringComparer.OrdinalIgnoreCase)
    { "GET", "POST", "PUT", "PATCH", "DELETE", "HEAD" };

    public static IReadOnlyList<DataOperationError> Validate(
        DataOperation operation, string sourceMode, bool sourceWritable)
    {
        _ = sourceMode;
        var errors = new List<DataOperationError>();
        errors.AddRange(CheckSettings(operation));
        switch (operation.Kind)
        {
            case DataOperationKind.Rest:
                errors.AddRange(ValidateRest(operation));
                break;
            case DataOperationKind.SqlServer:
                errors.AddRange(ValidateSqlServer(operation, sourceWritable));
                break;
            case DataOperationKind.Smtp:
                errors.AddRange(ValidateSmtp(operation));
                break;
            case DataOperationKind.Plugin:
                if (operation.Inputs.Any(input => string.Equals(input.Name, PluginConnector.CredentialInput,
                        StringComparison.OrdinalIgnoreCase)))
                    errors.Add(new DataOperationError("reserved_input", "inputs",
                        $"input \"{PluginConnector.CredentialInput}\" is set by the platform."));
                break;
            default:
                errors.AddRange(ValidateSql(operation.Sql, operation.Inputs));
                break;
        }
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
        if (operation.Kind is DataOperationKind.Rest or DataOperationKind.Smtp)
            return errors;
        if (operation.ReadOnly && sourceWritable)
            errors.Add(new DataOperationError("read_only_mismatch", "readOnly",
                "A readOnly Operation requires a SELECT-only Data Source."));
        else if (!operation.ReadOnly && !sourceWritable)
            errors.Add(new DataOperationError("write_on_select_only", "readOnly",
                "A write Operation requires a writable Data Source."));
        return errors;
    }

    /// <summary>#94: Publish and runtime refuse a definition whose top-level keys mix another
    /// kind's settings in, so a <c>sql</c> key cannot hide inside a <c>rest</c> Operation or a
    /// <c>path</c> inside an <c>smtp</c> one.</summary>
    private static IEnumerable<DataOperationError> CheckSettings(DataOperation operation)
    {
        var allowed = operation.Kind switch
        {
            DataOperationKind.Rest => RestSettingsKeys,
            DataOperationKind.SqlServer => SqlServerSettingsKeys,
            DataOperationKind.Smtp => SmtpSettingsKeys,
            DataOperationKind.Plugin => PluginSettingsKeys,
            _ => null,
        };
        if (allowed is null || operation.SettingsKeys is null)
            yield break;
        foreach (var key in operation.SettingsKeys)
        {
            if (!allowed.Contains(key))
                yield return new DataOperationError("unknown_setting", key,
                    $"""setting "{key}" does not belong to a {DataOperationKinds.Name(operation.Kind)} Operation.""");
        }
    }

    private static IEnumerable<DataOperationError> ValidateRest(DataOperation operation)
    {
        if (string.IsNullOrWhiteSpace(operation.Method)
            || !HttpMethods.Contains(operation.Method))
            yield return new DataOperationError("method_invalid", "method",
                "method must be GET, POST, PUT, PATCH, DELETE or HEAD.");

        if (string.IsNullOrWhiteSpace(operation.Path))
        {
            yield return new DataOperationError("path_invalid", "path", "path is required.");
        }
        else if (!operation.Path.StartsWith('/')
            || operation.Path.Contains('?') || operation.Path.Contains('#')
            || operation.Path.Contains('\r') || operation.Path.Contains('\n'))
        {
            yield return new DataOperationError("path_invalid", "path",
                "path must be a relative path: it starts with / and carries no ?, #, CR or LF.");
        }

        var templates = new List<(string Field, string Template)> { ("path", operation.Path ?? "") };
        foreach (var (key, value) in operation.Query ?? new Dictionary<string, string>())
            templates.Add(($"query.{key}", value));
        foreach (var error in ValidateTemplates(templates, operation.Inputs))
            yield return error;
    }

    private static IEnumerable<DataOperationError> ValidateSqlServer(DataOperation operation, bool sourceWritable)
    {
        foreach (var error in ValidateSql(operation.Sql, operation.Inputs, parameterMarker: '@'))
            yield return error;
        if (operation.ReadOnly && SqlServerWriteScan.HasWriteKeyword(operation.Sql))
            yield return new DataOperationError("write_on_read_only", "sql",
                "A readOnly Operation cannot contain a write keyword.");
        if (operation.ReadOnly && sourceWritable)
            yield return new DataOperationError("read_only_mismatch", "readOnly",
                "A readOnly Operation requires a SELECT-only Data Source.");
        else if (!operation.ReadOnly && !sourceWritable)
            yield return new DataOperationError("write_on_select_only", "readOnly",
                "A write Operation requires a writable Data Source.");
    }

    private static IEnumerable<DataOperationError> ValidateSmtp(DataOperation operation)
    {
        if (string.IsNullOrWhiteSpace(operation.To))
            yield return new DataOperationError("to_required", "to", "to is required.");

        var templates = new List<(string Field, string Template)>
        {
            ("to", operation.To ?? ""),
            ("subject", operation.Subject ?? ""),
            ("body", operation.Body ?? ""),
        };
        foreach (var error in ValidateTemplates(templates, operation.Inputs))
            yield return error;
    }

    /// <summary>The <c>{name}</c> placeholders of the kind's templates must match the declared
    /// inputs exactly: an unused input is refused like an unused SQL parameter (#94).</summary>
    private static IEnumerable<DataOperationError> ValidateTemplates(
        IReadOnlyList<(string Field, string Template)> templates,
        IReadOnlyList<DataOperationInput> inputs)
    {
        var declared = (inputs ?? [])
            .Where(input => !string.IsNullOrWhiteSpace(input.Name))
            .Select(input => input.Name)
            .ToHashSet(StringComparer.Ordinal);
        var used = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (field, template) in templates)
        {
            // The SMTP body may carry line breaks (MimeKit encodes it, #94 review); every
            // other template becomes a header or a path and refuses a CR or LF.
            if (field != "body" && (template.Contains('\r') || template.Contains('\n')))
                yield return new DataOperationError("crlf_header", field,
                    $"{field} must not contain a CR or LF.");
            foreach (var name in Placeholders(template))
            {
                used.Add(name);
                if (!declared.Contains(name))
                    yield return new DataOperationError("unbound_input", field,
                        $"placeholder {{{name}}} has no input");
            }
        }
        foreach (var input in inputs ?? [])
        {
            if (!string.IsNullOrWhiteSpace(input.Name) && !used.Contains(input.Name))
                yield return new DataOperationError("unknown_input", "inputs",
                    $"input \"{input.Name}\" is not used in the templates");
        }
    }

    internal static IEnumerable<string> Placeholders(string template)
    {
        var index = 0;
        while (index < template.Length)
        {
            if (template[index] != '{')
            {
                index++;
                continue;
            }
            var end = index + 1;
            while (end < template.Length && IsPlaceholderName(template[end])) end++;
            if (end > index + 1 && end < template.Length && template[end] == '}')
            {
                yield return template[(index + 1)..end];
                index = end + 1;
                continue;
            }
            index++;
        }
    }

    private static bool IsPlaceholderName(char value) => char.IsAsciiLetter(value) || char.IsAsciiDigit(value) || value == '_';

    public static IReadOnlyList<DataOperationError> ValidateSql(
        string sql, IReadOnlyList<DataOperationInput> inputs, char parameterMarker = ':')
    {
        if (string.IsNullOrWhiteSpace(sql))
            return [new DataOperationError("sql_required", "sql", "SQL is required.")];

        var scan = SqlTokenizer.Scan(sql, output: null, parameterMarker);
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
                    $"parameter {parameterMarker}{parameter} has no input"));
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
/// dollar-quoted bodies (#93). Only top-level parameters (<c>:name</c>, or <c>@name</c> for
/// the SQL Server kind via <paramref name="parameterMarker"/>), <c>;</c> and <c>||</c> count.</summary>
internal static class SqlTokenizer
{
    public static SqlScanResult Scan(string sql, StringBuilder? output, char parameterMarker = ':')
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
            if (current == parameterMarker)
            {
                // PostgreSQL's :: cast is not a parameter marker.
                if (parameterMarker == ':' && index + 1 < sql.Length && sql[index + 1] == ':')
                {
                    output?.Append("::");
                    index += 2;
                    continue;
                }
                // T-SQL's @@rowcount and friends are global functions, not parameters (#94).
                if (parameterMarker == '@' && index + 1 < sql.Length && sql[index + 1] == '@')
                {
                    output?.Append("@@");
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
                    output?.Append(parameterMarker).Append(name);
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

/// <summary>Scans a T-SQL statement for write keywords outside quoted strings, bracketed
/// identifiers and comments (#94). A first-token rule is not enough: <c>WITH x AS (...)
/// DELETE ...</c> starts with WITH and <c>SELECT ... INTO</c> starts with SELECT, and both
/// still write; every keyword occurrence counts. <c>INTO</c> covers the
/// <c>SELECT ... INTO</c> form (<c>INSERT INTO</c> is refused by INSERT itself).</summary>
internal static class SqlServerWriteScan
{
    private static readonly HashSet<string> WriteKeywords = new(StringComparer.OrdinalIgnoreCase)
    { "INSERT", "UPDATE", "DELETE", "MERGE", "EXEC", "EXECUTE", "INTO" };

    public static bool HasWriteKeyword(string sql)
    {
        var index = 0;
        while (index < sql.Length)
        {
            var current = sql[index];
            if (current == '\'')
            {
                index = SkipQuoted(sql, index, '\'');
                continue;
            }
            if (current == '[')
            {
                var closing = sql.IndexOf(']', index + 1);
                index = closing < 0 ? sql.Length : closing + 1;
                continue;
            }
            if (current == '-' && index + 1 < sql.Length && sql[index + 1] == '-')
            {
                var newline = sql.IndexOf('\n', index + 2);
                index = newline < 0 ? sql.Length : newline + 1;
                continue;
            }
            if (current == '/' && index + 1 < sql.Length && sql[index + 1] == '*')
            {
                var closing = sql.IndexOf("*/", index + 2, StringComparison.Ordinal);
                index = closing < 0 ? sql.Length : closing + 2;
                continue;
            }
            if (IsWordStart(current))
            {
                var end = index + 1;
                while (end < sql.Length && IsWordPart(sql[end])) end++;
                if (WriteKeywords.Contains(sql[index..end]))
                    return true;
                index = end;
                continue;
            }
            index++;
        }
        return false;
    }

    private static bool IsWordStart(char value) => char.IsAsciiLetter(value) || value == '_' || value == '#';

    private static bool IsWordPart(char value) => char.IsAsciiLetter(value) || char.IsAsciiDigit(value) || value is '_' or '#' or '@';

    private static int SkipQuoted(string sql, int start, char quote)
    {
        var index = start + 1;
        while (index < sql.Length)
        {
            if (sql[index] == quote)
            {
                // T-SQL doubles a quote inside a string literal.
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
}

/// <summary>Fills the <c>{name}</c> placeholders of a kind's templates from the run input
/// (#94). Inputs are typed by their declared type; a missing input refuses the run. The
/// optional <paramref name="format"/> transform applies to each placeholder's value — the
/// REST path uses it to percent-encode one segment (#94 review).</summary>
internal static class OperationTemplates
{
    public static bool TryFill(string template, IReadOnlyDictionary<string, object?>? input,
        out string filled, out string? missing, Func<object?, string>? format = null)
    {
        var builder = new StringBuilder(template.Length);
        filled = "";
        missing = null;
        var index = 0;
        while (index < template.Length)
        {
            if (template[index] != '{')
            {
                builder.Append(template[index]);
                index++;
                continue;
            }
            var end = index + 1;
            while (end < template.Length && (char.IsAsciiLetterOrDigit(template[end]) || template[end] == '_')) end++;
            if (end > index + 1 && end < template.Length && template[end] == '}')
            {
                var name = template[(index + 1)..end];
                if (input is null || !input.TryGetValue(name, out var raw))
                {
                    missing = name;
                    return false;
                }
                builder.Append(format is null ? Format(raw) : format(raw));
                index = end + 1;
                continue;
            }
            builder.Append(template[index]);
            index++;
        }
        filled = builder.ToString();
        return true;
    }

    internal static string Format(object? raw) => raw switch
    {
        null => "",
        string text => text,
        bool flag => flag ? "true" : "false",
        _ => Convert.ToString(raw, CultureInfo.InvariantCulture) ?? "",
    };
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
    /// <summary>True when RetryPolicy ran the connector and opened the data_operation
    /// Incident; a pre-connector refusal stays false and faults the Activity (#95).</summary>
    public bool IncidentOpened { get; init; }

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
internal sealed class DataOperationPublishValidator(IDataSources dataSources, IConnectorPlugins connectorPlugins)
    : IDataOperationValidator
{
    public async Task<IReadOnlyList<string>> ValidateAsync(Guid applicationId, string content,
        CancellationToken cancellationToken = default)
    {
        if (!DataOperationDefinition.TryParse(content, out var operation, out var parseError))
            return [parseError ?? "Data Operation is invalid."];
        var source = await dataSources.FindAsync(applicationId, operation!.DataSource, cancellationToken);
        if (source is null)
            return [$"""dataSource "{operation.DataSource}" does not exist."""];
        var errors = DataOperationValidator.Validate(operation, source.IsProduction ? "production" : "test",
            source.Mode == "read_write");
        if (await connectorPlugins.CheckOperationAsync(source, operation, cancellationToken) is { } refused)
            errors = [.. errors, refused];
        return errors
            .Select(error => $"{error.Code}: {error.Message}")
            .ToArray();
    }
}
