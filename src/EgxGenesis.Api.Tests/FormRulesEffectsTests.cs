using System.Text.Json.Nodes;
using EgxGenesis.Forms;
using EgxGenesis.Rules;

namespace EgxGenesis.Api.Tests;

// One effects corpus (rules/effects-cases.json, issue #199) runs against both implementations:
// the browser's computeRuleEffects in web/src/rules/effects.conformance.test.ts and the
// server's FormRules.Effects here. Hidden/required are sets, calculated are tagged values,
// errors compare {rule, code} only.
public class FormRulesEffectsTests
{
    private static readonly JsonObject Corpus = JsonNode.Parse(
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "effects-cases.json")))!.AsObject();

    public static IEnumerable<object[]> Cases() => Corpus["cases"]!.AsArray()
        .Select((c, i) => new object[] { c!["name"]!.GetValue<string>(), i });

    [Theory]
    [MemberData(nameof(Cases))]
    public void Effects_corpus_agrees(string name, int index)
    {
        var testCase = Corpus["cases"]![index]!.AsObject();
        var form = new JsonObject
        {
            ["components"] = testCase["fields"]!.DeepClone(),
            ["rules"] = testCase["rules"]!.DeepClone(),
        };

        var effects = FormRules.Effects(form.ToJsonString(), testCase["data"]!.AsObject());
        var expect = testCase["expect"]!.AsObject();

        Assert.True(Sorted(expect["hidden"]!) == Sorted(effects.Hidden),
            $"case \"{name}\": hidden {Sorted(effects.Hidden)} != {Sorted(expect["hidden"]!)}");
        Assert.True(Sorted(expect["required"]!) == Sorted(effects.Required),
            $"case \"{name}\": required {Sorted(effects.Required)} != {Sorted(expect["required"]!)}");

        var expectedCalculated = expect["calculated"]!.AsObject()
            .OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => $"{pair.Key}={RuleValues.Canonical(RuleValues.Parse(pair.Value))}");
        var actualCalculated = effects.Calculated
            .OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => $"{pair.Key}={RuleValues.Canonical(RuleValues.Parse(pair.Value))}");
        Assert.Equal(expectedCalculated, actualCalculated);

        var failures = effects.Errors.Select(error => $"{error.Rule}|{error.Code}");
        var expectedFailures = expect["errors"]!.AsArray()
            .Select(error => $"{error!["rule"]!.GetValue<string>()}|{error["code"]!.GetValue<string>()}");
        Assert.Equal(expectedFailures, failures);
    }

    private static string Sorted(IEnumerable<string> values) =>
        string.Join(",", values.Order(StringComparer.Ordinal));

    private static string Sorted(JsonNode values) =>
        Sorted(values.AsArray().Select(value => value!.GetValue<string>()));
}
