using System.Text.Json;

namespace EgxGenesis.Modules.Records;

/// <summary>One field that is not an additive Data Model change (ADR-0018).</summary>
public sealed record DataModelChangeError(string Field, string Rule, string Message);

public sealed class InvalidDataModelChangeException(IReadOnlyList<DataModelChangeError> errors)
    : Exception("The Data Model is not an additive change (ADR-0018).")
{
    public IReadOnlyList<DataModelChangeError> Errors { get; } = errors;
}

/// <summary>
/// ADR-0018 allowlist, compared before a Version is appended. One error per field; a rule
/// violation is a result, never a throw. A rename is a removal plus a new field.
/// </summary>
public static class DataModelChanges
{
    public static IReadOnlyList<DataModelChangeError> Validate(string previous, string next)
    {
        var errors = new List<DataModelChangeError>();
        CompareFields(DataModelDefinition.Parse(previous), DataModelDefinition.Parse(next),
            FieldsWithDefault(next), pathPrefix: "", errors);
        return errors;
    }

    private static void CompareFields(
        IReadOnlyList<DataModelField> before, IReadOnlyList<DataModelField> after,
        HashSet<string> defaults, string pathPrefix, List<DataModelChangeError> errors)
    {
        var nextByName = after.ToDictionary(field => field.Name, StringComparer.Ordinal);
        var previousNames = before.Select(field => field.Name).ToHashSet(StringComparer.Ordinal);

        foreach (var field in before)
        {
            var path = pathPrefix + field.Name;
            if (!nextByName.TryGetValue(field.Name, out var updated))
            {
                errors.Add(Error(path, "removed"));
                continue;
            }
            // A type change is the incompatibility; narrowing and required are reported only
            // when the type stays, and required wins when both apply to the same field.
            if (!string.Equals(updated.Type, field.Type, StringComparison.Ordinal))
            {
                errors.Add(Error(path, "type_changed"));
                continue;
            }
            if (!field.Required && updated.Required && !updated.Retired && !defaults.Contains(path))
            {
                errors.Add(Error(path, "required_without_default"));
                continue;
            }
            if (Narrowed(field, updated))
            {
                errors.Add(Error(path, "narrowed"));
                continue;
            }
            if (field.Fields is { } beforeSubs && updated.Fields is { } afterSubs)
                CompareFields(beforeSubs, afterSubs, defaults, $"{path}.", errors);
        }

        foreach (var field in after)
        {
            var path = pathPrefix + field.Name;
            if (field.CopyFrom is { } source
                && (!nextByName.TryGetValue(source, out var sourceField) || !sourceField.Retired))
                errors.Add(Error(path, "copy_from_not_retired"));
            if (previousNames.Contains(field.Name))
                continue;
            if (field.Required && !field.Retired && !defaults.Contains(path))
                errors.Add(Error(path, "required_without_default"));
        }
    }

    private static DataModelChangeError Error(string field, string rule) =>
        new(field, rule, $"{field} is not additive: {rule} (ADR-0018).");

    // A JSON null default is no default: nothing to backfill, so a required field cannot pass on it.
    private static HashSet<string> FieldsWithDefault(string definition)
    {
        using var document = JsonDocument.Parse(definition);
        var present = new HashSet<string>(StringComparer.Ordinal);
        CollectDefaults(document.RootElement.GetProperty("fields"), "", present);
        return present;
    }

    private static void CollectDefaults(JsonElement fields, string pathPrefix, HashSet<string> present)
    {
        foreach (var field in fields.EnumerateArray())
        {
            var path = pathPrefix + field.GetProperty("name").GetString()!;
            if (field.TryGetProperty("default", out var value) && value.ValueKind != JsonValueKind.Null)
                present.Add(path);
            if (field.TryGetProperty("fields", out var subFields) && subFields.ValueKind == JsonValueKind.Array)
                CollectDefaults(subFields, $"{path}.", present);
        }
    }

    private static bool Narrowed(DataModelField previous, DataModelField next) =>
        Inward(previous.MaxLength, next.MaxLength, smaller: true)
        || Inward(previous.MinLength, next.MinLength, smaller: false)
        || Inward(previous.Max, next.Max, smaller: true)
        || Inward(previous.Min, next.Min, smaller: false)
        || NarrowedDecimal(previous, next)
        || Inward(previous.MaxRows, next.MaxRows, smaller: true)
        || Inward(previous.MinRows ?? 0, next.MinRows ?? 0, smaller: false);

    // Every stored decimal must still fit: fewer fraction digits, or less whole-number
    // room, rejects values the previous Version accepted (precision - scale is the room).
    private static bool NarrowedDecimal(DataModelField previous, DataModelField next) =>
        (next.Scale ?? 0) < (previous.Scale ?? 0)
        || (next.Precision ?? 28) - (next.Scale ?? 0)
            < (previous.Precision ?? 28) - (previous.Scale ?? 0);

    // Adding a bound, or moving it inward, is narrowed. Removing a bound is widening.
    private static bool Inward(int? previous, int? next, bool smaller)
    {
        if (next is not { } bound)
            return false;
        if (previous is not { } old)
            return true;
        return smaller ? bound < old : bound > old;
    }

    private static bool Inward(decimal? previous, decimal? next, bool smaller)
    {
        if (next is not { } bound)
            return false;
        if (previous is not { } old)
            return true;
        return smaller ? bound < old : bound > old;
    }
}
