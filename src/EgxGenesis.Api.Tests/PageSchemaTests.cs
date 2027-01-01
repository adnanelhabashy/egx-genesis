using System.Text.Json.Nodes;
using EgxGenesis.Pages;

namespace EgxGenesis.Api.Tests;

public class PageSchemaTests
{
    [Fact]
    public void Schema_is_puck_independent()
    {
        const string content = """
            {"root":{"component":"page","props":{}},
             "components":{"greeting":{"component":"text","version":1,"props":{"text":"Hello"},"children":[]}},
             "roles":[],
             "content":[{"type":"Text","props":{"id":"greeting"}}],
             "zones":{},"dropzone":{}}
            """;

        Assert.Empty(PageSchema.Validate(content));

        // The platform schema is the model: Puck's keys are ignored, never read.
        var page = PageSchema.Parse(content);
        Assert.Equal("text", page.Components["greeting"].Component);
        Assert.Equal("Hello", page.Components["greeting"].Props["text"]!.GetValue<string>());

        // Serialize writes the platform schema back, so Parse reads the same Page again.
        var roundTripped = PageSchema.Parse(PageSchema.Serialize(page));
        Assert.Equal(page.Components.Keys, roundTripped.Components.Keys);
        Assert.Equal("Hello", roundTripped.Components["greeting"].Props["text"]!.GetValue<string>());
        Assert.Empty(roundTripped.Roles);

        // A Puck-only document has no Page and does not pass as one.
        Assert.Contains("root.component must be a non-empty string",
            PageSchema.Validate("""{"root":{"props":{}},"content":[]}"""));
    }

    [Fact]
    public void Top_level_order_is_kept_in_root_children()
    {
        const string components = """
            "components":{
              "a":{"component":"text","version":1,"props":{"text":"A"},"children":[]},
              "b":{"component":"text","version":1,"props":{"text":"B"},"children":[]}},"roles":[]
            """;
        var ordered = $$$"""{"root":{"component":"page","props":{},"children":["b","a"]},{{{components}}} }""";
        Assert.Empty(PageSchema.Validate(ordered));
        Assert.Equal(["b", "a"], PageSchema.Parse(PageSchema.Serialize(PageSchema.Parse(ordered))).Root.Children);

        // A Page saved before the order was stored stays valid.
        var older = $$$"""{"root":{"component":"page","props":{}},{{{components}}} }""";
        Assert.Empty(PageSchema.Validate(older));
        Assert.Empty(PageSchema.Parse(older).Root.Children);

        Assert.Contains("root: child \"ghost\" does not exist", PageSchema.Validate(
            $$$"""{"root":{"component":"page","props":{},"children":["ghost"]},{{{components}}} }"""));
        Assert.Contains("root: children must be an array of component ids", PageSchema.Validate(
            $$$"""{"root":{"component":"page","props":{},"children":"a"},{{{components}}} }"""));
    }

    [Fact]
    public void Built_in_components_are_registered()
    {
        var expected = new[]
        {
            ("action", 1, "page.action",
                """{"type":"object","required":["label"],"properties":{"label":{"type":"localisedText"},"url":{"type":"url"}}}"""),
            ("chart", 1, "page.chart",
                """{"type":"object","required":["entity","groupBy","valueField","aggregate","chartType"],"properties":{"entity":{"type":"string"},"groupBy":{"type":"string"},"valueField":{"type":"string"},"aggregate":{"type":"string","enum":["count","sum","avg","min","max"]},"chartType":{"type":"string","enum":["bar","line","pie"]},"filters":{"type":"array"},"label":{"type":"localisedText"}}}"""),
            ("form", 1, "page.form",
                """{"type":"object","required":["form"],"properties":{"form":{"type":"string"}}}"""),
            ("grid", 1, "page.grid",
                """{"type":"object","properties":{"entity":{"type":"string"},"columns":{"type":"array","items":{"header":{"type":"localisedText"}}},"sort":{"type":"array"},"filters":{"type":"array"},"pageSize":{"type":"number"},"label":{"type":"localisedText"}}}"""),
            ("kpi", 1, "page.kpi",
                """{"type":"object","required":["entity","aggregate"],"properties":{"entity":{"type":"string"},"aggregate":{"type":"string","enum":["count","sum","avg","min","max"]},"valueField":{"type":"string"},"filters":{"type":"array"},"label":{"type":"localisedText"}}}"""),
            ("reportViewer", 1, "page.reportViewer",
                """{"type":"object","required":["report"],"properties":{"report":{"type":"string"}}}"""),
            ("taskInbox", 1, "page.taskInbox",
                """{"type":"object","properties":{}}"""),
            ("text", 1, "page.text",
                """{"type":"object","properties":{"text":{"type":"localisedText"},"url":{"type":"url"},"headingLevel":{"type":"number","enum":[1,2,3,4,5,6]}}}"""),
        };

        var actual = ComponentRegistry.BuiltIn.All
            .OrderBy(component => component.Name, StringComparer.Ordinal)
            .Select(component => (component.Name, component.Version, component.RendererId,
                component.PropsSchema.ToJsonString()))
            .ToArray();
        Assert.Equal(expected, actual);

        Assert.NotNull(ComponentRegistry.BuiltIn.Find("grid", 1));
        Assert.Null(ComponentRegistry.BuiltIn.Find("grid", 99));

        // A Page using the built-in Components and their props validates.
        Assert.Empty(PageSchema.Validate("""
            {"root":{"component":"page","props":{}},
             "components":{
               "headline":{"component":"text","version":1,"props":{"text":"Disclosures","headingLevel":2},"children":[]},
               "open":{"component":"action","version":1,"props":{"label":"Open","url":"/disclosures"},"children":[]},
               "list":{"component":"grid","version":1,"props":{"entity":"Disclosure","columns":[],"label":"All"},"children":[]},
               "inbox":{"component":"taskInbox","version":1,"props":{},"children":[]}},
             "roles":[]}
            """));
    }

    private static IReadOnlyList<string> ValidateComponent(string component, string props) => PageSchema.Validate(
        $$$"""
        {"root":{"component":"page","props":{}},
         "components":{"c":{"component":"{{{component}}}","version":1,"props":{{{props}}},"children":[]}},"roles":[]}
        """);

    [Theory]
    [InlineData("action", """{"label":"Open"}""")]
    [InlineData("action", """{"label":{"ar":"فتح","en":"Open"}}""")]
    [InlineData("text", """{"text":{"ar":"مرحبا","en":""}}""")]
    [InlineData("kpi", """{"entity":"Claim","aggregate":"count","label":{"en":"Claims","ar":"المطالبات"}}""")]
    [InlineData("grid", """{"columns":[{"field":"a","header":"A"},{"field":"b","header":{"ar":"ب","en":"B"}},{"field":"c"}]}""")]
    public void Labels_and_headers_hold_one_text_or_both_languages(string component, string props) =>
        Assert.Empty(ValidateComponent(component, props));

    [Theory]
    [InlineData("action", """{"label":{"ar":"فتح"}}""", "label")]
    [InlineData("action", """{"label":{"ar":"فتح","en":"Open","fr":"Ouvrir"}}""", "label")]
    [InlineData("action", """{"label":{"ar":"فتح","en":1}}""", "label")]
    [InlineData("text", """{"text":["Hello"]}""", "text")]
    [InlineData("grid", """{"columns":[{"field":"a","header":"A"},{"field":"b","header":{"ar":"ب"}}]}""", "columns[1].header")]
    [InlineData("grid", """{"columns":[{"field":"a","header":7}]}""", "columns[0].header")]
    public void Any_other_label_or_header_is_refused(string component, string props, string prop) =>
        Assert.Equal(
            $"component \"c\": prop \"{prop}\" must be a text or an object with the texts ar and en",
            Assert.Single(ValidateComponent(component, props)));

    [Fact]
    public void Javascript_url_rejected()
    {
        static string PageWithUrl(string url) =>
            $$$"""{"root":{"component":"page","props":{}},"components":{"go":{"component":"action","version":1,"props":{"label":"Open","url":"{{{url}}}"},"children":[]}},"roles":[]}""";

        var javascript = PageSchema.Validate(PageWithUrl("javascript:alert(1)"));
        Assert.Contains(javascript, error => error.Contains("url") && error.Contains("javascript:"));

        var data = PageSchema.Validate(PageWithUrl("data:text/html,<b>x</b>"));
        Assert.Contains(data, error => error.Contains("url") && error.Contains("data:"));

        // No host is allowlisted by default, so an external https link is rejected too.
        Assert.NotEmpty(PageSchema.Validate(PageWithUrl("https://evil.example/report")));
        Assert.Empty(PageSchema.Validate(PageWithUrl("/disclosures")));
        Assert.False(ComponentRegistry.BuiltIn.IsAllowedUrl("/\\evil.example"));

        // The host's Pages:UrlAllowlist admits exactly the configured hosts.
        var registry = ComponentRegistry.FromUrlAllowlist("reports.egx.example, intranet.egx.example");
        Assert.Empty(PageSchema.Validate(PageWithUrl("https://reports.egx.example/q3"), registry));
        Assert.NotEmpty(PageSchema.Validate(PageWithUrl("https://evil.example/report"), registry));
    }

    [Fact]
    public void Raw_markup_rejected()
    {
        const string content = """
            {"root":{"component":"page","props":{}},
             "components":{"greeting":{"component":"text","version":1,"props":{"text":"Hello","html":"<b>Hello</b>"},"children":[]}},
             "roles":[]}
            """;
        var errors = PageSchema.ValidatePublish(content, []);
        Assert.Contains(errors, error => error == """component "greeting": prop "html" is not allowed""");
        // Parse is the only reader, so it rejects markup too, not just Publish.
        Assert.Throws<InvalidPageSchemaException>(() => PageSchema.Parse(content));

        // Forbidden keys nested inside a prop are caught, so markup cannot hide a level down.
        var nested = PageSchema.Validate("""
            {"root":{"component":"page","props":{"theme":{"style":"body{display:none}"}}},
             "components":{},"roles":[]}
            """);
        Assert.Contains(nested, error => error.Contains("prop \"style\" is not allowed"));
    }

    [Theory]
    [InlineData("""{"root":{"component":"page","props":{}},"components":{"c1":{"component":"grid","version":99,"props":{}}},"roles":[]}""", "grid", "99")]
    [InlineData("""{"root":{"component":"page","props":{}},"components":{"c1":{"component":"unknown","version":1,"props":{}}},"roles":[]}""", "unknown", "1")]
    public void Unknown_component_fails_publish(string content, string name, string version)
    {
        var errors = PageSchema.ValidatePublish(content, []);
        Assert.Contains(errors, error => error.Contains($"\"{name}\"") && error.Contains(version));
    }
}
