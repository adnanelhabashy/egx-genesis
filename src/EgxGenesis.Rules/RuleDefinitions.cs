using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace EgxGenesis.Rules;

public enum RuleKind
{
    Visibility,
    Required,
    Calculation,
}

public sealed record RuleTestCase(string Name, JsonObject Data, RuleExpectation Expect);

public sealed record RuleExpectation(RuleValue? Value, bool IsError);

/// <summary>
/// A Rule Definition: a typed condition and action for Form behaviour (ADR-0007). The
/// visual editor writes this JSON; the TypeScript and .NET evaluators both read it, so the
/// JSON is the single source of truth. Tests carry the browser evaluator's result and
/// Publish re-runs them here.
/// </summary>
public sealed record RuleDefinition(
    string Key,
    string? Name,
    RuleKind Kind,
    string Target,
    JsonNode Expression,
    IReadOnlyList<RuleTestCase> Tests);

public static partial class RuleDefinitions
{
    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9._-]*$", RegexOptions.CultureInvariant)]
    private static partial Regex KeyPattern();

    /// <summary>Parses and structurally validates a Form's <c>rules</c> array.</summary>
    public static (IReadOnlyList<RuleDefinition> Rules, IReadOnlyList<string> Errors) Parse(
        JsonNode? rules, IReadOnlyCollection<string> fields,
        IReadOnlyDictionary<string, string>? componentTypes = null,
        IReadOnlyCollection<string>? allowedFunctions = null)
    {
        var errors = new List<string>();
        var parsed = new List<RuleDefinition>();
        if (rules is null)
            return (parsed, errors);
        if (rules is not JsonArray array)
            return (parsed, ["rules must be an array"]);

        var keys = new HashSet<string>(StringComparer.Ordinal);
        for (var index = 0; index < array.Count; index++)
        {
            var path = $"rules[{index}]";
            if (array[index] is not JsonObject rule)
            {
                errors.Add($"{path} must be an object");
                continue;
            }
            if (rule["key"] is not JsonValue keyValue || keyValue.TryGetValue<string>(out var key) != true
                || !KeyPattern().IsMatch(key))
            {
                errors.Add($"{path}.key must start with a letter or digit and contain only letters, digits, dot, underscore or dash");
                continue;
            }
            if (!keys.Add(key))
                errors.Add($"{path}.key \"{key}\" is used by more than one Rule");

            var name = rule["name"] is JsonValue nameValue && nameValue.TryGetValue<string>(out var label)
                && !string.IsNullOrWhiteSpace(label) ? label : null;
            var kind = rule["kind"] is JsonValue kindValue && kindValue.TryGetValue<string>(out var kindText)
                ? kindText switch
                {
                    "visibility" => (RuleKind?)RuleKind.Visibility,
                    "required" => RuleKind.Required,
                    "calculation" => RuleKind.Calculation,
                    _ => null,
                }
                : null;
            if (kind is null)
            {
                errors.Add($"{path}.kind must be visibility, required or calculation");
                continue;
            }

            if (rule["target"] is not JsonValue targetValue || targetValue.TryGetValue<string>(out var target) != true
                || !fields.Contains(target))
            {
                errors.Add($"{path}.target must be a field on this Form");
                continue;
            }
            if (kind == RuleKind.Calculation && componentTypes is not null && IsGridChildTarget(target, componentTypes))
                errors.Add($"{path}.target \"{target}\" must be a header field, not a datagrid child");
            else if (kind == RuleKind.Calculation && componentTypes is not null
                && componentTypes.TryGetValue(target, out var componentType)
                && componentType is not ("number" or "integer"))
                errors.Add($"{path}.target \"{target}\" must be a number field for a calculation");

            var expression = rule["expression"];
            if (expression is null)
            {
                errors.Add($"{path}.expression is required");
                continue;
            }
            errors.AddRange(RuleAst.Validate(expression, fields, allowedFunctions)
                .Select(error => $"{path}.{error}"));

            if (kind == RuleKind.Calculation && FieldKeys(expression).Contains(target))
                errors.Add($"{path}: calculation \"{key}\" reads its own target \"{target}\"");

            var tests = ParseTests(rule["tests"], path, errors);
            if (tests.Count == 0)
                errors.Add($"{path}: a Rule needs at least one test case");
            else if (tests.All(test => test.Expect.IsError))
                errors.Add($"{path}: a Rule needs a test case that produces a value");

            parsed.Add(new RuleDefinition(key, name, kind.Value, target, expression, tests));
        }

        foreach (var duplicate in parsed.Where(rule => rule.Kind == RuleKind.Calculation)
                     .GroupBy(rule => rule.Target, StringComparer.Ordinal)
                     .Where(group => group.Count() > 1))
            errors.Add($"more than one calculation targets \"{duplicate.Key}\"");

        errors.AddRange(CalculationCycles(parsed));
        return (parsed, errors);
    }

    private static bool IsGridChildTarget(string target, IReadOnlyDictionary<string, string> componentTypes)
    {
        var dot = target.IndexOf('.');
        return dot > 0 && componentTypes.TryGetValue(target[..dot], out var prefix) && prefix == "datagrid";
    }

    private static List<RuleTestCase> ParseTests(JsonNode? tests, string path, List<string> errors)
    {
        var parsed = new List<RuleTestCase>();
        if (tests is not JsonArray array)
        {
            errors.Add($"{path}.tests must be an array");
            return parsed;
        }
        for (var index = 0; index < array.Count; index++)
        {
            var testPath = $"{path}.tests[{index}]";
            if (array[index] is not JsonObject test)
            {
                errors.Add($"{testPath} must be an object");
                continue;
            }
            var name = test["name"] is JsonValue nameValue && nameValue.TryGetValue<string>(out var label)
                ? label : $"case {index + 1}";
            if (test["data"] is not JsonObject data)
            {
                errors.Add($"{testPath}.data must be an object of tagged values");
                continue;
            }
            foreach (var (key, value) in data)
            {
                try
                {
                    RuleValues.Parse(value);
                }
                catch (RuleFormatException exception)
                {
                    errors.Add($"{testPath}.data.{key}: {exception.Message}");
                }
            }
            if (test["expect"] is not JsonObject expect)
            {
                errors.Add($"{testPath}.expect must be an object");
                continue;
            }
            var hasValue = expect.ContainsKey("value");
            var hasError = expect["error"] is JsonValue errorValue && errorValue.TryGetValue<bool>(out var isError) && isError;
            if (hasValue == hasError)
            {
                errors.Add($"{testPath}.expect must have exactly one of value or error");
                continue;
            }
            if (hasError)
            {
                parsed.Add(new RuleTestCase(name, data, new RuleExpectation(null, true)));
                continue;
            }
            try
            {
                parsed.Add(new RuleTestCase(name, data, new RuleExpectation(RuleValues.Parse(expect["value"]), false)));
            }
            catch (RuleFormatException exception)
            {
                errors.Add($"{testPath}.expect.value: {exception.Message}");
            }
        }
        return parsed;
    }

    /// <summary>Re-runs every Rule's test cases through the .NET evaluator. The recorded
    /// expectations come from the browser evaluator, so a mismatch is evaluator
    /// disagreement and Publish blocks the Release (ADR-0007).</summary>
    public static IReadOnlyList<string> RunTests(IReadOnlyList<RuleDefinition> rules)
    {
        var errors = new List<string>();
        foreach (var rule in rules)
        {
            foreach (var test in rule.Tests)
            {
                var result = RuleEvaluator.Evaluate(rule.Expression, test.Data);
                var label = $"rule \"{rule.Key}\" test \"{test.Name}\"";
                if (test.Expect.IsError)
                {
                    if (result.Ok)
                        errors.Add($"{label}: expected a rule error, but the .NET evaluator returned a value");
                    continue;
                }
                if (!result.Ok)
                {
                    errors.Add($"{label}: the .NET evaluator errored ({result.Message}) where the browser recorded a value");
                    continue;
                }
                if (rule.Kind is RuleKind.Visibility or RuleKind.Required && result.Value is not RuleValue.BoolValue)
                {
                    errors.Add($"{label}: a {KindName(rule.Kind)} condition must produce a boolean");
                    continue;
                }
                if (rule.Kind == RuleKind.Calculation && result.Value is not (RuleValue.DecimalValue or RuleValue.NullValue))
                {
                    errors.Add($"{label}: a calculation must produce a decimal or null");
                    continue;
                }
                var expected = RuleValues.Canonical(test.Expect.Value!);
                var actual = RuleValues.Canonical(result.Value!);
                if (!string.Equals(expected, actual, StringComparison.Ordinal))
                    errors.Add($"{label}: evaluator disagreement (expected {expected}, got {actual})");
            }
        }
        return errors;
    }

    private static IEnumerable<string> CalculationCycles(IReadOnlyList<RuleDefinition> rules)
    {
        var calculations = rules.Where(rule => rule.Kind == RuleKind.Calculation)
            .GroupBy(rule => rule.Target, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.ToList(), StringComparer.Ordinal);
        if (calculations.Count == 0) yield break;

        var visiting = new HashSet<string>(StringComparer.Ordinal);
        var visited = new HashSet<string>(StringComparer.Ordinal);
        foreach (var rule in rules.Where(candidate => candidate.Kind == RuleKind.Calculation))
            foreach (var cycle in Visit(rule))
                yield return cycle;

        IEnumerable<string> Visit(RuleDefinition rule)
        {
            if (!visited.Add(rule.Key)) yield break;
            visiting.Add(rule.Key);
            foreach (var reference in FieldKeys(rule.Expression))
            {
                if (!calculations.TryGetValue(reference, out var writers)) continue;
                foreach (var writer in writers)
                {
                    if (visiting.Contains(writer.Key))
                    {
                        yield return $"rule \"{rule.Key}\": calculation cycle through \"{reference}\"";
                        continue;
                    }
                    foreach (var nested in Visit(writer)) yield return nested;
                }
            }
            visiting.Remove(rule.Key);
        }
    }

    private static HashSet<string> FieldKeys(JsonNode? node)
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);
        void Walk(JsonNode? current)
        {
            switch (current)
            {
                case JsonObject obj:
                    if (obj["field"] is JsonValue value && value.TryGetValue<string>(out var field))
                        keys.Add(field.Split('.')[0]);
                    foreach (var (_, child) in obj) Walk(child);
                    break;
                case JsonArray array:
                    foreach (var item in array) Walk(item);
                    break;
            }
        }
        Walk(node);
        return keys;
    }

    private static string KindName(RuleKind kind) => kind switch
    {
        RuleKind.Visibility => "visibility",
        RuleKind.Required => "required",
        _ => "calculation",
    };
}
