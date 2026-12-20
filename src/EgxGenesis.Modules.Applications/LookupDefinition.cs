using System.Text.Json;

namespace EgxGenesis.Modules.Applications;

/// <summary>One Lookup Definition (#233): a Form field's options come from a read-only Data
/// Operation; <see cref="Entity"/> names the Data Model Entity whose read permission gates
/// the options route (#158-b).</summary>
public sealed record LookupDefinition(
    string OperationKey, string Entity, string ValueColumn, string LabelAr, string LabelEn,
    bool External, int CacheSeconds, LookupSearchSettings? Search = null)
{
    public const int DefaultCacheSeconds = 60;
    public const int MaxCacheSeconds = 600;

    /// <summary>Errors in the definition JSON; empty when valid. Rejects a missing or empty
    /// operationKey, entity, valueColumn, labelAr or labelEn, a non-boolean external, and a
    /// cacheSeconds outside 0..600.</summary>
    public static IReadOnlyList<string> Validate(string content)
    {
        JsonElement root;
        try
        {
            using var document = JsonDocument.Parse(content);
            root = document.RootElement.Clone();
        }
        catch (JsonException)
        {
            return ["Lookup is a JSON object."];
        }
        if (root.ValueKind != JsonValueKind.Object)
            return ["Lookup is a JSON object."];

        var errors = new List<string>();
        foreach (var property in new[] { "operationKey", "entity", "valueColumn", "labelAr", "labelEn" })
        {
            if (!root.TryGetProperty(property, out var value)
                || value.ValueKind != JsonValueKind.String
                || string.IsNullOrWhiteSpace(value.GetString()))
                errors.Add($"{property} is required.");
        }
        if (root.TryGetProperty("external", out var external)
            && external.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            errors.Add("external must be a boolean.");
        if (root.TryGetProperty("cacheSeconds", out var cacheSeconds)
            && (cacheSeconds.ValueKind != JsonValueKind.Number
                || !cacheSeconds.TryGetInt32(out var seconds)
                || seconds is < 0 or > MaxCacheSeconds))
            errors.Add($"cacheSeconds must be an integer from 0 to {MaxCacheSeconds}.");
        LookupSearchSettings.Parse(root, out var searchError);
        if (searchError is not null)
            errors.Add(searchError);
        return errors;
    }

    /// <summary>The parsed definition; throws InvalidOperationException when Validate has errors.</summary>
    public static LookupDefinition Parse(string content)
    {
        var errors = Validate(content);
        if (errors.Count > 0)
            throw new InvalidOperationException(string.Join("; ", errors));
        using var document = JsonDocument.Parse(content);
        var root = document.RootElement;
        return new LookupDefinition(
            root.GetProperty("operationKey").GetString()!.Trim(),
            root.GetProperty("entity").GetString()!.Trim(),
            root.GetProperty("valueColumn").GetString()!.Trim(),
            root.GetProperty("labelAr").GetString()!.Trim(),
            root.GetProperty("labelEn").GetString()!.Trim(),
            root.TryGetProperty("external", out var external) && external.GetBoolean(),
            root.TryGetProperty("cacheSeconds", out var cacheSeconds)
                ? cacheSeconds.GetInt32()
                : DefaultCacheSeconds,
            LookupSearchSettings.Parse(root, out _));
    }
}
