using System.Text.Json;
using System.Text.Json.Nodes;
using EgxGenesis.Forms;
using EgxGenesis.Modules.Access;
using EgxGenesis.Persistence;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace EgxGenesis.Modules.Records;

// Records is the only module allowed to touch Business Records (ADR-0001, ADR-0047).
// Issue #63: every write is validated server-side against the Entity's latest published
// Data Model Version (ADR-0009, ADR-0017) and every path applies the actor's field
// permissions — unreadable fields are stripped, unwritable fields are rejected.
public interface IRecords
{
    /// <summary>Publishes the next immutable Data Model Version of the Entity and returns
    /// its number. An invalid definition is rejected before anything is stored.</summary>
    Task<int> PublishDataModelAsync(Guid applicationId, Guid actorId, string entity, string definition,
        CancellationToken cancellationToken = default);

    /// <summary>Creates a Business Record validated against the Entity's latest Data Model
    /// Version; the stored record names the Version it was validated against (ADR-0009).</summary>
    /// <param name="formContent">The active Release's Form when the write came through a
    /// Form (ADR-0007): Records re-runs its Rules to drop hidden fields, recompute
    /// calculations and enforce conditional required. Null for non-Form paths.</param>
    Task<RecordWriteResult> CreateAsync(Guid applicationId, Guid actorId, IReadOnlyCollection<string> groups,
        string entity, string data, string? formContent = null, CancellationToken cancellationToken = default);

    /// <summary>The Entity's Business Records with unreadable fields stripped (ADR-0047).</summary>
    Task<RecordQueryResult> QueryAsync(Guid applicationId, Guid actorId, IReadOnlyCollection<string> groups,
        string entity, CancellationToken cancellationToken = default);

    /// <summary>The field definitions of the Entity's latest published Data Model Version,
    /// or null when the Entity has none (the Form Publish binding check, issue #69, #70).</summary>
    Task<IReadOnlyList<DataModelField>?> GetFieldDefinitionsAsync(
        Guid applicationId, string entity, CancellationToken cancellationToken = default);
}

public sealed record DataModelField(
    string Name, string Type, bool Required,
    decimal? Min, decimal? Max, int? MinLength, int? MaxLength, string? Format);

public enum RecordOutcome
{
    Ok,
    /// <summary>No published Data Model Version exists for the Entity.</summary>
    UnknownEntity,
    /// <summary>The actor holds no permission for the operation, or wrote unwritable fields.</summary>
    Denied,
    /// <summary>The payload violates the Data Model Version's constraints.</summary>
    Invalid,
}

public sealed record RecordError(string Field, string Message);

public sealed record RecordWriteResult(
    RecordOutcome Outcome,
    Guid? Id = null,
    int? DataModelVersion = null,
    IReadOnlyList<RecordError>? Errors = null,
    IReadOnlyList<string>? UnwritableFields = null);

public sealed record BusinessRecord(Guid Id, int DataModelVersion, JsonObject Data);

public sealed record RecordQueryResult(RecordOutcome Outcome, IReadOnlyList<BusinessRecord>? Records = null);

// Runs as egx_records under the target Application's scope (001_shared_tables.sql). Access
// evaluates permissions (ADR-0047); the connection string is read lazily so composing the
// host never requires database configuration.
internal sealed class RecordsModule(Func<string> connectionString, IAccess access) : IRecords
{
    private static readonly string[] FieldTypes = ["string", "number", "integer", "boolean"];
    private static readonly string[] StringFormats = ["email", "date", "url"];
    // Any other key (e.g. "pattern") would be stored but never enforced.
    private static readonly string[] FieldKeys = ["name", "type", "required", "min", "max", "minLength", "maxLength", "format"];

    private string? resolved;

    private string ConnectionString() => resolved ??= connectionString();

    public async Task<int> PublishDataModelAsync(Guid applicationId, Guid actorId, string entity,
        string definition, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(entity))
            throw new ArgumentException("An Entity needs a name.", nameof(entity));
        ParseDefinition(definition); // an invalid Data Model never reaches the store
        return await ApplicationScope.RunAsync(ConnectionString(), applicationId, null, async conn =>
        {
            // shortcut: two concurrent publishes race on the primary key and one fails
            // loudly, never corrupt — lock the Entity's latest row if that ever matters.
            await using var cmd = new NpgsqlCommand(
                """
                INSERT INTO records.data_model_versions (application_id, entity, version, definition, published_by)
                SELECT $1, $2, coalesce(max(version), 0) + 1, $3::jsonb, $4
                FROM records.data_model_versions WHERE application_id = $1 AND entity = $2
                RETURNING version
                """,
                conn);
            cmd.Parameters.AddWithValue(applicationId);
            cmd.Parameters.AddWithValue(entity);
            cmd.Parameters.AddWithValue(definition);
            cmd.Parameters.AddWithValue(actorId);
            return (int)(await cmd.ExecuteScalarAsync(cancellationToken))!;
        });
    }

    public async Task<RecordWriteResult> CreateAsync(Guid applicationId, Guid actorId,
        IReadOnlyCollection<string> groups, string entity, string data, string? formContent = null,
        CancellationToken cancellationToken = default)
    {
        JsonElement payload;
        try
        {
            using var document = JsonDocument.Parse(data);
            payload = document.RootElement.Clone();
        }
        catch (JsonException)
        {
            return Invalid(new RecordError("$", "The record is not valid JSON."));
        }
        if (payload.ValueKind != JsonValueKind.Object)
            return Invalid(new RecordError("$", "A Business Record is a JSON object."));

        // Deny by default (ADR-0047), before any validation detail could leak.
        if (!await access.CanAsync(applicationId, actorId, groups, "create", entity, cancellationToken))
            return new RecordWriteResult(RecordOutcome.Denied);

        return await ApplicationScope.RunAsync(ConnectionString(), applicationId, null, async conn =>
        {
            var model = await LatestVersionAsync(conn, applicationId, entity, cancellationToken);
            if (model is null)
                return new RecordWriteResult(RecordOutcome.UnknownEntity);

            // ADR-0007: a Form submission is re-evaluated here. Hidden fields were cleared
            // in the browser, but a crafted request may still carry them; they are not part
            // of the record. Calculations are recomputed, never trusted from the client.
            // Only the active Form bound to this Entity applies; another Entity's Form must
            // never filter this payload.
            if (formContent is not null
                && string.Equals(FormioSchema.Binding(formContent).Entity, entity, StringComparison.Ordinal))
            {
                var rules = FormRules.Apply(formContent, JsonNode.Parse(payload.GetRawText())!.AsObject());
                if (rules.Errors.Count > 0)
                    return Invalid(rules.Errors.Select(error => new RecordError(error.Field, error.Message)).ToArray());

                var formErrors = FormioValidation.ValidateSubmission(formContent, rules.Data);
                if (formErrors.Count > 0)
                    return Invalid(formErrors.Select(e => new RecordError(e.Key, e.Rule)).ToArray());

                using var filtered = JsonDocument.Parse(rules.Data.ToJsonString());
                payload = filtered.RootElement.Clone();
            }

            // Entity-level create never opens a field: every written field needs its own
            // write grant, and one unwritable field rejects the whole record.
            var unwritable = new List<string>();
            foreach (var property in payload.EnumerateObject())
                if (model.Value.Fields.Any(field => field.Name == property.Name)
                    && !await access.CanAsync(applicationId, actorId, groups, "write",
                        $"{entity}.{property.Name}", cancellationToken))
                    unwritable.Add(property.Name);
            if (unwritable.Count > 0)
                return new RecordWriteResult(RecordOutcome.Denied, UnwritableFields: unwritable);

            var errors = Validate(model.Value.Fields, payload);
            if (errors.Count > 0)
                return new RecordWriteResult(RecordOutcome.Invalid, Errors: errors);

            var id = Guid.NewGuid();
            await using var cmd = new NpgsqlCommand(
                """
                INSERT INTO records.business_records (id, application_id, entity, data_model_version, data)
                VALUES ($1, $2, $3, $4, $5::jsonb)
                """,
                conn);
            cmd.Parameters.AddWithValue(id);
            cmd.Parameters.AddWithValue(applicationId);
            cmd.Parameters.AddWithValue(entity);
            cmd.Parameters.AddWithValue(model.Value.Version);
            cmd.Parameters.AddWithValue(payload.GetRawText());
            await cmd.ExecuteNonQueryAsync(cancellationToken);
            return new RecordWriteResult(RecordOutcome.Ok, id, model.Value.Version);
        });
    }

    public async Task<RecordQueryResult> QueryAsync(Guid applicationId, Guid actorId,
        IReadOnlyCollection<string> groups, string entity, CancellationToken cancellationToken = default)
    {
        if (!await access.CanAsync(applicationId, actorId, groups, "read", entity, cancellationToken))
            return new RecordQueryResult(RecordOutcome.Denied);

        return await ApplicationScope.RunAsync(ConnectionString(), applicationId, null, async conn =>
        {
            var model = await LatestVersionAsync(conn, applicationId, entity, cancellationToken);
            if (model is null)
                return new RecordQueryResult(RecordOutcome.UnknownEntity);

            // ADR-0047: a field the actor holds no read grant for never leaves Records —
            // including fields only older Versions defined.
            // shortcut: one permission round trip per model field; batch CanAsync when a
            // wide Entity makes it measurable.
            var visible = new HashSet<string>(StringComparer.Ordinal);
            foreach (var field in model.Value.Fields)
                if (await access.CanAsync(applicationId, actorId, groups, "read",
                        $"{entity}.{field.Name}", cancellationToken))
                    visible.Add(field.Name);

            var records = new List<BusinessRecord>();
            // shortcut: unpaged; the Grid ticket adds paging and filter pushdown.
            await using var cmd = new NpgsqlCommand(
                """
                SELECT id, data_model_version, data FROM records.business_records
                WHERE application_id = $1 AND entity = $2
                """,
                conn);
            cmd.Parameters.AddWithValue(applicationId);
            cmd.Parameters.AddWithValue(entity);
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var data = JsonNode.Parse(reader.GetString(2))!.AsObject();
                var stripped = new JsonObject();
                foreach (var (key, value) in data.ToList())
                    if (visible.Contains(key))
                        stripped[key] = value?.DeepClone();
                records.Add(new BusinessRecord(reader.GetGuid(0), reader.GetInt32(1), stripped));
            }
            return new RecordQueryResult(RecordOutcome.Ok, records);
        });
    }

    private static RecordWriteResult Invalid(params RecordError[] errors) =>
        new(RecordOutcome.Invalid, Errors: errors);

    public async Task<IReadOnlyList<DataModelField>?> GetFieldDefinitionsAsync(
        Guid applicationId, string entity, CancellationToken cancellationToken = default)
        => await ApplicationScope.RunAsync(ConnectionString(), applicationId, null, async conn =>
        {
            var model = await LatestVersionAsync(conn, applicationId, entity, cancellationToken);
            IReadOnlyList<DataModelField>? definitions = model?.Fields.Select(field => new DataModelField(
                field.Name, field.Type, field.Required,
                field.Min, field.Max, field.MinLength, field.MaxLength, field.Format)).ToArray();
            return definitions;
        });

    // The latest published Data Model Version of the Entity (issue #63 assumption: "the
    // Version" is the newest; Release-pinned Data Models arrive with Definition keys).
    private static async Task<(int Version, IReadOnlyList<FieldDefinition> Fields)?> LatestVersionAsync(
        NpgsqlConnection conn, Guid applicationId, string entity, CancellationToken cancellationToken)
    {
        await using var cmd = new NpgsqlCommand(
            """
            SELECT version, definition FROM records.data_model_versions
            WHERE application_id = $1 AND entity = $2
            ORDER BY version DESC LIMIT 1
            """,
            conn);
        cmd.Parameters.AddWithValue(applicationId);
        cmd.Parameters.AddWithValue(entity);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
            return null;
        return (reader.GetInt32(0), ParseDefinition(reader.GetString(1)));
    }

    // Data Model constraints (ADR-0017): type, required, range, length and format on the field.
    private sealed record FieldDefinition(
        string Name, string Type, bool Required,
        decimal? Min, decimal? Max, int? MinLength, int? MaxLength, string? Format);

    private static IReadOnlyList<FieldDefinition> ParseDefinition(string definition)
    {
        JsonElement root;
        try
        {
            using var document = JsonDocument.Parse(definition);
            root = document.RootElement.Clone();
        }
        catch (JsonException ex)
        {
            throw new ArgumentException($"The Data Model is not valid JSON: {ex.Message}", nameof(definition));
        }
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("fields", out var fields)
            || fields.ValueKind != JsonValueKind.Array)
            throw new ArgumentException("""A Data Model is an object with a "fields" array.""", nameof(definition));

        var parsed = new List<FieldDefinition>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in fields.EnumerateArray())
        {
            if (field.ValueKind != JsonValueKind.Object
                || !field.TryGetProperty("name", out var name)
                || name.ValueKind != JsonValueKind.String
                || string.IsNullOrWhiteSpace(name.GetString())
                || !field.TryGetProperty("type", out var type)
                || type.ValueKind != JsonValueKind.String
                || type.GetString() is not { } fieldType
                || !FieldTypes.Contains(fieldType))
                throw new ArgumentException(
                    $"""Every field needs a "name" and a "type" of {string.Join(", ", FieldTypes)}.""",
                    nameof(definition));
            var fieldName = name.GetString()!;
            if (!names.Add(fieldName))
                throw new ArgumentException($"""Field "{fieldName}" is defined twice.""", nameof(definition));
            // A stored-but-unenforced constraint would lie to the Creator; reject unknown keys.
            if (field.EnumerateObject().Select(p => p.Name).FirstOrDefault(key => !FieldKeys.Contains(key)) is { } unknown)
                throw new ArgumentException(
                    $"""Field "{fieldName}": "{unknown}" constraints are not enforced yet.""", nameof(definition));
            parsed.Add(new FieldDefinition(fieldName, fieldType,
                field.TryGetProperty("required", out var required) && required.ValueKind == JsonValueKind.True,
                OptionalDecimal(field, "min", fieldName), OptionalDecimal(field, "max", fieldName),
                OptionalInt(field, "minLength", fieldName), OptionalInt(field, "maxLength", fieldName),
                OptionalFormat(field, fieldType, fieldName)));
        }
        return parsed;
    }

    // A constraint that is present must be usable; "10" or 2.5 as a length is rejected, not ignored.
    private static decimal? OptionalDecimal(JsonElement field, string property, string fieldName) =>
        !field.TryGetProperty(property, out var value) ? null
        : value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out var number) ? number
        : throw new ArgumentException($"""Field "{fieldName}": "{property}" must be a number.""", "definition");

    private static int? OptionalInt(JsonElement field, string property, string fieldName) =>
        !field.TryGetProperty(property, out var value) ? null
        : value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) && number >= 0 ? number
        : throw new ArgumentException($"""Field "{fieldName}": "{property}" must be a whole number.""", "definition");

    private static string? OptionalFormat(JsonElement field, string fieldType, string fieldName)
    {
        if (!field.TryGetProperty("format", out var value)) return null;
        if (fieldType == "string" && value.ValueKind == JsonValueKind.String
            && value.GetString() is { } format && StringFormats.Contains(format))
            return format;
        throw new ArgumentException(
            $"""Field "{fieldName}": "format" must be one of {string.Join(", ", StringFormats)} on a string field.""",
            "definition");
    }

    private static List<RecordError> Validate(IReadOnlyList<FieldDefinition> model, JsonElement payload)
    {
        var errors = new List<RecordError>();
        foreach (var property in payload.EnumerateObject())
            if (!model.Any(field => field.Name == property.Name))
                errors.Add(new RecordError(property.Name, "Unknown field."));

        foreach (var field in model)
        {
            if (!payload.TryGetProperty(field.Name, out var value) || value.ValueKind == JsonValueKind.Null)
            {
                if (field.Required)
                    errors.Add(new RecordError(field.Name, "Required."));
                continue;
            }
            switch (field.Type)
            {
                case "string":
                    if (value.ValueKind != JsonValueKind.String)
                    {
                        errors.Add(new RecordError(field.Name, "Must be a string."));
                        break;
                    }
                    var text = value.GetString()!;
                    if (field.MinLength is { } minLength && text.Length < minLength)
                        errors.Add(new RecordError(field.Name, $"Must be at least {minLength} characters."));
                    if (field.MaxLength is { } maxLength && text.Length > maxLength)
                        errors.Add(new RecordError(field.Name, $"Must be at most {maxLength} characters."));
                    if (field.Format is { } format && !FormioValidation.MatchesFormat(format, text))
                        errors.Add(new RecordError(field.Name, $"invalid_{format}"));
                    break;
                case "number":
                    // TryGetDecimal: 1e400 is valid JSON but no decimal; it must be a 400, not a 500.
                    if (value.ValueKind != JsonValueKind.Number || !value.TryGetDecimal(out var number))
                        errors.Add(new RecordError(field.Name, "Must be a number."));
                    else
                        CheckRange(errors, field, number);
                    break;
                case "integer":
                    if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt64(out var whole))
                        errors.Add(new RecordError(field.Name, "Must be an integer."));
                    else
                        CheckRange(errors, field, whole);
                    break;
                case "boolean":
                    if (value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                        errors.Add(new RecordError(field.Name, "Must be a boolean."));
                    break;
            }
        }
        return errors;
    }

    private static void CheckRange(List<RecordError> errors, FieldDefinition field, decimal value)
    {
        if (field.Min is { } min && value < min)
            errors.Add(new RecordError(field.Name, $"Must be at least {min}."));
        if (field.Max is { } max && value > max)
            errors.Add(new RecordError(field.Name, $"Must be at most {max}."));
    }
}

public static class RecordsModuleRegistration
{
    public static IServiceCollection AddRecordsModule(
        this IServiceCollection services, Func<IServiceProvider, string> connectionString)
        => services.AddSingleton<IRecords>(sp =>
            new RecordsModule(() => connectionString(sp), sp.GetRequiredService<IAccess>()));
}
