using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace EgxGenesis.Forms;

/// <summary>
/// Server-side validator for the supported Form.io validation subset
/// (ADR-0017). On Publish, Form constraints set in the builder are translated
/// to these checks, so the browser cannot bypass them; the shared corpus
/// forms/validation-cases.json proves .NET and Form.io's browser validation
/// agree (Phase 0 gate P4).
/// </summary>
public static class FormioValidation
{
    // Form.io's own email validator, @formio/core validateEmail — mirrored so
    // both sides accept and reject exactly the same addresses.
    private static readonly Regex Email =
        new("""^(([^<>()[\]\\.,;:\s@"]+(\.[^<>()[\]\\.,;:\s@"]+)*)|(".+"))@((\[[0-9]{1,3}\.[0-9]{1,3}\.[0-9]{1,3}\.[0-9]{1,3}])|(([a-zA-Z\-0-9]+\.)+[a-zA-Z]{2,}))$""",
            RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    /// <summary>
    /// Validates one submitted value against one Form.io component schema and
    /// returns the canonical rule keys that fired, sorted. Keys match
    /// Form.io's error catalog (required, minLength, maxLength, min, max,
    /// pattern, invalid_email, invalid_day).
    /// </summary>
    public static IReadOnlyList<string> Validate(JsonNode? component, JsonNode? value)
    {
        var errors = new SortedSet<string>();
        if (component is not JsonObject schema)
        {
            throw new InvalidOperationException("corpus case component must be a JSON object");
        }

        var type = schema["type"]?.GetValue<string>() ?? "unknown";
        var validate = schema["validate"]?.AsObject();
        var required = validate?["required"]?.GetValue<bool>() == true;
        var empty = IsEmpty(value);

        if (required && empty)
        {
            errors.Add("required");
        }

        // Form.io skips every other validator for empty values (its rules
        // bail out when !value); required above already covered emptiness.
        if (empty)
        {
            return [.. errors];
        }

        if (validate?["minLength"] is { } minLengthNode && minLengthNode.GetValue<int>() is var minLength
            && value!.GetValue<string>().Length < minLength)
        {
            errors.Add("minLength");
        }

        if (validate?["maxLength"] is { } maxLengthNode && maxLengthNode.GetValue<int>() is var maxLength
            && value!.GetValue<string>().Length > maxLength)
        {
            errors.Add("maxLength");
        }

        if (validate?["pattern"] is { } patternNode && patternNode.GetValue<string>() is var pattern
            && type == "textfield"
            && !Regex.IsMatch(value!.GetValue<string>(), pattern, RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1)))
        {
            errors.Add("pattern");
        }

        if (type == "email" && value!.GetValue<string>() is { } email && !Email.IsMatch(email))
        {
            errors.Add("invalid_email");
        }

        if (type == "number" && value!.GetValue<decimal>() is var number)
        {
            if (validate?["min"] is { } minNode && number < minNode.GetValue<decimal>())
            {
                errors.Add("min");
            }

            if (validate?["max"] is { } maxNode && number > maxNode.GetValue<decimal>())
            {
                errors.Add("max");
            }
        }

        if (type == "day" && !IsValidDay(value!.GetValue<string>()))
        {
            errors.Add("invalid_day");
        }

        return [.. errors];
    }

    private static bool IsEmpty(JsonNode? value) => value is null || (value is JsonValue v && v.TryGetValue<string>(out var s) && s.Length == 0);

    // Form.io's day component stores "MM/DD/YYYY" (dayFirst is false by
    // default) and rejects dates beyond each month's real length, including
    // leap years (@formio/core validateDay).
    private static bool IsValidDay(string value)
    {
        var parts = value.Split('/');
        if (parts.Length != 3)
        {
            return false;
        }

        if (!int.TryParse(parts[0], out var month) || !int.TryParse(parts[1], out var day) || !int.TryParse(parts[2], out var year))
        {
            return false;
        }

        if (month is < 1 or > 12)
        {
            return false;
        }

        var daysInMonth = month switch
        {
            1 or 3 or 5 or 7 or 8 or 10 or 12 => 31,
            4 or 6 or 9 or 11 => 30,
            2 => DateTime.IsLeapYear(year) ? 29 : 28,
            _ => 31,
        };
        return day >= 1 && day <= daysInMonth;
    }
}
