using System.Text.Json;

namespace EgxGenesis.Modules.Records;

/// <summary>One reason a Data Model definition is rejected, keyed by the JSON path the
/// Creator must fix (RFC 9457 problem details, issue #175).</summary>
public sealed record DataModelValidationError(string Path, string Message);

/// <summary>
/// The structural rules of a Data Model definition (ADR-0009, ADR-0017): Records rejects an
/// invalid definition before storing it, and the Studio marks the field each path names.
/// </summary>
public static class DataModelDefinition
{
    private static readonly string[] FieldTypes =
        ["string", "number", "integer", "boolean", "date", "datetime", "decimal", "localisedText", "attachment", "list"];
    private static readonly string[] SubFieldTypes =
        ["string", "number", "integer", "boolean", "date", "datetime", "decimal", "localisedText"];
    private static readonly string[] StorageModes = ["record_store", "managed"];
    private static readonly string[] StringFormats = ["email", "date", "url"];
    private static readonly string[] RequiredLanguageValues = ["both", "ar", "en", "either"];
    // Any other key (e.g. "pattern") would be stored but never enforced.
    private static readonly string[] FieldKeys =
    [
        "name", "type", "required", "default", "min", "max", "minLength", "maxLength", "format",
        "precision", "scale", "requiredLanguages", "minRows", "maxRows", "fields",
        "retired", "copyFrom",
    ];
    private static readonly string[] ListOnlyKeys = ["minRows", "maxRows", "fields"];

    /// <summary>The fields of a definition, or ArgumentException with the first
    /// <see cref="Validate"/> error. Records and Publish read models through this.</summary>
    public static IReadOnlyList<DataModelField> Parse(string definition)
    {
        if (Validate(definition).FirstOrDefault() is { } error)
            throw new ArgumentException(error.Message, nameof(definition));

        using var document = JsonDocument.Parse(definition);
        return ParseFields(document.RootElement.GetProperty("fields"));
    }

    private static IReadOnlyList<DataModelField> ParseFields(JsonElement fields) =>
        [.. fields.EnumerateArray().Select(field => new DataModelField(field.GetProperty("name").GetString()!,
            field.GetProperty("type").GetString()!,
            field.TryGetProperty("required", out var required) && required.ValueKind == JsonValueKind.True,
            field.TryGetProperty("min", out var min) ? min.GetDecimal() : null,
            field.TryGetProperty("max", out var max) ? max.GetDecimal() : null,
            field.TryGetProperty("minLength", out var minLength) ? minLength.GetInt32() : null,
            field.TryGetProperty("maxLength", out var maxLength) ? maxLength.GetInt32() : null,
            field.TryGetProperty("format", out var format) ? format.GetString() : null,
            field.TryGetProperty("precision", out var precision) ? precision.GetInt32() : null,
            field.TryGetProperty("scale", out var scale) ? scale.GetInt32() : null,
            field.TryGetProperty("requiredLanguages", out var languages) ? languages.GetString() : null,
            field.TryGetProperty("minRows", out var minRows) ? minRows.GetInt32() : null,
            field.TryGetProperty("maxRows", out var maxRows) ? maxRows.GetInt32() : null,
            field.TryGetProperty("fields", out var subFields) ? ParseFields(subFields) : null,
            field.TryGetProperty("retired", out var retired) && retired.ValueKind == JsonValueKind.True,
            field.TryGetProperty("copyFrom", out var copyFrom) && copyFrom.ValueKind == JsonValueKind.String
                ? copyFrom.GetString() : null))];

    /// <summary>The root "storage" mode; omitted means record_store (ADR-0009, #98).</summary>
    public static string StorageMode(string definition)
    {
        using var document = JsonDocument.Parse(definition);
        var root = document.RootElement;
        if (root.ValueKind == JsonValueKind.Object
            && root.TryGetProperty("storage", out var storage))
        {
            if (storage.ValueKind != JsonValueKind.String
                || storage.GetString() is not { } mode || !StorageModes.Contains(mode))
                throw new ArgumentException("""'storage' must be "record_store" or "managed".""");
            return mode;
        }
        return "record_store";
    }

    public static IReadOnlyList<DataModelValidationError> Validate(string definition)
    {
        JsonElement root;
        try
        {
            using var document = JsonDocument.Parse(definition);
            root = document.RootElement.Clone();
        }
        catch (JsonException ex)
        {
            return [new DataModelValidationError("content", $"The Data Model is not valid JSON: {ex.Message}")];
        }
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("fields", out var fields)
            || fields.ValueKind != JsonValueKind.Array)
            return
            [
                new DataModelValidationError("content",
                    """A Data Model is an object with a "fields" array."""),
            ];

        var errors = new List<DataModelValidationError>();
        if (root.TryGetProperty("storage", out var storage)
            && (storage.ValueKind != JsonValueKind.String
                || storage.GetString() is not { } storageMode || !StorageModes.Contains(storageMode)))
            errors.Add(new DataModelValidationError("storage",
                $"""'storage' must be one of {string.Join(", ", StorageModes)}."""));
        ValidateFields(fields, "fields", isSubField: false, errors);
        return errors;
    }

    private static void ValidateFields(JsonElement fields, string pathPrefix, bool isSubField,
        List<DataModelValidationError> errors)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        for (var index = 0; index < fields.GetArrayLength(); index++)
        {
            var field = fields[index];
            var path = $"{pathPrefix}[{index}]";
            if (field.ValueKind != JsonValueKind.Object
                || !field.TryGetProperty("name", out var name)
                || name.ValueKind != JsonValueKind.String
                || string.IsNullOrWhiteSpace(name.GetString()))
            {
                errors.Add(new DataModelValidationError($"{path}.name", """Every field needs a "name"."""));
                continue;
            }
            var fieldName = name.GetString()!;
            if (isSubField && fieldName == "_rowId")
                errors.Add(new DataModelValidationError($"{path}.name",
                    $"""Field "{fieldName}": "_rowId" is reserved for the server."""));
            if (!names.Add(fieldName))
                errors.Add(new DataModelValidationError($"{path}.name", $"""Field "{fieldName}" is defined twice."""));
            var allowedTypes = isSubField ? SubFieldTypes : FieldTypes;
            if (!field.TryGetProperty("type", out var type)
                || type.ValueKind != JsonValueKind.String
                || type.GetString() is not { } fieldType
                || !allowedTypes.Contains(fieldType))
            {
                errors.Add(new DataModelValidationError($"{path}.type",
                    $"""Every {(isSubField ? "sub-field" : "field")} needs a "type" of {string.Join(", ", allowedTypes)}."""));
                continue;
            }
            if (field.EnumerateObject().Select(property => property.Name)
                    .FirstOrDefault(key => !FieldKeys.Contains(key)) is { } unknown)
                errors.Add(new DataModelValidationError($"{path}.{unknown}",
                    $"""Field "{fieldName}": "{unknown}" constraints are not enforced yet."""));
            if (field.TryGetProperty("retired", out var retired)
                && retired.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                errors.Add(new DataModelValidationError($"{path}.retired",
                    $"""Field "{fieldName}": "retired" must be a boolean."""));
            if (field.TryGetProperty("copyFrom", out var copyFrom)
                && (copyFrom.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(copyFrom.GetString())))
                errors.Add(new DataModelValidationError($"{path}.copyFrom",
                    $"""Field "{fieldName}": "copyFrom" must name the retired source field."""));
            // A constraint the field's type does not enforce is rejected, never stored and ignored.
            var rejected = new HashSet<string>(StringComparer.Ordinal);
            void NotEnforced(string key)
            {
                rejected.Add(key);
                errors.Add(new DataModelValidationError($"{path}.{key}",
                    $"""Field "{fieldName}": "{key}" is not enforced for a {fieldType} field."""));
            }
            if (fieldType == "list")
            {
                foreach (var key in new[] { "min", "max", "minLength", "maxLength", "precision", "scale", "format", "requiredLanguages" })
                    if (field.TryGetProperty(key, out _))
                        NotEnforced(key);
                var minRows = 0;
                if (field.TryGetProperty("minRows", out var minRowsJson)
                    && (minRowsJson.ValueKind != JsonValueKind.Number
                        || !minRowsJson.TryGetInt32(out minRows) || minRows < 0))
                {
                    minRows = 0;
                    errors.Add(new DataModelValidationError($"{path}.minRows",
                        $"""Field "{fieldName}": "minRows" must be a whole number of 0 or more."""));
                }
                if (!field.TryGetProperty("maxRows", out var maxRowsJson)
                    || maxRowsJson.ValueKind != JsonValueKind.Number
                    || !maxRowsJson.TryGetInt32(out var maxRows) || maxRows is < 1 or > 500)
                    errors.Add(new DataModelValidationError($"{path}.maxRows",
                        $"""Field "{fieldName}": "maxRows" is required and must be a whole number from 1 to 500."""));
                else if (minRows > maxRows)
                    errors.Add(new DataModelValidationError($"{path}.minRows",
                        $"""Field "{fieldName}": "minRows" must not exceed "maxRows"."""));
                if (!field.TryGetProperty("fields", out var subFields)
                    || subFields.ValueKind != JsonValueKind.Array || subFields.GetArrayLength() == 0)
                    errors.Add(new DataModelValidationError($"{path}.fields",
                        $"""Field "{fieldName}": a list field needs a non-empty "fields" array."""));
                else
                    ValidateFields(subFields, $"{path}.fields", isSubField: true, errors);
                continue;
            }
            foreach (var key in ListOnlyKeys)
                if (field.TryGetProperty(key, out _))
                    NotEnforced(key);
            if (fieldType is "date" or "datetime")
            {
                foreach (var key in new[] { "min", "max", "minLength", "maxLength", "precision", "scale" })
                    if (field.TryGetProperty(key, out _))
                        NotEnforced(key);
            }
            else if (fieldType == "attachment")
            {
                // An Attachment id carries no length or numeric bound of its own.
                foreach (var key in new[] { "min", "max", "minLength", "maxLength", "precision", "scale" })
                    if (field.TryGetProperty(key, out _))
                        NotEnforced(key);
            }
            else if (fieldType == "localisedText")
            {
                // Lengths apply to each language; a bound on the pair as a whole is not enforced.
                if (field.TryGetProperty("min", out _)) NotEnforced("min");
                if (field.TryGetProperty("max", out _)) NotEnforced("max");
                if (field.TryGetProperty("precision", out _)) NotEnforced("precision");
                if (field.TryGetProperty("scale", out _)) NotEnforced("scale");
                if (!field.TryGetProperty("requiredLanguages", out var languages))
                    errors.Add(new DataModelValidationError($"{path}.requiredLanguages",
                        $"""Field "{fieldName}": a localisedText field needs "requiredLanguages"."""));
                else if (languages.ValueKind != JsonValueKind.String
                    || languages.GetString() is not { } language || !RequiredLanguageValues.Contains(language))
                    errors.Add(new DataModelValidationError($"{path}.requiredLanguages",
                        $"""Field "{fieldName}": "requiredLanguages" must be one of {string.Join(", ", RequiredLanguageValues)}."""));
            }
            else if (fieldType != "decimal")
            {
                if (field.TryGetProperty("precision", out _)) NotEnforced("precision");
                if (field.TryGetProperty("scale", out _)) NotEnforced("scale");
            }
            else
            {
                // Exact decimal: precision is the total digit count, scale the fraction digits.
                if (!field.TryGetProperty("precision", out var precision))
                    errors.Add(new DataModelValidationError($"{path}.precision",
                        $"""Field "{fieldName}": a decimal field needs "precision"."""));
                else if (precision.ValueKind != JsonValueKind.Number
                    || !precision.TryGetInt32(out var digits) || digits is < 1 or > 28)
                    errors.Add(new DataModelValidationError($"{path}.precision",
                        $"""Field "{fieldName}": "precision" must be a whole number from 1 to 28."""));
                else if (field.TryGetProperty("scale", out var scale)
                    && (scale.ValueKind != JsonValueKind.Number
                        || !scale.TryGetInt32(out var places) || places < 0 || places > digits))
                    errors.Add(new DataModelValidationError($"{path}.scale",
                        $"""Field "{fieldName}": "scale" must be a whole number from 0 to {digits}."""));
            }
            if (fieldType != "localisedText" && field.TryGetProperty("requiredLanguages", out _))
                NotEnforced("requiredLanguages");
            // A constraint that is present must be usable; "10" or 2.5 as a length is rejected, not ignored.
            if (!rejected.Contains("min") && field.TryGetProperty("min", out var min)
                && (min.ValueKind != JsonValueKind.Number || !min.TryGetDecimal(out _)))
                errors.Add(new DataModelValidationError($"{path}.min",
                    $"""Field "{fieldName}": "min" must be a number."""));
            if (!rejected.Contains("max") && field.TryGetProperty("max", out var max)
                && (max.ValueKind != JsonValueKind.Number || !max.TryGetDecimal(out _)))
                errors.Add(new DataModelValidationError($"{path}.max",
                    $"""Field "{fieldName}": "max" must be a number."""));
            if (!rejected.Contains("minLength") && field.TryGetProperty("minLength", out var minLength)
                && (minLength.ValueKind != JsonValueKind.Number
                    || !minLength.TryGetInt32(out var minimum) || minimum < 0))
                errors.Add(new DataModelValidationError($"{path}.minLength",
                    $"""Field "{fieldName}": "minLength" must be a whole number."""));
            if (!rejected.Contains("maxLength") && field.TryGetProperty("maxLength", out var maxLength)
                && (maxLength.ValueKind != JsonValueKind.Number
                    || !maxLength.TryGetInt32(out var maximum) || maximum < 0))
                errors.Add(new DataModelValidationError($"{path}.maxLength",
                    $"""Field "{fieldName}": "maxLength" must be a whole number."""));
            if (field.TryGetProperty("format", out var format)
                && (fieldType != "string" || format.ValueKind != JsonValueKind.String
                    || format.GetString() is not { } formatName || !StringFormats.Contains(formatName)))
                errors.Add(new DataModelValidationError($"{path}.format",
                    $"""Field "{fieldName}": "format" must be one of {string.Join(", ", StringFormats)} on a string field."""));
        }
    }
}
