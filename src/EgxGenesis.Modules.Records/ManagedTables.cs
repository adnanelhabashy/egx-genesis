using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Npgsql;

namespace EgxGenesis.Modules.Records;

public sealed record ManagedTableValidationError(string Code, string Message);

public sealed class NotAdditiveException(string message) : Exception(message);

// ADR-0005 / ADR-0009 (#98): Managed Tables live in app_<slug> inside the Application's
// schema, owned by egx_ddl, with application_id and RLS. Every identifier is validated before
// any DDL runs and quoted in the generated statements; values never reach the SQL text.
public static class ManagedTables
{
    public const string ManagedStorage = "managed";
    public const string RecordStoreStorage = "record_store";

    private static readonly Regex Identifier =
        new("^[A-Za-z_][A-Za-z0-9_]{0,62}$", RegexOptions.CultureInvariant);
    private static readonly Regex Slug =
        new("^[a-z0-9][a-z0-9-]{0,58}$", RegexOptions.CultureInvariant);
    private static readonly Regex SchemaPattern =
        new("^app_[a-z0-9][a-z0-9-]{0,58}$", RegexOptions.CultureInvariant);

    private static readonly string[] SupportedTypes =
        ["string", "number", "integer", "boolean", "date", "datetime", "decimal", "localisedText", "attachment"];

    public static readonly string[] ReservedColumns =
        ["id", "application_id", "partner_owner_id", "revision", "data_model_version"];

    public static string SchemaName(string applicationSlug) => $"app_{applicationSlug}";

    public static string QuoteIdentifier(string identifier)
    {
        if (!Identifier.IsMatch(identifier))
            throw new ArgumentException($"Unsafe identifier \"{identifier}\".");
        return "\"" + identifier + "\"";
    }

    public static string QuoteSchemaName(string schema)
    {
        if (!SchemaPattern.IsMatch(schema))
            throw new ArgumentException($"Unsafe schema name \"{schema}\".");
        return "\"" + schema + "\"";
    }

    public static ManagedTableValidationError? ValidateSlug(string slug)
    {
        if (!Slug.IsMatch(slug))
            return new("invalid_identifier",
                $"Application slug \"{slug}\" cannot form a table schema (use ^[a-z0-9][a-z0-9-]{{0,58}}$).");
        return null;
    }

    public static void ValidateIdentifiers(string entityKey, IReadOnlyList<DataModelField> fields)
    {
        if (CheckIdentifiers(entityKey, fields) is { } error)
            throw new ArgumentException(error.Message);
    }

    public static void ValidateManagedTypes(IReadOnlyList<DataModelField> fields)
    {
        foreach (var field in fields)
            if (!SupportedTypes.Contains(field.Type))
                throw new ArgumentException(
                    $"Field \"{field.Name}\": type \"{field.Type}\" is not supported in a Managed Table.");
    }

    /// <summary>Validates the request before DDL: safe identifiers, reserved names, known
    /// types and the Data Model's own structural rules. Returns the error code for the route.</summary>
    public static ManagedTableValidationError? ValidateDefinition(string entityKey, string definition)
    {
        if (!Identifier.IsMatch(entityKey))
            return new("invalid_identifier",
                $"Entity \"{entityKey}\" is not a safe identifier (use ^[A-Za-z_][A-Za-z0-9_]{{0,62}}$).");

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(definition);
        }
        catch (JsonException)
        {
            return new("invalid_type", "The Data Model is not valid JSON.");
        }
        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return new("invalid_type", "A Data Model is an object with a \"fields\" array.");
            foreach (var property in root.EnumerateObject())
                if (property.Name is not ("fields" or "storage"))
                    return new("invalid_identifier",
                        $"Unknown Data Model property \"{property.Name}\"; raw SQL is not accepted.");
            if (root.TryGetProperty("storage", out var storage)
                && (storage.ValueKind != JsonValueKind.String
                    || storage.GetString() is not (ManagedStorage or RecordStoreStorage)))
                return new("invalid_type", "\"storage\" must be \"record_store\" or \"managed\".");
            if (!root.TryGetProperty("fields", out var fields) || fields.ValueKind != JsonValueKind.Array)
                return new("invalid_type", "A Data Model is an object with a \"fields\" array.");
            foreach (var field in fields.EnumerateArray())
            {
                if (field.ValueKind != JsonValueKind.Object
                    || !field.TryGetProperty("name", out var nameElement)
                    || nameElement.ValueKind != JsonValueKind.String
                    || nameElement.GetString() is not { } name)
                    return new("invalid_type", "Every field needs a \"name\".");
                if (!Identifier.IsMatch(name))
                    return new("invalid_identifier",
                        $"Field \"{name}\" is not a safe identifier (use ^[A-Za-z_][A-Za-z0-9_]{{0,62}}$).");
                if (ReservedColumns.Contains(name, StringComparer.Ordinal))
                    return new("reserved_column", $"Field \"{name}\" is a reserved column name.");
                if (!field.TryGetProperty("type", out var typeElement)
                    || typeElement.ValueKind != JsonValueKind.String
                    || typeElement.GetString() is not { } type
                    || !SupportedTypes.Contains(type, StringComparer.Ordinal))
                    return new("invalid_type",
                        $"Field \"{name}\": type must be one of {string.Join(", ", SupportedTypes)}.");
            }
        }

        var errors = DataModelDefinition.Validate(definition);
        if (errors.Count > 0)
            return new("invalid_type", errors[0].Message);

        var parsed = DataModelDefinition.Parse(definition);
        return CheckIdentifiers(entityKey, parsed);
    }

    private static ManagedTableValidationError? CheckIdentifiers(string entityKey, IReadOnlyList<DataModelField> fields)
    {
        if (!Identifier.IsMatch(entityKey))
            return new("invalid_identifier",
                $"Entity \"{entityKey}\" is not a safe identifier (use ^[A-Za-z_][A-Za-z0-9_]{{0,62}}$).");
        var columns = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in fields)
        {
            if (!Identifier.IsMatch(field.Name))
                return new("invalid_identifier",
                    $"Field \"{field.Name}\" is not a safe identifier (use ^[A-Za-z_][A-Za-z0-9_]{{0,62}}$).");
            if (ReservedColumns.Contains(field.Name, StringComparer.Ordinal))
                return new("reserved_column", $"Field \"{field.Name}\" is a reserved column name.");
            foreach (var column in ColumnNames(field))
            {
                if (column.Length > 63)
                    return new("invalid_identifier", $"Column \"{column}\" is over 63 bytes.");
                if (ReservedColumns.Contains(column, StringComparer.Ordinal))
                    return new("reserved_column", $"Field \"{field.Name}\" collides with reserved column \"{column}\".");
                if (!columns.Add(column))
                    return new("invalid_identifier", $"Field \"{field.Name}\" generates duplicate column \"{column}\".");
            }
        }
        return null;
    }

    private static IReadOnlyList<string> ColumnNames(DataModelField field) => field.Type switch
    {
        "localisedText" => [$"{field.Name}_ar", $"{field.Name}_en"],
        "attachment" => [$"{field.Name}_id"],
        _ => [field.Name],
    };

    private static string DdlType(DataModelField field) => field.Type switch
    {
        "string" or "localisedText" => "text",
        "number" => "numeric",
        "integer" => "bigint",
        "boolean" => "boolean",
        "date" => "date",
        "datetime" => "timestamptz",
        "decimal" => $"numeric({field.Precision ?? throw new ArgumentException($"Field \"{field.Name}\" needs precision.")},{field.Scale ?? 0})",
        "attachment" => "uuid",
        _ => throw new ArgumentException($"Field \"{field.Name}\": unknown type \"{field.Type}\"."),
    };

    private static string BaseDataType(string sqlType) => sqlType switch
    {
        "text" => "text",
        "numeric" or "decimal" => "numeric",
        "bigint" => "bigint",
        "integer" => "integer",
        "boolean" => "boolean",
        "date" => "date",
        "timestamptz" => "timestamp with time zone",
        "uuid" => "uuid",
        _ => sqlType,
    };

    // The columns this Version's fields own (in a stable order).
    private static List<(string Name, string SqlType)> FieldColumns(IReadOnlyList<DataModelField> fields)
    {
        var columns = new List<(string, string)>();
        foreach (var field in fields)
        {
            if (field.Type == "localisedText")
            {
                columns.Add(($"{field.Name}_ar", "text"));
                columns.Add(($"{field.Name}_en", "text"));
            }
            else if (field.Type == "attachment")
                columns.Add(($"{field.Name}_id", "uuid"));
            else
                columns.Add((field.Name, DdlType(field)));
        }
        return columns;
    }

    private static List<string> CreateColumnDefinitions(IReadOnlyList<DataModelField> fields, List<string> tableChecks)
    {
        var definitions = new List<string>();
        foreach (var field in fields)
        {
            switch (field.Type)
            {
                case "localisedText":
                {
                    foreach (var language in new[] { "ar", "en" })
                    {
                        var column = $"{field.Name}_{language}";
                        var quoted = QuoteIdentifier(column);
                        var required = field.RequiredLanguages is "both" || field.RequiredLanguages == language;
                        var definition = $"{quoted} text";
                        if (required)
                            definition += $" NOT NULL CHECK ({quoted} <> '')";
                        if (field.MinLength is { } minLength)
                            definition += $" CHECK ({quoted} IS NULL OR {quoted} = '' OR char_length({quoted}) >= {minLength})";
                        if (field.MaxLength is { } maxLength)
                            definition += $" CHECK ({quoted} IS NULL OR char_length({quoted}) <= {maxLength})";
                        definitions.Add(definition);
                    }
                    if (field.RequiredLanguages == "either")
                    {
                        var ar = QuoteIdentifier($"{field.Name}_ar");
                        var en = QuoteIdentifier($"{field.Name}_en");
                        tableChecks.Add(
                            $"CHECK (char_length(coalesce({ar}, '')) > 0 OR char_length(coalesce({en}, '')) > 0)");
                    }
                    break;
                }
                case "attachment":
                {
                    var quoted = QuoteIdentifier($"{field.Name}_id");
                    definitions.Add($"{quoted} uuid{(field.Required ? " NOT NULL" : "")}");
                    break;
                }
                default:
                {
                    var quoted = QuoteIdentifier(field.Name);
                    var definition = $"{quoted} {DdlType(field)}{(field.Required ? " NOT NULL" : "")}";
                    if (field.Type is "number" or "integer" or "decimal")
                    {
                        if (field.Min is { } min)
                            definition += $" CHECK ({quoted} >= {min.ToString(CultureInfo.InvariantCulture)})";
                        if (field.Max is { } max)
                            definition += $" CHECK ({quoted} <= {max.ToString(CultureInfo.InvariantCulture)})";
                    }
                    if (field.Type == "string")
                    {
                        if (field.MinLength is { } minLength)
                            definition += $" CHECK ({quoted} IS NULL OR char_length({quoted}) >= {minLength})";
                        if (field.MaxLength is { } maxLength)
                            definition += $" CHECK ({quoted} IS NULL OR char_length({quoted}) <= {maxLength})";
                    }
                    definitions.Add(definition);
                    break;
                }
            }
        }
        return definitions;
    }

    public static async Task CreateAsync(NpgsqlConnection ddlConnection, Guid applicationId,
        string applicationSlug, string entityKey, int dataModelVersion, string definition,
        CancellationToken cancellationToken = default)
    {
        if (ValidateSlug(applicationSlug) is { } slugError)
            throw new ArgumentException(slugError.Message, nameof(applicationSlug));
        if (ValidateDefinition(entityKey, definition) is { } error)
            throw new ArgumentException(error.Message, nameof(definition));

        var fields = DataModelDefinition.Parse(definition);
        var schema = SchemaName(applicationSlug);
        var quotedSchema = QuoteSchemaName(schema);
        var quotedTable = QuoteIdentifier(entityKey);
        var qualified = $"{quotedSchema}.{quotedTable}";

        await using var transaction = await ddlConnection.BeginTransactionAsync(cancellationToken);
        var existing = await ExistingColumnsAsync(ddlConnection, transaction, schema, entityKey, cancellationToken);
        if (existing.Count > 0)
        {
            var expected = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["id"] = "uuid",
                ["application_id"] = "uuid",
                ["partner_owner_id"] = "uuid",
                ["revision"] = "integer",
                ["data_model_version"] = "integer",
            };
            foreach (var (name, sqlType) in FieldColumns(fields))
                expected[name] = BaseDataType(sqlType);
            foreach (var (name, type) in expected)
                if (existing.TryGetValue(name, out var actual) && actual != type)
                    throw new NotAdditiveException(
                        $"Column \"{name}\" already exists with type {actual}, not {type}.");
        }

        await ExecuteAsync(ddlConnection, transaction,
            $"CREATE SCHEMA IF NOT EXISTS {quotedSchema} AUTHORIZATION egx_ddl", cancellationToken);
        var tableChecks = new List<string>();
        var definitions = new List<string>
        {
            "\"id\" uuid PRIMARY KEY",
            "\"application_id\" uuid NOT NULL",
            "\"partner_owner_id\" uuid",
            "\"revision\" integer NOT NULL DEFAULT 1",
            "\"data_model_version\" integer NOT NULL",
        };
        definitions.AddRange(CreateColumnDefinitions(fields, tableChecks));
        definitions.AddRange(tableChecks);
        await ExecuteAsync(ddlConnection, transaction,
            $"CREATE TABLE IF NOT EXISTS {qualified} (\n  {string.Join(",\n  ", definitions)}\n)",
            cancellationToken);

        foreach (var (name, sqlType) in FieldColumns(fields))
        {
            await ExecuteAsync(ddlConnection, transaction,
                $"ALTER TABLE {qualified} ADD COLUMN IF NOT EXISTS {QuoteIdentifier(name)} {sqlType}",
                cancellationToken);
        }

        await ExecuteAsync(ddlConnection, transaction,
            $"ALTER TABLE {qualified} ENABLE ROW LEVEL SECURITY", cancellationToken);
        await ExecuteAsync(ddlConnection, transaction,
            $"ALTER TABLE {qualified} FORCE ROW LEVEL SECURITY", cancellationToken);
        await ExecuteAsync(ddlConnection, transaction,
            $"DROP POLICY IF EXISTS isolation ON {qualified}", cancellationToken);
        await ExecuteAsync(ddlConnection, transaction,
            $"""
             CREATE POLICY isolation ON {qualified}
                 USING (application_id = (SELECT NULLIF(current_setting('app.application_id', true), ''))::uuid)
                 WITH CHECK (application_id = (SELECT NULLIF(current_setting('app.application_id', true), ''))::uuid)
             """, cancellationToken);
        await ExecuteAsync(ddlConnection, transaction,
            $"DROP POLICY IF EXISTS partner_scope ON {qualified}", cancellationToken);
        await ExecuteAsync(ddlConnection, transaction,
            $"""
             CREATE POLICY partner_scope ON {qualified} AS RESTRICTIVE
                 USING (current_setting('app.partner_mode', true) = 'internal'
                        OR (current_setting('app.partner_mode', true) = 'partner'
                            AND partner_owner_id = (SELECT NULLIF(current_setting('app.partner_id', true), ''))::uuid))
                 WITH CHECK (current_setting('app.partner_mode', true) = 'internal'
                        OR (current_setting('app.partner_mode', true) = 'partner'
                            AND partner_owner_id = (SELECT NULLIF(current_setting('app.partner_id', true), ''))::uuid))
             """, cancellationToken);
        await ExecuteAsync(ddlConnection, transaction,
            $"GRANT USAGE ON SCHEMA {quotedSchema} TO egx_records", cancellationToken);
        await ExecuteAsync(ddlConnection, transaction,
            $"GRANT SELECT, INSERT, UPDATE, DELETE ON {qualified} TO egx_records", cancellationToken);

        await using (var register = new NpgsqlCommand(
            """
            INSERT INTO records.managed_tables (application_id, entity, schema_name, table_name)
            VALUES ($1, $2, $3, $4)
            ON CONFLICT (application_id, entity) DO UPDATE
            SET schema_name = EXCLUDED.schema_name, table_name = EXCLUDED.table_name
            """, ddlConnection, transaction))
        {
            register.Parameters.AddWithValue(applicationId);
            register.Parameters.AddWithValue(entityKey);
            register.Parameters.AddWithValue(schema);
            register.Parameters.AddWithValue(entityKey);
            await register.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        string sql, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<Dictionary<string, string>> ExistingColumnsAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, string schema, string table, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            """
            SELECT column_name, data_type
            FROM information_schema.columns
            WHERE table_schema = $1 AND table_name = $2
            """, connection, transaction);
        command.Parameters.AddWithValue(schema);
        command.Parameters.AddWithValue(table);
        var columns = new Dictionary<string, string>(StringComparer.Ordinal);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            columns[reader.GetString(0)] = reader.GetString(1);
        return columns;
    }
}
