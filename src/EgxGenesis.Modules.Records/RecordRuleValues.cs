using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using EgxGenesis.Rules;

namespace EgxGenesis.Modules.Records;

/// <summary>Bridges a stored Business Record value and the tagged Rule value format
/// (ADR-0007) by the Data Model field's type (#249), so a Workflow branches on record
/// data and writes tagged results back as the plain JSON Records stores.</summary>
public static class RecordRuleValues
{
    /// <summary>The tagged form of one stored value; null when the field's type has no
    /// tagged equivalent, so the field is omitted rather than mistyped.</summary>
    public static RuleValue? ToRuleValue(DataModelField field, JsonNode? stored) =>
        (field.Type, stored?.GetValueKind()) switch
        {
            ("string", JsonValueKind.String) => new RuleValue.StringValue(stored!.GetValue<string>()),
            ("number" or "decimal" or "integer", JsonValueKind.String or JsonValueKind.Number)
                when Plain(stored) is { } text && RuleValues.TryParseDecimal(text, out var number) =>
                new RuleValue.DecimalValue(number),
            ("boolean", JsonValueKind.True or JsonValueKind.False) => new RuleValue.BoolValue(stored!.GetValue<bool>()),
            ("date", JsonValueKind.String) when DateOnly.TryParseExact(stored!.GetValue<string>(), "yyyy-MM-dd",
                CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) => new RuleValue.DateValue(date),
            ("datetime", JsonValueKind.String) when DateTimeOffset.TryParse(stored!.GetValue<string>(),
                CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out var timestamp) => new RuleValue.DateTimeValue(timestamp),
            // Localised Text is one object holding both languages (ADR-0038); its tagged form
            // is the list of the languages present.
            ("localisedText", JsonValueKind.Object) => new RuleValue.ListValue(
                ((JsonObject)stored!).Where(language => language.Value is JsonValue)
                    .Select(language => (RuleValue)new RuleValue.StringValue(language.Value!.GetValue<string>()))
                    .ToList()),
            // A Detail List is rows inside the header record (ADR-0057); each row keeps its
            // typed sub-fields so a Rule can project `lines.amount` over them.
            ("list", JsonValueKind.Array) => new RuleValue.ListValue(
                ((JsonArray)stored!).Select(row => row is JsonObject obj
                        ? (RuleValue)new RuleValue.RowValue(
                            (field.Fields ?? []).Select(sub => (sub.Name, Value: ToRuleValue(sub, obj[sub.Name])))
                                .Where(pair => pair.Value is not null)
                                .ToDictionary(pair => pair.Name, pair => pair.Value!, StringComparer.Ordinal))
                        : new RuleValue.NullValue())
                    .ToList()),
            _ => null,
        };

    /// <summary>The tagged JSON of one stored value, or null when it has no tagged form.</summary>
    public static JsonObject? ToTagged(DataModelField field, JsonNode? stored) =>
        ToRuleValue(field, stored) is { } value ? RuleValues.ToJson(value) : null;

    /// <summary>The plain JSON Records stores for a tagged value, by the field's type
    /// (ADR-0007: decimal and datetime are canonical text). A tagged value the field's
    /// type cannot hold faults the Activity instead of writing a wrong value.</summary>
    public static JsonNode? ToStored(DataModelField field, RuleValue value)
    {
        if (value is RuleValue.NullValue)
            return null;
        return (field.Type, value) switch
        {
            ("string", RuleValue.StringValue text) => JsonValue.Create(text.V),
            ("number" or "decimal", RuleValue.DecimalValue number) =>
                JsonValue.Create(RuleValues.CanonicalDecimal(number.V)),
            ("integer", RuleValue.DecimalValue whole) when whole.V == decimal.Truncate(whole.V) =>
                JsonValue.Create((long)whole.V),
            ("boolean", RuleValue.BoolValue boolean) => JsonValue.Create(boolean.V),
            ("date", RuleValue.DateValue date) => JsonValue.Create(
                date.V.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)),
            ("datetime", RuleValue.DateTimeValue timestamp) => JsonValue.Create(
                RuleValues.CanonicalDateTime(timestamp.V)),
            _ => throw new InvalidOperationException(
                $"A tagged {value.GetType().Name} cannot be stored in Data Model field \"{field.Name}\" ({field.Type})."),
        };
    }

    // A parsed JSON number carries its text; a string carries its own.
    private static string? Plain(JsonNode? stored) => stored?.GetValueKind() switch
    {
        JsonValueKind.String => stored.GetValue<string>(),
        JsonValueKind.Number => stored.ToJsonString(),
        _ => null,
    };
}
