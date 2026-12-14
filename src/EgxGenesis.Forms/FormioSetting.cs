using System.Globalization;
using System.Text.Json.Nodes;

namespace EgxGenesis.Forms;

/// <summary>Reads the settings Form.io writes into a component. The Studio's builder stores
/// an empty string for every number and flag left unset, and a saved number may be JSON
/// text; an unset setting is absent, not a crash (ADR-0017, #70).</summary>
internal static class FormioSetting
{
    public static bool Flag(JsonObject? settings, string name) => Flag(settings?[name]);

    public static bool Flag(JsonNode? node) =>
        node is JsonValue value && TryFlag(value, out var flag) && flag;

    public static int? Integer(JsonObject? settings, string name) => Integer(settings?[name]);

    public static int? Integer(JsonNode? node) =>
        Number(node) is { } number && number == decimal.Truncate(number)
            && number is >= int.MinValue and <= int.MaxValue
            ? (int)number
            : null;

    public static decimal? Number(JsonObject? settings, string name) => Number(settings?[name]);

    public static decimal? Number(JsonNode? node) =>
        node is JsonValue value && TryNumber(value, out var number) ? number : null;

    private static bool TryFlag(JsonValue value, out bool flag)
    {
        if (value.TryGetValue<bool>(out flag))
            return true;
        return value.TryGetValue<string>(out var text) && bool.TryParse(text, out flag);
    }

    private static bool TryNumber(JsonValue value, out decimal number)
    {
        if (value.TryGetValue<decimal>(out number))
            return true;
        return value.TryGetValue<string>(out var text)
            && decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out number);
    }
}
