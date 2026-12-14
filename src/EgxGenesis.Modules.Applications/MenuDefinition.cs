using System.Text.Json;
using System.Text.RegularExpressions;

namespace EgxGenesis.Modules.Applications;

public sealed record MenuLabel(string Ar, string En);

public sealed record MenuItemDefinition(string Key, MenuLabel Label, string Kind, string Target, int Order);

/// <summary>A Menu Definition (#105): the ordered Runtime navigation items (Pages and Entry
/// Points) and the optional default landing page opened at the Application host's root.</summary>
public sealed partial record MenuDefinition(IReadOnlyList<MenuItemDefinition> Items, string? DefaultLandingPage)
{
    public const string EntryPointKind = "EntryPoint";
    public const string PageKind = "Page";

    public static string? Validate(string content) => TryParse(content, out _, out var error) ? null : error;

    public static MenuDefinition Parse(string content) =>
        TryParse(content, out var menu, out var error)
            ? menu!
            : throw new ArgumentException(error, nameof(content));

    public static bool TryParse(string content, out MenuDefinition? menu, out string? error)
    {
        menu = null;
        error = null;
        JsonElement root;
        try
        {
            using var document = JsonDocument.Parse(content);
            root = document.RootElement.Clone();
        }
        catch (JsonException)
        {
            error = "Menu is a JSON object.";
            return false;
        }
        if (root.ValueKind != JsonValueKind.Object)
        {
            error = "Menu is a JSON object.";
            return false;
        }

        string? landingPage = null;
        if (root.TryGetProperty("defaultLandingPage", out var landing) && landing.ValueKind != JsonValueKind.Null)
        {
            if (landing.ValueKind != JsonValueKind.String || !IsLocalPath(landing.GetString()))
            {
                error = "defaultLandingPage must be a local path starting with '/'.";
                return false;
            }
            landingPage = landing.GetString();
        }

        if (!root.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
        {
            error = """Menu is an object with an "items" array.""";
            return false;
        }

        var parsedItems = new List<MenuItemDefinition>();
        foreach (var item in items.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object
                || !NonEmpty(item, "key") || !KeyPattern().IsMatch(item.GetProperty("key").GetString()!)
                || !item.TryGetProperty("label", out var label) || label.ValueKind != JsonValueKind.Object
                || !NonEmpty(label, "ar") || !NonEmpty(label, "en")
                || !NonEmpty(item, "target") || !KeyPattern().IsMatch(item.GetProperty("target").GetString()!)
                || !item.TryGetProperty("order", out var order) || !order.TryGetInt32(out var orderNumber)
                || !item.TryGetProperty("kind", out var kind) || kind.ValueKind != JsonValueKind.String
                || kind.GetString() is not (EntryPointKind or PageKind))
            {
                error = """Every menu item needs key, label { ar, en }, kind (EntryPoint or Page), target and order.""";
                return false;
            }
            parsedItems.Add(new MenuItemDefinition(
                item.GetProperty("key").GetString()!,
                new MenuLabel(label.GetProperty("ar").GetString()!, label.GetProperty("en").GetString()!),
                kind.GetString()!,
                item.GetProperty("target").GetString()!,
                orderNumber));
        }

        menu = new MenuDefinition(parsedItems, landingPage);
        return true;
    }

    private static bool IsLocalPath(string? path) =>
        path is not null && path.StartsWith('/') && !path.StartsWith("//", StringComparison.Ordinal);

    private static bool NonEmpty(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value)
        && value.ValueKind == JsonValueKind.String
        && !string.IsNullOrWhiteSpace(value.GetString());

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9._-]{0,127}$", RegexOptions.CultureInvariant)]
    private static partial Regex KeyPattern();
}
