using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace EgxGenesis.Forms;

public sealed record FormValidationError(string Key, string Rule);

/// <summary>Evaluates the Form.io validation subset from ADR-0017.</summary>
public static class FormioValidation
{
    private static readonly TimeSpan PatternTimeout = TimeSpan.FromSeconds(1);
    private static readonly Regex Email =
        new("""^(([^<>()[\]\\.,;:\s@"]+(\.[^<>()[\]\\.,;:\s@"]+)*)|(".+"))@((\[[0-9]{1,3}\.[0-9]{1,3}\.[0-9]{1,3}\.[0-9]{1,3}])|(([a-zA-Z\-0-9]+\.)+[a-zA-Z]{2,}))$""",
            RegexOptions.CultureInvariant | RegexOptions.ECMAScript, PatternTimeout);
    private static readonly Regex UtcOffsetAtEnd =
        new(@"(Z|[+-]\d{2}:\d{2})$", RegexOptions.CultureInvariant);

    /// <summary>Returns the canonical Form.io validation rule keys that failed.</summary>
    public static IReadOnlyList<string> Validate(JsonNode? component, JsonNode? value)
    {
        if (component is not JsonObject schema)
            throw new ArgumentException("Expected a Form.io component object.", nameof(component));

        var errors = new SortedSet<string>(StringComparer.Ordinal);
        var type = schema["type"]?.GetValue<string>();
        var settings = schema["validate"] as JsonObject;
        var text = value is JsonValue scalar && scalar.TryGetValue<string>(out var str) ? str : null;

        if (FormioSetting.Flag(settings, "required") && !HasRequiredValue(type, value))
            errors.Add("required");

        if (type == "datagrid")
        {
            var count = value is JsonArray rows ? rows.Count : 0;
            if (FormioSetting.Integer(settings, "minLength") is { } minRows && count < minRows)
                errors.Add("minLength");
            if (FormioSetting.Integer(settings, "maxLength") is { } maxRows && count > maxRows)
                errors.Add("maxLength");
            return [.. errors];
        }

        if (type is "textfield" or "textarea" or "email" && !string.IsNullOrEmpty(text))
        {
            if (FormioSetting.Integer(settings, "minLength") is { } minLength && text.Length < minLength)
                errors.Add("minLength");

            if (FormioSetting.Integer(settings, "maxLength") is { } maxLength && text.Length > maxLength)
                errors.Add("maxLength");

            if (type == "textfield" && settings?["pattern"]?.GetValue<string>() is { Length: > 0 } pattern
                && !MatchesPattern(text, pattern))
                errors.Add("pattern");

            if (type == "email" && !Email.IsMatch(text))
                errors.Add("invalid_email");
        }

        if (type == "number" && value is not null && text != "")
        {
            var hasNumber = TryNumber(value, text, out var number);
            if (FormioSetting.Number(settings, "min") is { } min && (!hasNumber || number < min))
                errors.Add("min");

            if (FormioSetting.Number(settings, "max") is { } max && (!hasNumber || number > max))
                errors.Add("max");
        }

        // #238: a stars component holds an integer 1..5 or is empty; the server decides,
        // whatever the browser sent.
        if (type == "stars" && value is not null && text != "")
        {
            if (!TryStars(value, out var stars))
                errors.Add("integer");
            else
            {
                if (stars < 1) errors.Add("min");
                if (stars > 5) errors.Add("max");
            }
        }

        if (type == "day" && value is not null && text != "" &&
            (text is null || !IsValidDay(text, FormioSetting.Flag(schema["dayFirst"]))))
            errors.Add("invalid_day");

        if (type == "datetime" && value is not null && text != "" &&
            (text is null || !TryParseDateTime(text, out _)))
            errors.Add("invalid_datetime");

        return [.. errors];
    }

    /// <summary>An ISO-8601 date-time that names its offset (Z or ±hh:mm), the only
    /// datetime text a Data Model accepts (ADR-0007).</summary>
    public static bool TryParseDateTime(string text, out DateTimeOffset value)
    {
        value = default;
        return UtcOffsetAtEnd.IsMatch(text)
            && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out value);
    }

    /// <summary>Parses a Form.io day component's text (dd/MM/yyyy, MM/dd/yyyy when
    /// <paramref name="dayFirst"/> is false, or YYYY-MM-DD) to a calendar date.</summary>
    public static bool TryParseDay(string value, bool dayFirst, out DateOnly date)
    {
        date = default;
        if (value.Length == 10 && value[4] == '-' && value[7] == '-'
            && DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out date))
            return true;

        var parts = value.Split('/');
        if (parts.Length != 3
            || !int.TryParse(parts[dayFirst ? 0 : 1], NumberStyles.None, CultureInfo.InvariantCulture, out var day)
            || !int.TryParse(parts[dayFirst ? 1 : 0], NumberStyles.None, CultureInfo.InvariantCulture, out var month)
            || !int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var year)
            || year is < 1 or > 9999 || month is < 1 or > 12
            || day < 1 || day > DateTime.DaysInMonth(year, month))
            return false;
        date = new DateOnly(year, month, day);
        return true;
    }

    /// <summary>Rewrites a bound Form's day values to the YYYY-MM-DD the Data Model stores,
    /// per Detail Row for a grid's day cells.</summary>
    public static void CanonicalizeDayValues(string formContent, JsonObject data)
    {
        foreach (var (key, dayFirst) in FormioSchema.DayFirstComponents(formContent))
        {
            var dot = key.IndexOf('.');
            if (dot < 0)
            {
                CanonicalizeDay(data, key, dayFirst);
                continue;
            }
            var gridKey = key[..dot];
            var childKey = key[(dot + 1)..];
            if (data[gridKey] is JsonArray rows)
                foreach (var row in rows)
                    if (row is JsonObject rowObject)
                        CanonicalizeDay(rowObject, childKey, dayFirst);
        }
    }

    private static void CanonicalizeDay(JsonObject container, string property, bool dayFirst)
    {
        if (container[property] is JsonValue value && value.TryGetValue<string>(out var text)
            && TryParseDay(text, dayFirst, out var date))
            container[property] = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    }

    /// <summary>Removes a Form's button values from the submitted data. The Studio's builder
    /// saves a submit button, and Form.io adds its value to the submission; a button is not an
    /// input, so its key is not record data.</summary>
    public static void DropButtonValues(string formContent, JsonObject data)
    {
        foreach (var key in FormioSchema.ButtonKeys(formContent))
            data.Remove(key);
    }

    /// <summary>Validates every data component of the given Form content against the
    /// submitted data (ADR-0017). The caller supplies the step's Form content.</summary>
    public static IReadOnlyList<FormValidationError> ValidateSubmission(string formContent, JsonObject data)
    {
        JsonNode? form;
        try
        {
            form = JsonNode.Parse(formContent, documentOptions: new JsonDocumentOptions { MaxDepth = 64 });
        }
        catch (JsonException)
        {
            return [];
        }
        if (form is not JsonObject root)
            return [];

        var errors = new List<FormValidationError>();
        WalkSubmission(root["components"], data, errors);
        return errors;
    }

    private static void WalkSubmission(JsonNode? node, JsonObject data, List<FormValidationError> errors)
    {
        switch (node)
        {
            case JsonObject component:
                var type = component["type"] is JsonValue typeValue && typeValue.TryGetValue<string>(out var name)
                    ? name : null;
                if (type is not null && FormioSchema.IsLayout(type))
                {
                    WalkSubmission(component["components"], data, errors);
                    if (type == "columns" && component["columns"] is JsonArray columns)
                        foreach (var column in columns)
                            if (column is JsonObject columnObject)
                                WalkSubmission(columnObject["components"], data, errors);
                }
                else if (component["key"] is JsonValue keyValue && keyValue.TryGetValue<string>(out var key))
                {
                    if (type == "datagrid")
                        WalkGrid(component, key, data, errors);
                    else
                        foreach (var rule in Validate(component, data[key]))
                            errors.Add(new FormValidationError(key, rule));
                }
                break;
            case JsonArray array:
                foreach (var item in array)
                    WalkSubmission(item, data, errors);
                break;
        }
    }

    private static void WalkGrid(JsonObject component, string key, JsonObject data, List<FormValidationError> errors)
    {
        var value = data[key];
        foreach (var rule in Validate(component, value))
            errors.Add(new FormValidationError(key, rule));
        if (value is not JsonArray rows || component["components"] is not JsonArray children)
            return;
        for (var index = 0; index < rows.Count; index++)
        {
            if (rows[index] is not JsonObject row)
                continue;
            foreach (var item in children)
            {
                if (item is not JsonObject child)
                    continue;
                var childType = child["type"] is JsonValue typeValue && typeValue.TryGetValue<string>(out var type)
                    ? type : null;
                if (childType is null || FormioSchema.IsLayout(childType))
                    continue;
                if (child["key"] is not JsonValue keyValue || !keyValue.TryGetValue<string>(out var childKey)
                    || childKey.Trim().Length == 0)
                    continue;
                foreach (var rule in Validate(child, row[childKey]))
                    errors.Add(new FormValidationError($"{key}[{index}].{childKey}", rule));
            }
        }
    }

    private static bool HasRequiredValue(string? type, JsonNode? value) =>
        type == "day" && value is JsonValue day && day.TryGetValue<string>(out var date) && date == "00/00/0000"
            ? false
            : HasValue(value, type is "checkbox" or "selectboxes");

    private static bool HasValue(JsonNode? value, bool uncheckedIsEmpty)
    {
        switch (value)
        {
            case null:
                return false;
            case JsonArray array:
                return array.Any(item => HasValue(item, uncheckedIsEmpty: true));
            case JsonObject fields:
                return fields.Any(field => HasValue(field.Value, uncheckedIsEmpty));
            case JsonValue scalar when scalar.TryGetValue<string>(out var text):
                return !string.IsNullOrWhiteSpace(text);
            case JsonValue scalar when uncheckedIsEmpty && scalar.TryGetValue<bool>(out var selected):
                return selected;
            default:
                return true;
        }
    }

    private static bool TryNumber(JsonNode value, string? text, out decimal number) =>
        decimal.TryParse(text ?? value.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture, out number);

    private static bool TryStars(JsonNode? value, out decimal stars)
    {
        stars = 0;
        if (value is not JsonValue scalar || scalar.GetValueKind() != JsonValueKind.Number
            || !decimal.TryParse(scalar.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture,
                out var number)
            || number != decimal.Truncate(number))
            return false;
        stars = number;
        return true;
    }

    /// <summary>Whether a value satisfies a Data Model <c>format</c> constraint (ADR-0017).</summary>
    public static bool MatchesFormat(string format, string value) => format switch
    {
        "email" => Email.IsMatch(value),
        "date" => value.Length == 10 && value[4] == '-' && value[7] == '-'
            && DateTime.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out _),
        "url" => Uri.TryCreate(value, UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps),
        _ => false,
    };

    private static bool MatchesPattern(string value, string pattern)
    {
        try
        {
            // Form.io adds these anchors to the Creator's pattern.
            return Regex.IsMatch(value, $"^{pattern}$", RegexOptions.CultureInvariant | RegexOptions.ECMAScript, PatternTimeout);
        }
        catch (Exception exception) when (exception is ArgumentException or RegexMatchTimeoutException)
        {
            return false;
        }
    }

    private static bool IsValidDay(string value, bool dayFirst)
    {
        // A stored Business Record carries a canonical ISO date (#184, #211); a Task with no
        // writable date field still validates that stored value against its pinned Form (#75).
        if (value.Length == 10 && value[4] == '-' && value[7] == '-'
            && DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out _))
            return true;
        var parts = value.Split('/');
        if (parts.Length != 3 ||
            !int.TryParse(parts[dayFirst ? 1 : 0], NumberStyles.None, CultureInfo.InvariantCulture, out var month) ||
            !int.TryParse(parts[dayFirst ? 0 : 1], NumberStyles.None, CultureInfo.InvariantCulture, out var day) ||
            !int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var year) ||
            month is < 0 or > 12 || year is < 0 or > 9999)
            return false;

        // Form.io uses zero for parts of a Day input that are still empty.
        var daysInMonth = month == 0 ? 31 : DateTime.DaysInMonth(year == 0 ? 400 : year, month);
        return day >= 0 && day <= daysInMonth;
    }
}
