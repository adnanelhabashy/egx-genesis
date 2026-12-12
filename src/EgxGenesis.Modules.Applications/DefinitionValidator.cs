using System.Text.Json;
using EgxGenesis.Forms;
using EgxGenesis.Modules.Records;

namespace EgxGenesis.Modules.Applications;

public sealed class InvalidDefinitionException(IReadOnlyList<string> errors)
    : Exception($"The Definition cannot be published: {string.Join("; ", errors)}")
{
    public IReadOnlyList<string> Errors { get; } = errors;
}

// Publish validation (ADR-0006, #210): every changed Draft is checked before the Elsa call
// and before any row is written, so one invalid Definition activates nothing.
public static class DefinitionValidator
{
    public static async Task<IReadOnlyList<string>> ValidateAsync(Guid applicationId,
        IReadOnlyList<DraftDefinition> drafts, IRecords records,
        CancellationToken cancellationToken = default)
    {
        var errors = new List<string>();
        foreach (var draft in drafts.OrderBy(draft => draft.Kind).ThenBy(draft => draft.Key, StringComparer.Ordinal))
        {
            switch (draft.Kind)
            {
                case DefinitionKind.Form:
                    foreach (var error in await ValidateFormAsync(applicationId, draft.Content, records, cancellationToken))
                        errors.Add($"Form/{draft.Key}: {error}");
                    break;
                case DefinitionKind.DataModel:
                    try
                    {
                        DataModelDefinition.Parse(draft.Content);
                    }
                    catch (ArgumentException exception)
                    {
                        errors.Add($"DataModel/{draft.Key}: {exception.Message}");
                    }
                    break;
                case DefinitionKind.RolePermissions:
                    foreach (var error in ValidateRolePermissions(draft.Content))
                        errors.Add($"RolePermissions/{draft.Key}: {error}");
                    break;
                case DefinitionKind.Workflow:
                    if (HasScheduledStart(draft.Content))
                        errors.Add($"Workflow/{draft.Key}: scheduled starts come from an EntryPoint cron (#178)");
                    break;
            }
        }
        return errors;
    }

    public static void ThrowIfInvalid(IReadOnlyList<string> errors)
    {
        if (errors.Count == 0)
            return;
        if (errors.Any(error => error.StartsWith("Form/", StringComparison.Ordinal)))
            throw new InvalidFormSchemaException(errors);
        throw new InvalidDefinitionException(errors);
    }

    private static async Task<IReadOnlyList<string>> ValidateFormAsync(Guid applicationId,
        string content, IRecords records, CancellationToken cancellationToken)
    {
        var errors = FormioSchema.UnsupportedFeatures(content);
        if (errors.Count > 0)
            return errors;

        var binding = FormioSchema.Binding(content);
        if (binding.Entity is not null)
        {
            var fields = await records.GetFieldDefinitionsAsync(applicationId, binding.Entity, cancellationToken);
            if (fields is null)
                return [$"""entity: no published Data Model Version for "{binding.Entity}" """];
            var known = fields.ToDictionary(
                field => field.Name,
                field => new FormModelField(field.Name, field.Type, field.Required,
                    field.Min, field.Max, field.MinLength, field.MaxLength, field.Format),
                StringComparer.Ordinal);
            var unknown = binding.Keys.Where(key => !known.ContainsKey(key)).Distinct().ToArray();
            if (unknown.Length > 0)
                return unknown.Select(key =>
                    $"""component key "{key}" is not a field of Entity "{binding.Entity}" """).ToArray();
            var looser = FormioSchema.LooserThanModel(content, known);
            if (looser.Count > 0)
                return looser;
        }

        return FormRules.Validate(content).Select(error => $"rules: {error}").ToArray();
    }

    private static IEnumerable<string> ValidateRolePermissions(string content)
    {
        JsonElement root;
        try
        {
            using var document = JsonDocument.Parse(content);
            root = document.RootElement.Clone();
        }
        catch (JsonException)
        {
            return ["content is not valid JSON"];
        }
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("permissions", out var permissions)
            || permissions.ValueKind != JsonValueKind.Array)
            return ["""RolePermissions is an object with a "permissions" array."""];

        var errors = new List<string>();
        foreach (var permission in permissions.EnumerateArray())
        {
            if (permission.ValueKind != JsonValueKind.Object
                || !NonEmptyString(permission, "action")
                || !NonEmptyString(permission, "entity")
                || permission.TryGetProperty("field", out var field) && field.ValueKind != JsonValueKind.String)
            {
                errors.Add("""Every permission needs a non-empty "action" and "entity" and an optional string "field".""");
                break;
            }
        }
        return errors;
    }

    private static bool NonEmptyString(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value)
        && value.ValueKind == JsonValueKind.String
        && !string.IsNullOrWhiteSpace(value.GetString());

    public static bool HasScheduledStart(string content)
    {
        try
        {
            using var document = JsonDocument.Parse(content);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                return false;
            var root = document.RootElement.TryGetProperty("root", out var wrapped)
                && wrapped.ValueKind == JsonValueKind.Object ? wrapped : document.RootElement;
            return (root.TryGetProperty("type", out var type)
                    && type.ValueKind == JsonValueKind.String && IsScheduledType(type.GetString()))
                || (root.TryGetProperty("missingTypeName", out var missing)
                    && missing.ValueKind == JsonValueKind.String && IsScheduledType(missing.GetString()));
        }
        catch (JsonException)
        {
            return false;
        }
    }

    internal static bool IsScheduledType(string? type) =>
        type is "Timer" or "Cron" or "Elsa.Timer" or "Elsa.Cron";
}
