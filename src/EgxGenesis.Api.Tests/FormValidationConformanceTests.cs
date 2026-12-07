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
