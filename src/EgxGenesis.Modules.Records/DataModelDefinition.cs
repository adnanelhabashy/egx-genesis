using System.Text.Json;

namespace EgxGenesis.Modules.Records;

// Data Model constraints (ADR-0017): type, required, range, length and format on the field.
public static class DataModelDefinition
{
    private static readonly string[] FieldTypes = ["string", "number", "integer", "boolean"];
    private static readonly string[] StringFormats = ["email", "date", "url"];
    // Any other key (e.g. "pattern") would be stored but never enforced.
    private static readonly string[] FieldKeys = ["name", "type", "required", "min", "max", "minLength", "maxLength", "format"];

    public static IReadOnlyList<DataModelField> Parse(string definition)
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

        var parsed = new List<DataModelField>();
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
            parsed.Add(new DataModelField(fieldName, fieldType,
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
}
