using System.Text.Json;
using System.Text.Json.Nodes;

namespace EgxGenesis.Forms;

/// <summary>One Lookup input (#159): a Form field or a constant, typed like its target
/// Data Operation input.</summary>
public sealed record LookupInput(string Name, string From, string Source, string Type);

/// <summary>
/// Dependent Lookups (#159): a Lookup's <c>inputs</c> map parent Form fields or constants to
/// typed Data Operation inputs. Publish rejects missing fields, type mismatches, cycles, depth
/// above 3, reserved names and inputs the Operation does not declare.</summary>
public static class DependentLookup
{
    public const int MaxDepth = 3;

    private static readonly HashSet<string> Reserved =
        new(StringComparer.OrdinalIgnoreCase) { "q", "lang" };

    // The issue's Form.io type → Data Model data type mapping for field inputs.
    private static readonly Dictionary<string, string> FormioTypes = new(StringComparer.Ordinal)
    {
        ["textfield"] = "string",
        ["textarea"] = "string",
        ["email"] = "string",
        ["select"] = "string",
        ["radio"] = "string",
        ["selectboxes"] = "string",
        ["number"] = "number",
        ["checkbox"] = "boolean",
        ["day"] = "string",
    };

    /// <summary>The parsed inputs; throws InvalidOperationException when the mapping is invalid.</summary>
    public static IReadOnlyList<LookupInput> Parse(string lookupContent)
    {
        if (!TryParse(lookupContent, out var inputs, out var errors))
            throw new InvalidOperationException(string.Join("; ", errors));
        return inputs;
    }

    /// <summary>Errors for one Form that binds this Lookup: field existence, field data type,
    /// cycles and depth. Empty when the mapping is valid.</summary>
    public static IReadOnlyList<string> Validate(string lookupContent, string formContent,
        IReadOnlyDictionary<string, string> lookups)
    {
        if (!TryParse(lookupContent, out var inputs, out var errors))
            return errors;

        var formKeys = FormioSchema.Binding(formContent).Keys.ToHashSet(StringComparer.Ordinal);
        var componentTypes = FormioSchema.ComponentTypes(formContent);
        var fieldLookups = FormioSchema.Lookups(formContent);
        foreach (var input in inputs)
        {
            if (input.From != "field")
                continue;
            if (!formKeys.Contains(input.Source))
            {
                errors.Add($"""input "{input.Name}": field "{input.Source}" is not on the Form""");
                continue;
            }
            if (!componentTypes.TryGetValue(input.Source, out var componentType)
                || !FormioTypes.TryGetValue(componentType, out var dataType))
            {
                errors.Add($"""input "{input.Name}": field "{input.Source}" has no mapped data type""");
                continue;
            }
            if (!string.Equals(dataType, input.Type, StringComparison.Ordinal))
                errors.Add($"""input "{input.Name}": type "{input.Type}" does not match field "{input.Source}" type "{dataType}" """);
        }

        var parents = ParentLookups(inputs, fieldLookups);
        var depths = new Dictionary<string, int>(StringComparer.Ordinal);
        var cycle = false;
        var maxParentDepth = 0;
        foreach (var parent in parents)
        {
            var depth = Depth(parent, fieldLookups, lookups, depths, new HashSet<string>(StringComparer.Ordinal));
            if (depth is null)
            {
                cycle = true;
                break;
            }
            maxParentDepth = Math.Max(maxParentDepth, depth.Value);
        }
        if (cycle)
            errors.Add("lookup inputs form a cycle");
        else if (maxParentDepth + 1 > MaxDepth)
            errors.Add($"dependent lookup depth {maxParentDepth + 1} exceeds {MaxDepth}");
        return errors;
    }

    /// <summary>Current input values from a submission after FormRules.Apply: constants use
    /// their literal source, fields read the filtered data (null when missing or hidden).</summary>
    public static IReadOnlyDictionary<string, string?> InputValues(
        string lookupContent, JsonObject filteredSubmission)
    {
        var values = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var input in Parse(lookupContent))
        {
            if (input.From == "constant")
            {
                values[input.Name] = input.Source;
                continue;
            }
            values[input.Name] = filteredSubmission.TryGetPropertyValue(input.Source, out var node)
                ? Format(node)
                : null;
        }
        return values;
    }

    private static int? Depth(string key, IReadOnlyDictionary<string, string> fieldLookups,
        IReadOnlyDictionary<string, string> lookups, Dictionary<string, int> depths, HashSet<string> path)
    {
        if (depths.TryGetValue(key, out var known))
            return known;
        if (!path.Add(key))
            return null;
        var depth = 1;
        if (lookups.TryGetValue(key, out var content))
        {
            var inputs = ParseOrEmpty(content);
            foreach (var parent in ParentLookups(inputs, fieldLookups))
            {
                var parentDepth = Depth(parent, fieldLookups, lookups, depths, path);
                if (parentDepth is null)
                {
                    path.Remove(key);
                    return null;
                }
                depth = Math.Max(depth, parentDepth.Value + 1);
            }
        }
        path.Remove(key);
        depths[key] = depth;
        return depth;
    }

    private static IReadOnlyList<string> ParentLookups(IReadOnlyList<LookupInput> inputs,
        IReadOnlyDictionary<string, string> fieldLookups) =>
        inputs.Where(input => input.From == "field" && fieldLookups.ContainsKey(input.Source))
            .Select(input => fieldLookups[input.Source])
            .Distinct(StringComparer.Ordinal)
            .ToArray();

    private static IReadOnlyList<LookupInput> ParseOrEmpty(string content) =>
        TryParse(content, out var inputs, out _) ? inputs : [];

    private static bool TryParse(string lookupContent, out IReadOnlyList<LookupInput> inputs,
        out List<string> errors)
    {
        inputs = [];
        errors = [];
        JsonNode? root;
        try
        {
            root = JsonNode.Parse(lookupContent);
        }
        catch (JsonException)
        {
            errors.Add("inputs are not valid JSON.");
            return false;
        }
        if (root is not JsonObject lookup)
        {
            errors.Add("inputs require a Lookup JSON object.");
            return false;
        }
        if (!lookup.TryGetPropertyValue("inputs", out var raw) || raw is null)
            return true;
        if (raw is not JsonArray array)
        {
            errors.Add("inputs must be an array.");
            return false;
        }

        var parsed = new List<LookupInput>(array.Count);
        var names = new HashSet<string>(StringComparer.Ordinal);
        for (var index = 0; index < array.Count; index++)
        {
            if (array[index] is not JsonObject item)
            {
                errors.Add($"inputs[{index}] must be an object.");
                continue;
            }
            var name = StringProperty(item, "name")?.Trim();
            var from = StringProperty(item, "from")?.Trim();
            var source = StringProperty(item, "source");
            var type = StringProperty(item, "type")?.Trim();
            var label = string.IsNullOrWhiteSpace(name) ? $"inputs[{index}]" : $"input \"{name}\"";
            if (string.IsNullOrWhiteSpace(name))
                errors.Add($"{label}: name is required.");
            else if (Reserved.Contains(name))
                errors.Add($"{label}: name is reserved.");
            else if (!names.Add(name))
                errors.Add($"{label}: duplicate name.");
            if (from is not ("field" or "constant"))
                errors.Add($"{label}: from must be \"field\" or \"constant\".");
            if (source is null || (from == "field" && source.Length == 0))
                errors.Add($"{label}: source is required.");
            if (string.IsNullOrWhiteSpace(type))
                errors.Add($"{label}: type is required.");
            parsed.Add(new LookupInput(name ?? "", from ?? "",
                from == "constant" ? source ?? "" : source?.Trim() ?? "", type ?? ""));
        }
        if (errors.Count > 0)
            return false;
        inputs = parsed;
        return true;
    }

    private static string? StringProperty(JsonObject item, string name) =>
        item[name] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static string? Format(JsonNode? node)
    {
        if (node is null)
            return null;
        var element = JsonSerializer.SerializeToElement(node);
        return element.ValueKind switch
        {
            JsonValueKind.Null or JsonValueKind.Undefined => null,
            JsonValueKind.String => element.GetString(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            JsonValueKind.Number => element.GetRawText(),
            _ => element.GetRawText(),
        };
    }
}
