using EgxGenesis.Modules.Records;

namespace EgxGenesis.Api.Tests;

/// <summary>
/// Issue #175: a rejected Data Model is keyed by the JSON path the Studio marks, so the
/// Creator sees the error on the field (or on "content" when the root is wrong).
/// </summary>
public sealed class DataModelDefinitionTests
{
    [Theory]
    [InlineData("not json", "content")]
    [InlineData("""{"display":"form"}""", "content")]
    [InlineData("[]", "content")]
    [InlineData("""{"fields":[{"type":"string"}]}""", "fields[0].name")]
    [InlineData("""{"fields":[{"name":"x"}]}""", "fields[0].type")]
    [InlineData("""{"fields":[{"name":"x","type":"uuid"}]}""", "fields[0].type")]
    [InlineData("""{"fields":[{"name":"x","type":"string"},{"name":"x","type":"number"}]}""", "fields[1].name")]
    [InlineData("""{"fields":[{"name":"x","type":"string","pattern":"^a"}]}""", "fields[0].pattern")]
    [InlineData("""{"fields":[{"name":"x","type":"number","min":"0"}]}""", "fields[0].min")]
    [InlineData("""{"fields":[{"name":"x","type":"number","max":"9"}]}""", "fields[0].max")]
    [InlineData("""{"fields":[{"name":"x","type":"string","minLength":-1}]}""", "fields[0].minLength")]
    [InlineData("""{"fields":[{"name":"x","type":"string","maxLength":2.5}]}""", "fields[0].maxLength")]
    [InlineData("""{"fields":[{"name":"x","type":"string","format":"uuid"}]}""", "fields[0].format")]
    [InlineData("""{"fields":[{"name":"x","type":"decimal"}]}""", "fields[0].precision")]
    [InlineData("""{"fields":[{"name":"x","type":"decimal","precision":29}]}""", "fields[0].precision")]
    [InlineData("""{"fields":[{"name":"x","type":"decimal","precision":2,"scale":3}]}""", "fields[0].scale")]
    [InlineData("""{"fields":[{"name":"x","type":"string","precision":2}]}""", "fields[0].precision")]
    [InlineData("""{"fields":[{"name":"x","type":"datetime","min":1}]}""", "fields[0].min")]
    public void Rejections_carry_the_field_path(string definition, string path)
    {
        var error = Assert.Single(DataModelDefinition.Validate(definition));
        Assert.Equal(path, error.Path);
    }

    [Fact]
    public void Valid_definition_has_no_errors()
    {
        Assert.Empty(DataModelDefinition.Validate(
            """
            {"fields":[
              {"name":"amount","type":"number","required":true,"min":0,"max":10},
              {"name":"reason","type":"string","minLength":0,"maxLength":10,"format":"email"},
              {"name":"urgent","type":"boolean"},
              {"name":"eventDate","type":"date"},
              {"name":"at","type":"datetime"},
              {"name":"paid","type":"decimal","precision":12,"scale":2,"min":0}
            ]}
            """));
    }
}
