using EgxGenesis.Forms;

namespace EgxGenesis.Api.Tests;

/// <summary>
/// ADR-0017 layer 3 (issue #69): the Publish allowlist for Form.io schemas. The builder
/// hides the JavaScript and external-data escape hatches; these are the server-side
/// negatives that make a crafted Draft unable to publish them.
/// </summary>
public class FormioSchemaTests
{
    [Fact]
    public void Supported_form_has_no_errors()
    {
        const string form = """
            {"display":"form","components":[
              {"type":"textfield","key":"name","label":"Name","validate":{"required":true,"minLength":2}},
              {"type":"email","key":"contact"},
              {"type":"day","key":"meeting","dayFirst":true},
              {"type":"select","key":"kind","data":{"values":[{"label":"A","value":"a"}]},"dataSrc":"values"},
              {"type":"attachment","key":"doc"},
              {"type":"columns","key":"columns","columns":[{"components":[
                {"type":"textarea","key":"notes"}]}]},
              {"type":"button","key":"submit","action":"submit"}
            ]}
            """;

        Assert.Empty(FormioSchema.UnsupportedFeatures(form));
    }

    [Fact]
    public void WithoutFields_removes_nested_inputs_and_keeps_layout()
    {
        const string form = """
            {"title":"Review","components":[
              {"type":"panel","key":"panel","components":[
                {"type":"columns","key":"cols","columns":[
                  {"components":[{"type":"number","key":"salary"}]},
                  {"components":[{"type":"textfield","key":"note"}]}
                ]}
              ]},
              {"type":"button","key":"submit","action":"submit"}
            ]}
            """;

        var result = System.Text.Json.JsonDocument.Parse(
            FormioSchema.WithoutFields(form, new HashSet<string> { "salary" })).RootElement;
        Assert.Equal(["note"], FormioSchema.Binding(result.GetRawText()).Keys);
        Assert.Equal("Review", result.GetProperty("title").GetString());
        Assert.Contains("panel", result.GetRawText());
        Assert.Contains("submit", result.GetRawText());
    }

    [Theory]
    [InlineData("""{"components":[{"type":"html","key":"x","html":"<b>hi</b>"}]}""", "component 'html'")]
    [InlineData("""{"components":[{"type":"file","key":"x"}]}""", "component 'file'")]
    [InlineData("""{"components":[{"type":"textfield","key":"x","validate":{"custom":"valid = true;"}}]}""", "validate.custom")]
    [InlineData("""{"components":[{"type":"textfield","key":"x","validate":{"json":"{}"}}]}""", "validate.json")]
    [InlineData("""{"components":[{"type":"textfield","key":"x","calculateValue":"window.x = 1"}]}""", "calculateValue")]
    [InlineData("""{"components":[{"type":"textfield","key":"x","customDefaultValue":"window.x = 1"}]}""", "customDefaultValue")]
    [InlineData("""{"components":[{"type":"textfield","key":"x","customConditional":"show = true"}]}""", "customConditional")]
    [InlineData("""{"components":[{"type":"textfield","key":"x","conditional":{"show":true,"when":"other","eq":"1"}}]}""", "conditional")]
    [InlineData("""{"components":[{"type":"textfield","key":"x","logic":[{"name":"l"}]}]}""", "logic")]
    [InlineData("""{"components":[{"type":"textfield","key":"x","multiple":1}]}""", "multiple")]
    [InlineData("""{"components":[{"type":"select","key":"x","dataSrc":"url","data":{"url":"https://example.test"}}]}""", "dataSrc")]
    [InlineData("""{"components":[{"type":"textfield","key":"x","customClass":"col-md-6"}]}""", "customClass")]
    [InlineData("""{"components":[{"type":"textfield","key":"x","widget":{"type":"calendar"}}]}""", "widget")]
    [InlineData("""{"components":[{"type":"textfield","key":"x","widget":{"type":"input","format":"yyyy"}}]}""", "widget")]
    [InlineData("""{"components":[{"type":"button","key":"x","action":"event"}]}""", "button action 'event'")]
    [InlineData("""{"components":[{"type":"file","key":"x"}],"name":"nested"}""", "component 'file'")]
    public void Unsupported_features_are_reported(string form, string expected)
    {
        var errors = FormioSchema.UnsupportedFeatures(form);

        Assert.Contains(errors, error => error.Contains(expected));
    }

    [Fact]
    public void The_builders_plain_input_widget_is_not_a_feature()
    {
        // What the Studio builder actually saves for a dragged-in Text Field.
        Assert.Empty(FormioSchema.UnsupportedFeatures(
            """{"components":[{"type":"textfield","key":"x","widget":{"type":"input"}}]}"""));
    }

    [Fact]
    public void Datetime_component_is_supported()
    {
        Assert.Contains("datetime", FormioSchema.SupportedTypes);
        Assert.Empty(FormioSchema.UnsupportedFeatures(
            """{"components":[{"type":"datetime","key":"at"}]}"""));
    }

    [Fact]
    public void Entity_at_the_root_is_allowed()
    {
        Assert.Empty(FormioSchema.UnsupportedFeatures(
            """{"display":"form","entity":"Disclosure","components":[{"type":"textfield","key":"amount"}]}"""));
    }

    [Theory]
    [InlineData("""{"entity":42,"components":[]}""")]
    [InlineData("""{"entity":"","components":[]}""")]
    public void Entity_must_be_a_non_empty_string(string form)
    {
        Assert.Contains(FormioSchema.UnsupportedFeatures(form), error => error.Contains("entity"));
    }

    [Fact]
    public void Binding_reports_the_entity_and_only_input_keys()
    {
        var binding = FormioSchema.Binding("""
            {"entity":"Disclosure","components":[
              {"type":"textfield","key":"amount"},
              {"type":"columns","key":"layout","columns":[{"components":[
                {"type":"number","key":"copies"}]}]},
              {"type":"panel","key":"panel","components":[{"type":"select","key":"kind"}]},
              {"type":"fieldset","key":"group","components":[{"type":"checkbox","key":"urgent"}]},
              {"type":"button","key":"submit","action":"submit"}
            ]}
            """);

        Assert.Equal("Disclosure", binding.Entity);
        Assert.Equal(["amount", "copies", "kind", "urgent"], binding.Keys);
    }

    [Fact]
    public void Empty_defaults_are_not_errors()
    {
        // Form.io writes defaults back into saved schemas; a false/empty key is not a feature.
        const string form = """
            {"display":"form","components":[
              {"type":"textfield","key":"name",
               "calculateValue":"","customConditional":"","logic":[],
               "validate":{"custom":"","json":"","unique":false},
               "conditional":{"show":null,"when":null,"eq":""},
               "multiple":false}
            ]}
            """;

        Assert.Empty(FormioSchema.UnsupportedFeatures(form));
    }

    [Fact]
    public void Builder_saved_settings_are_read_by_publish_checks()
    {
        var fields = new Dictionary<string, FormModelField>
        {
            // The Form must keep the field at most 10 characters and it is required.
            ["title"] = new("title", "string", true, null, null, null, 10, null),
        };

        // The builder writes an empty string for an unset number and may save a set number as text.
        Assert.Empty(FormioSchema.LooserThanModel("""
            {"entity":"Disclosure","components":[
              {"type":"textfield","key":"title","validate":{"required":"true","minLength":"","maxLength":"3"}}
            ]}
            """, fields));

        // An empty string is still not set: against a model minimum the Form is looser.
        fields["title"] = new FormModelField("title", "string", true, null, null, 3, null, null);
        Assert.Contains(FormioSchema.LooserThanModel("""
            {"entity":"Disclosure","components":[
              {"type":"textfield","key":"title","validate":{"required":"true","minLength":""}}
            ]}
            """, fields), error => error.Contains("minLength absent"));
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("""{"display":"form"}""")]
    public void Malformed_drafts_are_reported(string content)
    {
        Assert.NotEmpty(FormioSchema.UnsupportedFeatures(content));
    }
}
