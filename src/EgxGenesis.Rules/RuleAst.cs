using System.Text.Json.Nodes;

namespace EgxGenesis.Rules;

/// <summary>
/// Structural validation of Rule JSON before Publish: known operators and fields, arity,
/// literal shapes, the ADR-0007 depth/node caps and the result-scale cap. Trusted functions
/// are validated against the same registry the evaluator uses, so an unregistered function
/// never ships.
/// </summary>
public static class RuleAst
{
    public const int MaxDepth = 32;
    public const int MaxNodes = 256;
    /// <summary>Form outputs are EGP money and rates: more than 8 decimals would be rounded
    /// away by storage, so a field-free expression must not produce more (issue #199).</summary>
    public const int MaxResultScale = 8;

    public static IReadOnlyList<string> Validate(JsonNode? expression, IReadOnlyCollection<string> fields,
        IReadOnlyCollection<string>? allowedFunctions = null)
    {
        var errors = new List<string>();
        var nodes = 0;
        Walk(expression, fields, allowedFunctions, 1, "expression", errors, ref nodes);
        return errors;
    }

    /// <summary>True when any node in the subtree is a <c>field</c> reference.</summary>
    public static bool ContainsField(JsonNode? node) => node switch
    {
        JsonObject o => o.ContainsKey("field") || o.Any(pair => ContainsField(pair.Value)),
        JsonArray a => a.Any(ContainsField),
        _ => false,
    };

    private static void Walk(JsonNode? node, IReadOnlyCollection<string> fields,
        IReadOnlyCollection<string>? allowedFunctions, int depth, string path,
        List<string> errors, ref int nodes)
    {
        nodes++;
        if (depth > MaxDepth)
        {
            errors.Add($"{path}: expression is too deep (max {MaxDepth})");
            return;
        }
        if (nodes > MaxNodes)
        {
            errors.Add($"{path}: expression has too many nodes (max {MaxNodes})");
            return;
        }
        if (node is not JsonObject expression)
        {
            errors.Add($"{path}: a Rule node must be an object");
            return;
        }

        var variants = new[] { "lit", "field", "op" }.Count(expression.ContainsKey);
        if (variants != 1)
        {
            errors.Add($"{path}: a Rule node must have exactly one of lit, field or op");
            return;
        }

        // A subtree without a field reference has one result at Publish; cap its scale here.
        if (!ContainsField(expression)) CheckScale(expression, path, errors);

        if (expression.ContainsKey("lit"))
        {
            try
            {
                RuleValues.Parse(expression["lit"]);
            }
            catch (RuleFormatException exception)
            {
                errors.Add($"{path}: {exception.Message}");
            }
            return;
        }

        if (expression.ContainsKey("field"))
        {
            if (expression["field"] is not JsonValue value || value.TryGetValue<string>(out var field) != true
                || string.IsNullOrEmpty(field))
            {
                errors.Add($"{path}: field must be a non-empty string");
                return;
            }
            var first = field.Split('.')[0];
            if (!fields.Contains(first))
                errors.Add($"{path}: \"{first}\" is not a field on this Form");
            return;
        }

        if (expression["op"] is not JsonValue opValue || opValue.TryGetValue<string>(out var op) != true)
        {
            errors.Add($"{path}: op must be a string");
            return;
        }
        if (expression["args"] is not JsonArray args)
        {
            errors.Add($"{path}: op \"{op}\" requires an args array");
            return;
        }
        if (op == "if")
        {
            if (args.Count != 3) errors.Add($"{path}: op \"if\" requires exactly 3 args");
        }
        else if (!RuleFunctions.TryGet(op, out var function))
        {
            errors.Add($"{path}: unknown op \"{op}\"");
        }
        else if (allowedFunctions is not null && !allowedFunctions.Contains(op))
        {
            errors.Add($"{path}: op \"{op}\" is not enabled for this Application");
        }
        else if (function.Arity is { } arity && args.Count != arity)
        {
            errors.Add($"{path}: op \"{op}\" requires exactly {arity} arg{(arity == 1 ? string.Empty : "s")}");
        }

        for (var index = 0; index < args.Count; index++)
            Walk(args[index], fields, allowedFunctions, depth + 1, $"{path}.args[{index}]", errors, ref nodes);
    }

    private static void CheckScale(JsonNode expression, string path, List<string> errors)
    {
        var result = RuleEvaluator.Evaluate(expression, new JsonObject());
        // A subtree that does not evaluate is already reported by the walk; cap only results.
        if (!result.Ok || result.Value is not RuleValue.DecimalValue value) return;
        var scale = (decimal.GetBits(value.V)[3] >> 16) & 0x7F;
        if (scale > MaxResultScale)
            errors.Add($"{path}: result scale {scale} exceeds {MaxResultScale}");
    }
}
