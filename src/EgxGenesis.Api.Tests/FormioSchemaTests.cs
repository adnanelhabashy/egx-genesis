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

    [Fact]
    public void Datagrid_bound_to_a_list_is_valid()
    {
        var fields = new Dictionary<string, FormModelField>
        {
            ["amount"] = new("amount", "number", false, null, null, null, null, null),
            ["lines"] = new("lines", "list", false, null, null, null, null, null, 1, 3,
            [
                new("amount", "decimal", false, null, null, null, null, null),
                new("sku", "string", true, null, null, 1, 10, null),
                new("note", "localisedText", false, null, null, null, null, null),
                new("due", "date", false, null, null, null, null, "date"),
            ]),
        };
        const string form = """
            {"entity":"Invoice","components":[
              {"type":"number","key":"amount"},
              {"type":"datagrid","key":"lines","validate":{"minLength":1,"maxLength":2},"components":[
                {"type":"number","key":"amount"},
                {"type":"textfield","key":"sku","validate":{"required":true,"minLength":2,"maxLength":8}},
                {"type":"localisedText","key":"note"},
                {"type":"day","key":"due"}
              ]}
            ]}
            """;

        Assert.Empty(FormioSchema.UnsupportedFeatures(form));
        Assert.Empty(FormioSchema.LooserThanModel(form, fields));
        Assert.Equal(["amount", "lines"], FormioSchema.Binding(form).Keys);

        // A grid child named amount never collides with the header field amount.
        var types = FormioSchema.ComponentTypes(form);
        Assert.Equal("number", types["amount"]);
        Assert.Equal("datagrid", types["lines"]);
        Assert.Equal("number", types["lines.amount"]);
        Assert.Equal("textfield", types["lines.sku"]);
        var paths = FormioSchema.FieldPaths(form);
        Assert.Contains(paths, path => path.Path == "lines.amount" && path.Parent == "lines");
        Assert.DoesNotContain(paths, path => path.Path == "amount" && path.Parent is not null);
    }

    [Fact]
    public void Datagrid_must_bind_a_list_field()
    {
        var fields = new Dictionary<string, FormModelField>
        {
            ["lines"] = new("lines", "string", false, null, null, null, null, null),
        };
        const string form = """{"entity":"Invoice","components":[{"type":"datagrid","key":"lines","components":[]}]}""";

        Assert.Contains(FormioSchema.LooserThanModel(form, fields),
            error => error.Contains("must bind a list field"));
    }

    [Fact]
    public void List_field_must_be_bound_by_a_datagrid()
    {
        var fields = new Dictionary<string, FormModelField>
        {
            ["lines"] = new("lines", "list", false, null, null, null, null, null, null, 5,
                [new("sku", "string", false, null, null, null, null, null)]),
        };
        const string form = """{"entity":"Invoice","components":[{"type":"textfield","key":"lines"}]}""";

        Assert.Contains(FormioSchema.LooserThanModel(form, fields),
            error => error.Contains("must be bound by a datagrid"));
    }

    [Theory]
    [InlineData("""{"type":"textfield","key":"missing"}""", "not a sub-field")]
    [InlineData("""{"type":"textfield","key":"amount"}""", "field \"lines.amount\" is \"decimal\"")]
    [InlineData("""{"type":"attachment","key":"sku"}""", "not supported inside a datagrid")]
    [InlineData("""{"type":"selectboxes","key":"sku"}""", "not supported inside a datagrid")]
    public void Datagrid_child_must_bind_a_compatible_sub_field(string child, string expected)
    {
        var fields = new Dictionary<string, FormModelField>
        {
            ["lines"] = new("lines", "list", false, null, null, null, null, null, null, 5,
            [
                new("sku", "string", false, null, null, null, null, null),
                new("amount", "decimal", false, null, null, null, null, null),
            ]),
        };
        var form = $$"""{"entity":"Invoice","components":[{"type":"datagrid","key":"lines","components":[{{child}}]}]}""";

        Assert.Contains(FormioSchema.LooserThanModel(form, fields), error => error.Contains(expected));
    }

    [Theory]
    [InlineData("""{"minLength":0,"maxLength":5}""", "minRows 1")]
    [InlineData("""{"minLength":1,"maxLength":9}""", "maxRows 3")]
    [InlineData("""{"minLength":1}""", "maxLength absent")]
    [InlineData("""{"maxLength":3}""", "minLength absent")]
    public void Grid_row_count_must_lie_inside_model_min_max_rows(string validate, string expected)
    {
        var fields = new Dictionary<string, FormModelField>
        {
            ["lines"] = new("lines", "list", false, null, null, null, null, null, 1, 3,
                [new("sku", "string", false, null, null, null, null, null)]),
        };
        var form = $$"""
            {"entity":"Invoice","components":[{"type":"datagrid","key":"lines","validate":{{validate}},
              "components":[{"type":"textfield","key":"sku"}]}]}
            """;

        Assert.Contains(FormioSchema.LooserThanModel(form, fields), error => error.Contains(expected));
    }

    [Fact]
    public void Grid_must_be_stricter_than_required_list()
    {
        var fields = new Dictionary<string, FormModelField>
        {
            ["lines"] = new("lines", "list", true, null, null, null, null, null, null, 3,
                [new("sku", "string", false, null, null, null, null, null)]),
        };
        const string form = """
            {"entity":"Invoice","components":[{"type":"datagrid","key":"lines","validate":{"minLength":0,"maxLength":3},
              "components":[{"type":"textfield","key":"sku"}]}]}
            """;

        Assert.Contains(FormioSchema.LooserThanModel(form, fields),
            error => error.Contains("required false is looser"));
    }

    [Theory]
    [InlineData("""{"type":"datagrid","key":"inner"}""", "nested datagrid")]
    [InlineData("""{"type":"editgrid","key":"inner"}""", "editgrid")]
    [InlineData("""{"type":"columns","key":"cols","columns":[]}""", "not supported inside a datagrid")]
    [InlineData("""{"type":"button","key":"b","action":"submit"}""", "not supported inside a datagrid")]
    [InlineData("""{"type":"select","key":"kind","lookup":"Kinds"}""", "lookup binding is not supported inside a datagrid")]
    public void Unsupported_grid_children_and_lookups_are_refused(string child, string expected)
    {
        var form = $$"""{"components":[{"type":"datagrid","key":"lines","components":[{{child}}]}]}""";

        Assert.Contains(FormioSchema.UnsupportedFeatures(form), error => error.Contains(expected));
    }

    [Theory]
    [InlineData("""{"conditionalAddButton":"show = true"}""", "conditionalAddButton")]
    [InlineData("""{"enableRowGroups":true}""", "enableRowGroups")]
    [InlineData("""{"rowGroups":[{"numberOfRows":2}]}""", "rowGroups")]
    [InlineData("""{"groupToggle":true}""", "groupToggle")]
    public void Grid_escape_hatches_are_refused(string settings, string expected)
    {
        var properties = settings.Trim('{', '}');
        var form = $$"""
            {"components":[{"type":"datagrid","key":"lines",{{properties}},"components":[
              {"type":"textfield","key":"sku"}]}]}
            """;

        Assert.Contains(FormioSchema.UnsupportedFeatures(form), error => error.Contains(expected));
    }

    [Fact]
    public void Empty_grid_escape_defaults_are_not_errors()
    {
        const string form = """
            {"components":[{"type":"datagrid","key":"lines","conditionalAddButton":"","enableRowGroups":false,
              "rowGroups":[],"groupToggle":false,"initEmpty":true,"reorder":true,
              "components":[{"type":"textfield","key":"sku"}]}]}
            """;

        Assert.Empty(FormioSchema.UnsupportedFeatures(form));
    }

    [Fact]
    public void WithoutFields_removes_a_grid_child_and_a_whole_grid()
    {
        const string form = """
            {"entity":"Invoice","components":[
              {"type":"datagrid","key":"lines","components":[
                {"type":"textfield","key":"sku"},
                {"type":"number","key":"amount"}
              ]},
              {"type":"textfield","key":"reference"}
            ]}
            """;

        var withoutChild = FormioSchema.WithoutFields(form, new HashSet<string> { "lines.amount", "reference" });
        var paths = FormioSchema.FieldPaths(withoutChild).Select(path => path.Path).ToArray();
        Assert.Equal(["lines", "lines.sku"], paths);

        var withoutGrid = FormioSchema.WithoutFields(form, new HashSet<string> { "lines" });
        Assert.Equal(["reference"], FormioSchema.FieldPaths(withoutGrid).Select(path => path.Path).ToArray());
    }

    [Theory]
    [InlineData("""{"components":[{"type":"textfield","key":"a"},{"type":"textfield","key":"a"}]}""", "a")]
    [InlineData("""{"components":[{"type":"datagrid","key":"lines","components":[{"type":"textfield","key":"a"},{"type":"number","key":"a"}]}]}""", "lines.a")]
    public void Duplicate_component_keys_are_refused_clearly(string form, string key)
    {
        var errors = FormioSchema.UnsupportedFeatures(form);

        Assert.Contains(errors, error => error.Contains("defined twice") && error.Contains(key));
    }

    [Theory]
    [InlineData("""{"components":[{"components":[{"type":"textfield","key":"a"}]}]}""", "form.components[0].type")]
    [InlineData("""{"components":[{"type":"columns","key":"c","columns":[{"components":[{"components":[]}]}]}]}""", "form.components[0].columns[0].components[0].type")]
    [InlineData("""{"components":[{"type":"datagrid","key":"lines","components":[{"components":[{"type":"textfield","key":"a"}]}]}]}""", "form.components[0].components[0].type")]
    public void Components_without_a_string_type_are_refused_everywhere(string form, string path)
    {
        var errors = FormioSchema.UnsupportedFeatures(form);

        Assert.Contains(errors, error => error.Contains(path));
    }

    [Fact]
    public void An_empty_grid_default_array_is_not_prefilled()
    {
        const string emptyRows = """
            {"components":[{"type":"datagrid","key":"lines","validate":{"required":true},
              "defaultValue":[{}],"components":[{"type":"textfield","key":"sku"}]}]}
            """;
        const string aValue = """
            {"components":[{"type":"datagrid","key":"lines","validate":{"required":true},
              "defaultValue":[{"sku":"A"}],"components":[{"type":"textfield","key":"sku"}]}]}
            """;

        Assert.False(Assert.Single(FormioSchema.FieldPaths(emptyRows), field => field.Path == "lines").Prefilled);
        Assert.True(Assert.Single(FormioSchema.FieldPaths(aValue), field => field.Path == "lines").Prefilled);
    }

    [Fact]
    public void Stars_requires_the_plugin_to_be_known_and_enabled()
    {
        const string form = """{"components":[{"type":"stars","key":"rating"}]}""";
        var stars = new HashSet<string>(StringComparer.Ordinal) { "stars" };

        Assert.Contains(FormioSchema.UnsupportedFeatures(form),
            error => error.Contains("component 'stars' is not supported"));
        Assert.Contains(FormioSchema.UnsupportedFeatures(form, knownPluginTypes: stars),
            error => error.Contains("component 'stars' is not enabled for this Application"));
        Assert.Contains(FormioSchema.UnsupportedFeatures(form, enabledPluginTypes: stars),
            error => error.Contains("component 'stars' is not supported"));
        Assert.Empty(FormioSchema.UnsupportedFeatures(form, stars, stars));
    }

    [Fact]
    public void Stars_is_refused_inside_a_datagrid()
    {
        const string form = """
            {"components":[{"type":"datagrid","key":"lines","components":[
              {"type":"stars","key":"rating"}
            ]}]}
            """;
        var stars = new HashSet<string>(StringComparer.Ordinal) { "stars" };

        Assert.Contains(FormioSchema.UnsupportedFeatures(form, stars, stars),
            error => error.Contains("component 'stars' is not supported inside a datagrid"));
    }

    [Theory]
    [InlineData("string", "string")]
    [InlineData("number", "number")]
    [InlineData("decimal", "decimal")]
    public void Stars_binds_only_to_an_integer_field(string fieldType, string expectedType)
    {
        var fields = new Dictionary<string, FormModelField>
        {
            ["rating"] = new("rating", fieldType, false, null, null, null, null, null),
        };

        Assert.Contains(FormioSchema.LooserThanModel(
                """{"entity":"Review","components":[{"type":"stars","key":"rating"}]}""", fields),
            error => error.Contains("is a \"stars\" component but field \"rating\" is \"" + expectedType + "\""));
    }

    [Fact]
    public void Stars_bounds_are_one_to_five_and_stricter_only()
    {
        const string form = """
            {"entity":"Review","components":[{"type":"stars","key":"rating","validate":{"required":true}}]}
            """;
        Dictionary<string, FormModelField> Fields(bool required, decimal? min, decimal? max) =>
            new() { ["rating"] = new("rating", "integer", required, min, max, null, null, null) };

        Assert.Empty(FormioSchema.LooserThanModel(form, Fields(true, 1, 5)));
        Assert.Empty(FormioSchema.LooserThanModel(form, Fields(true, 0, 10)));
        Assert.Contains(FormioSchema.LooserThanModel(form, Fields(true, 2, 5)),
            error => error.Contains("min 1 is looser") && error.Contains("min 2"));
        Assert.Contains(FormioSchema.LooserThanModel(form, Fields(true, 1, 3)),
            error => error.Contains("max 5 is looser") && error.Contains("max 3"));
        Assert.Contains(FormioSchema.LooserThanModel(
                """{"entity":"Review","components":[{"type":"stars","key":"rating"}]}""",
                Fields(true, 1, 5)),
            error => error.Contains("required false is looser"));
    }

    [Fact]
    public void WithoutFields_removes_a_stars_component()
    {
        const string form = """
            {"components":[{"type":"stars","key":"rating"},{"type":"textfield","key":"note"}]}
            """;
        var without = FormioSchema.WithoutFields(form, new HashSet<string> { "rating" });

        Assert.Equal(["note"], FormioSchema.FieldPaths(without).Select(path => path.Path));
    }
}
