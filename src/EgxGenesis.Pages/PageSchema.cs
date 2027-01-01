using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace EgxGenesis.Pages;

/// <summary>The Page container: a Component name and its props. <c>Children</c> is the order of
/// the top-level Components (#524): the <c>components</c> object cannot carry it, because
/// PostgreSQL's jsonb sorts object keys. Empty in Pages saved before it existed.</summary>
public sealed record PageNode(string Component, JsonObject Props, IReadOnlyList<string> Children);

/// <summary>One Component placed on the Page; <c>Children</c> names the components nested in it.</summary>
public sealed record PageComponent(string Component, int Version, JsonObject Props, IReadOnlyList<string> Children);

/// <summary>A Page as stored in the platform's own schema (#203): not Puck's format.</summary>
public sealed record PageDefinition(PageNode Root, IReadOnlyDictionary<string, PageComponent> Components,
    IReadOnlyList<string> Roles);

/// <summary>
/// The only reader and writer of Page content (#203). A Page is built from registered
/// Components with Versions and validated prop by prop; its props never carry markup, CSS or
/// scripts (ADR-0021). Publish additionally checks the Application Roles in <c>roles</c>.
/// </summary>
public static class PageSchema
{
    /// <summary>Prop names that would let a Page carry custom markup, CSS or JavaScript.</summary>
    public static readonly IReadOnlySet<string> ForbiddenPropKeys = new HashSet<string>(StringComparer.Ordinal)
    {
        "html", "innerHTML", "dangerouslySetInnerHTML", "css", "style", "className", "script", "template",
    };

    public static PageDefinition Parse(string content)
    {
        var (page, errors) = Read(content);
        if (page is not null && errors.Count == 0)
        {
            WalkForbidden(page.Root.Props, "page", errors);
            foreach (var (id, component) in page.Components)
                WalkForbidden(component.Props, $"component \"{id}\"", errors);
        }
        return errors.Count == 0
            ? page!
            : throw new InvalidPageSchemaException(errors);
    }

    public static string Serialize(PageDefinition page)
    {
        var components = new JsonObject();
        foreach (var (id, component) in page.Components)
        {
            components[id] = new JsonObject
            {
                ["component"] = component.Component,
                ["version"] = component.Version,
                ["props"] = component.Props.DeepClone(),
                ["children"] = new JsonArray(component.Children
                    .Select(child => (JsonNode?)JsonValue.Create(child)).ToArray()),
            };
        }
        return new JsonObject
        {
            ["root"] = new JsonObject
            {
                ["component"] = page.Root.Component,
                ["props"] = page.Root.Props.DeepClone(),
                ["children"] = new JsonArray(page.Root.Children
                    .Select(child => (JsonNode?)JsonValue.Create(child)).ToArray()),
            },
            ["components"] = components,
            ["roles"] = new JsonArray(page.Roles.Select(role => (JsonNode?)JsonValue.Create(role)).ToArray()),
        }.ToJsonString();
    }

    /// <summary>Structural and Component errors for a Draft's content, empty when the Page is
    /// valid. Unknown top-level keys, including Puck's, are ignored.</summary>
    public static IReadOnlyList<string> Validate(string content, ComponentRegistry? registry = null)
    {
        var (page, errors) = Read(content);
        if (page is not null && errors.Count == 0)
            ValidatePage(page, registry ?? ComponentRegistry.BuiltIn, null, errors);
        return errors;
    }

    /// <summary>Everything <see cref="Validate"/> checks, plus every role existing in the
    /// Draft's RolePermissions Definitions (#174).</summary>
    public static IReadOnlyList<string> ValidatePublish(string content,
        IReadOnlyCollection<string> knownRoles, ComponentRegistry? registry = null)
    {
        var (page, errors) = Read(content);
        if (page is not null && errors.Count == 0)
        {
            ValidatePage(page, registry ?? ComponentRegistry.BuiltIn, knownRoles, errors);
            ValidateKpiValueFields(page, errors);
        }
        return errors;
    }

    // The #203 schema subset cannot express "valueField is required unless aggregate is count".
    private static void ValidateKpiValueFields(PageDefinition page, List<string> errors)
    {
        foreach (var (id, component) in page.Components.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            if (component.Component != "kpi" || component.Version != 1)
                continue;
            if (component.Props["aggregate"] is not JsonValue aggregateValue
                || !aggregateValue.TryGetValue<string>(out var aggregate)
                || aggregate == "count")
                continue;
            if (component.Props["valueField"] is not JsonValue fieldValue
                || !fieldValue.TryGetValue<string>(out var field)
                || string.IsNullOrWhiteSpace(field))
                errors.Add($"component \"{id}\": prop \"valueField\" is required when aggregate is not \"count\".");
        }
    }

    private static (PageDefinition? Page, List<string> Errors) Read(string content)
    {
        JsonNode? document;
        try
        {
            document = JsonNode.Parse(content, documentOptions: new JsonDocumentOptions { MaxDepth = 64 });
        }
        catch (JsonException)
        {
            return (null, ["content is not valid JSON"]);
        }
        if (document is not JsonObject root)
            return (null, ["a Page schema must be a JSON object"]);

        var errors = new List<string>();
        PageNode? pageRoot = null;
        if (root["root"] is not JsonObject rootNode)
            errors.Add("root must be an object");
        else if (!NonEmptyString(rootNode["component"], out var rootComponent))
            errors.Add("root.component must be a non-empty string");
        else if (Props(rootNode, "root", errors) is { } rootProps)
            pageRoot = new PageNode(rootComponent, rootProps, ReadChildren(rootNode["children"], "root", errors));

        var components = new Dictionary<string, PageComponent>(StringComparer.Ordinal);
        if (root["components"] is { } componentValue && componentValue is not JsonObject)
            errors.Add("components must be an object");
        else if (root["components"] is JsonObject componentMap)
        {
            foreach (var (id, value) in componentMap)
            {
                if (value is not JsonObject component)
                {
                    errors.Add($"""component "{id}": must be an object""");
                    continue;
                }
                var named = NonEmptyString(component["component"], out var name);
                var positive = PositiveInt(component["version"], out var version);
                if (!named)
                    errors.Add($"""component "{id}": component must be a non-empty string""");
                if (!positive)
                    errors.Add($"""component "{id}": version must be a positive integer""");
                var props = Props(component, $"component \"{id}\"", errors) ?? new JsonObject();
                var children = ReadChildren(component["children"], $"component \"{id}\"", errors);
                if (named && positive)
                    components[id] = new PageComponent(name, version, props, children);
            }
        }

        var roles = ReadRoles(root["roles"], errors);
        return pageRoot is not null && errors.Count == 0
            ? (new PageDefinition(pageRoot, components, roles), errors)
            : (null, errors);
    }

    private static void ValidatePage(PageDefinition page, ComponentRegistry registry,
        IReadOnlyCollection<string>? knownRoles, List<string> errors)
    {
        if (page.Root.Component != "page")
            errors.Add("root: component must be \"page\"");
        CheckProps("page", page.Root.Props, null, registry, errors);

        var ids = page.Components.Keys.ToHashSet(StringComparer.Ordinal);
        foreach (var child in page.Root.Children)
            if (!ids.Contains(child))
                errors.Add($"root: child \"{child}\" does not exist");
        foreach (var (id, component) in page.Components.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            var path = $"component \"{id}\"";
            var descriptor = registry.Find(component.Component, component.Version);
            if (descriptor is null)
            {
                errors.Add($"{path}: component \"{component.Component}\" version {component.Version} is not registered");
                CheckProps(id, component.Props, null, registry, errors);
            }
            else
            {
                CheckProps(id, component.Props, descriptor.PropsSchema, registry, errors);
            }
            foreach (var child in component.Children)
                if (!ids.Contains(child))
                    errors.Add($"{path}: child \"{child}\" does not exist");
        }

        if (knownRoles is null)
            return;
        foreach (var role in page.Roles.Distinct(StringComparer.Ordinal))
            if (!knownRoles.Contains(role))
                errors.Add($"""page: role "{role}" does not exist""");
    }

    private static void CheckProps(string id, JsonObject props, JsonObject? schema,
        ComponentRegistry registry, List<string> errors)
    {
        var path = id == "page" ? "page" : $"component \"{id}\"";
        WalkForbidden(props, path, errors);
        if (schema is null)
            return;

        var properties = schema["properties"] as JsonObject ?? new JsonObject();
        foreach (var (name, value) in props)
        {
            if (!properties.ContainsKey(name))
            {
                if (!ForbiddenPropKeys.Contains(name))
                    errors.Add($"{path}: prop \"{name}\" is not allowed");
                continue;
            }
            if (properties[name] is JsonObject property)
                CheckValue(path, name, value, property, registry, errors);
        }

        if (schema["required"] is not JsonArray required)
            return;
        foreach (var item in required)
            if (item is JsonValue value && value.TryGetValue<string>(out var name) && props[name] is null)
                errors.Add($"{path}: prop \"{name}\" is required");
    }

    private static void CheckValue(string path, string name, JsonNode? value, JsonObject schema,
        ComponentRegistry registry, List<string> errors)
    {
        var type = schema["type"] is JsonValue typeValue && typeValue.TryGetValue<string>(out var text)
            ? text
            : null;
        var valid = type switch
        {
            "string" => value is JsonValue scalar && scalar.GetValueKind() == JsonValueKind.String,
            "number" => value is not null && value.GetValueKind() == JsonValueKind.Number,
            "boolean" => value is not null
                && value.GetValueKind() is JsonValueKind.True or JsonValueKind.False,
            "array" => value is JsonArray,
            "object" => value is JsonObject,
            "url" => value is JsonValue scalar && scalar.GetValueKind() == JsonValueKind.String,
            "localisedText" => IsLocalisedText(value),
            _ => true,
        };
        if (!valid)
        {
            errors.Add(type == "localisedText"
                ? $"{path}: prop \"{name}\" must be a text or an object with the texts ar and en"
                : $"{path}: prop \"{name}\" must be a {type}");
            return;
        }

        // `items` types the named keys of each object in an array; other keys are left alone.
        if (schema["items"] is JsonObject items && value is JsonArray entries)
            for (var index = 0; index < entries.Count; index++)
                foreach (var (key, itemSchema) in items)
                    if (entries[index] is JsonObject entry && entry[key] is { } entryValue && itemSchema is JsonObject typed)
                        CheckValue(path, $"{name}[{index}].{key}", entryValue, typed, registry, errors);

        if (type == "url"
            && (value is not JsonValue urlValue || !urlValue.TryGetValue<string>(out var url)
                || !registry.IsAllowedUrl(url)))
            errors.Add($"{path}: prop \"{name}\" is not an allowed URL: {value?.ToJsonString()}");

        if (schema["enum"] is JsonArray allowed
            && !allowed.Any(option => JsonNode.DeepEquals(option, value)))
            errors.Add($"{path}: prop \"{name}\" must be one of {string.Join(", ", allowed.Select(option => option?.ToJsonString()))}");

        if (schema["maxLength"] is JsonValue max && max.TryGetValue<int>(out var maxLength)
            && value is JsonValue textValue && textValue.TryGetValue<string>(out var valueText)
            && valueText.Length > maxLength)
            errors.Add($"{path}: prop \"{name}\" must be at most {maxLength} characters");

        if (schema["pattern"] is JsonValue patternValue && patternValue.TryGetValue<string>(out var pattern)
            && value is JsonValue stringValue && stringValue.TryGetValue<string>(out var candidate)
            && !Regex.IsMatch(candidate, pattern, RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(200)))
            errors.Add($"{path}: prop \"{name}\" must match {pattern}");
    }

    // Either text may be empty: the Runtime then shows the other language.
    private static bool IsLocalisedText(JsonNode? value) => value switch
    {
        JsonValue single => single.GetValueKind() == JsonValueKind.String,
        JsonObject pair => pair.Count == 2
            && pair["ar"]?.GetValueKind() == JsonValueKind.String
            && pair["en"]?.GetValueKind() == JsonValueKind.String,
        _ => false,
    };

    private static void WalkForbidden(JsonNode? node, string path, List<string> errors)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (var (key, value) in obj)
                {
                    if (ForbiddenPropKeys.Contains(key))
                        errors.Add($"{path}: prop \"{key}\" is not allowed");
                    WalkForbidden(value, path, errors);
                }
                break;
            case JsonArray array:
                foreach (var item in array)
                    WalkForbidden(item, path, errors);
                break;
        }
    }

    private static JsonObject? Props(JsonObject owner, string path, List<string> errors)
    {
        if (owner["props"] is null)
            return new JsonObject();
        if (owner["props"] is JsonObject props)
            return props;
        errors.Add($"{path}: props must be an object");
        return null;
    }

    private static IReadOnlyList<string> ReadChildren(JsonNode? node, string path, List<string> errors)
    {
        if (node is null)
            return [];
        if (node is not JsonArray array)
        {
            errors.Add($"{path}: children must be an array of component ids");
            return [];
        }
        var children = new List<string>();
        foreach (var item in array)
        {
            if (item is JsonValue value && value.TryGetValue<string>(out var child) && child.Length > 0)
                children.Add(child);
            else
                errors.Add($"{path}: children must be an array of component ids");
        }
        return children;
    }

    private static IReadOnlyList<string> ReadRoles(JsonNode? node, List<string> errors)
    {
        if (node is null)
            return [];
        if (node is not JsonArray array)
        {
            errors.Add("page: roles must be an array of role names");
            return [];
        }
        var roles = new List<string>();
        foreach (var item in array)
        {
            if (item is JsonValue value && value.TryGetValue<string>(out var role) && role.Length > 0)
                roles.Add(role);
            else
                errors.Add("page: roles must be an array of role names");
        }
        return roles;
    }

    private static bool NonEmptyString(JsonNode? node, out string value)
    {
        if (node is JsonValue scalar && scalar.TryGetValue<string>(out var text)
            && !string.IsNullOrWhiteSpace(text))
        {
            value = text;
            return true;
        }
        value = "";
        return false;
    }

    private static bool PositiveInt(JsonNode? node, out int value)
    {
        if (node is JsonValue scalar && scalar.TryGetValue<int>(out var number) && number > 0)
        {
            value = number;
            return true;
        }
        value = 0;
        return false;
    }
}

/// <summary>A Page cannot be parsed or published (#203); nothing was released.</summary>
public sealed class InvalidPageSchemaException(IReadOnlyList<string> errors)
    : Exception($"The Page cannot be published: {string.Join("; ", errors)}")
{
    public IReadOnlyList<string> Errors { get; } = errors;
}
