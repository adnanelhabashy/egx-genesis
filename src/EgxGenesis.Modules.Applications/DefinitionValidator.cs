using System.Text.Json;
using EgxGenesis.Forms;
using EgxGenesis.Modules.Records;

namespace EgxGenesis.Modules.Applications;

public sealed class InvalidDefinitionException(IReadOnlyList<string> errors)
    : Exception($"The Definition cannot be published: {string.Join("; ", errors)}")
{
    public IReadOnlyList<string> Errors { get; } = errors;
}

/// <summary>A RolePermissions Definition names an Entity or field its Release does not
/// contain (issue #174); <see cref="Detail"/> is <c>entity:Key</c> or <c>field:Entity.Field</c>.</summary>
public sealed class InvalidPermissionException(string detail)
    : Exception($"The RolePermissions Definition names an unknown permission target: {detail}")
{
    public string Detail { get; } = detail;
}

// Publish validation (ADR-0006, #210): every changed Draft is checked before the Elsa call
// and before any row is written, so one invalid Definition activates nothing.
public static class DefinitionValidator
{
    public static async Task<IReadOnlyList<string>> ValidateAsync(Guid applicationId,
        IReadOnlyList<DraftDefinition> drafts, IRecords records, IApplications applications,
        CancellationToken cancellationToken = default)
    {
        var errors = new List<string>();
        var changes = new List<DataModelChangeError>();
        // A Release's RolePermissions may name only Entities and fields that Release carries;
        // changed DataModel Drafts count, unchanged ones keep their published Version (#174).
        var models = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var draft in drafts.Where(draft => draft.Kind == DefinitionKind.DataModel))
        {
            try
            {
                models[draft.Key] = DataModelDefinition.Parse(draft.Content)
                    .Select(field => field.Name).ToHashSet(StringComparer.Ordinal);
            }
            catch (ArgumentException)
            {
                // Reported by the DataModel case below.
            }
        }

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
                        if (await records.GetLatestDefinitionAsync(applicationId, draft.Key, cancellationToken) is { } previous)
                            changes.AddRange(DataModelChanges.Validate(previous, draft.Content));
                    }
                    catch (ArgumentException exception)
                    {
                        errors.Add($"DataModel/{draft.Key}: {exception.Message}");
                    }
                    break;
                case DefinitionKind.RolePermissions:
                {
                    var structural = ValidateRolePermissions(draft.Content).ToArray();
                    if (structural.Length == 0)
                        await ValidateRoleReferencesAsync(draft.Content, models, applicationId, records,
                            cancellationToken);
                    foreach (var error in structural)
                        errors.Add($"RolePermissions/{draft.Key}: {error}");
                    break;
                }
                case DefinitionKind.Workflow:
                    if (HasScheduledStart(draft.Content))
                        errors.Add($"Workflow/{draft.Key}: scheduled starts come from an EntryPoint cron (#178)");
                    foreach (var error in await ValidateEvaluateRuleAsync(
                                 applicationId, draft.Content, drafts, applications, cancellationToken))
                        errors.Add($"Workflow/{draft.Key}: {error}");
                    break;
            }
        }
        // One pass, before Elsa and before any row: a non-additive model activates nothing.
        if (changes.Count > 0)
            throw new InvalidDataModelChangeException(changes);
        return errors;
    }

    public static void ThrowIfInvalid(IReadOnlyList<string> errors)
    {
        if (errors.Count == 0)
            return;
        if (errors.Any(error => error.StartsWith("Form/", StringComparison.Ordinal)
                                || error.StartsWith("Workflow/", StringComparison.Ordinal)))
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

    // #72: an Evaluate Rule step reads a Rule from the Release being published, so Publish
    // rejects a missing Rule, a data key the Rule does not read, or a blank result variable.
    private static async Task<IReadOnlyList<string>> ValidateEvaluateRuleAsync(Guid applicationId,
        string content, IReadOnlyList<DraftDefinition> drafts, IApplications applications,
        CancellationToken cancellationToken)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(content);
        }
        catch (JsonException)
        {
            return [];
        }
        using (document)
        {
            var activities = new List<JsonElement>();
            FindEvaluateRuleActivities(document.RootElement, activities);
            if (activities.Count == 0)
                return [];

            // The Rule may be a changed Draft of this Publish or a Version the Release carries.
            var rules = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var rule in await applications.GetActiveDefinitionsAsync(
                         applicationId, DefinitionKind.Rule, cancellationToken))
                rules[rule.Key] = rule.Content;
            foreach (var rule in drafts.Where(draft => draft.Kind == DefinitionKind.Rule))
                rules[rule.Key] = rule.Content;

            var errors = new List<string>();
            foreach (var activity in activities)
            {
                var ruleKey = InputValue(activity, "ruleKey");
                var resultVariable = InputValue(activity, "resultVariable");
                if (string.IsNullOrWhiteSpace(resultVariable))
                    errors.Add("ResultVariable is required.");
                if (string.IsNullOrWhiteSpace(ruleKey))
                {
                    errors.Add("RuleKey is required.");
                    continue;
                }
                if (!rules.TryGetValue(ruleKey, out var ruleContent))
                {
                    errors.Add($"""RuleKey "{ruleKey}" is not a Rule Definition in this Release.""");
                    continue;
                }
                var dataJson = InputValue(activity, "dataJson");
                if (string.IsNullOrWhiteSpace(dataJson))
                    continue;
                JsonDocument data;
                try
                {
                    data = JsonDocument.Parse(dataJson);
                }
                catch (JsonException)
                {
                    continue;
                }
                using (data)
                {
                    if (data.RootElement.ValueKind != JsonValueKind.Object)
                        continue;
                    var fields = RuleFields(ruleContent);
                    foreach (var key in data.RootElement.EnumerateObject().Select(property => property.Name))
                        if (!fields.Contains(key))
                            errors.Add($"""Data key "{key}" is not a field Rule "{ruleKey}" reads.""");
                }
            }
            return errors;
        }
    }

    private static void FindEvaluateRuleActivities(JsonElement node, List<JsonElement> activities)
    {
        switch (node.ValueKind)
        {
            case JsonValueKind.Object:
                if (node.TryGetProperty("type", out var type)
                    && type.ValueKind == JsonValueKind.String
                    && type.GetString() is { } typeName
                    && (typeName == "EvaluateRuleActivity"
                        || typeName.EndsWith(".EvaluateRuleActivity", StringComparison.Ordinal)))
                {
                    activities.Add(node);
                    return;
                }
                foreach (var property in node.EnumerateObject())
                    FindEvaluateRuleActivities(property.Value, activities);
                break;
            case JsonValueKind.Array:
                foreach (var item in node.EnumerateArray())
                    FindEvaluateRuleActivities(item, activities);
                break;
        }
    }

    // The Studio stores an Input as {expression:{value:...}}; a hand-written Draft may use
    // the literal itself. A non-literal expression is checked at run time, not here.
    private static string? InputValue(JsonElement activity, string name)
    {
        if (!activity.TryGetProperty(name, out var value))
            return null;
        if (value.ValueKind == JsonValueKind.String)
            return value.GetString();
        return value.ValueKind == JsonValueKind.Object
               && value.TryGetProperty("expression", out var expression)
               && expression.ValueKind == JsonValueKind.Object
               && expression.TryGetProperty("value", out var literal)
               && literal.ValueKind == JsonValueKind.String
            ? literal.GetString()
            : null;
    }

    private static HashSet<string> RuleFields(string ruleJson)
    {
        var fields = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            using var document = JsonDocument.Parse(ruleJson);
            CollectFields(document.RootElement, fields);
        }
        catch (JsonException)
        {
            // An unparseable Rule is the Rules module's error to report, not this check's.
        }
        return fields;
    }

    private static void CollectFields(JsonElement node, HashSet<string> fields)
    {
        switch (node.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var property in node.EnumerateObject())
                {
                    if (property.Name == "field" && property.Value.ValueKind == JsonValueKind.String
                        && property.Value.GetString() is { Length: > 0 } field)
                        fields.Add(field.Split('.')[0]);
                    else
                        CollectFields(property.Value, fields);
                }
                break;
            case JsonValueKind.Array:
                foreach (var item in node.EnumerateArray())
                    CollectFields(item, fields);
                break;
        }
    }

    // Reserved runtime Resources do not come from a Data Model (issue #174).
    private static bool IsReservedResource(string entity) =>
        entity is "Form" or "HumanTask" || entity.StartsWith("Workflow.", StringComparison.Ordinal);

    private static async Task ValidateRoleReferencesAsync(string content,
        Dictionary<string, HashSet<string>> models, Guid applicationId, IRecords records,
        CancellationToken cancellationToken)
    {
        using var document = JsonDocument.Parse(content);
        if (!document.RootElement.TryGetProperty("permissions", out var permissions)
            || permissions.ValueKind != JsonValueKind.Array)
            return;

        foreach (var permission in permissions.EnumerateArray())
        {
            if (permission.ValueKind != JsonValueKind.Object
                || !permission.TryGetProperty("entity", out var entity)
                || entity.ValueKind != JsonValueKind.String
                || entity.GetString() is not { } entityName
                || IsReservedResource(entityName))
                continue;

            if (!models.TryGetValue(entityName, out var fields))
            {
                var published = await records.GetFieldDefinitionsAsync(applicationId, entityName,
                    cancellationToken);
                if (published is null)
                    throw new InvalidPermissionException($"entity:{entityName}");
                fields = published.Select(field => field.Name).ToHashSet(StringComparer.Ordinal);
                models[entityName] = fields;
            }

            if (permission.TryGetProperty("field", out var field)
                && field.ValueKind == JsonValueKind.String
                && field.GetString() is { Length: > 0 } fieldName
                && !fields.Contains(fieldName))
                throw new InvalidPermissionException($"field:{entityName}.{fieldName}");
        }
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
