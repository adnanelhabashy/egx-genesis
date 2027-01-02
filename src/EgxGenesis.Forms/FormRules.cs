using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using EgxGenesis.Rules;

namespace EgxGenesis.Forms;

public sealed record FormRuleError(string Field, string Message);

public sealed record FormRuleResult(JsonObject Data, IReadOnlyList<FormRuleError> Errors);

/// <summary>One effect error with a stable Rule error code; the shared effects corpus
/// (rules/effects-cases.json) compares {rule, code} and never the message.</summary>
public sealed record RuleEffectError(string Rule, string Code, string Message);

/// <summary>What the Rules decide for one submission. The browser adapter applies this
/// (web/src/rules/effects.ts); the server computes the same result to filter a write.
/// <see cref="Calculated"/> holds each visible calculation's tagged result, null when it
/// cannot compute yet.</summary>
public sealed record FormRuleEffects(
    IReadOnlySet<string> Hidden,
    IReadOnlySet<string> Required,
    IReadOnlyDictionary<string, JsonNode?> Calculated,
    IReadOnlyList<RuleEffectError> Errors);

/// <summary>A Publish warning, never a blocker: a visibility Rule can hide a field the Data
/// Model requires, which would make the Form impossible to submit (issue #199).</summary>
public sealed record FormPublishWarning(string Rule, string Field, string Code, string Message);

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
    public static IReadOnlyList<string> Validate(
        string content,
        IReadOnlyCollection<string>? allowedFunctions = null)
    {
        var (rules, errors) = Parse(content, out var componentTypes, out _, allowedFunctions);
        if (errors.Count > 0) return errors;
        return [.. UnknownColumns(rules, componentTypes), .. RuleDefinitions.RunTests(rules)];
    }

    // A column that is gone reads as null in every row, so sum(lines.amount) would quietly
    // become 0 and its own test cases would still agree. Checked at Publish only: a live
    // Release keeps accepting submissions.
    private static IEnumerable<string> UnknownColumns(
        IReadOnlyList<RuleDefinition> rules, IReadOnlyDictionary<string, string> componentTypes)
    {
        foreach (var rule in rules)
            foreach (var path in FieldPaths(rule.Expression).Distinct(StringComparer.Ordinal))
            {
                var segments = path.Split('.');
                if (segments.Length > 1
                    && componentTypes.TryGetValue(segments[0], out var type) && type == "datagrid"
                    && !componentTypes.ContainsKey($"{segments[0]}.{segments[1]}"))
                    yield return $"rule \"{rule.Key}\": \"{segments[1]}\" is not a column of \"{segments[0]}\" on this Form";
            }
    }

    private static IEnumerable<string> FieldPaths(JsonNode? node) => node switch
    {
        JsonObject o when o["field"] is JsonValue value && value.TryGetValue<string>(out var field) => [field],
        // A literal is data: a row in it may have a key called "field".
        JsonObject o => o.Where(pair => pair.Key != "lit").SelectMany(pair => FieldPaths(pair.Value)),
        JsonArray a => a.SelectMany(FieldPaths),
        _ => [],
    };

    /// <summary>Publish warnings when a visibility Rule can hide a field the Data Model
    /// requires. The Release validation result (#179) appends them; Publish never blocks.</summary>
    public static IReadOnlyList<FormPublishWarning> PublishWarnings(
        string content, IReadOnlyCollection<string> requiredDataModelFields)
    {
        var (rules, errors) = Parse(content, out _, out _);
        if (errors.Count > 0) return [];

        var warnings = new List<FormPublishWarning>();
        foreach (var rule in rules)
        {
            if (rule.Kind != RuleKind.Visibility || !requiredDataModelFields.Contains(rule.Target))
                continue;
            // A field-free expression is decidable now: a constant false never hides the field.
            // Anything else can hide it, so it warns (deny by default).
            if (!RuleAst.ContainsField(rule.Expression))
            {
                var result = RuleEvaluator.Evaluate(rule.Expression, new JsonObject());
                if (result.Ok && result.Value is RuleValue.BoolValue constant && !constant.V) continue;
            }
            warnings.Add(new FormPublishWarning(rule.Key, rule.Target, "hidden_required_field",
                $"Rule \"{rule.Key}\" can hide \"{rule.Target}\", which the Data Model requires"));
        }
        return warnings;
    }

    /// <summary>The Rules' decision for one submission, without deciding what to store.</summary>
    public static FormRuleEffects Effects(string content, JsonObject submitted)
    {
        var (rules, errors) = Parse(content, out var componentTypes, out var fields);
        if (errors.Count > 0) return FailedEffects(new FormRuleError("$", string.Join("; ", errors)));
        return Compute(rules, componentTypes, fields, submitted).Effects;
    }

    /// <summary>Recomputes a submission server-side. Returns the filtered/calculated data
    /// and any Rule errors; an error means nothing is stored (fail closed).</summary>
    public static FormRuleResult Apply(string content, JsonObject submitted)
    {
        var (rules, errors) = Parse(content, out var componentTypes, out var fields);
        if (errors.Count > 0)
            return new FormRuleResult(new JsonObject(), [new FormRuleError("$", string.Join("; ", errors))]);
        // No Rules: nothing to recompute, and no reason to re-tag or reject field values.
        if (rules.Count == 0) return new FormRuleResult((JsonObject)submitted.DeepClone(), []);

        var (effects, working) = Compute(rules, componentTypes, fields, submitted);
        if (effects.Errors.Count > 0)
            return new FormRuleResult(new JsonObject(),
                [.. effects.Errors.Select(error => new FormRuleError(error.Rule, $"rule \"{error.Rule}\": {error.Message}"))]);

        foreach (var rule in rules.Where(rule => rule.Kind == RuleKind.Required))
        {
            if (TryGridChildTarget(rule.Target, fields, out _, out _, out _))
            {
                foreach (var path in effects.Required.Where(path => IsSameChildTarget(path, rule.Target, fields))
                             .OrderBy(path => path, StringComparer.Ordinal))
                {
                    if (!TryParseRowPath(path, out var gridKey, out var index, out var childKey))
                        continue;
                    var cellValue = ParseTagged(CellNode(working!, gridKey, index, childKey));
                    var cellType = componentTypes.TryGetValue(rule.Target, out var childTypeName) ? childTypeName : "textfield";
                    if (cellValue is null)
                        return new FormRuleResult(new JsonObject(),
                            [new FormRuleError(path, $"rule \"{rule.Key}\": field \"{path}\" cannot be read")]);
                    if (IsMissing(cellValue, cellType))
                        return new FormRuleResult(new JsonObject(), [new FormRuleError(path, "Required.")]);
                }
                continue;
            }
            if (!effects.Required.Contains(rule.Target)) continue;
            var value = ParseTagged(working![rule.Target]);
            var type = componentTypes.TryGetValue(rule.Target, out var componentType) ? componentType : "textfield";
            if (value is null)
                return new FormRuleResult(new JsonObject(),
                    [new FormRuleError("$", $"rule \"{rule.Key}\": field \"{rule.Target}\" cannot be read")]);
            if (IsMissing(value, type))
                return new FormRuleResult(new JsonObject(),
                    [new FormRuleError(rule.Target, "Required.")]);
        }

        var data = (JsonObject)submitted.DeepClone();
        RemoveHiddenFromData(data, effects.Hidden);
        foreach (var (target, node) in effects.Calculated)
        {
            // Never keep a client-sent value for a calculated field, even when the result is null.
            data.Remove(target);
            if (ParseTagged(node) is RuleValue.DecimalValue calculated)
                data[target] = calculated.V;
        }
        return new FormRuleResult(data, []);
    }

    // The hide → null → settle → calculate → required loop. The browser runs the same one
    // (web/src/rules/effects.ts). Working is the settled snapshot the caller checks and stores.
    private static (FormRuleEffects Effects, JsonObject? Working) Compute(
        IReadOnlyList<RuleDefinition> rules,
        IReadOnlyDictionary<string, string> componentTypes,
        IReadOnlyDictionary<string, FieldSpec> fields,
        JsonObject submitted)
    {
        if (rules.Count == 0)
            return (new FormRuleEffects(Set(), Set(), new Dictionary<string, JsonNode?>(), []), null);

        var tagged = TagData(submitted, fields);
        if (tagged.Errors.Count > 0) return (FailedEffects([.. tagged.Errors]), null);

        var errors = new List<RuleEffectError>();
        var visibility = rules.Where(rule => rule.Kind == RuleKind.Visibility).ToList();
        var required = rules.Where(rule => rule.Kind == RuleKind.Required).ToList();
        var calculations = rules.Where(rule => rule.Kind == RuleKind.Calculation).ToList();
        var maxIterations = Math.Max(2, rules.Count + 1);

        var hidden = Set();
        JsonObject? working = null;
        var settled = false;
        for (var iteration = 0; iteration < maxIterations && !settled; iteration++)
        {
            working = (JsonObject)tagged.Data.DeepClone();
            ApplyHiddenToWorking(working, hidden);

            if (!ApplyCalculations(calculations, working, hidden, errors))
                return (WithErrors(errors), working);

            var nextHidden = Set();
            foreach (var rule in visibility)
            {
                if (!EvaluateVisibility(rule, working, fields, nextHidden, errors))
                    return (WithErrors(errors), working);
            }

            settled = nextHidden.SetEquals(hidden);
            hidden = nextHidden;
        }
        if (!settled)
        {
            errors.Add(new RuleEffectError("$", RuleErrorCodes.InvalidDefinition,
                "visibility and calculations do not settle"));
            return (WithErrors(errors), working);
        }

        ApplyHiddenToWorking(working!, hidden);

        var conditionallyRequired = Set();
        foreach (var rule in required)
        {
            if (!EvaluateRequired(rule, working!, fields, hidden, conditionallyRequired, errors))
                return (WithErrors(hidden, conditionallyRequired, errors), working);
        }

        var calculated = new Dictionary<string, JsonNode?>(StringComparer.Ordinal);
        foreach (var rule in calculations)
        {
            if (hidden.Contains(rule.Target)) continue;
            calculated[rule.Target] = working![rule.Target]?.DeepClone();
        }

        return (new FormRuleEffects(hidden, conditionallyRequired, calculated, []), working);
    }

    private static HashSet<string> Set() => new(StringComparer.Ordinal);

    // A failing computation reports exactly the parts the browser has settled at that point.
    private static FormRuleEffects WithErrors(List<RuleEffectError> errors) =>
        new(Set(), Set(), new Dictionary<string, JsonNode?>(), errors);

    private static FormRuleEffects WithErrors(
        IReadOnlySet<string> hidden, IReadOnlySet<string> required, List<RuleEffectError> errors) =>
        new(hidden, required, new Dictionary<string, JsonNode?>(), errors);

    private static FormRuleEffects FailedEffects(params FormRuleError[] errors) =>
        new(Set(), Set(), new Dictionary<string, JsonNode?>(),
            [.. errors.Select(error => new RuleEffectError(error.Field, RuleErrorCodes.InvalidDefinition, error.Message))]);

    private static (IReadOnlyList<RuleDefinition> Rules, IReadOnlyList<string> Errors) Parse(
        string content, out IReadOnlyDictionary<string, string> componentTypes,
        out IReadOnlyDictionary<string, FieldSpec> fields,
        IReadOnlyCollection<string>? allowedFunctions = null)
    {
        componentTypes = FormioSchema.ComponentTypes(content);
        fields = new Dictionary<string, FieldSpec>(StringComparer.Ordinal);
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
        fields = FieldSpecs(form);
        if (!form.TryGetPropertyValue("rules", out var rules) || rules is null)
            return ([], []);
        var (parsed, errors) = RuleDefinitions.Parse(rules, componentTypes.Keys.ToArray(), componentTypes,
            allowedFunctions);
        return (parsed, errors);
    }

    private static IReadOnlyDictionary<string, FieldSpec> FieldSpecs(JsonObject form)
    {
        var specs = new Dictionary<string, FieldSpec>(StringComparer.Ordinal);
        CollectFieldSpecs(form["components"], specs);
        return specs;
    }

    private static void CollectFieldSpecs(JsonNode? node, Dictionary<string, FieldSpec> specs)
    {
        switch (node)
        {
            case JsonObject component:
                var type = component["type"] is JsonValue typeValue && typeValue.TryGetValue<string>(out var name)
                    ? name : null;
                var key = component["key"] is JsonValue keyValue && keyValue.TryGetValue<string>(out var text)
                    && text.Trim().Length > 0 ? text : null;
                if (type == "datagrid" && key is not null)
                {
                    specs[key] = new FieldSpec(type, false, GridChildren(component["components"]));
                    return;
                }
                if (type is not null && key is not null && !FormioSchema.IsLayout(type))
                    specs[key] = new FieldSpec(type,
                        type == "day" && FormioSetting.Flag(component["dayFirst"]), null);
                foreach (var (_, value) in component)
                    CollectFieldSpecs(value, specs);
                break;
            case JsonArray array:
                foreach (var item in array)
                    CollectFieldSpecs(item, specs);
                break;
        }
    }

    private static IReadOnlyList<GridChild> GridChildren(JsonNode? node)
    {
        var children = new List<GridChild>();
        if (node is not JsonArray array) return children;
        foreach (var item in array)
        {
            if (item is not JsonObject child) continue;
            var type = child["type"] is JsonValue typeValue && typeValue.TryGetValue<string>(out var name)
                ? name : null;
            var key = child["key"] is JsonValue keyValue && keyValue.TryGetValue<string>(out var text)
                && text.Trim().Length > 0 ? text : null;
            if (type is null || key is null || FormioSchema.IsLayout(type)) continue;
            children.Add(new GridChild(key, type, type == "day" && FormioSetting.Flag(child["dayFirst"])));
        }
        return children;
    }

    private static TaggedData TagData(JsonObject submitted, IReadOnlyDictionary<string, FieldSpec> fields)
    {
        var data = new JsonObject();
        var errors = new List<FormRuleError>();
        foreach (var (key, spec) in fields)
        {
            try
            {
                // A Localised Text field is one record value but two tagged strings for Rules
                // (ADR-0038): key.ar and key.en. tagFormData makes the same pair.
                if (spec.Type == "localisedText")
                {
                    var pair = submitted[key] as JsonObject;
                    data[$"{key}.ar"] = RuleValues.ToJson(Tag(pair?["ar"], "textfield", false));
                    data[$"{key}.en"] = RuleValues.ToJson(Tag(pair?["en"], "textfield", false));
                    continue;
                }
                data[key] = RuleValues.ToJson(TagField(submitted[key], spec));
            }
            catch (RuleFormatException exception)
            {
                errors.Add(new FormRuleError(key, exception.Message));
            }
        }
        return new TaggedData(data, errors);
    }

    private static RuleValue TagField(JsonNode? value, FieldSpec spec) =>
        spec.Type == "datagrid" ? TagRows(value, spec.Children ?? []) : Tag(value, spec.Type, spec.DayFirst);

    private static RuleValue TagRows(JsonNode? value, IReadOnlyList<GridChild> children)
    {
        if (value is null) return new RuleValue.NullValue();
        if (value is not JsonArray rows)
            throw new RuleFormatException("a datagrid field must hold an array of rows");
        var tagged = new List<RuleValue>(rows.Count);
        foreach (var row in rows)
        {
            if (row is not JsonObject obj)
                throw new RuleFormatException("a datagrid row must be an object");
            var cells = new Dictionary<string, RuleValue>(StringComparer.Ordinal);
            foreach (var child in children)
                cells[child.Key] = child.Type == "localisedText"
                    ? TagLocalisedCell(obj[child.Key] as JsonObject)
                    : Tag(obj[child.Key], child.Type, child.DayFirst);
            tagged.Add(new RuleValue.RowValue(cells));
        }
        return new RuleValue.ListValue(tagged);
    }

    private static RuleValue TagLocalisedCell(JsonObject? pair) =>
        new RuleValue.RowValue(new Dictionary<string, RuleValue>(StringComparer.Ordinal)
        {
            ["ar"] = Tag(pair?["ar"], "textfield", false),
            ["en"] = Tag(pair?["en"], "textfield", false),
        });

    private static RuleValue Tag(JsonNode? value, string componentType, bool dayFirst)
    {
        if (value is null) return new RuleValue.NullValue();
        if (value is JsonValue scalar && scalar.TryGetValue<string>(out var text) && text.Length == 0)
        {
            // Form.io submits an untouched text field as ""; the TypeScript tagger keeps
            // it as an empty string and only numeric, checkbox and calendar empties become null.
            return componentType is "number" or "integer" or "stars" or "day" or "datetime"
                ? new RuleValue.NullValue()
                : new RuleValue.StringValue(string.Empty);
        }

        if (componentType == "day")
        {
            if (value is JsonValue dayValue && dayValue.TryGetValue<string>(out var dayText))
            {
                if (dayText == "00/00/0000") return new RuleValue.NullValue();
                if (FormioValidation.TryParseDay(dayText, dayFirst, out var day))
                    return new RuleValue.DateValue(day);
            }
            throw new RuleFormatException("a day field must hold a calendar date");
        }
        if (componentType == "datetime")
        {
            if (value is JsonValue atValue && atValue.TryGetValue<string>(out var timestamp)
                && FormioValidation.TryParseDateTime(timestamp, out var at))
                return new RuleValue.DateTimeValue(at.ToUniversalTime());
            throw new RuleFormatException("a datetime field must hold a date-time with a UTC offset");
        }

        if (componentType is "number" or "integer" or "stars")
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

    private static bool EvaluateVisibility(RuleDefinition rule, JsonObject working,
        IReadOnlyDictionary<string, FieldSpec> fields, HashSet<string> nextHidden, List<RuleEffectError> errors)
    {
        if (!TryGridChildTarget(rule.Target, fields, out var gridKey, out var childKey, out _))
        {
            var result = RuleEvaluator.Evaluate(rule.Expression, working);
            if (!result.Ok)
            {
                errors.Add(new RuleEffectError(rule.Key, result.Code!, result.Message!));
                return false;
            }
            if (result.Value is not RuleValue.BoolValue visibilityValue)
            {
                errors.Add(new RuleEffectError(rule.Key, RuleErrorCodes.Type,
                    "visibility condition must produce a boolean"));
                return false;
            }
            if (!visibilityValue.V) nextHidden.Add(rule.Target);
            return true;
        }
        var children = fields[gridKey].Children ?? [];
        for (var index = 0; index < RowCount(working, gridKey); index++)
        {
            var result = EvaluateRow(rule.Expression, working, gridKey, index, children);
            if (!result.Ok)
            {
                errors.Add(new RuleEffectError(rule.Key, result.Code!, result.Message!));
                return false;
            }
            if (result.Value is not RuleValue.BoolValue visibilityValue)
            {
                errors.Add(new RuleEffectError(rule.Key, RuleErrorCodes.Type,
                    "visibility condition must produce a boolean"));
                return false;
            }
            if (!visibilityValue.V) nextHidden.Add(RowPath(gridKey, index, childKey));
        }
        return true;
    }

    private static bool EvaluateRequired(RuleDefinition rule, JsonObject working,
        IReadOnlyDictionary<string, FieldSpec> fields, IReadOnlySet<string> hidden,
        HashSet<string> required, List<RuleEffectError> errors)
    {
        if (TryGridChildTarget(rule.Target, fields, out var gridKey, out var childKey, out _))
        {
            if (hidden.Contains(gridKey))
                return true;
            var children = fields[gridKey].Children ?? [];
            for (var index = 0; index < RowCount(working, gridKey); index++)
            {
                var path = RowPath(gridKey, index, childKey);
                if (hidden.Contains(path))
                    continue;
                var result = EvaluateRow(rule.Expression, working, gridKey, index, children);
                if (!result.Ok)
                {
                    errors.Add(new RuleEffectError(rule.Key, result.Code!, result.Message!));
                    return false;
                }
                if (result.Value is not RuleValue.BoolValue requiredValue)
                {
                    errors.Add(new RuleEffectError(rule.Key, RuleErrorCodes.Type,
                        "required condition must produce a boolean"));
                    return false;
                }
                if (requiredValue.V) required.Add(path);
            }
            return true;
        }
        if (hidden.Contains(rule.Target))
            return true;
        var headerResult = RuleEvaluator.Evaluate(rule.Expression, working);
        if (!headerResult.Ok)
        {
            errors.Add(new RuleEffectError(rule.Key, headerResult.Code!, headerResult.Message!));
            return false;
        }
        if (headerResult.Value is not RuleValue.BoolValue requiredValueHeader)
        {
            errors.Add(new RuleEffectError(rule.Key, RuleErrorCodes.Type,
                "required condition must produce a boolean"));
            return false;
        }
        if (requiredValueHeader.V) required.Add(rule.Target);
        return true;
    }

    private static RuleResult EvaluateRow(JsonNode expression, JsonObject working, string gridKey,
        int index, IReadOnlyList<GridChild> children)
    {
        var saved = new Dictionary<string, JsonNode?>(StringComparer.Ordinal);
        void Set(string key, JsonNode? value)
        {
            if (!saved.ContainsKey(key))
                saved[key] = working[key]?.DeepClone();
            working[key] = value;
        }
        foreach (var child in children)
        {
            var path = $"{gridKey}.{child.Key}";
            var cell = CellNode(working, gridKey, index, child.Key);
            Set(path, (cell ?? NullTagged).DeepClone());
            if (child.Type == "localisedText")
            {
                Set($"{path}.ar", LocalisedCell(cell, "ar").DeepClone());
                Set($"{path}.en", LocalisedCell(cell, "en").DeepClone());
            }
        }
        try
        {
            return RuleEvaluator.Evaluate(expression, working);
        }
        finally
        {
            foreach (var (key, value) in saved)
            {
                if (value is null) working.Remove(key);
                else working[key] = value;
            }
        }
    }

    private static JsonNode LocalisedCell(JsonNode? cell, string language) =>
        cell is JsonObject row && row["t"]?.GetValue<string>() == "row"
        && row["v"] is JsonObject pair && pair.TryGetPropertyValue(language, out var value) && value is not null
            ? value
            : NullTagged;

    private static void ApplyHiddenToWorking(JsonObject working, IReadOnlySet<string> hidden)
    {
        foreach (var key in hidden)
        {
            if (TryParseRowPath(key, out var gridKey, out var index, out var childKey))
            {
                if (working[gridKey] is JsonObject list && list["v"] is JsonArray rows
                    && index >= 0 && index < rows.Count && rows[index] is JsonObject row
                    && row["t"]?.GetValue<string>() == "row" && row["v"] is JsonObject cells)
                    cells[childKey] = NullTagged.DeepClone();
            }
            else
            {
                working[key] = NullTagged.DeepClone();
            }
        }
    }

    private static void RemoveHiddenFromData(JsonObject data, IReadOnlySet<string> hidden)
    {
        foreach (var key in hidden)
        {
            if (TryParseRowPath(key, out var gridKey, out var index, out var childKey))
            {
                if (data[gridKey] is JsonArray rows && index >= 0 && index < rows.Count
                    && rows[index] is JsonObject row)
                    row.Remove(childKey);
            }
            else
            {
                data.Remove(key);
            }
        }
    }

    private static JsonNode? CellNode(JsonObject working, string gridKey, int index, string childKey)
    {
        if (working[gridKey] is not JsonObject list || list["t"]?.GetValue<string>() != "list")
            return null;
        if (list["v"] is not JsonArray rows || index < 0 || index >= rows.Count)
            return null;
        if (rows[index] is not JsonObject row || row["t"]?.GetValue<string>() != "row")
            return null;
        return row["v"] is JsonObject cells && cells.TryGetPropertyValue(childKey, out var cell) ? cell : null;
    }

    private static int RowCount(JsonObject working, string gridKey) =>
        working[gridKey] is JsonObject list && list["t"]?.GetValue<string>() == "list"
        && list["v"] is JsonArray rows ? rows.Count : 0;

    private static bool TryGridChildTarget(string target, IReadOnlyDictionary<string, FieldSpec> fields,
        out string gridKey, out string childKey, out GridChild child)
    {
        gridKey = childKey = string.Empty;
        child = null!;
        foreach (var (key, spec) in fields)
        {
            if (spec.Type != "datagrid" || spec.Children is null) continue;
            if (target.Length <= key.Length + 1 || !target.StartsWith(key + ".", StringComparison.Ordinal))
                continue;
            var candidate = target[(key.Length + 1)..];
            foreach (var item in spec.Children)
                if (item.Key == candidate)
                {
                    gridKey = key;
                    childKey = candidate;
                    child = item;
                    return true;
                }
        }
        return false;
    }

    private static bool IsSameChildTarget(string path, string target, IReadOnlyDictionary<string, FieldSpec> fields) =>
        TryParseRowPath(path, out var gridKey, out _, out var childKey)
        && target == $"{gridKey}.{childKey}";

    private static string RowPath(string gridKey, int index, string childKey) =>
        $"{gridKey}[{index.ToString(CultureInfo.InvariantCulture)}].{childKey}";

    private static bool TryParseRowPath(string path, out string gridKey, out int index, out string childKey)
    {
        gridKey = childKey = string.Empty;
        index = -1;
        var open = path.IndexOf('[');
        var close = open >= 0 ? path.IndexOf(']', open + 1) : -1;
        if (open <= 0 || close < open + 2 || close + 1 >= path.Length || path[close + 1] != '.')
            return false;
        if (!int.TryParse(path[(open + 1)..close], NumberStyles.None, CultureInfo.InvariantCulture, out index))
            return false;
        gridKey = path[..open];
        childKey = path[(close + 2)..];
        return childKey.Length > 0;
    }

    private static bool ApplyCalculations(IReadOnlyList<RuleDefinition> rules, JsonObject working,
        IReadOnlySet<string> hidden, List<RuleEffectError> errors)
    {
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
                errors.Add(new RuleEffectError(rule.Key, result.Code!, result.Message!));
                return false;
            }
            // Null is a guarded "cannot compute yet" (an empty or hidden input): the field stays empty.
            if (result.Value is not (RuleValue.DecimalValue or RuleValue.NullValue))
            {
                errors.Add(new RuleEffectError(rule.Key, RuleErrorCodes.Type,
                    "calculation must produce a decimal or null"));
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
        RuleValue.RowValue row when componentType == "localisedText" =>
            row.V.Values.All(language => language switch
            {
                RuleValue.NullValue => true,
                RuleValue.StringValue text => string.IsNullOrWhiteSpace(text.V),
                _ => false,
            }),
        // Form.io treats an untouched Day input as empty (validationHarness semantics).
        RuleValue.StringValue text => componentType == "day"
            ? text.V == "00/00/0000" || string.IsNullOrWhiteSpace(text.V)
            : string.IsNullOrWhiteSpace(text.V),
        RuleValue.ListValue list => list.V.Count == 0,
        RuleValue.BoolValue boolean => componentType == "checkbox" && !boolean.V,
        _ => false,
    };

    private sealed record FieldSpec(string Type, bool DayFirst, IReadOnlyList<GridChild>? Children = null);

    private sealed record GridChild(string Key, string Type, bool DayFirst);

    private sealed record TaggedData(JsonObject Data, IReadOnlyList<FormRuleError> Errors);
}
