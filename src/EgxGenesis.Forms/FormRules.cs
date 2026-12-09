using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using EgxGenesis.Rules;

namespace EgxGenesis.Forms;

public sealed record FormRuleError(string Field, string Message);

public sealed record FormRuleResult(JsonObject Data, IReadOnlyList<FormRuleError> Errors);

/// <summary>
/// Form Rules (ADR-0007, issue #71): visibility, conditional required and calculations
/// stored at the Form schema root. The visual editor writes the JSON; the browser adapter
/// applies it instantly and the server recomputes the same result to decide which fields a
/// submission really contains. Hidden fields are evaluated as null, so a child of a hidden
/// parent does not see stale data (#159).
/// </summary>
public static class FormRules
{
    private static readonly JsonObject NullTagged = new() { ["t"] = "null" };

    /// <summary>Publish validation: Rule structure, fields, AST caps and the .NET
    /// evaluator's agreement with the browser-recorded test expectations.</summary>
    public static IReadOnlyList<string> Validate(string content)
    {
        var (rules, errors) = Parse(content, out _);
        if (errors.Count > 0) return errors;
        return RuleDefinitions.RunTests(rules);
    }

    /// <summary>Recomputes a submission server-side. Returns the filtered/calculated data
    /// and any Rule errors; an error means nothing is stored (fail closed).</summary>
    public static FormRuleResult Apply(string content, JsonObject submitted)
    {
        var (rules, errors) = Parse(content, out var componentTypes);
        if (errors.Count > 0)
            return new FormRuleResult(new JsonObject(), [new FormRuleError("$", string.Join("; ", errors))]);
        // No Rules: nothing to recompute, and no reason to re-tag or reject field values.
        if (rules.Count == 0) return new FormRuleResult((JsonObject)submitted.DeepClone(), []);

        var tagged = TagData(submitted, componentTypes);
        if (tagged.Errors.Count > 0) return new FormRuleResult(new JsonObject(), tagged.Errors);

        var visibility = rules.Where(rule => rule.Kind == RuleKind.Visibility).ToList();
        var required = rules.Where(rule => rule.Kind == RuleKind.Required).ToList();
        var calculations = rules.Where(rule => rule.Kind == RuleKind.Calculation).ToList();
        var maxIterations = Math.Max(2, rules.Count + 1);

        var hidden = new HashSet<string>(StringComparer.Ordinal);
        JsonObject working = null!;
        var settled = false;
        for (var iteration = 0; iteration < maxIterations && !settled; iteration++)
        {
            working = (JsonObject)tagged.Data.DeepClone();
            foreach (var key in hidden) working[key] = NullTagged.DeepClone();

            if (!ApplyCalculations(calculations, working, hidden, out var calculationError))
                return new FormRuleResult(new JsonObject(), [calculationError!]);

            var nextHidden = new HashSet<string>(StringComparer.Ordinal);
            foreach (var rule in visibility)
            {
                var result = RuleEvaluator.Evaluate(rule.Expression, working);
                if (!result.Ok)
                    return Failed(rule.Key, result.Error!);
                if (result.Value is not RuleValue.BoolValue visibilityValue)
                    return Failed(rule.Key, "visibility condition must produce a boolean");
                if (!visibilityValue.V) nextHidden.Add(rule.Target);
            }

            settled = nextHidden.SetEquals(hidden);
            hidden = nextHidden;
        }
        if (!settled)
            return Failed("$", "visibility and calculations do not settle");

        foreach (var key in hidden) working[key] = NullTagged.DeepClone();

        foreach (var rule in required)
        {
            if (hidden.Contains(rule.Target)) continue;
            var result = RuleEvaluator.Evaluate(rule.Expression, working);
            if (!result.Ok)
                return Failed(rule.Key, result.Error!);
            if (result.Value is not RuleValue.BoolValue requiredValue)
                return Failed(rule.Key, "required condition must produce a boolean");
            if (!requiredValue.V) continue;
            var value = ParseTagged(working[rule.Target]);
            var type = componentTypes.TryGetValue(rule.Target, out var componentType) ? componentType : "textfield";
            if (value is null)
                return Failed(rule.Key, $"field \"{rule.Target}\" cannot be read");
            if (IsMissing(value, type))
                return new FormRuleResult(new JsonObject(),
                    [new FormRuleError(rule.Target, "Required.")]);
        }

        var data = (JsonObject)submitted.DeepClone();
        foreach (var key in hidden) data.Remove(key);
        foreach (var rule in calculations)
        {
            if (hidden.Contains(rule.Target)) continue;
            // Never keep a client-sent value for a calculated field, even when the result is null.
            data.Remove(rule.Target);
            if (ParseTagged(working[rule.Target]) is RuleValue.DecimalValue calculated)
                data[rule.Target] = calculated.V;
        }
        return new FormRuleResult(data, []);
    }

    private static (IReadOnlyList<RuleDefinition> Rules, IReadOnlyList<string> Errors) Parse(
        string content, out IReadOnlyDictionary<string, string> componentTypes)
    {
        componentTypes = FormioSchema.ComponentTypes(content);
        JsonNode? root;
        try
        {
            root = JsonNode.Parse(content, documentOptions: new JsonDocumentOptions { MaxDepth = 64 });
        }
        catch (JsonException)
        {
            return ([], ["rules: content is not valid JSON"]);
        }
        if (root is not JsonObject form)
            return ([], ["rules: a Form schema must be a JSON object"]);
        if (!form.TryGetPropertyValue("rules", out var rules) || rules is null)
            return ([], []);
        var (parsed, errors) = RuleDefinitions.Parse(rules, componentTypes.Keys.ToArray(), componentTypes);
        return (parsed, errors);
    }

    private static TaggedData TagData(JsonObject submitted, IReadOnlyDictionary<string, string> componentTypes)
    {
        var data = new JsonObject();
        var errors = new List<FormRuleError>();
        foreach (var (key, type) in componentTypes)
        {
            try
            {
                data[key] = RuleValues.ToJson(Tag(submitted[key], type));
            }
            catch (RuleFormatException exception)
            {
                errors.Add(new FormRuleError(key, exception.Message));
            }
        }
        return new TaggedData(data, errors);
    }

    private static RuleValue Tag(JsonNode? value, string componentType)
    {
        if (value is null) return new RuleValue.NullValue();
        if (value is JsonValue scalar && scalar.TryGetValue<string>(out var text) && text.Length == 0)
        {
            // Form.io submits an untouched text field as ""; the TypeScript tagger keeps
            // it as an empty string and only numeric/checkbox empties become null.
            return componentType is "number" or "integer"
                ? new RuleValue.NullValue()
                : new RuleValue.StringValue(string.Empty);
        }

        if (componentType is "number" or "integer")
        {
            if (value is JsonValue number && number.TryGetValue<decimal>(out var decimalNumber))
                return new RuleValue.DecimalValue(decimalNumber);
            if (value is JsonValue textValue && textValue.TryGetValue<string>(out var numberText)
                && RuleValues.TryParseDecimal(numberText, out var parsed))
                return new RuleValue.DecimalValue(parsed);
            throw new RuleFormatException("a number field must hold a number");
        }
        if (componentType == "checkbox")
        {
            if (value is JsonValue checkbox && checkbox.TryGetValue<bool>(out var boolean))
                return new RuleValue.BoolValue(boolean);
            throw new RuleFormatException("a checkbox field must hold a boolean");
        }
        if (componentType == "selectboxes")
        {
            var selected = new List<RuleValue>();
            if (value is JsonObject options)
            {
                foreach (var (option, checkedValue) in options)
                    if (checkedValue is JsonValue checkedNode && checkedNode.TryGetValue<bool>(out var isChecked) && isChecked)
                        selected.Add(new RuleValue.StringValue(option));
            }
            else if (value is JsonArray array)
            {
                foreach (var item in array)
                    if (item is JsonValue itemValue && itemValue.TryGetValue<string>(out var option))
                        selected.Add(new RuleValue.StringValue(option));
            }
            else
            {
                throw new RuleFormatException("a selectboxes field must hold its selected options");
            }
            return new RuleValue.ListValue(selected);
        }

        if (value is JsonValue stringValue && stringValue.TryGetValue<string>(out var stringText))
            return new RuleValue.StringValue(stringText);
        if (value is JsonValue numberValue && numberValue.TryGetValue<decimal>(out var numericText))
            return new RuleValue.StringValue(numericText.ToString(CultureInfo.InvariantCulture));
        if (value is JsonValue boolValue && boolValue.TryGetValue<bool>(out var boolText))
            return new RuleValue.BoolValue(boolText);
        throw new RuleFormatException($"cannot read a {componentType} field");
    }

    private static bool ApplyCalculations(IReadOnlyList<RuleDefinition> rules, JsonObject working,
        IReadOnlySet<string> hidden, out FormRuleError? error)
    {
        error = null;
        foreach (var rule in rules)
        {
            if (hidden.Contains(rule.Target))
            {
                working[rule.Target] = NullTagged.DeepClone();
                continue;
            }
            var result = RuleEvaluator.Evaluate(rule.Expression, working);
            if (!result.Ok)
            {
                error = new FormRuleError("$", $"rule \"{rule.Key}\": {result.Error}");
                return false;
            }
            // Null is a guarded "cannot compute yet" (an empty or hidden input): the field stays empty.
            if (result.Value is not (RuleValue.DecimalValue or RuleValue.NullValue))
            {
                error = new FormRuleError("$", $"rule \"{rule.Key}\": calculation must produce a decimal or null");
                return false;
            }
            working[rule.Target] = RuleValues.ToJson(result.Value);
        }
        return true;
    }

    private static RuleValue? ParseTagged(JsonNode? node)
    {
        try
        {
            return node is null ? new RuleValue.NullValue() : RuleValues.Parse(node);
        }
        catch (RuleFormatException)
        {
            return null;
        }
    }

    private static bool IsMissing(RuleValue value, string componentType) => value switch
    {
        RuleValue.NullValue => true,
        // Form.io treats an untouched Day input as empty (validationHarness semantics).
        RuleValue.StringValue text => componentType == "day"
            ? text.V == "00/00/0000" || string.IsNullOrWhiteSpace(text.V)
            : string.IsNullOrWhiteSpace(text.V),
        RuleValue.ListValue list => list.V.Count == 0,
        RuleValue.BoolValue boolean => componentType == "checkbox" && !boolean.V,
        _ => false,
    };

    private static FormRuleResult Failed(string rule, string message) =>
        new(new JsonObject(), [new FormRuleError("$", $"rule \"{rule}\": {message}")]);

    private sealed record TaggedData(JsonObject Data, IReadOnlyList<FormRuleError> Errors);
}
