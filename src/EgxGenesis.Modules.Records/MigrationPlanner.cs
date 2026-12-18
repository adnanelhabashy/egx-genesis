using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Npgsql;

namespace EgxGenesis.Modules.Records;

public sealed class AllowlistViolationException(string message) : InvalidOperationException(message);

public sealed record PlanStep(string Description, string Sql, bool InTransaction);

// ADR-0018: a closed set of pre-reviewed DDL templates. Anything destructive or table-rewriting
// throws AllowlistViolationException before any SQL exists.
public static class MigrationPlanner
{
    public const string LockTimeout = "2s";
    public const string ExpandAndContract = "add a new field, copy, and retire the old one";

    private static readonly Regex Segment =
        new("^[A-Za-z_][A-Za-z0-9_]{0,62}$", RegexOptions.CultureInvariant);
    private static readonly Regex SafeSqlType = new(
        @"^(text|varchar\([1-9][0-9]{0,3}\)|numeric(\([1-9][0-9]{0,1}(,[0-9]{1,2})?\))?|integer|bigint|boolean|date|timestamptz|uuid|jsonb)$",
        RegexOptions.CultureInvariant);

    public static string QuoteIdentifier(string identifier)
    {
        var segments = identifier.Split('.');
        if (segments.Length is < 1 or > 2 || segments.Any(segment => !Segment.IsMatch(segment)))
            throw new ArgumentException($"Unsafe identifier \"{identifier}\".", nameof(identifier));
        return string.Join('.', segments.Select(segment => $"\"{segment}\""));
    }

    public static IReadOnlyList<PlanStep> Plan(string table, string previousDefinition, string nextDefinition)
    {
        var quotedTable = QuoteIdentifier(table);
        var storage = DataModelDefinition.StorageMode(nextDefinition);
        var previous = DataModelDefinition.Parse(previousDefinition);
        var next = DataModelDefinition.Parse(nextDefinition);
        var previousByName = previous.ToDictionary(field => field.Name, StringComparer.Ordinal);
        var nextByName = next.ToDictionary(field => field.Name, StringComparer.Ordinal);
        using var nextDocument = JsonDocument.Parse(nextDefinition);
        var steps = new List<PlanStep>();

        foreach (var field in previous)
        {
            if (!nextByName.TryGetValue(field.Name, out var updated))
                throw Violation($"Field \"{field.Name}\" was removed; {ExpandAndContract}.");
            if (!string.Equals(field.Type, updated.Type, StringComparison.Ordinal))
                throw Violation(
                    $"Field \"{field.Name}\" changed type from {field.Type} to {updated.Type}; {ExpandAndContract}.");
            if (Narrowed(field, updated))
                throw Violation($"Field \"{field.Name}\" was narrowed; {ExpandAndContract}.");
            if (updated.Required && !field.Required && DefaultJson(nextDocument, field.Name) is null)
                throw Violation($"Field \"{field.Name}\" became required without a default; {ExpandAndContract}.");
            if (updated.Retired || storage != ManagedTables.ManagedStorage)
                continue;
            if (field.Required && !updated.Required)
            {
                foreach (var column in FieldColumns(updated))
                    steps.Add(MakeFieldOptional(quotedTable, column.Name));
            }
            if (field.Type == "string" && field.MaxLength is { } currentLength
                && updated.MaxLength is { } newLength && newLength > currentLength)
                steps.Add(WidenTextType(quotedTable, updated.Name, currentLength, newLength));
        }

        foreach (var field in next)
        {
            if (field.CopyFrom is { } source
                && (!nextByName.TryGetValue(source, out var sourceField) || !sourceField.Retired))
                throw Violation(
                    $"Field \"{field.Name}\" copies from \"{source}\", which must be retired in the same definition; " +
                    ExpandAndContract + ".");
            if (previousByName.ContainsKey(field.Name) || storage != ManagedTables.ManagedStorage)
                continue;
            var defaultJson = DefaultJson(nextDocument, field.Name);
            var columns = FieldColumns(field);
            if (field.Required && defaultJson is null)
                throw Violation($"Field \"{field.Name}\" is required without a default; {ExpandAndContract}.");
            foreach (var column in columns)
            {
                if (!field.Required)
                {
                    steps.Add(AddOptionalField(quotedTable, column.Name, column.Type));
                    continue;
                }
                var literal = column.Language is null
                    ? QuoteDefault(defaultJson!.Value)
                    : QuoteDefaultProperty(defaultJson!.Value, column.Language);
                steps.Add(AddRequiredFieldWithDefault(quotedTable, column.Name, column.Type, literal));
            }
        }
        return steps;
    }

    public static PlanStep AddOptionalField(string table, string column, string type) =>
        new($"add optional field {column}",
            $"ALTER TABLE {QuoteIdentifier(table)} ADD COLUMN {QuoteIdentifier(column)} {CheckedType(type)}",
            InTransaction: true);

    public static PlanStep AddRequiredFieldWithDefault(
        string table, string column, string type, string constantDefault) =>
        new($"add required field {column} with default",
            $"ALTER TABLE {QuoteIdentifier(table)} ADD COLUMN {QuoteIdentifier(column)} {CheckedType(type)} " +
            $"NOT NULL DEFAULT {QuoteLiteral(constantDefault)}",
            InTransaction: true);

    public static PlanStep MakeFieldOptional(string table, string column) =>
        new($"make field {column} optional",
            $"ALTER TABLE {QuoteIdentifier(table)} ALTER COLUMN {QuoteIdentifier(column)} DROP NOT NULL",
            InTransaction: true);

    public static PlanStep WidenTextType(string table, string column, int currentLength, int newLength)
    {
        if (newLength <= currentLength)
            throw Violation(
                $"narrowing {table}.{column} from varchar({currentLength}) to varchar({newLength}) " +
                $"is not in the allowlist; {ExpandAndContract}");
        return new($"widen field {column} to varchar({newLength})",
            $"ALTER TABLE {QuoteIdentifier(table)} ALTER COLUMN {QuoteIdentifier(column)} TYPE varchar({newLength})",
            InTransaction: true);
    }

    public static PlanStep AddCheckConstraintNotValidated(
        string table, string name, string expression) =>
        new($"add check {name} not valid",
            $"ALTER TABLE {QuoteIdentifier(table)} ADD CONSTRAINT {QuoteIdentifier(name)} CHECK ({expression}) NOT VALID",
            InTransaction: true);

    public static PlanStep ValidateConstraint(string table, string name) =>
        new($"validate constraint {name}",
            $"ALTER TABLE {QuoteIdentifier(table)} VALIDATE CONSTRAINT {QuoteIdentifier(name)}",
            InTransaction: true);

    public static PlanStep AddIndex(string table, string name, string column) =>
        new($"add index {name}",
            $"CREATE INDEX CONCURRENTLY {QuoteIdentifier(name)} ON {QuoteIdentifier(table)} ({QuoteIdentifier(column)})",
            InTransaction: false);

    private static AllowlistViolationException Violation(string message) => new(message);

    private static string CheckedType(string type) =>
        SafeSqlType.IsMatch(type)
            ? type
            : throw new ArgumentException($"Unsafe column type \"{type}\".", nameof(type));

    private static string QuoteLiteral(string constantDefault)
    {
        if (constantDefault is "true" or "false")
            return constantDefault.ToUpperInvariant();
        if (decimal.TryParse(constantDefault, NumberStyles.Number, CultureInfo.InvariantCulture, out _))
            return constantDefault;
        return "'" + constantDefault.Replace("'", "''") + "'";
    }

    private static JsonElement? DefaultJson(JsonDocument document, string fieldName)
    {
        foreach (var field in document.RootElement.GetProperty("fields").EnumerateArray())
        {
            if (field.GetProperty("name").GetString() == fieldName
                && field.TryGetProperty("default", out var value)
                && value.ValueKind != JsonValueKind.Null)
                return value.Clone();
        }
        return null;
    }

    private static string QuoteDefault(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => QuoteLiteral(value.GetString()!),
        JsonValueKind.Number => value.GetRawText(),
        JsonValueKind.True => "TRUE",
        JsonValueKind.False => "FALSE",
        _ => throw Violation("Only scalar Creator defaults can be rendered as a column default."),
    };

    private static string QuoteDefaultProperty(JsonElement value, string property) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(property, out var inner)
            ? QuoteDefault(inner)
            : throw Violation($"A localised default needs a \"{property}\" value.");

    private static bool Narrowed(DataModelField previous, DataModelField next) =>
        (next.MaxLength is { } maxLength && (previous.MaxLength is not { } oldLength || maxLength < oldLength))
        || (next.Scale ?? 0) < (previous.Scale ?? 0)
        || (next.Precision ?? 28) - (next.Scale ?? 0) < (previous.Precision ?? 28) - (previous.Scale ?? 0);

    private static (string Name, string Type, string? Language)[] FieldColumns(DataModelField field) =>
        field.Type switch
        {
            "string" => [(field.Name, field.MaxLength is { } length ? $"varchar({length})" : "text", null)],
            "number" => [(field.Name, "numeric", null)],
            "integer" => [(field.Name, "bigint", null)],
            "boolean" => [(field.Name, "boolean", null)],
            "date" => [(field.Name, "date", null)],
            "datetime" => [(field.Name, "timestamptz", null)],
            "decimal" => [(field.Name, $"numeric({field.Precision ?? 28},{field.Scale ?? 0})", null)],
            "localisedText" => [($"{field.Name}_ar", "text", "ar"), ($"{field.Name}_en", "text", "en")],
            "attachment" => [($"{field.Name}_id", "uuid", null)],
            _ => throw Violation($"Field \"{field.Name}\": type \"{field.Type}\" cannot be a Managed Table column."),
        };
}

public static class MigrationRunner
{
    public static async Task ExecuteAsync(
        NpgsqlConnection connection, PlanStep step, CancellationToken cancellationToken)
    {
        if (step.InTransaction)
        {
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
            await using (var timeout = new NpgsqlCommand(
                $"SET LOCAL lock_timeout = '{MigrationPlanner.LockTimeout}'", connection, transaction))
                await timeout.ExecuteNonQueryAsync(cancellationToken);
            await using (var command = new NpgsqlCommand(step.Sql, connection, transaction))
                await command.ExecuteNonQueryAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        else
        {
            await using (var timeout = new NpgsqlCommand(
                $"SET lock_timeout = '{MigrationPlanner.LockTimeout}'", connection))
                await timeout.ExecuteNonQueryAsync(cancellationToken);
            await using (var command = new NpgsqlCommand(step.Sql, connection))
                await command.ExecuteNonQueryAsync(cancellationToken);
        }
    }
}
