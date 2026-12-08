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
    [InlineData("""{"components":[{"type":"button","key":"x","action":"event"}]}""", "button action 'event'")]
    [InlineData("""{"components":[{"type":"file","key":"x"}],"name":"nested"}""", "component 'file'")]
    public void Unsupported_features_are_reported(string form, string expected)
    {
        var errors = FormioSchema.UnsupportedFeatures(form);

        Assert.Contains(errors, error => error.Contains(expected));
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

    [Theory]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("""{"display":"form"}""")]
    public void Malformed_drafts_are_reported(string content)
    {
        Assert.NotEmpty(FormioSchema.UnsupportedFeatures(content));
    }
}
