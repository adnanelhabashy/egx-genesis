using System.Text.Json.Nodes;

namespace EgxGenesis.Pages;

/// <summary>
/// One registered Component at one Version (#203): the props schema, the Runtime renderer and
/// the name the Page editor lists. The Page schema, editor (#204) and Runtime (#205) all read
/// this registry, so an unknown name or Version cannot reach a Release.
/// </summary>
public sealed record ComponentDescriptor(string Name, int Version, string RendererId, JsonObject PropsSchema);

/// <summary>
/// The Components a Page may use (#203). A URL prop renders as a link, so it accepts a
/// same-origin path or an https URL whose host is allowlisted; <c>javascript:</c> and
/// <c>data:</c> never are (ADR-0021: no custom HTML, CSS or JS).
/// </summary>
public sealed class ComponentRegistry
{
    private readonly Dictionary<(string Name, int Version), ComponentDescriptor> byNameAndVersion;
    private readonly IReadOnlySet<string> urlAllowlist;

    /// <summary>The platform Components, all at version 1; no external URL host is allowed.</summary>
    public static ComponentRegistry BuiltIn { get; } =
        new(Descriptors(), new HashSet<string>(StringComparer.OrdinalIgnoreCase));

    public ComponentRegistry(IEnumerable<ComponentDescriptor> components, IReadOnlySet<string> urlAllowlist)
    {
        All = components.ToArray();
        byNameAndVersion = All.ToDictionary(component => (component.Name, component.Version));
        this.urlAllowlist = urlAllowlist;
    }

    public IReadOnlyCollection<ComponentDescriptor> All { get; }

    public ComponentDescriptor? Find(string name, int version) => byNameAndVersion.GetValueOrDefault((name, version));

    public bool IsAllowedUrl(string value)
    {
        // "/\host" is protocol-relative once the browser normalises the backslash.
        if (value.StartsWith('/') && !value.StartsWith("//", StringComparison.Ordinal)
            && !value.StartsWith("/\\", StringComparison.Ordinal))
            return true;
        return Uri.TryCreate(value, UriKind.Absolute, out var uri)
            && uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            && urlAllowlist.Contains(uri.Host);
    }

    /// <summary>The BuiltIn Components with the hosts listed in <c>Pages:UrlAllowlist</c>
    /// (comma separated) added to the URL allowlist; the Api, StudioHost and Worker hosts build
    /// their registry from the same setting.</summary>
    public static ComponentRegistry FromUrlAllowlist(string? allowlist) =>
        new(BuiltIn.All, (allowlist ?? "")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToHashSet(StringComparer.OrdinalIgnoreCase));

    // The table in issue #203; keep it in step with web/src/runtime/pageSchema.ts. A
    // localisedText prop is {ar, en}, or one text for both languages as in older Pages (#541).
    private static IEnumerable<ComponentDescriptor> Descriptors() =>
    [
        new("text", 1, "page.text", Schema(
            """{"type":"object","properties":{"text":{"type":"localisedText"},"url":{"type":"url"},"headingLevel":{"type":"number","enum":[1,2,3,4,5,6]}}}""")),
        new("action", 1, "page.action", Schema(
            """{"type":"object","required":["label"],"properties":{"label":{"type":"localisedText"},"url":{"type":"url"}}}""")),
        new("grid", 1, "page.grid", Schema(
            """{"type":"object","properties":{"entity":{"type":"string"},"columns":{"type":"array","items":{"header":{"type":"localisedText"}}},"sort":{"type":"array"},"filters":{"type":"array"},"pageSize":{"type":"number"},"label":{"type":"localisedText"}}}""")),
        new("form", 1, "page.form", Schema(
            """{"type":"object","required":["form"],"properties":{"form":{"type":"string"}}}""")),
        new("kpi", 1, "page.kpi", Schema(
            """{"type":"object","required":["entity","aggregate"],"properties":{"entity":{"type":"string"},"aggregate":{"type":"string","enum":["count","sum","avg","min","max"]},"valueField":{"type":"string"},"filters":{"type":"array"},"label":{"type":"localisedText"}}}""")),
        new("chart", 1, "page.chart", Schema(
            """{"type":"object","required":["entity","groupBy","valueField","aggregate","chartType"],"properties":{"entity":{"type":"string"},"groupBy":{"type":"string"},"valueField":{"type":"string"},"aggregate":{"type":"string","enum":["count","sum","avg","min","max"]},"chartType":{"type":"string","enum":["bar","line","pie"]},"filters":{"type":"array"},"label":{"type":"localisedText"}}}""")),
        new("taskInbox", 1, "page.taskInbox", Schema("""{"type":"object","properties":{}}""")),
        new("reportViewer", 1, "page.reportViewer", Schema(
            """{"type":"object","required":["report"],"properties":{"report":{"type":"string"}}}""")),
    ];

    private static JsonObject Schema(string json) => JsonNode.Parse(json)!.AsObject();
}
