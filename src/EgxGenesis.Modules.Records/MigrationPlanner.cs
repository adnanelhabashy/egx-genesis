using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Npgsql;

namespace EgxGenesis.Modules.Records;

public sealed class AllowlistViolationException(string message, string? field = null, string? rule = null)
    : InvalidOperationException(message)
{
    public string? Field { get; } = field;
    public string? Rule { get; } = rule;
}

public sealed record CopySpec(string SourceColumn, DataModelField TargetField, string TargetColumn, bool RecordStore);

public sealed record PlanStep(string Description, string Sql, bool InTransaction)
{
    public string? IndexName { get; init; }
    public string? TableName { get; init; }
    public CopySpec? Copy { get; init; }
}

public sealed class MigrationJournal(NpgsqlConnection connection, NpgsqlTransaction transaction)
{
    public async Task<int> LastCompletedStepAsync(
        Guid applicationId, string entity, int version, CancellationToken cancellationToken = default)
    {
        await using var command = new NpgsqlCommand(
            """
            SELECT coalesce(max(step), -1) FROM records.migration_journal
            WHERE application_id = $1 AND entity = $2 AND version = $3 AND state = 'done'
            """, connection, transaction);
        command.Parameters.AddWithValue(applicationId);
        command.Parameters.AddWithValue(entity);
        command.Parameters.AddWithValue(version);
        return (int)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    public Task MarkRunningAsync(Guid applicationId, string entity, int version, int step,
        CancellationToken cancellationToken = default) =>
        UpsertAsync(applicationId, entity, version, step, "running", null, cancellationToken);

    public Task MarkDoneAsync(Guid applicationId, string entity, int version, int step,
        CancellationToken cancellationToken = default) =>
        UpsertAsync(applicationId, entity, version, step, "done", null, cancellationToken);

    public Task MarkFailedAsync(Guid applicationId, string entity, int version, int step, string error,
        CancellationToken cancellationToken = default) =>
        UpsertAsync(applicationId, entity, version, step, "failed", error, cancellationToken);

    private async Task UpsertAsync(Guid applicationId, string entity, int version, int step,
        string state, string? error, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            """
            INSERT INTO records.migration_journal (application_id, entity, version, step, state, error)
            VALUES ($1, $2, $3, $4, $5, $6)
            ON CONFLICT (application_id, entity, version, step)
            DO UPDATE SET state = EXCLUDED.state, error = EXCLUDED.error, updated_at = now()
            """, connection, transaction);
        command.Parameters.AddWithValue(applicationId);
        command.Parameters.AddWithValue(entity);
        command.Parameters.AddWithValue(version);
        command.Parameters.AddWithValue(step);
        command.Parameters.AddWithValue(state);
        command.Parameters.AddWithValue((object?)error ?? DBNull.Value);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}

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
        QuoteIdentifier(table);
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
                throw Violation($"Field \"{field.Name}\" was removed; {ExpandAndContract}.", field.Name, "removed");
            if (!string.Equals(field.Type, updated.Type, StringComparison.Ordinal))
                throw Violation(
                    $"Field \"{field.Name}\" changed type from {field.Type} to {updated.Type}; {ExpandAndContract}.",
                    field.Name, "type_changed");
            if (Narrowed(field, updated))
                throw Violation($"Field \"{field.Name}\" was narrowed; {ExpandAndContract}.", field.Name, "narrowed");
            if (updated.Required && !field.Required && DefaultJson(nextDocument, field.Name) is null)
                throw Violation($"Field \"{field.Name}\" became required without a default; {ExpandAndContract}.",
                    field.Name, "required_without_default");
            if (storage != ManagedTables.ManagedStorage)
                continue;
            // New records leave a Retired Field empty, so retiring also drops its NOT NULL (#539).
            if (field.Required && !field.Retired && (updated.Retired || !updated.Required))
            {
                foreach (var column in FieldColumns(updated))
                    steps.Add(MakeFieldOptional(table, column.Name));
            }
            if (updated.Retired)
                continue;
            if (field.Type == "string" && field.MaxLength is { } currentLength
                && updated.MaxLength is { } newLength && newLength > currentLength)
                steps.Add(WidenTextType(table, updated.Name, currentLength, newLength));
        }

        foreach (var field in next)
        {
            if (field.CopyFrom is { } source
                && (!nextByName.TryGetValue(source, out var sourceField) || !sourceField.Retired))
                throw Violation(
                    $"Field \"{field.Name}\" copies from \"{source}\", which must be retired in the same definition; " +
                    ExpandAndContract + ".", field.Name, "copy_from_not_retired");
            if (previousByName.ContainsKey(field.Name))
                continue;
            if (field.CopyFrom is { } copySource)
            {
                if (storage == ManagedTables.ManagedStorage)
                {
                    var targetColumns = FieldColumns(field);
                    if (targetColumns.Length > 1)
                        throw Violation($"Field \"{field.Name}\" has multiple columns; copy each language separately.",
                            field.Name, "copy_unsupported");
                    var sourceColumn = SourceColumn(copySource, nextByName[copySource], targetColumns[0].Language);
                    steps.Add(AddOptionalField(table, targetColumns[0].Name, targetColumns[0].Type));
                    steps.Add(new PlanStep($"copy {copySource} to {field.Name}",
                        $"UPDATE {QuoteIdentifier(table)} SET {QuoteIdentifier(targetColumns[0].Name)} = $1 WHERE id = ANY($2)",
                        InTransaction: false)
                    {
                        Copy = new CopySpec(sourceColumn, field, targetColumns[0].Name, RecordStore: false),
                        TableName = table,
                    });
                }
                else
                {
                    steps.Add(new PlanStep($"copy {copySource} to {field.Name}",
                        "UPDATE records.business_records SET data = jsonb_set(data, $2::text[], to_jsonb($3)) WHERE id = ANY($1)",
                        InTransaction: false)
                    {
                        Copy = new CopySpec(copySource, field, field.Name, RecordStore: true),
                        TableName = table,
                    });
                }
            }
            if (storage != ManagedTables.ManagedStorage)
                continue;
            var defaultJson = DefaultJson(nextDocument, field.Name);
            var columns = FieldColumns(field);
            if (field.CopyFrom is not null)
                continue;
            if (field.Required && defaultJson is null)
                throw Violation($"Field \"{field.Name}\" is required without a default; {ExpandAndContract}.");
            foreach (var column in columns)
            {
                if (!field.Required)
                {
                    steps.Add(AddOptionalField(table, column.Name, column.Type));
                    continue;
                }
                var literal = column.Language is null
                    ? QuoteDefault(defaultJson!.Value)
                    : QuoteDefaultProperty(defaultJson!.Value, column.Language);
                steps.Add(AddRequiredFieldWithDefault(table, column.Name, column.Type, literal));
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
            InTransaction: false)
        {
            IndexName = QualifiedIndexName(table, name),
            TableName = table,
        };

    internal static async Task ExecuteCopyLoopAsync(
        NpgsqlConnection connection, Guid applicationId, string entity, int version, int stepIndex, string stepSql,
        string table, CopySpec copy, CancellationToken cancellationToken, NpgsqlTransaction? ambientTransaction = null)
    {
        var quotedTable = QuoteIdentifier(table);
        var source = QuoteIdentifier(copy.SourceColumn);
        var target = QuoteIdentifier(copy.TargetColumn);
        var lastId = Guid.Empty;
        while (true)
        {
            await using var ownedTransaction = ambientTransaction is null
                ? await connection.BeginTransactionAsync(cancellationToken)
                : null;
            var transaction = ambientTransaction ?? ownedTransaction!;
            await using (var timeout = new NpgsqlCommand(
                $"SET LOCAL lock_timeout = '{MigrationPlanner.LockTimeout}'", connection, transaction))
                await timeout.ExecuteNonQueryAsync(cancellationToken);
            await MigrationRunner.DeclareApplicationAsync(connection, transaction, applicationId, cancellationToken);

            var batch = new List<(Guid Id, JsonElement? Raw)>();
            await using (var read = copy.RecordStore
                             ? new NpgsqlCommand(
                                 $"""
                                 SELECT id, data -> $3 FROM {quotedTable}
                                 WHERE application_id = $1 AND entity = $2 AND id > $4
                                   AND data -> $3 IS NOT NULL AND NOT (data ? $5)
                                 ORDER BY id LIMIT 1000
                                 """, connection, transaction)
                             : new NpgsqlCommand(
                                 $"""
                                 SELECT id, to_jsonb({source}) FROM {quotedTable}
                                 WHERE application_id = $1 AND {target} IS NULL AND id > $2
                                 ORDER BY id LIMIT 1000
                                 """, connection, transaction))
            {
                read.Parameters.AddWithValue(applicationId);
                if (copy.RecordStore)
                {
                    read.Parameters.AddWithValue(entity);
                    read.Parameters.AddWithValue(copy.SourceColumn);
                }
                read.Parameters.AddWithValue(lastId);
                if (copy.RecordStore)
                    read.Parameters.AddWithValue(copy.TargetColumn);
                await using var reader = await read.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                {
                    var raw = reader.IsDBNull(1) ? (JsonElement?)null
                        : JsonDocument.Parse(reader.GetString(1)).RootElement.Clone();
                    batch.Add((reader.GetGuid(0), raw));
                }
            }
            if (batch.Count == 0)
            {
                if (ownedTransaction is not null)
                    await ownedTransaction.CommitAsync(cancellationToken);
                break;
            }
            lastId = batch[^1].Id;

            foreach (var (id, raw) in batch)
            {
                if (!TryConvert(raw, copy.TargetField, out var converted, out var reason))
                {
                    await using var quarantine = new NpgsqlCommand(
                        """
                        INSERT INTO records.migration_quarantine
                            (application_id, entity, field, record_id, raw_value, reason)
                        VALUES ($1, $2, $3, $4, $5::jsonb, $6)
                        """, connection, transaction);
                    quarantine.Parameters.AddWithValue(applicationId);
                    quarantine.Parameters.AddWithValue(entity);
                    quarantine.Parameters.AddWithValue(copy.TargetColumn);
                    quarantine.Parameters.AddWithValue(id);
                    quarantine.Parameters.AddWithValue(raw?.GetRawText() ?? "null");
                    quarantine.Parameters.AddWithValue(reason!);
                    await quarantine.ExecuteNonQueryAsync(cancellationToken);
                    continue;
                }
                if (converted is null)
                    continue;
                await using var update = new NpgsqlCommand(stepSql, connection, transaction);
                if (copy.RecordStore)
                {
                    update.Parameters.AddWithValue(new[] { id });
                    update.Parameters.AddWithValue(new[] { copy.TargetColumn });
                    update.Parameters.AddWithValue(converted);
                    update.Parameters.AddWithValue(applicationId);
                }
                else
                {
                    update.Parameters.AddWithValue(converted);
                    update.Parameters.AddWithValue(new[] { id });
                }
                await update.ExecuteNonQueryAsync(cancellationToken);
            }
            if (ownedTransaction is not null)
                await ownedTransaction.CommitAsync(cancellationToken);
        }
        if (ambientTransaction is not null)
        {
            await new MigrationJournal(connection, ambientTransaction)
                .MarkDoneAsync(applicationId, entity, version, stepIndex, cancellationToken);
        }
        else
        {
            await MigrationRunner.MarkInNewTransactionAsync(connection, applicationId, entity, version, stepIndex,
                journal => journal.MarkDoneAsync(applicationId, entity, version, stepIndex));
        }
    }

    private static bool TryConvert(JsonElement? raw, DataModelField target,
        out object? converted, out string? reason)
    {
        converted = null;
        reason = null;
        if (raw is not { } value || value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            return true;

        var text = value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        switch (target.Type)
        {
            case "string" when text is not null:
                if (target.MaxLength is { } max && text.Length > max)
                    reason = $"String exceeds maxLength {max}.";
                else
                    converted = text;
                break;
            case "number" or "decimal" when (value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out var num))
                    || (text is not null && decimal.TryParse(text, NumberStyles.Number, CultureInfo.InvariantCulture, out num)):
                if (target.Min is { } min && num < min)
                    reason = $"Value is below min {target.Min}.";
                else if (target.Max is { } maxNum && num > maxNum)
                    reason = $"Value exceeds max {target.Max}.";
                else if (target.Scale is { } scale && decimal.Round(num, scale) != num)
                    reason = $"Value has more than {scale} decimal places.";
                else
                    converted = num;
                break;
            case "integer" when (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var whole))
                    || (text is not null && long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out whole)):
                converted = whole;
                break;
            case "boolean" when value.ValueKind is JsonValueKind.True or JsonValueKind.False:
                converted = value.GetBoolean();
                break;
            case "date" when text is not null && DateOnly.TryParseExact(text, "yyyy-MM-dd",
                    CultureInfo.InvariantCulture, DateTimeStyles.None, out var date):
                converted = date;
                break;
            case "datetime" when text is not null && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture,
                    DateTimeStyles.RoundtripKind, out var timestamp):
                converted = timestamp.UtcDateTime;
                break;
            case "attachment" when text is not null && Guid.TryParse(text, out var attachmentId):
                converted = attachmentId;
                break;
        }
        if (converted is null && reason is null)
            reason = $"Value is not a valid {target.Type} for field \"{target.Name}\".";
        return converted is not null || reason is null;
    }

    private static string SourceColumn(string sourceField, DataModelField source, string? language) =>
        source.Type switch
        {
            "attachment" => $"{sourceField}_id",
            "localisedText" when language is not null => $"{sourceField}_{language}",
            _ => sourceField,
        };

    private static string QualifiedIndexName(string table, string name) =>
        table.Contains('.') ? $"{QuoteIdentifier(table.Split('.')[0])}.{QuoteIdentifier(name)}" : QuoteIdentifier(name);

    private static AllowlistViolationException Violation(string message, string? field = null, string? rule = null) =>
        new(message, field, rule);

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

    public static async Task ExecutePlanAsync(
        NpgsqlConnection connection, Guid applicationId, string entity, int version,
        IReadOnlyList<PlanStep> steps, CancellationToken cancellationToken)
    {
        int start;
        await using (var readTx = await connection.BeginTransactionAsync(cancellationToken))
        {
            await DeclareApplicationAsync(connection, readTx, applicationId, cancellationToken);
            start = await new MigrationJournal(connection, readTx)
                .LastCompletedStepAsync(applicationId, entity, version, cancellationToken) + 1;
            await readTx.CommitAsync(cancellationToken);
        }

        for (var index = start; index < steps.Count; index++)
        {
            var step = steps[index];
            if (step.Copy is { } copy)
            {
                await MigrationPlanner.ExecuteCopyLoopAsync(connection, applicationId, entity, version, index, step.Sql,
                    step.TableName!, copy, cancellationToken);
            }
            else if (step.InTransaction)
            {
                await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
                try
                {
                    await using (var timeout = new NpgsqlCommand(
                        $"SET LOCAL lock_timeout = '{MigrationPlanner.LockTimeout}'", connection, transaction))
                        await timeout.ExecuteNonQueryAsync(cancellationToken);
                    await DeclareApplicationAsync(connection, transaction, applicationId, cancellationToken);
                    var journal = new MigrationJournal(connection, transaction);
                    await journal.MarkRunningAsync(applicationId, entity, version, index, cancellationToken);
                    await using (var command = new NpgsqlCommand(step.Sql, connection, transaction))
                        await command.ExecuteNonQueryAsync(cancellationToken);
                    await journal.MarkDoneAsync(applicationId, entity, version, index, cancellationToken);
                    await transaction.CommitAsync(cancellationToken);
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    await transaction.RollbackAsync(CancellationToken.None);
                    await MarkInNewTransactionAsync(connection, applicationId, entity, version, index,
                        journal => journal.MarkFailedAsync(applicationId, entity, version, index, exception.Message));
                    throw;
                }
            }
            else
            {
                await using (var timeout = new NpgsqlCommand(
                    $"SET lock_timeout = '{MigrationPlanner.LockTimeout}'", connection))
                    await timeout.ExecuteNonQueryAsync(cancellationToken);
                await using (var declare = new NpgsqlCommand(
                    "SELECT set_config('app.application_id', $1, false)", connection))
                {
                    declare.Parameters.AddWithValue(applicationId.ToString());
                    await declare.ExecuteNonQueryAsync(cancellationToken);
                }
                await MarkInNewTransactionAsync(connection, applicationId, entity, version, index,
                    journal => journal.MarkRunningAsync(applicationId, entity, version, index));
                try
                {
                    if (step.IndexName is { } indexName
                        && await IsInvalidIndexAsync(connection, table: step.TableName!, indexName, cancellationToken))
                    {
                        await using var drop = new NpgsqlCommand(
                            $"DROP INDEX CONCURRENTLY IF EXISTS {indexName}", connection);
                        await drop.ExecuteNonQueryAsync(cancellationToken);
                    }
                    await using (var command = new NpgsqlCommand(step.Sql, connection))
                        await command.ExecuteNonQueryAsync(cancellationToken);
                    await MarkInNewTransactionAsync(connection, applicationId, entity, version, index,
                        journal => journal.MarkDoneAsync(applicationId, entity, version, index));
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    await MarkInNewTransactionAsync(connection, applicationId, entity, version, index,
                        journal => journal.MarkFailedAsync(applicationId, entity, version, index, exception.Message));
                    throw;
                }
                finally
                {
                    await using var reset = new NpgsqlCommand(
                        "RESET lock_timeout; SELECT set_config('app.application_id', '', false)", connection);
                    await reset.ExecuteNonQueryAsync(CancellationToken.None);
                }
            }
        }
    }

    private static async Task<bool> IsInvalidIndexAsync(NpgsqlConnection connection, string table, string indexName,
        CancellationToken cancellationToken)
    {
        var bareName = indexName.Contains('.') ? indexName.Split('.')[1].Trim('"') : indexName.Trim('"');
        await using var command = new NpgsqlCommand(
            """
            SELECT EXISTS (
                SELECT 1 FROM pg_index i
                JOIN pg_class c ON c.oid = i.indexrelid
                WHERE i.indrelid = to_regclass($1) AND c.relname = $2 AND NOT i.indisvalid)
            """, connection);
        command.Parameters.AddWithValue(table);
        command.Parameters.AddWithValue(bareName);
        return (bool)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    internal static async Task MarkInNewTransactionAsync(NpgsqlConnection connection, Guid applicationId,
        string entity, int version, int step, Func<MigrationJournal, Task> mark)
    {
        await using var transaction = await connection.BeginTransactionAsync();
        await DeclareApplicationAsync(connection, transaction, applicationId, CancellationToken.None);
        await mark(new MigrationJournal(connection, transaction));
        await transaction.CommitAsync();
    }

    internal static async Task DeclareApplicationAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid applicationId, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            "SELECT set_config('app.application_id', $1, true)", connection, transaction);
        command.Parameters.AddWithValue(applicationId.ToString());
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
