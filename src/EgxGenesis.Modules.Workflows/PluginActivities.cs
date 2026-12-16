using System.Text.Json;

namespace EgxGenesis.Modules.Workflows;

// Collects every Activity type named in a serialized Elsa Workflow Definition. Elsa stores
// the graph as JSON; activity entries carry "type" (or "missingTypeName" for an unknown type).
internal static class PluginActivities
{
    public static IReadOnlyList<string> TypesIn(string? workflowJson)
    {
        if (string.IsNullOrWhiteSpace(workflowJson))
            return [];
        var types = new List<string>();
        using var document = JsonDocument.Parse(workflowJson);
        Collect(document.RootElement, types);
        return types.Distinct(StringComparer.Ordinal).ToArray();
    }

    private static void Collect(JsonElement element, List<string> types)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in element.EnumerateObject())
            {
                if ((property.NameEquals("type") || property.NameEquals("missingTypeName"))
                    && property.Value.ValueKind == JsonValueKind.String
                    && property.Value.GetString() is { Length: > 0 } type)
                {
                    types.Add(type);
                }
                else
                {
                    Collect(property.Value, types);
                }
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
                Collect(item, types);
        }
    }
}
