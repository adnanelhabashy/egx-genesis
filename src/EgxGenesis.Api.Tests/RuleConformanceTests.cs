using System.Globalization;
using System.Text.Json.Nodes;
using EgxGenesis.Modules.Rules;
using EgxGenesis.Rules;
using Microsoft.Extensions.DependencyInjection;

namespace EgxGenesis.Api.Tests;

// Shared conformance corpus for the typed Rule format (ADR-0007, gate P5).
// The same rules/conformance-cases.json runs against the TypeScript evaluator
// in web/src/rules/evaluator.conformance.test.ts; any disagreement blocks a Release.
public class RuleConformanceTests
{
    private static readonly JsonObject Corpus = JsonNode.Parse(
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "conformance-cases.json")))!.AsObject();

    public static IEnumerable<object[]> Cases() => Corpus["cases"]!.AsArray()
        .Select((c, i) => new object[] { c!["name"]!.GetValue<string>(), i });

    [Theory]
    [MemberData(nameof(Cases))]
    public void ConformanceCase(string name, int index)
    {
        var testCase = Corpus["cases"]!.AsArray()[index]!.AsObject();
        var result = RuleEvaluator.Evaluate(testCase["rule"], testCase["data"]);
        var expect = testCase["expect"]!.AsObject();

        if (expect["error"] is not null)
        {
            Assert.False(result.Ok, $"case \"{name}\": expected a rule error, got {(result.Ok ? CanonicalActual(result.Value) : "an error")}");
            return;
        }

        Assert.True(result.Ok, $"case \"{name}\": {result.Error}");
        Assert.Equal(CanonicalExpected(expect["value"]), CanonicalActual(result.Value));
    }

    // Both sides canonicalize decimals to plain notation without trailing
    // zeros, so a non-canonical corpus expectation fails here as it does in
    // the TypeScript suite.
    private static string CanonicalExpected(JsonNode? node)
    {
        var o = node!.AsObject();
        return o["t"]!.GetValue<string>() switch
        {
            "null" => "{\"t\":\"null\"}",
            "bool" => BoolJson(o["v"]!.GetValue<bool>()),
            "decimal" => DecimalJson(decimal.Parse(o["v"]!.GetValue<string>(), CultureInfo.InvariantCulture)),
            "string" => StringJson("string", o["v"]!.GetValue<string>()),
            "date" => StringJson("date", o["v"]!.GetValue<string>()),
            "list" => $"{{\"t\":\"list\",\"v\":[{string.Join(",", o["v"]!.AsArray().Select(CanonicalExpected))}]}}",
            _ => throw new InvalidOperationException($"unexpected expected value type: {o["t"]}"),
        };
    }

    private static string CanonicalActual(RuleValue? value) => value switch
    {
        RuleValue.NullValue => "{\"t\":\"null\"}",
        RuleValue.BoolValue b => BoolJson(b.V),
        RuleValue.DecimalValue d => DecimalJson(d.V),
        RuleValue.StringValue s => StringJson("string", s.V),
        RuleValue.DateValue date => StringJson("date", date.V.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)),
        RuleValue.ListValue l => $"{{\"t\":\"list\",\"v\":[{string.Join(",", l.V.Select(CanonicalActual))}]}}",
        null => throw new InvalidOperationException("no value"),
    };

    private static string BoolJson(bool v) => $"{{\"t\":\"bool\",\"v\":{v.ToString().ToLowerInvariant()}}}";

    private static string StringJson(string type, string v) => $"{{\"t\":\"{type}\",\"v\":{JsonValue.Create(v)}}}";

    private static string DecimalJson(decimal d) => $"{{\"t\":\"decimal\",\"v\":{JsonValue.Create(CanonicalDecimal(d))}}}";

    private static string CanonicalDecimal(decimal d)
    {
        var s = d.ToString(CultureInfo.InvariantCulture);
        var dot = s.IndexOf('.');
        if (dot < 0)
            return s;
        s = s.TrimEnd('0');
        return s.EndsWith('.') ? s[..^1] : s;
    }
}

/// <summary>The Rules module seam returns canonical tagged JSON and exposes the function
/// registry, so the Evaluate Rule Activity (#72) and Publish share one engine.</summary>
public class RulesModuleTests
{
    private static IRules Module() => new ServiceCollection()
        .AddRulesModule()
        .BuildServiceProvider()
        .GetRequiredService<IRules>();

    [Fact]
    public void Evaluate_returns_the_canonical_tagged_value()
    {
        var result = Module().Evaluate(
            """{"op":"div","args":[{"lit":{"t":"decimal","v":"1"}},{"lit":{"t":"decimal","v":"8"}}]}""",
            "{}");

        Assert.True(result.Ok);
        Assert.Equal("""{"t":"decimal","v":"0.125"}""", result.Value);
    }

    [Fact]
    public void Evaluate_reports_rule_and_json_errors()
    {
        var rules = Module();
        Assert.False(rules.Evaluate("""{"op":"nope","args":[]}""", "{}").Ok);
        Assert.False(rules.Evaluate("not json", "{}").Ok);
        Assert.False(rules.Evaluate("{}", "{}").Ok);
    }

    [Fact]
    public void The_function_name_grammar_matches_the_TypeScript_side()
    {
        Assert.Throws<ArgumentException>(() =>
            RuleFunctions.Register("2b", 0, _ => new RuleValue.NullValue()));
    }

    [Fact]
    public void The_function_registry_matches_the_TypeScript_side()
    {
        Assert.Equal(
            ["add", "and", "div", "empty", "eq", "gt", "gte", "in", "is_null", "lt", "lte", "mul", "ne", "not", "or", "sub"],
            Module().Functions);
    }
}
