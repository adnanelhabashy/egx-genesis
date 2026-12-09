using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;

namespace EgxGenesis.Rules;

/// <summary>Parsing and canonical JSON for the tagged Rule value format (ADR-0007).</summary>
public static class RuleValues
{
    private static readonly HashSet<string> Types =
        new(StringComparer.Ordinal) { "null", "bool", "decimal", "string", "date", "list" };

    /// <summary>Parses a tagged value; throws <see cref="RuleFormatException"/> when invalid.</summary>
    public static RuleValue Parse(JsonNode? json)
    {
        if (json is not JsonObject value)
            throw new RuleFormatException("value must be an object");
        if (!value.TryGetPropertyValue("t", out var tag) || tag is not JsonValue tagValue
            || tagValue.TryGetValue<string>(out var type) != true)
            throw new RuleFormatException("value must have a t tag");
        switch (type)
        {
            case "null":
                return new RuleValue.NullValue();
            case "bool":
                if (value["v"] is not JsonValue boolean || boolean.TryGetValue<bool>(out var b) != true)
                    throw new RuleFormatException("bool value must be a boolean");
                return new RuleValue.BoolValue(b);
            case "decimal":
                if (value["v"] is not JsonValue decimalValue
                    || decimalValue.TryGetValue<string>(out var text) != true
                    || !TryParseDecimal(text, out var d))
                    throw new RuleFormatException("decimal value must be a plain decimal string");
                return new RuleValue.DecimalValue(d);
            case "string":
                if (value["v"] is not JsonValue stringValue || stringValue.TryGetValue<string>(out var s) != true)
                    throw new RuleFormatException("string value must be a string");
                return new RuleValue.StringValue(s);
            case "date":
                if (value["v"] is not JsonValue dateValue || dateValue.TryGetValue<string>(out var date) != true
                    || !DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                        DateTimeStyles.None, out var dateOnly))
                    throw new RuleFormatException("date value must be a YYYY-MM-DD calendar date");
                return new RuleValue.DateValue(dateOnly);
            case "list":
                if (value["v"] is not JsonArray list)
                    throw new RuleFormatException("list value must be an array");
                return new RuleValue.ListValue(list.Select(Parse).ToList());
            default:
                throw new RuleFormatException($"unknown value type: {type}");
        }
    }

    /// <summary>A tagged JSON node for Rule JSON (the evaluator's field resolver reads it).</summary>
    public static JsonObject ToJson(RuleValue value) => value switch
    {
        RuleValue.NullValue => new JsonObject { ["t"] = "null" },
        RuleValue.BoolValue b => new JsonObject { ["t"] = "bool", ["v"] = b.V },
        RuleValue.DecimalValue d => new JsonObject { ["t"] = "decimal", ["v"] = CanonicalDecimal(d.V) },
        RuleValue.StringValue s => new JsonObject { ["t"] = "string", ["v"] = s.V },
        RuleValue.DateValue date => new JsonObject
        {
            ["t"] = "date",
            ["v"] = date.V.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        },
        RuleValue.ListValue l => new JsonObject { ["t"] = "list", ["v"] = new JsonArray(l.V.Select(v => (JsonNode)ToJson(v)).ToArray()) },
        _ => throw new ArgumentOutOfRangeException(nameof(value)),
    };

    /// <summary>Canonical tagged JSON: plain decimal notation without trailing zeros, so
    /// the browser and server compare the same expectation.</summary>
    public static string Canonical(RuleValue value)
    {
        var builder = new StringBuilder();
        Append(builder, value);
        return builder.ToString();
    }

    private static void Append(StringBuilder builder, RuleValue value)
    {
        switch (value)
        {
            case RuleValue.NullValue:
                builder.Append("""{"t":"null"}""");
                break;
            case RuleValue.BoolValue b:
                builder.Append("{\"t\":\"bool\",\"v\":").Append(b.V ? "true" : "false").Append('}');
                break;
            case RuleValue.DecimalValue d:
                builder.Append("{\"t\":\"decimal\",\"v\":").Append(JsonValue.Create(CanonicalDecimal(d.V))!.ToJsonString()).Append('}');
                break;
            case RuleValue.StringValue s:
                builder.Append("{\"t\":\"string\",\"v\":").Append(JsonValue.Create(s.V)!.ToJsonString()).Append('}');
                break;
            case RuleValue.DateValue date:
                builder.Append("{\"t\":\"date\",\"v\":").Append(JsonValue.Create(
                    date.V.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))!.ToJsonString()).Append('}');
                break;
            case RuleValue.ListValue list:
                builder.Append("{\"t\":\"list\",\"v\":[");
                for (var index = 0; index < list.V.Count; index++)
                {
                    if (index > 0) builder.Append(',');
                    Append(builder, list.V[index]);
                }
                builder.Append("]}");
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(value));
        }
    }

    public static string CanonicalDecimal(decimal d)
    {
        var text = d.ToString(CultureInfo.InvariantCulture);
        var dot = text.IndexOf('.');
        if (dot < 0) return text;
        text = text.TrimEnd('0');
        return text.EndsWith('.') ? text[..^1] : text;
    }

    /// <summary>A plain decimal string (no exponent, no grouping) parsed exactly.</summary>
    public static bool TryParseDecimal(string text, out decimal value)
    {
        var start = text.StartsWith('-') ? 1 : 0;
        var valid = start < text.Length && char.IsDigit(text[start]);
        var dot = text.IndexOf('.');
        valid &= dot < 0
            ? text.Skip(start).All(char.IsDigit)
            : dot > start && dot < text.Length - 1
                && text.Skip(start).Take(dot - start).All(char.IsDigit)
                && text.Skip(dot + 1).All(char.IsDigit);
        value = 0;
        if (!valid || !decimal.TryParse(text, NumberStyles.Number, CultureInfo.InvariantCulture, out value))
            return false;
        // System.Decimal underflows a nonzero value smaller than 1e-28 to zero; the
        // browser tagger rejects it too rather than letting the sides disagree.
        return value != 0 || !text.Any(c => c is >= '1' and <= '9');
    }

    internal static bool IsTagged(JsonNode? json) =>
        json is JsonObject o && o.TryGetPropertyValue("t", out var tag)
        && tag is JsonValue tv && tv.TryGetValue<string>(out var s) && Types.Contains(s);

    internal static bool IsNullValue(JsonNode? json) => IsTagged(json)
        && json is JsonObject o && o["t"] is JsonValue tv && tv.TryGetValue<string>(out var s) && s == "null";
}

/// <summary>A Rule value or expression violates the format; the evaluator maps it to an
/// error result and Publish rejects the Rule.</summary>
public sealed class RuleFormatException(string message) : Exception(message);
