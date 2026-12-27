using System.Text.Json.Nodes;
using EgxGenesis.Forms;

namespace EgxGenesis.Api.Tests;

// Shared conformance corpus for the supported Form.io validation subset
// (ADR-0017, gate P4). The same forms/validation-cases.json runs against the
// real Form.io renderer in Chromium (web/tests/formio-offline.mjs, driven by
// FormioOfflineTests); any disagreement between the two blocks a Release.
public class FormValidationConformanceTests
{
    private static readonly JsonObject Corpus = JsonNode.Parse(
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "validation-cases.json")))!.AsObject();

    public static IEnumerable<object[]> Cases() => Corpus["cases"]!.AsArray()
        .Select((c, i) => new object[] { c!["name"]!.GetValue<string>(), i });

    [Fact]
    public void Canonical_ISO_day_validates_for_a_stored_record()
    {
        var component = JsonNode.Parse("""{"type":"day","key":"eventDate","validate":{"required":false}}""");

        Assert.Empty(FormioValidation.Validate(component, "2026-12-18"));
        Assert.Equal(["invalid_day"], FormioValidation.Validate(component, "2026-02-30"));
    }

    [Fact]
    public void Datetime_component_requires_an_offset()
    {
        var component = JsonNode.Parse("""{"type":"datetime","key":"at"}""");

        Assert.Equal(["invalid_datetime"], FormioValidation.Validate(component, "2026-12-11T14:30:00"));
        Assert.Empty(FormioValidation.Validate(component, "2026-12-11T14:30:00Z"));
        Assert.Empty(FormioValidation.Validate(component, "2026-12-11T14:30:00+02:00"));
    }

    [Fact]
    public void Stars_accepts_only_an_integer_1_to_5_or_empty_and_honours_required()
    {
        var optional = JsonNode.Parse("""{"type":"stars","key":"rating","validate":{"required":false}}""");
        foreach (var valid in new JsonNode?[]
                 {
                     null, JsonValue.Create(""), JsonValue.Create(1), JsonValue.Create(3), JsonValue.Create(5),
                 })
            Assert.Empty(FormioValidation.Validate(optional, valid));

        Assert.Equal(["min"], FormioValidation.Validate(optional, JsonValue.Create(0)));
        Assert.Equal(["max"], FormioValidation.Validate(optional, JsonValue.Create(6)));
        Assert.Equal(["integer"], FormioValidation.Validate(optional, JsonValue.Create(2.5)));
        Assert.Equal(["integer"], FormioValidation.Validate(optional, JsonValue.Create("abc")));
        Assert.Equal(["integer"], FormioValidation.Validate(optional, JsonValue.Create("3")));
        Assert.Equal(["integer"], FormioValidation.Validate(optional,
            JsonNode.Parse("""{"rating":3}""")));

        var required = JsonNode.Parse("""{"type":"stars","key":"rating","validate":{"required":true}}""");
        Assert.Equal(["required"], FormioValidation.Validate(required, null));
        Assert.Equal(["required"], FormioValidation.Validate(required, JsonValue.Create("")));
        Assert.Empty(FormioValidation.Validate(required, JsonValue.Create(4)));
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void ConformanceCase(string name, int index)
    {
        var testCase = Corpus["cases"]!.AsArray()[index]!.AsObject();
        var got = FormioValidation.Validate(testCase["component"], testCase["value"]);
        var want = testCase["expect"]!.AsObject()["errors"]!.AsArray()
            .Select(e => e!.GetValue<string>())
            .OrderBy(e => e)
            .ToList();

        Assert.True(
            got.SequenceEqual(want),
            $"case \"{name}\": .NET validator returned [{string.Join(", ", got)}], corpus expects [{string.Join(", ", want)}]");
    }
}
