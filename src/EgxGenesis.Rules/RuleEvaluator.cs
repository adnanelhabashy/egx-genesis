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
        catch (RuleFormatException e)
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

    private static RuleException Fail(string message) => new(message);

    private static RuleValue EvalNode(JsonNode node, JsonNode data)
    {
        if (node is not JsonObject n)
            throw Fail("rule node must be an object");
        if (n.TryGetPropertyValue("lit", out var lit))
            return RuleValues.Parse(lit);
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

    // Intermediate path segments are plain JSON objects of tagged values; a
    // missing key, an untagged or tagged null, or traversal through null
    // yields null, while traversing through a scalar (tagged) value is an error.
    private static RuleValue ResolveField(JsonNode data, string path)
    {
        JsonNode? current = data;
        foreach (var segment in path.Split('.'))
        {
            if (current is null || RuleValues.IsNullValue(current))
                return new RuleValue.NullValue();
            if (current is not JsonObject obj || RuleValues.IsTagged(current))
                throw Fail($"cannot traverse field path \"{path}\" through a non-object");
            if (!obj.TryGetPropertyValue(segment, out var next))
                return new RuleValue.NullValue();
            current = next;
        }
        if (current is null)
            return new RuleValue.NullValue();
        return RuleValues.Parse(current);
    }

    private static RuleValue EvalOp(string op, JsonArray args, JsonNode data)
    {
        if (op == "if")
        {
            // Branches are lazy: only the taken branch is evaluated.
            if (args.Count != 3)
                throw Fail("op \"if\" requires exactly 3 args");
            var cond = EvalNode(args[0]!, data);
            return EvalNode(RuleFunctions.AsBool(cond) ? args[1]! : args[2]!, data);
        }

        // Strict like and/or: every argument is evaluated before the function runs.
        var values = args.Select(a => EvalNode(a!, data)).ToList();
        if (!RuleFunctions.TryGet(op, out var function))
            throw Fail($"unknown op: {op}");
        if (function.Arity is { } arity && values.Count != arity)
            throw Fail($"op \"{op}\" requires exactly {arity} arg{(arity == 1 ? string.Empty : "s")}");
        return function.Invoke(values);
    }
}
