using System.Text.Json;
using System.Text.RegularExpressions;

namespace EgxGenesis.Modules.Records;

public sealed record ReportingViewValidationError(string Code, string Message);

public sealed class ReportingViewValidationException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

public sealed record ReportingViewDefinition(string Entity, string Role, IReadOnlyList<string> Fields)
{
    public static readonly Regex Identifier = new("^[A-Za-z][A-Za-z0-9_]{0,62}$", RegexOptions.CultureInvariant);
    private static readonly string[] ReservedFields = ["id", "data_model_version"];
    private static readonly string[] AllowedKeys = ["entity", "role", "fields"];

    public static ReportingViewValidationError? Validate(string content, out ReportingViewDefinition? definition)
    {
        definition = null;
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(content);
        }
        catch (JsonException)
        {
            return new("reporting_view_invalid_field", "The Reporting View is not valid JSON.");
        }
        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return new("reporting_view_invalid_field", "A Reporting View is an object with entity, role and fields.");
            foreach (var property in root.EnumerateObject())
                if (!AllowedKeys.Contains(property.Name, StringComparer.Ordinal))
                    return new("reporting_view_definition_has_sql",
                        $"Unknown Reporting View property \"{property.Name}\"; SQL and raw view names are not accepted.");
            if (!TryString(root, "entity", out var entity) || !Identifier.IsMatch(entity))
                return new("reporting_view_invalid_field", "entity must match ^[A-Za-z][A-Za-z0-9_]{0,62}$.");
            if (!TryString(root, "role", out var role) || !Identifier.IsMatch(role))
                return new("reporting_view_invalid_field", "role must match ^[A-Za-z][A-Za-z0-9_]{0,62}$.");
            if (!root.TryGetProperty("fields", out var fieldsElement) || fieldsElement.ValueKind != JsonValueKind.Array)
                return new("reporting_view_invalid_field", "fields must be an array of field names.");
            var fields = new List<string>();
            foreach (var item in fieldsElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String || item.GetString() is not { } field
                    || !Identifier.IsMatch(field) || ReservedFields.Contains(field, StringComparer.Ordinal))
                    return new("reporting_view_invalid_field", "Every field must be a safe, non-reserved field name.");
                if (!fields.Contains(field, StringComparer.Ordinal))
                    fields.Add(field);
            }
            definition = new ReportingViewDefinition(entity, role, fields);
            return null;
        }
    }

    private static bool TryString(JsonElement root, string name, out string value)
    {
        value = "";
        if (!root.TryGetProperty(name, out var element) || element.ValueKind != JsonValueKind.String)
            return false;
        value = element.GetString() ?? "";
        return true;
    }
}
