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
    public sealed record DateTimeValue(DateTimeOffset V) : RuleValue;
    public sealed record ListValue(IReadOnlyList<RuleValue> V) : RuleValue;
    public sealed record RowValue(IReadOnlyDictionary<string, RuleValue> V) : RuleValue;
}

/// <summary>One evaluation result: a value, or a stable error code
/// (<see cref="RuleErrorCodes"/>) with a human-readable message.</summary>
public sealed record RuleResult(bool Ok, RuleValue? Value, string? Code, string? Message)
{
    public static RuleResult Success(RuleValue value) => new(true, value, null, null);
    public static RuleResult Failure(string code, string message) => new(false, null, code, message);
}

public static class RuleEvaluator
{
    public static RuleResult Evaluate(JsonNode rule, JsonNode data)
    {
        try
        {
            return RuleResult.Success(EvalNode(rule, data, new Budget(), 1));
        }
        catch (RuleException e)
        {
            return RuleResult.Failure(e.Code, e.Message);
        }
        catch (RuleFormatException e)
        {
            return RuleResult.Failure(RuleErrorCodes.InvalidDefinition, e.Message);
        }
        catch (OverflowException)
        {
            // System.Decimal throws where decimal.js rounds at precision 29; both report
            // decimal_overflow instead of diverging (see the parity research doc).
            return RuleResult.Failure(RuleErrorCodes.DecimalOverflow, "decimal overflow");
        }
    }

    private sealed class Budget
    {
        public int Nodes;
    }

    private static RuleException Fail(string code, string message) => new(code, message);

    private static RuleValue EvalNode(JsonNode node, JsonNode data, Budget budget, int depth)
    {
        // The ADR-0007 caps are enforced during evaluation too, so the shared corpus can pin
        // the boundary; the browser counts identically (web/src/rules/evaluator.ts).
        budget.Nodes++;
        if (depth > RuleAst.MaxDepth)
            throw Fail(RuleErrorCodes.TooDeep, $"expression is too deep (max {RuleAst.MaxDepth})");
        if (budget.Nodes > RuleAst.MaxNodes)
            throw Fail(RuleErrorCodes.TooManyNodes, $"expression has too many nodes (max {RuleAst.MaxNodes})");

        if (node is not JsonObject n)
            throw Fail(RuleErrorCodes.InvalidDefinition, "rule node must be an object");
        if (n.TryGetPropertyValue("lit", out var lit))
            return RuleValues.Parse(lit);
        if (n.TryGetPropertyValue("field", out var field))
        {
            if (field is not JsonValue fv || fv.TryGetValue<string>(out var path) != true)
                throw Fail(RuleErrorCodes.InvalidDefinition, "field must be a string");
            return ResolveField(data, path);
        }
        if (n.TryGetPropertyValue("op", out var op))
        {
            if (op is not JsonValue ov || ov.TryGetValue<string>(out var opName) != true)
                throw Fail(RuleErrorCodes.InvalidDefinition, "op must be a string");
            if (!n.TryGetPropertyValue("args", out var args) || args is not JsonArray argArray)
                throw Fail(RuleErrorCodes.InvalidDefinition, $"op \"{opName}\" requires an args array");
            return EvalOp(opName, argArray, data, budget, depth);
        }
        throw Fail(RuleErrorCodes.InvalidDefinition, "rule node must have lit, field or op");
    }

    // Intermediate path segments are plain JSON objects of tagged values; a
    // missing key, an untagged or tagged null, or traversal through null
    // yields null, while traversing through a scalar (tagged) value is an error.
    // A path over a Detail List row list projects the remaining segment over every row.
    private static RuleValue ResolveField(JsonNode data, string path)
    {
        // A Localised Text field is tagged as the flat keys `<key>.ar` and `<key>.en`
        // (ADR-0038), so a dotted path can name a key instead of a nested object.
        if (data is JsonObject whole && whole.TryGetPropertyValue(path, out var flat))
            return flat is null || RuleValues.IsNullValue(flat)
                ? new RuleValue.NullValue()
                : RuleValues.Parse(flat);
        return ResolvePath(data, path.Split('.'), 0, path);
    }

    private static RuleValue ResolvePath(JsonNode? current, string[] segments, int index, string path)
    {
        if (current is null || RuleValues.IsNullValue(current))
            return new RuleValue.NullValue();
        if (index >= segments.Length)
            return RuleValues.Parse(current);
        if (RuleValues.TagOf(current) is { } tag && current is JsonObject tagged)
        {
            if (tag == "list")
            {
                if (tagged["v"] is not JsonArray items)
                    throw Fail(RuleErrorCodes.InvalidDefinition, "list value must be an array");
                return new RuleValue.ListValue(
                    items.Select(item => ResolvePath(item, segments, index, path)).ToList());
            }
            if (tag == "row")
            {
                if (tagged["v"] is not JsonObject row)
                    throw Fail(RuleErrorCodes.InvalidDefinition, "row value must be an object");
                return ResolvePath(row, segments, index, path);
            }
            throw Fail(RuleErrorCodes.MissingField, $"cannot traverse field path \"{path}\" through a non-object");
        }
        if (current is not JsonObject obj)
            throw Fail(RuleErrorCodes.MissingField, $"cannot traverse field path \"{path}\" through a non-object");
        if (!obj.TryGetPropertyValue(segments[index], out var next))
            return new RuleValue.NullValue();
        return ResolvePath(next, segments, index + 1, path);
    }

    private static RuleValue EvalOp(string op, JsonArray args, JsonNode data, Budget budget, int depth)
    {
        if (op == "if")
        {
            // Branches are lazy: only the taken branch is evaluated.
            if (args.Count != 3)
                throw Fail(RuleErrorCodes.Arity, "op \"if\" requires exactly 3 args");
            var cond = EvalNode(args[0]!, data, budget, depth + 1);
            return EvalNode(RuleFunctions.AsBool(cond) ? args[1]! : args[2]!, data, budget, depth + 1);
        }

        // Strict like and/or: every argument is evaluated before the function runs.
        var values = args.Select(a => EvalNode(a!, data, budget, depth + 1)).ToList();
        if (!RuleFunctions.TryGet(op, out var function))
            throw Fail(RuleErrorCodes.MissingFunction, $"unknown op: {op}");
        if (function.Arity is { } arity && values.Count != arity)
            throw Fail(RuleErrorCodes.Arity, $"op \"{op}\" requires exactly {arity} arg{(arity == 1 ? string.Empty : "s")}");
        return function.Invoke(values);
    }
}
