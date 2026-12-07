using System.Globalization;
using System.Text.Json.Nodes;

namespace EgxGenesis.Rules;

// Typed Rule format (ADR-0007, gate P5). Semantics:
// docs/research/rule-evaluator-parity.md. The TypeScript evaluator is
// web/src/rules/evaluator.ts; rules/conformance-cases.json runs against both.
public abstract record RuleValue
{
    public sealed record NullValue : RuleValue;
    public sealed record BoolValue(bool V) : RuleValue;
    public sealed record DecimalValue(decimal V) : RuleValue;
    public sealed record StringValue(string V) : RuleValue;
    public sealed record DateValue(DateOnly V) : RuleValue;
    public sealed record ListValue(IReadOnlyList<RuleValue> V) : RuleValue;
}

public sealed record RuleResult(bool Ok, RuleValue? Value, string? Error)
{
    public static RuleResult Success(RuleValue value) => new(true, value, null);
    public static RuleResult Failure(string error) => new(false, null, error);
}

public static class RuleEvaluator
{
    public static RuleResult Evaluate(JsonNode rule, JsonNode data)
    {
        try
        {
            return RuleResult.Success(EvalNode(rule, data));
        }
        catch (RuleException e)
        {
            return RuleResult.Failure(e.Message);
        }
        catch (OverflowException)
        {
            // System.Decimal throws where decimal.js rounds at precision 29;
            // both report a rule error instead of diverging (see caveat in
            // docs/research/rule-evaluator-parity.md).
            return RuleResult.Failure("decimal overflow");
        }
    }

    private sealed class RuleException(string message) : Exception(message);

    private static RuleException Fail(string message) => new(message);

    private static RuleValue EvalNode(JsonNode node, JsonNode data)
    {
        if (node is not JsonObject n)
            throw Fail("rule node must be an object");
        if (n.TryGetPropertyValue("lit", out var lit))
            return ParseValue(lit);
        if (n.TryGetPropertyValue("field", out var field))
        {
            if (field is not JsonValue fv || fv.TryGetValue<string>(out var path) != true)
                throw Fail("field must be a string");
            return ResolveField(data, path);
        }
        if (n.TryGetPropertyValue("op", out var op))
        {
            if (op is not JsonValue ov || ov.TryGetValue<string>(out var opName) != true)
                throw Fail("op must be a string");
            if (!n.TryGetPropertyValue("args", out var args) || args is not JsonArray argArray)
                throw Fail($"op \"{opName}\" requires an args array");
            return EvalOp(opName, argArray, data);
        }
        throw Fail("rule node must have lit, field or op");
    }

    private static RuleValue ParseValue(JsonNode? json)
    {
        if (json is not JsonObject v)
            throw Fail("value must be an object");
        if (!v.TryGetPropertyValue("t", out var tag) || tag is not JsonValue tagValue
            || tagValue.TryGetValue<string>(out var type) != true)
            throw Fail("value must have a t tag");
        switch (type)
        {
            case "null":
                return new RuleValue.NullValue();
            case "bool":
                if (v["v"] is not JsonValue bv || bv.TryGetValue<bool>(out var b) != true)
                    throw Fail("bool value must be a boolean");
                return new RuleValue.BoolValue(b);
            case "decimal":
                if (v["v"] is not JsonValue dv || dv.TryGetValue<string>(out var dec) != true
                    || !IsPlainDecimal(dec) || !decimal.TryParse(dec, NumberStyles.Number, CultureInfo.InvariantCulture, out var d))
                    throw Fail("decimal value must be a plain decimal string");
                return new RuleValue.DecimalValue(d);
            case "string":
                if (v["v"] is not JsonValue sv || sv.TryGetValue<string>(out var s) != true)
                    throw Fail("string value must be a string");
                return new RuleValue.StringValue(s);
            case "date":
                if (v["v"] is not JsonValue dateV || dateV.TryGetValue<string>(out var date) != true
                    || !DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var dateOnly))
                    throw Fail("date value must be a YYYY-MM-DD calendar date");
                return new RuleValue.DateValue(dateOnly);
            case "list":
                if (v["v"] is not JsonArray list)
                    throw Fail("list value must be an array");
                return new RuleValue.ListValue(list.Select(ParseValue).ToList());
            default:
                throw Fail($"unknown value type: {type}");
        }
    }

    private static bool IsPlainDecimal(string s)
    {
        var start = s.StartsWith('-') ? 1 : 0;
        if (start == s.Length || !char.IsDigit(s[start]))
            return false;
        var dot = s.IndexOf('.');
        if (dot < 0)
            return s.Skip(start).All(char.IsDigit);
        return dot > start && dot < s.Length - 1
            && s.Skip(start).Take(dot - start).All(char.IsDigit)
            && s.Skip(dot + 1).All(char.IsDigit);
    }

    // Intermediate path segments are plain JSON objects of tagged values; a
    // missing key, an untagged or tagged null, or traversal through null
    // yields null, while traversing through a scalar (tagged) value is an error.
    private static RuleValue ResolveField(JsonNode data, string path)
    {
        JsonNode? current = data;
        foreach (var segment in path.Split('.'))
        {
            if (current is null || IsNullValue(current))
                return new RuleValue.NullValue();
            if (current is not JsonObject obj || IsTagged(current))
                throw Fail($"cannot traverse field path \"{path}\" through a non-object");
            if (!obj.TryGetPropertyValue(segment, out var next))
                return new RuleValue.NullValue();
            current = next;
        }
        if (current is null)
            return new RuleValue.NullValue();
        return ParseValue(current);
    }

    private static readonly HashSet<string> ValueTypes = ["null", "bool", "decimal", "string", "date", "list"];

    private static bool IsTagged(JsonNode? json) =>
        json is JsonObject o && o.TryGetPropertyValue("t", out var tag)
        && tag is JsonValue tv && tv.TryGetValue<string>(out var s) && ValueTypes.Contains(s);

    private static bool IsNullValue(JsonNode? json) => IsTagged(json)
        && json is JsonObject o && o["t"] is JsonValue tv && tv.TryGetValue<string>(out var s) && s == "null";

    private static RuleValue EvalOp(string op, JsonArray args, JsonNode data)
    {
        if (op == "if")
        {
            // Branches are lazy: only the taken branch is evaluated.
            if (args.Count != 3)
                throw Fail("op \"if\" requires exactly 3 args");
            var cond = EvalNode(args[0]!, data);
            return EvalNode(AsBool(cond) ? args[1]! : args[2]!, data);
        }
        var values = args.Select(a => EvalNode(a!, data)).ToList();
        switch (op)
        {
            case "eq":
            case "ne":
            case "lt":
            case "lte":
            case "gt":
            case "gte":
            case "add":
            case "sub":
            case "mul":
            case "div":
            case "in":
                if (values.Count != 2)
                    throw Fail($"op \"{op}\" requires exactly 2 args");
                break;
            case "not":
            case "is_null":
            case "empty":
                if (values.Count != 1)
                    throw Fail($"op \"{op}\" requires exactly 1 arg");
                break;
        }
        switch (op)
        {
            case "eq":
                return new RuleValue.BoolValue(CompareEq(values[0], values[1]));
            case "ne":
                return new RuleValue.BoolValue(!CompareEq(values[0], values[1]));
            case "lt":
            case "lte":
            case "gt":
            case "gte":
                return new RuleValue.BoolValue(CompareOrder(op, values[0], values[1]));
            case "and":
                return new RuleValue.BoolValue(values.Select(AsBool).All(x => x));
            case "or":
                return new RuleValue.BoolValue(values.Select(AsBool).Any(x => x));
            case "not":
                return new RuleValue.BoolValue(!AsBool(values[0]));
            case "is_null":
                return new RuleValue.BoolValue(values[0] is RuleValue.NullValue);
            case "empty":
            {
                var v = values[0];
                var empty = v switch
                {
                    RuleValue.NullValue => true,
                    RuleValue.StringValue s => s.V.Length == 0,
                    RuleValue.ListValue l => l.V.Count == 0,
                    _ => false,
                };
                return new RuleValue.BoolValue(empty);
            }
            case "in":
            {
                if (values[0] is RuleValue.ListValue || values[1] is not RuleValue.ListValue list)
                    throw Fail("op \"in\" requires a scalar item and a list");
                return new RuleValue.BoolValue(list.V.Any(element => CompareEq(values[0], element)));
            }
            case "add":
                return new RuleValue.DecimalValue(AsDecimal(values[0]) + AsDecimal(values[1]));
            case "sub":
                return new RuleValue.DecimalValue(AsDecimal(values[0]) - AsDecimal(values[1]));
            case "mul":
                return new RuleValue.DecimalValue(AsDecimal(values[0]) * AsDecimal(values[1]));
            case "div":
            {
                var divisor = AsDecimal(values[1]);
                if (divisor == 0)
                    throw Fail("division by zero");
                // Result quantized to 8 dp, half-even (matches the TS evaluator).
                return new RuleValue.DecimalValue(decimal.Round(AsDecimal(values[0]) / divisor, 8, MidpointRounding.ToEven));
            }
            default:
                throw Fail($"unknown op: {op}");
        }
    }

    // eq/ne are null-aware and never error on type mismatch: null equals only
    // null, and values of different types are simply not equal.
    private static bool CompareEq(RuleValue a, RuleValue b) => (a, b) switch
    {
        (RuleValue.ListValue, _) or (_, RuleValue.ListValue) => throw Fail("eq/ne are not defined on lists"),
        (RuleValue.NullValue, RuleValue.NullValue) => true,
        (RuleValue.NullValue, _) or (_, RuleValue.NullValue) => false,
        (RuleValue.BoolValue x, RuleValue.BoolValue y) => x.V == y.V,
        (RuleValue.DecimalValue x, RuleValue.DecimalValue y) => x.V == y.V,
        (RuleValue.StringValue x, RuleValue.StringValue y) => x.V == y.V,
        (RuleValue.DateValue x, RuleValue.DateValue y) => x.V == y.V,
        _ => false,
    };

    // Ordered comparison requires the same non-null scalar type: decimal
    // numeric, string ordinal (UTF-16 code units, no case folding), date
    // chronological.
    private static bool CompareOrder(string op, RuleValue a, RuleValue b)
    {
        int cmp = (a, b) switch
        {
            (RuleValue.NullValue, _) or (_, RuleValue.NullValue) => throw Fail("ordered comparison with null"),
            (RuleValue.BoolValue, _) or (_, RuleValue.BoolValue) => throw Fail("ordered comparison is not defined on bool"),
            (RuleValue.ListValue, _) or (_, RuleValue.ListValue) => throw Fail("ordered comparison is not defined on list"),
            (RuleValue.DecimalValue x, RuleValue.DecimalValue y) => x.V.CompareTo(y.V),
            (RuleValue.StringValue x, RuleValue.StringValue y) => string.CompareOrdinal(x.V, y.V),
            (RuleValue.DateValue x, RuleValue.DateValue y) => x.V.CompareTo(y.V),
            _ => throw Fail("ordered comparison across different types"),
        };
        return op switch
        {
            "lt" => cmp < 0,
            "lte" => cmp <= 0,
            "gt" => cmp > 0,
            _ => cmp >= 0,
        };
    }

    private static bool AsBool(RuleValue v) => v is RuleValue.BoolValue b ? b.V : throw Fail($"expected bool, got {v.GetType().Name}");

    private static decimal AsDecimal(RuleValue v) => v is RuleValue.DecimalValue d ? d.V : throw Fail($"expected decimal, got {v.GetType().Name}");
}
