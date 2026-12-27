using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace EgxGenesis.Forms;

/// <summary>
/// The Publish allowlist of ADR-0017 layer 3: a Form.io schema may only use the supported
/// component subset, and none of the JavaScript, logic, template, widget or external-data
/// escape hatches. The browser builder hides them; this is the server-side backstop that a
/// crafted Draft cannot bypass. Keep <see cref="SupportedTypes"/> in step with
/// <c>web/src/forms/builder.ts</c> (the builder palette).
/// </summary>
public static class FormioSchema
{
    public static readonly IReadOnlySet<string> SupportedTypes = new HashSet<string>(StringComparer.Ordinal)
    {
        "textfield", "textarea", "number", "checkbox", "select", "selectboxes", "radio",
        "email", "day", "datetime", "button", "attachment", "localisedText", "datagrid",
        "columns", "fieldset", "panel",
    };

    // A detail list's cells: leaf input types only (ADR-0057, #378). Attachment, selectboxes
    // and button are excluded; layout components and nested grids are refused.
    private static readonly IReadOnlySet<string> GridChildTypes = new HashSet<string>(StringComparer.Ordinal)
    {
        "textfield", "textarea", "number", "checkbox", "select", "radio",
        "email", "day", "datetime", "localisedText",
    };

    // Keys that carry the features ADR-0017 excludes: JavaScript (custom validation,
    // calculated values, defaults), Form.io logic, markup templates, widgets, masks and
    // custom CSS. Empty/false values are ignored: Form.io writes defaults back on save.
    private static readonly string[] ForbiddenKeys =
    [
        "logic", "conditional", "customConditional", "calculateValue", "calculateServer",
        "allowCalculateOverride", "customDefaultValue", "refreshOn", "template", "widget",
        "inputMask", "displayMask", "customClass", "properties", "custom", "json",
        "multiple", "unique", "validateWhenHidden",
        // Form.io's grid escape hatches: conditional add-button JavaScript and row groups.
        "conditionalAddButton", "enableRowGroups", "rowGroups", "groupToggle",
    ];

    /// <summary>Errors for a Draft's content, empty when the Form may be published. A
    /// component plugin type is accepted only when it is both known (<paramref name="knownPluginTypes"/>)
    /// and enabled for this Application (<paramref name="enabledPluginTypes"/>); a caller that
    /// passes neither refuses every plugin type.</summary>
    public static IReadOnlyList<string> UnsupportedFeatures(string content,
        IReadOnlySet<string>? enabledPluginTypes = null,
        IReadOnlySet<string>? knownPluginTypes = null)
    {
        JsonNode? form;
        try
        {
            form = JsonNode.Parse(content, documentOptions: new JsonDocumentOptions { MaxDepth = 64 });
        }
        catch (JsonException)
        {
            return ["content is not valid JSON"];
        }

        var errors = new List<string>();
        if (form is not JsonObject root)
        {
            errors.Add("a Form schema must be a JSON object");
        }
        else if (root["components"] is not JsonArray)
        {
            errors.Add("components must be an array");
        }
        else
        {
            if (root["entity"] is { } entity
                && (entity is not JsonValue value || !value.TryGetValue<string>(out var name)
                    || string.IsNullOrWhiteSpace(name)))
                errors.Add("entity must be a non-empty string");
            DuplicateComponentKeys(root["components"], null, new HashSet<string>(StringComparer.Ordinal), errors);
            Walk(root, "form", errors, false, enabledPluginTypes, knownPluginTypes);
        }
        return errors;
    }

    private static void DuplicateComponentKeys(JsonNode? node, string? gridKey,
        HashSet<string> seen, List<string> errors)
    {
        switch (node)
        {
            case JsonObject component:
                var type = String(component, "type");
                var key = String(component, "key")?.Trim();
                if (type is not null && IsLayout(type))
                {
                    CollectLayoutChildren(component, type, child => DuplicateComponentKeys(child, gridKey, seen, errors));
                    return;
                }
                if (type is null || string.IsNullOrEmpty(key))
                    return;
                var path = gridKey is null ? key : $"{gridKey}.{key}";
                if (!seen.Add(path))
                    errors.Add($"""component key "{path}" is defined twice (duplicate key)""");
                if (type == "datagrid" && gridKey is null && component["components"] is JsonArray children)
                    foreach (var child in children)
                        DuplicateComponentKeys(child, key, seen, errors);
                break;
            case JsonArray array:
                foreach (var item in array)
                    DuplicateComponentKeys(item, gridKey, seen, errors);
                break;
        }
    }

    /// <summary>The Form's Entity binding: the root-level <c>entity</c> name and every
    /// top-level component key that carries data. A Detail List is bound by its top-level
    /// key (<c>lines</c>); its children are named <c>lines.amount</c> elsewhere, never as a
    /// top-level field. Layout components (columns, panel, fieldset) and buttons have no
    /// data key to validate against the Data Model.</summary>
    public static FormBinding Binding(string content)
    {
        JsonNode? form;
        try
        {
            form = JsonNode.Parse(content, documentOptions: new JsonDocumentOptions { MaxDepth = 64 });
        }
        catch (JsonException)
        {
            return new FormBinding(null, []);
        }
        if (form is not JsonObject root)
            return new FormBinding(null, []);

        var entity = root["entity"] is JsonValue value && value.TryGetValue<string>(out var name)
            && name.Trim().Length > 0 ? name.Trim() : null;
        var keys = new List<string>();
        CollectKeys(root["components"], keys);
        return new FormBinding(entity, keys);
    }

    /// <summary>Every Form field a Human Task step may name: top-level fields and a Detail
    /// List's children at their dotted paths (<c>lines.amount</c>). Layout containers and
    /// buttons carry no field.</summary>
    public static IReadOnlyList<FormFieldPath> FieldPaths(string content)
    {
        JsonNode? form;
        try
        {
            form = JsonNode.Parse(content, documentOptions: new JsonDocumentOptions { MaxDepth = 64 });
        }
        catch (JsonException)
        {
            return [];
        }
        if (form is not JsonObject root)
            return [];

        var fields = new List<FormFieldPath>();
        CollectFieldPaths(root["components"], fields);
        return fields;
    }

    private static void CollectFieldPaths(JsonNode? node, List<FormFieldPath> fields)
    {
        switch (node)
        {
            case JsonObject component:
                var type = String(component, "type");
                var key = String(component, "key")?.Trim();
                if (type is not null && IsLayout(type))
                {
                    CollectLayoutChildren(component, type, child => CollectFieldPaths(child, fields));
                    return;
                }
                if (type is null || string.IsNullOrEmpty(key))
                    return;
                fields.Add(FieldPath(component, key, type, null));
                if (type == "datagrid" && component["components"] is JsonArray children)
                {
                    foreach (var item in children)
                    {
                        if (item is not JsonObject child)
                            continue;
                        var childType = String(child, "type");
                        var childKey = String(child, "key")?.Trim();
                        if (childType is null || string.IsNullOrEmpty(childKey) || IsLayout(childType))
                            continue;
                        fields.Add(FieldPath(child, $"{key}.{childKey}", childType, key));
                    }
                }
                break;
            case JsonArray array:
                foreach (var item in array)
                    CollectFieldPaths(item, fields);
                break;
        }
    }

    private static FormFieldPath FieldPath(JsonObject component, string path, string type, string? parent)
    {
        var validate = component["validate"] as JsonObject;
        var label = String(component, "label");
        // A null or empty default is not prefilled; any other value is, except that an
        // empty Detail List default array (or rows with no non-empty value) has no rows.
        var prefilled = component["defaultValue"] switch
        {
            null => false,
            JsonValue stringValue when stringValue.TryGetValue<string>(out var text) => !string.IsNullOrEmpty(text),
            JsonArray array => array.Any(HasNonEmptyValue),
            _ => true,
        };
        return new FormFieldPath(path, type, string.IsNullOrWhiteSpace(label) ? null : label, parent,
            FormioSetting.Flag(validate, "required"), prefilled);
    }

    private static bool HasNonEmptyValue(JsonNode? value) => value switch
    {
        null => false,
        JsonValue scalar when scalar.TryGetValue<string>(out var text) => !string.IsNullOrEmpty(text),
        JsonArray array => array.Any(HasNonEmptyValue),
        JsonObject obj => obj.Any(pair => HasNonEmptyValue(pair.Value)),
        _ => true,
    };

    /// <summary>Every Form field bound to a Lookup: top-level key (or <c>lines.child</c> for
    /// a grid child a crafted Draft still tried to bind) → Lookup key. Only select, radio and
    /// selectboxes may carry the binding (#233).</summary>
    public static IReadOnlyDictionary<string, string> Lookups(string content)
    {
        var lookups = new Dictionary<string, string>(StringComparer.Ordinal);
        JsonNode? form;
        try
        {
            form = JsonNode.Parse(content, documentOptions: new JsonDocumentOptions { MaxDepth = 64 });
        }
        catch (JsonException)
        {
            return lookups;
        }
        if (form is JsonObject root)
            CollectLookups(root["components"], null, lookups);
        return lookups;
    }

    private static void CollectLookups(JsonNode? node, string? gridKey, Dictionary<string, string> lookups)
    {
        switch (node)
        {
            case JsonObject component:
                var type = String(component, "type");
                var key = String(component, "key")?.Trim();
                if (type is not null && key is not null && !IsLayout(type))
                {
                    if (type == "datagrid" && gridKey is null)
                    {
                        if (component["components"] is JsonArray children)
                            foreach (var child in children)
                                CollectLookups(child, key, lookups);
                        return;
                    }
                    if (gridKey is null && type is "select" or "radio" or "selectboxes"
                        && component["lookup"] is JsonValue lookupValue
                        && lookupValue.TryGetValue<string>(out var lookup)
                        && !string.IsNullOrWhiteSpace(lookup))
                        lookups[key] = lookup.Trim();
                    else if (gridKey is not null && type is "select" or "radio" or "selectboxes"
                        && component["lookup"] is JsonValue childLookupValue
                        && childLookupValue.TryGetValue<string>(out var childLookup)
                        && !string.IsNullOrWhiteSpace(childLookup))
                        lookups[$"{gridKey}.{key}"] = childLookup.Trim();
                }
                if (type is not null && IsLayout(type))
                    CollectLayoutChildren(component, type, child => CollectLookups(child, gridKey, lookups));
                break;
            case JsonArray array:
                foreach (var item in array)
                    CollectLookups(item, gridKey, lookups);
                break;
        }
    }

    /// <summary>Every input component's key and Form.io type. A Detail List's child is keyed
    /// by its dotted path (<c>lines.amount</c>) so it never collides with a header field.
    /// Rules are validated against this map and the server tags submitted data by the same
    /// types (ADR-0007).</summary>
    public static IReadOnlyDictionary<string, string> ComponentTypes(string content)
    {
        var types = new Dictionary<string, string>(StringComparer.Ordinal);
        JsonNode? form;
        try
        {
            form = JsonNode.Parse(content, documentOptions: new JsonDocumentOptions { MaxDepth = 64 });
        }
        catch (JsonException)
        {
            return types;
        }
        if (form is JsonObject root)
            CollectTypes(root["components"], null, types);
        return types;
    }

    private static void CollectKeys(JsonNode? node, List<string> keys)
    {
        switch (node)
        {
            case JsonObject component:
                var type = String(component, "type");
                var key = String(component, "key")?.Trim();
                if (type is null || string.IsNullOrEmpty(key))
                {
                    if (type is not null && IsLayout(type))
                        CollectLayoutChildren(component, type, child => CollectKeys(child, keys));
                    return;
                }
                if (IsLayout(type))
                {
                    CollectLayoutChildren(component, type, child => CollectKeys(child, keys));
                    return;
                }
                keys.Add(key);
                break;
            case JsonArray array:
                foreach (var item in array)
                    CollectKeys(item, keys);
                break;
        }
    }

    private static void CollectTypes(JsonNode? node, string? gridKey, Dictionary<string, string> types)
    {
        switch (node)
        {
            case JsonObject component:
                var type = String(component, "type");
                var key = String(component, "key")?.Trim();
                if (type is not null && IsLayout(type))
                {
                    CollectLayoutChildren(component, type, child => CollectTypes(child, gridKey, types));
                    return;
                }
                if (type is null || string.IsNullOrEmpty(key))
                    return;
                if (gridKey is not null)
                {
                    types[$"{gridKey}.{key}"] = type;
                    return;
                }
                types[key] = type;
                if (type == "datagrid" && component["components"] is JsonArray children)
                    foreach (var child in children)
                        CollectTypes(child, key, types);
                break;
            case JsonArray array:
                foreach (var item in array)
                    CollectTypes(item, gridKey, types);
                break;
        }
    }

    /// <summary>Each day component's key (a grid child at <c>lines.day</c>) and dayFirst
    /// flag (Form.io's default is month-first). Records rewrites its text to the Data
    /// Model's calendar date, per row for a Detail List.</summary>
    public static IReadOnlyDictionary<string, bool> DayFirstComponents(string content)
    {
        var flags = new Dictionary<string, bool>(StringComparer.Ordinal);
        JsonNode? form;
        try
        {
            form = JsonNode.Parse(content, documentOptions: new JsonDocumentOptions { MaxDepth = 64 });
        }
        catch (JsonException)
        {
            return flags;
        }
        if (form is JsonObject root)
            CollectDayFirst(root["components"], flags);
        return flags;
    }

    private static void CollectDayFirst(JsonNode? node, Dictionary<string, bool> flags)
    {
        switch (node)
        {
            case JsonObject component:
                var type = String(component, "type");
                var key = String(component, "key")?.Trim();
                if (type is not null && IsLayout(type))
                {
                    CollectLayoutChildren(component, type, child => CollectDayFirst(child, flags));
                    return;
                }
                if (type is null || string.IsNullOrEmpty(key))
                    return;
                if (type == "datagrid" && component["components"] is JsonArray children)
                {
                    foreach (var child in children)
                        if (child is JsonObject childObject
                            && String(childObject, "type") == "day"
                            && String(childObject, "key")?.Trim() is { Length: > 0 } childKey)
                            flags[$"{key}.{childKey}"] = FormioSetting.Flag(childObject["dayFirst"]);
                    return;
                }
                if (type == "day")
                    flags[key] = FormioSetting.Flag(component["dayFirst"]);
                break;
            case JsonArray array:
                foreach (var item in array)
                    CollectDayFirst(item, flags);
                break;
        }
    }

    /// <summary>Every button component's key. Form.io submits a button's value with the
    /// data, but a button carries no record field.</summary>
    public static IReadOnlyList<string> ButtonKeys(string content)
    {
        var keys = new List<string>();
        JsonNode? form;
        try
        {
            form = JsonNode.Parse(content, documentOptions: new JsonDocumentOptions { MaxDepth = 64 });
        }
        catch (JsonException)
        {
            return keys;
        }
        if (form is JsonObject root)
            CollectButtonKeys(root["components"], keys);
        return keys;
    }

    private static void CollectButtonKeys(JsonNode? node, List<string> keys)
    {
        switch (node)
        {
            case JsonObject component:
                var type = String(component, "type");
                var key = String(component, "key")?.Trim();
                if (type is not null && IsLayout(type))
                {
                    if (type == "button" && !string.IsNullOrEmpty(key))
                        keys.Add(key);
                    CollectLayoutChildren(component, type, child => CollectButtonKeys(child, keys));
                    return;
                }
                if (type is null || string.IsNullOrEmpty(key))
                    return;
                if (type == "datagrid" && component["components"] is JsonArray children)
                    foreach (var child in children)
                        CollectButtonKeys(child, keys);
                break;
            case JsonArray array:
                foreach (var item in array)
                    CollectButtonKeys(item, keys);
                break;
        }
    }

    private static readonly HashSet<string> LayoutTypes =
        new(StringComparer.Ordinal) { "columns", "panel", "fieldset", "button" };

    /// <summary>Whether the component type is a layout node or button that carries no data key.</summary>
    public static bool IsLayout(string type) => LayoutTypes.Contains(type);

    private static void CollectLayoutChildren(JsonObject component, string type, Action<JsonNode> visit)
    {
        if (component["components"] is JsonArray components)
            foreach (var child in components)
                if (child is not null)
                    visit(child);
        if (type == "columns" && component["columns"] is JsonArray columns)
            foreach (var column in columns)
                if (column is JsonObject columnObject && columnObject["components"] is JsonArray children)
                    foreach (var child in children)
                        if (child is not null)
                            visit(child);
    }

    /// <summary>The Form schema with the named input components removed at any depth (#400).
    /// A hidden key is either a top-level field (<c>amount</c>, removes the component) or a
    /// Detail List child (<c>lines.amount</c>, removes that column from the grid). Layout
    /// containers and buttons are kept.</summary>
    public static string WithoutFields(string content, IReadOnlySet<string> keys)
    {
        if (keys.Count == 0)
            return content;
        if (JsonNode.Parse(content) is not JsonObject root)
            return content;
        root["components"] = WithoutHidden(root["components"], keys, null);
        return root.ToJsonString();
    }

    private static JsonNode? WithoutHidden(JsonNode? node, IReadOnlySet<string> keys, string? gridKey)
    {
        switch (node)
        {
            case JsonObject component:
                var type = String(component, "type");
                var key = String(component, "key")?.Trim();
                if (type is not null && IsLayout(type))
                {
                    if (type == "columns" && component["columns"] is JsonArray columns)
                    {
                        foreach (var column in columns)
                            if (column is JsonObject columnObject)
                            {
                                var kept = WithoutHidden(columnObject["components"], keys, gridKey);
                                if (kept is null) columnObject.Remove("components");
                                else columnObject["components"] = kept;
                            }
                    }
                    if (component["components"] is JsonArray children)
                    {
                        var kept = WithoutHidden(children, keys, gridKey);
                        if (kept is null) component.Remove("components");
                        else component["components"] = kept;
                    }
                    return component;
                }
                if (type is not null && !string.IsNullOrEmpty(key))
                {
                    var path = gridKey is null ? key : $"{gridKey}.{key}";
                    if (keys.Contains(path))
                        return null;
                    if (type == "datagrid" && gridKey is null)
                    {
                        if (component["components"] is JsonArray children)
                        {
                            var kept = WithoutHidden(children, keys, key);
                            var remaining = kept as JsonArray;
                            if (remaining is null || remaining.Count == 0)
                                return null;
                            component["components"] = remaining;
                        }
                    }
                }
                return component;
            case JsonArray array:
                for (var index = array.Count - 1; index >= 0; index--)
                {
                    var kept = WithoutHidden(array[index], keys, gridKey);
                    if (kept is null)
                        array.RemoveAt(index);
                    else if (!ReferenceEquals(kept, array[index]))
                        array[index] = kept;
                }
                return array;
            default:
                return node;
        }
    }

    /// <summary>Removes hidden fields from record data: a top-level field is removed; a
    /// hidden Detail List child (<c>lines.note</c>) is removed from every row without
    /// changing its `_rowId` (#400, #378).</summary>
    public static void RemoveHiddenFields(JsonObject data, IReadOnlySet<string> hidden)
    {
        foreach (var key in hidden)
        {
            var dot = key.IndexOf('.');
            if (dot < 0)
            {
                data.Remove(key);
                continue;
            }
            var gridKey = key[..dot];
            var childKey = key[(dot + 1)..];
            if (data[gridKey] is JsonArray rows)
                foreach (var row in rows)
                    if (row is JsonObject rowObject)
                        rowObject.Remove(childKey);
        }
    }

    /// <summary>Constraints where a bound Form component is looser than its Data Model field
    /// (ADR-0017): a Form may only be stricter than the Data Model, never looser. A Data
    /// Grid's children are checked against the Detail List's sub-fields with their dotted
    /// paths (<c>lines.amount</c>).</summary>
    public static IReadOnlyList<string> LooserThanModel(
        string content, IReadOnlyDictionary<string, FormModelField> entityFields)
    {
        JsonNode? form;
        try
        {
            form = JsonNode.Parse(content, documentOptions: new JsonDocumentOptions { MaxDepth = 64 });
        }
        catch (JsonException)
        {
            return [];
        }
        if (form is not JsonObject root)
            return [];

        var entity = root["entity"] is JsonValue entityValue && entityValue.TryGetValue<string>(out var name)
            ? name : "";
        var errors = new List<string>();
        WalkModel(root["components"], entity, entityFields, errors);
        return errors;
    }

    private static void WalkModel(JsonNode? node, string entity,
        IReadOnlyDictionary<string, FormModelField> entityFields, List<string> errors)
    {
        switch (node)
        {
            case JsonObject component:
                var type = String(component, "type");
                if (type is not null && IsLayout(type))
                {
                    WalkModel(component["components"], entity, entityFields, errors);
                    if (type == "columns" && component["columns"] is JsonArray columns)
                        foreach (var column in columns)
                            if (column is JsonObject columnObject)
                                WalkModel(columnObject["components"], entity, entityFields, errors);
                }
                else if (String(component, "key")?.Trim() is { Length: > 0 } key
                    && entityFields.TryGetValue(key, out var field))
                {
                    if (type == "datagrid")
                        CheckGrid(component, key, entity, field, errors);
                    else if (field.Type == "list")
                        errors.Add($"""component "{key}": field "{key}" is a list and must be bound by a datagrid, not a "{type ?? "unknown"}" component""");
                    else
                        CheckComponent(component, type, key, entity, field, errors);
                }
                break;
            case JsonArray array:
                foreach (var item in array)
                    WalkModel(item, entity, entityFields, errors);
                break;
        }
    }

    private static void CheckGrid(JsonObject component, string key, string entity,
        FormModelField field, List<string> errors)
    {
        if (field.Type != "list")
        {
            errors.Add($"component \"{key}\": a datagrid must bind a list field, but field \"{key}\" is \"{field.Type}\"");
            return;
        }
        var settings = component["validate"] as JsonObject;
        if (field.Required && !FormioSetting.Flag(settings, "required"))
            errors.Add(LooserError(key, "required", "false", entity, field.Key, "true"));
        CheckRows(errors, key, "minLength", field.MinRows, FormioSetting.Integer(settings, "minLength"),
            entity, "minRows", below: true);
        CheckRows(errors, key, "maxLength", field.MaxRows, FormioSetting.Integer(settings, "maxLength"),
            entity, "maxRows", below: false);
        if (component["components"] is not JsonArray children)
            return;
        var subs = field.Fields ?? [];
        foreach (var item in children)
        {
            if (item is not JsonObject child)
                continue;
            var childType = String(child, "type");
            var childKey = String(child, "key")?.Trim();
            if (string.IsNullOrEmpty(childKey))
                continue;
            var path = $"{key}.{childKey}";
            if (childType is null || !GridChildTypes.Contains(childType))
            {
                errors.Add($"""component "{path}": component type "{childType ?? "unknown"}" is not supported inside a datagrid""");
                continue;
            }
            var sub = subs.FirstOrDefault(candidate => candidate.Key == childKey);
            if (sub is null)
            {
                errors.Add($"component \"{path}\": is not a sub-field of list field \"{key}\"");
                continue;
            }
            CheckComponent(child, childType, path, entity, sub, errors, path);
        }
    }

    private static void CheckRows<T>(List<string> errors, string key, string rule, T? limit, T? actual,
        string entity, string modelRule, bool below) where T : struct, IComparable<T>, IFormattable
    {
        if (limit is not { } bound) return;
        var expected = bound.ToString(null, CultureInfo.InvariantCulture);
        if (actual is not { } value)
            errors.Add($"""component "{key}": {rule} absent is looser than Entity "{entity}" field "{key}" {modelRule} {expected}""");
        else if (below ? value.CompareTo(bound) < 0 : value.CompareTo(bound) > 0)
            errors.Add($"""component "{key}": {rule} {value.ToString(null, CultureInfo.InvariantCulture)} is looser than Entity "{entity}" field "{key}" {modelRule} {expected}""");
    }

    private static void CheckComponent(JsonObject component, string? type, string key,
        string entity, FormModelField field, List<string> errors, string? modelPath = null)
    {
        var fieldPath = modelPath ?? field.Key;
        var settings = component["validate"] as JsonObject;
        var componentType = type switch
        {
            "textfield" or "textarea" or "email" or "select" or "radio" => "string",
            "attachment" => "attachment",
            "day" => "date",
            "datetime" => "datetime",
            "localisedText" => "localisedText",
            "number" => FormioSetting.Flag(settings, "integer") ? "integer" : "number",
            "stars" => "integer",
            "checkbox" => "boolean",
            _ => null,
        };

        if (componentType is null)
        {
            errors.Add($"""component "{key}": type {type} has no Data Model equivalent for field "{fieldPath}" type {field.Type}""");
            return;
        }

        var compatible = type == "stars"
            ? field.Type == "integer"
            : field.Type switch
            {
                "string" => componentType == "string",
                "number" => componentType is "number" or "integer",
                "integer" => componentType == "integer",
                "boolean" => componentType == "boolean",
                "date" => componentType == "date",
                "datetime" => componentType == "datetime",
                "decimal" => componentType is "number" or "integer",
                "localisedText" => componentType == "localisedText",
                "attachment" => componentType == "attachment",
                _ => false,
            };
        if (!compatible)
            errors.Add($"component key \"{key}\" is a \"{type}\" component but field \"{fieldPath}\" is \"{field.Type}\"");

        // requiredLanguages lives on the component schema, not in validate: Records enforces
        // which languages are filled, so the generic required/length checks do not apply.
        if (componentType == "localisedText")
            return;

        if (field.Required && !FormioSetting.Flag(settings, "required"))
            errors.Add(LooserError(key, "required", "false", entity, fieldPath, "true"));
        CheckBound(errors, key, "minLength", field.MinLength, FormioSetting.Integer(settings, "minLength"), entity, fieldPath, below: true);
        CheckBound(errors, key, "maxLength", field.MaxLength, FormioSetting.Integer(settings, "maxLength"), entity, fieldPath, below: false);
        // A stars component holds an integer 1..5, so those are the bounds compared with the
        // Data Model field's min/max.
        var min = type == "stars" ? 1m : FormioSetting.Number(settings, "min");
        var max = type == "stars" ? 5m : FormioSetting.Number(settings, "max");
        CheckBound(errors, key, "min", field.Min, min, entity, fieldPath, below: true);
        CheckBound(errors, key, "max", field.Max, max, entity, fieldPath, below: false);
    }

    private static void CheckBound<T>(List<string> errors, string key, string rule, T? limit, T? actual,
        string entity, string fieldKey, bool below) where T : struct, IComparable<T>, IFormattable
    {
        if (limit is not { } bound) return;
        var expected = bound.ToString(null, CultureInfo.InvariantCulture);
        if (actual is not { } value)
            errors.Add(LooserError(key, rule, null, entity, fieldKey, expected));
        else if (below ? value.CompareTo(bound) < 0 : value.CompareTo(bound) > 0)
            errors.Add(LooserError(key, rule, value.ToString(null, CultureInfo.InvariantCulture), entity, fieldKey, expected));
    }

    private static string LooserError(string key, string rule, string? actual,
        string entity, string fieldKey, string expected) => actual is null
        ? $"""component "{key}": {rule} absent is looser than Entity "{entity}" field "{fieldKey}" {rule} {expected}"""
        : $"""component "{key}": {rule} {actual} is looser than Entity "{entity}" field "{fieldKey}" {rule} {expected}""";

    private static void Walk(JsonNode? node, string path, List<string> errors, bool inGrid = false,
        IReadOnlySet<string>? enabledPluginTypes = null, IReadOnlySet<string>? knownPluginTypes = null)
    {
        switch (node)
        {
            case JsonObject component:
                string? type = null;
                if (component["type"] is JsonValue typeValue
                    && typeValue.TryGetValue<string>(out type))
                {
                    if (type == "datagrid" && inGrid)
                        errors.Add($"{path}.type: a nested datagrid is not supported");
                    else if (inGrid && !GridChildTypes.Contains(type))
                        errors.Add($"{path}.type: component '{type}' is not supported inside a datagrid");
                    if (ComponentTypeError(type, path, enabledPluginTypes, knownPluginTypes) is { } typeError)
                        errors.Add(typeError);
                }

                if (type == "datagrid"
                    && (component["key"] is not JsonValue gridKey
                        || !gridKey.TryGetValue<string>(out var gridKeyText)
                        || string.IsNullOrWhiteSpace(gridKeyText)))
                    errors.Add($"{path}.key: a datagrid needs a field key");

                if (type is "button"
                    && component["action"] is JsonValue actionValue
                    && actionValue.TryGetValue<string>(out var action)
                    && action is not ("submit" or "reset"))
                    errors.Add($"{path}.action: button action '{action}' is not supported");

                if (component["dataSrc"] is JsonValue sourceValue
                    && sourceValue.TryGetValue<string>(out var source)
                    && source != "values")
                    errors.Add($"{path}.dataSrc: data source '{source}' is not supported");

                if (component.TryGetPropertyValue("lookup", out var lookup))
                {
                    if (inGrid && lookup is not null)
                        errors.Add($"{path}.lookup: a lookup binding is not supported inside a datagrid");
                    if (type is not ("select" or "radio" or "selectboxes"))
                        errors.Add($"{path}.lookup: binding is only allowed on select, radio and selectboxes");
                    else if (lookup is not JsonValue lookupValue
                             || !lookupValue.TryGetValue<string>(out var lookupKey)
                             || string.IsNullOrWhiteSpace(lookupKey))
                        errors.Add($"{path}.lookup: lookup must be a non-empty string");
                }

                foreach (var (key, value) in component)
                {
                    // Rules are validated separately (EgxGenesis.Forms/FormRules.cs); their
                    // test data may legitimately contain keys like "logic" or "conditional".
                    if (path == "form" && key == "rules") continue;
                    // Every item of a components array must name its component type; Form.io
                    // treats a typeless item as a container and still renders its children.
                    if (key == "components" && value is JsonArray items)
                        for (var index = 0; index < items.Count; index++)
                            if (items[index] is not JsonObject item
                                || item["type"] is not JsonValue itemType
                                || !itemType.TryGetValue<string>(out _))
                                errors.Add($"{path}.components[{index}].type: every component needs a string type");
                    // The builder writes the plain text widget ({type: "input"}) onto every
                    // text field; only another widget (calendar, ...) is the feature.
                    if (key == "widget" && IsPlainInputWidget(value))
                        continue;
                    if (ForbiddenKeys.Contains(key) && HasContent(value))
                        errors.Add($"{path}.{key} is not supported");
                    var childInGrid = inGrid || (type == "datagrid" && key == "components");
                    Walk(value, $"{path}.{key}", errors, childInGrid, enabledPluginTypes, knownPluginTypes);
                }
                break;
            case JsonArray array:
                for (var index = 0; index < array.Count; index++)
                    Walk(array[index], $"{path}[{index}]", errors, inGrid, enabledPluginTypes, knownPluginTypes);
                break;
        }
    }

    private static string? ComponentTypeError(string type, string path,
        IReadOnlySet<string>? enabledPluginTypes, IReadOnlySet<string>? knownPluginTypes)
    {
        if (SupportedTypes.Contains(type))
            return null;
        if (knownPluginTypes?.Contains(type) == true)
            return enabledPluginTypes?.Contains(type) == true
                ? null
                : $"{path}.type: component '{type}' is not enabled for this Application";
        return $"{path}.type: component '{type}' is not supported";
    }

    private static string? String(JsonObject component, string name) =>
        component[name] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static bool IsPlainInputWidget(JsonNode? value) =>
        value is JsonObject widget
        && widget["type"] is JsonValue type && type.TryGetValue<string>(out var name) && name == "input"
        && widget.Where(pair => pair.Key != "type").All(pair => !HasContent(pair.Value));

    private static bool HasContent(JsonNode? value) => value switch
    {
        null => false,
        JsonValue scalar when scalar.TryGetValue<bool>(out var flag) => flag,
        JsonValue scalar when scalar.TryGetValue<string>(out var text) => text.Length > 0,
        // A number is a real setting too ("multiple": 1); only 0 is the inert default.
        JsonValue scalar when scalar.TryGetValue<decimal>(out var number) => number != 0,
        JsonArray array => array.Count > 0,
        // The builder writes inert defaults back (conditional: {show: null, when: null,
        // eq: ""}); only a property with a real value is a feature.
        JsonObject obj => obj.Any(pair => HasContent(pair.Value)),
        _ => false,
    };
}

/// <summary>Publish found the Form outside the supported subset or with an Entity binding that
/// does not match a published Data Model Version (ADR-0017); nothing was released.</summary>
public sealed class InvalidFormSchemaException(IReadOnlyList<string> errors)
    : Exception($"The Form cannot be published: {string.Join("; ", errors)}")
{
    public IReadOnlyList<string> Errors { get; } = errors;
}

/// <summary>A Form's Entity binding: the Entity name and the component keys carrying data.</summary>
public sealed record FormBinding(string? Entity, IReadOnlyList<string> Keys);

/// <summary>A Form field the step access editor and Publish validation may name: a top-level
/// field or a Detail List child at its dotted path (<c>lines.amount</c>).</summary>
public sealed record FormFieldPath(
    string Path, string Type, string? Label, string? Parent, bool Required, bool Prefilled);

/// <summary>The Data Model field constraints a bound Form component is checked against.</summary>
public sealed record FormModelField(
    string Key, string Type, bool Required,
    decimal? Min, decimal? Max, int? MinLength, int? MaxLength, string? Format,
    int? MinRows = null, int? MaxRows = null, IReadOnlyList<FormModelField>? Fields = null);
