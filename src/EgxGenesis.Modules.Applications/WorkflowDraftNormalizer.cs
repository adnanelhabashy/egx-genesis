using System.Text.Json;
using System.Text.Json.Nodes;

namespace EgxGenesis.Modules.Applications;

/// <summary>T27: Elsa Studio saves a graphical Workflow with JSON-string Object expressions and
/// null inputs; the platform validation copy uses canonical literal values and omits unset
/// inputs. Normalizing here keeps the validator strict and gives Elsa Studio one bridge.</summary>
public static class WorkflowDraftNormalizer
{
    /// <summary>Keeps the document's own shape; returns it untouched when nothing needs
    /// normalizing, so an ordinary save stays byte-for-byte what the Creator sent.</summary>
    public static string Normalize(string content)
    {
        try
        {
            var document = JsonNode.Parse(content);
            return NormalizeNode(document) ? document!.ToJsonString() : content;
        }
        catch (Exception error) when (error is JsonException or ArgumentException)
        {
            return content; // the validator reports malformed or duplicate-key JSON
        }
    }

    public static string NormalizeRoot(string activityJson)
    {
        JsonNode? parsed;
        try
        {
            parsed = JsonNode.Parse(activityJson);
        }
        catch (JsonException)
        {
            return activityJson;
        }
        if (parsed is not JsonObject root)
            return activityJson;
        NormalizeNode(root);
        return new JsonObject { ["root"] = root }.ToJsonString();
    }

    // Only Human Task inputs: "Object" expressions on other activities are left alone.
    private static bool NormalizeNode(JsonNode? node)
    {
        var changed = false;
        if (node is JsonArray array)
        {
            foreach (var item in array)
                changed |= NormalizeNode(item);
        }
        else if (node is JsonObject obj)
        {
            var humanTask = IsHumanTask(obj);
            foreach (var name in obj.Select(pair => pair.Key).ToArray())
            {
                var value = obj[name];
                if (humanTask && (value is null || IsUnset(value)))
                {
                    obj.Remove(name);
                    changed = true;
                }
                else if (humanTask && value is JsonObject child && TryLiteralizeObjectExpression(child, out var literal))
                {
                    obj[name] = literal;
                    changed = true;
                }
                else
                {
                    changed |= NormalizeNode(value);
                }
            }
        }
        return changed;
    }

    private static bool IsUnset(JsonNode value) =>
        value is JsonObject child && child["expression"] is JsonObject expression
        && expression.TryGetPropertyValue("value", out var inner) && inner is null;

    private static bool IsHumanTask(JsonObject obj) =>
        obj.TryGetPropertyValue("type", out var type) && type is JsonValue value
        && value.TryGetValue<string>(out var text)
        && (text == "HumanTaskActivity" || text.EndsWith(".HumanTaskActivity", StringComparison.Ordinal));

    // Elsa Studio encodes an array/object input as {"expression":{"type":"Object","value":"<json>"}}.
    private static bool TryLiteralizeObjectExpression(JsonObject candidate, out JsonObject replacement)
    {
        replacement = null!;
        if (!candidate.TryGetPropertyValue("expression", out var expression) || expression is not JsonObject expr)
            return false;
        if (expr["type"] is not JsonValue typeValue || !typeValue.TryGetValue<string>(out var type)
            || type != "Object")
            return false;
        if (expr["value"] is not JsonValue valueNode || !valueNode.TryGetValue<string>(out var raw))
            return false;
        try
        {
            var parsed = JsonNode.Parse(raw);
            if (parsed is null)
                return false;
            replacement = new JsonObject
            {
                ["typeName"] = candidate["typeName"]?.DeepClone(),
                ["expression"] = new JsonObject
                {
                    ["type"] = "Literal",
                    ["value"] = parsed.DeepClone(),
                },
            };
            if (replacement["typeName"] is null)
                replacement.Remove("typeName");
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
