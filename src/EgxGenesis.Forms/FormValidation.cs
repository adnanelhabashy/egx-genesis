using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace EgxGenesis.Forms;

/// <summary>Evaluates the Form.io validation subset from ADR-0017.</summary>
public static class FormioValidation
{
    private static readonly TimeSpan PatternTimeout = TimeSpan.FromSeconds(1);
    private static readonly Regex Email =
        new("""^(([^<>()[\]\\.,;:\s@"]+(\.[^<>()[\]\\.,;:\s@"]+)*)|(".+"))@((\[[0-9]{1,3}\.[0-9]{1,3}\.[0-9]{1,3}\.[0-9]{1,3}])|(([a-zA-Z\-0-9]+\.)+[a-zA-Z]{2,}))$""",
            RegexOptions.CultureInvariant | RegexOptions.ECMAScript, PatternTimeout);

    /// <summary>Returns the canonical Form.io validation rule keys that failed.</summary>
    public static IReadOnlyList<string> Validate(JsonNode? component, JsonNode? value)
    {
        if (component is not JsonObject schema)
            throw new ArgumentException("Expected a Form.io component object.", nameof(component));

        var errors = new SortedSet<string>(StringComparer.Ordinal);
        var type = schema["type"]?.GetValue<string>();
        var settings = schema["validate"] as JsonObject;
        var text = value is JsonValue scalar && scalar.TryGetValue<string>(out var str) ? str : null;

        if (settings?["required"]?.GetValue<bool>() == true && !HasRequiredValue(type, value))
            errors.Add("required");

        if (type is "textfield" or "textarea" or "email" && !string.IsNullOrEmpty(text))
        {
            if (settings?["minLength"] is { } minLength && text.Length < minLength.GetValue<int>())
                errors.Add("minLength");

            if (settings?["maxLength"] is { } maxLength && text.Length > maxLength.GetValue<int>())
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
            if (settings?["min"] is { } min && (!hasNumber || number < min.GetValue<decimal>()))
                errors.Add("min");

            if (settings?["max"] is { } max && (!hasNumber || number > max.GetValue<decimal>()))
                errors.Add("max");
        }

        if (type == "day" && value is not null && text != "" &&
            (text is null || !IsValidDay(text, schema["dayFirst"]?.GetValue<bool>() == true)))
            errors.Add("invalid_day");

        return [.. errors];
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
