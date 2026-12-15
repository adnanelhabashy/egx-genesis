using System.Text;
using System.Text.Json;

namespace EgxGenesis.Modules.Endpoints;

// RFC 8785 canonical JSON (#87): members sorted by UTF-16 code unit, no whitespace, exponent
// numbers rejected before hashing. Strings use the minimal RFC 8785 escapes.
public static class Jcs
{
    public static string Canonicalize(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        using var document = JsonDocument.Parse(json);
        var builder = new StringBuilder(json.Length);
        Write(builder, document.RootElement, 0);
        return builder.ToString();
    }

    private static void Write(StringBuilder builder, JsonElement element, int depth)
    {
        if (depth > 64)
            throw new JsonException("JSON nesting exceeds 64 levels.");

        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
            {
                builder.Append('{');
                var names = new HashSet<string>(StringComparer.Ordinal);
                var properties = element.EnumerateObject()
                    .OrderBy(property => property.Name, StringComparer.Ordinal)
                    .ToArray();
                var first = true;
                foreach (var property in properties)
                {
                    if (!names.Add(property.Name))
                        throw new JsonException($"Duplicate member \"{property.Name}\".");
                    if (!first)
                        builder.Append(',');
                    first = false;
                    WriteString(builder, property.Name);
                    builder.Append(':');
                    Write(builder, property.Value, depth + 1);
                }
                builder.Append('}');
                break;
            }
            case JsonValueKind.Array:
            {
                builder.Append('[');
                var first = true;
                foreach (var item in element.EnumerateArray())
                {
                    if (!first)
                        builder.Append(',');
                    first = false;
                    Write(builder, item, depth + 1);
                }
                builder.Append(']');
                break;
            }
            case JsonValueKind.String:
                WriteString(builder, element.GetString()!);
                break;
            case JsonValueKind.Number:
            {
                var raw = element.GetRawText();
                if (raw.Contains('e', StringComparison.OrdinalIgnoreCase))
                    throw new JsonException("Exponent numbers are not allowed in an idempotency payload.");
                builder.Append(raw);
                break;
            }
            case JsonValueKind.True:
                builder.Append("true");
                break;
            case JsonValueKind.False:
                builder.Append("false");
                break;
            case JsonValueKind.Null:
                builder.Append("null");
                break;
            default:
                throw new JsonException("Unsupported JSON value.");
        }
    }

    private static void WriteString(StringBuilder builder, string value)
    {
        builder.Append('"');
        foreach (var character in value)
        {
            switch (character)
            {
                case '"': builder.Append("\\\""); break;
                case '\\': builder.Append("\\\\"); break;
                case '\b': builder.Append("\\b"); break;
                case '\f': builder.Append("\\f"); break;
                case '\n': builder.Append("\\n"); break;
                case '\r': builder.Append("\\r"); break;
                case '\t': builder.Append("\\t"); break;
                default:
                    if (character < 0x20)
                        builder.Append("\\u").Append(((int)character).ToString("x4"));
                    else
                        builder.Append(character);
                    break;
            }
        }
        builder.Append('"');
    }
}
