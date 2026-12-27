using System.Globalization;
using System.Text.Json.Nodes;
using EgxGenesis.Modules.Rules;
using EgxGenesis.Plugins;
using EgxGenesis.Rules;
using Microsoft.Extensions.DependencyInjection;

namespace EgxGenesis.Api.Tests;

// Shared conformance corpus for the typed Rule format (ADR-0007, gate P5).
// The same rules/conformance-cases.json runs against the TypeScript evaluator
// in web/src/rules/evaluator.conformance.test.ts; any disagreement blocks a Release.
public class RuleConformanceTests
{
    static RuleConformanceTests() => RuleFunctionAdapter.RegisterFunctions();

    private static readonly JsonObject Corpus = JsonNode.Parse(
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "conformance-cases.json")))!.AsObject();

    public static IEnumerable<object[]> Cases() => Corpus["cases"]!.AsArray()
        .Select((c, i) => new object[] { c!["name"]!.GetValue<string>(), i });

    [Theory]
    [MemberData(nameof(Cases))]
    public void ConformanceCase(string name, int index)
    {
        var testCase = Corpus["cases"]!.AsArray()[index]!.AsObject();
        var rule = testCase["build"] is JsonObject build ? Expand(build) : testCase["rule"];
        var result = RuleEvaluator.Evaluate(rule, testCase["data"]);
        var expect = testCase["expect"]!.AsObject();

        if (expect["error"] is JsonObject error)
        {
            Assert.False(result.Ok, $"case \"{name}\": expected a rule error, got {(result.Ok ? CanonicalActual(result.Value) : "an error")}");
            Assert.Equal(error["code"]!.GetValue<string>(), result.Code);
            return;
        }

        Assert.True(result.Ok, $"case \"{name}\": {result.Message}");
        Assert.Equal(CanonicalExpected(expect["value"]), CanonicalActual(result.Value));
    }

    // Cap families are generated so the corpus pins the boundaries without 300 lines of JSON:
    // build.depth: n means n levels (n - 1 nested `not` nodes around a true literal);
    // build.args: n means an `and` of n true literals.
    private static JsonNode Expand(JsonObject build)
    {
        if (build["depth"] is JsonValue depthValue)
        {
            JsonNode node = new JsonObject { ["lit"] = new JsonObject { ["t"] = "bool", ["v"] = true } };
            for (var level = 1; level < depthValue.GetValue<int>(); level++)
                node = new JsonObject { ["op"] = "not", ["args"] = new JsonArray(node) };
            return node;
        }
        var args = new JsonArray();
        for (var index = 0; index < build["args"]!.GetValue<int>(); index++)
            args.Add(new JsonObject { ["lit"] = new JsonObject { ["t"] = "bool", ["v"] = true } });
        return new JsonObject { ["op"] = build["op"]!.GetValue<string>(), ["args"] = args };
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
            "datetime" => StringJson("datetime", o["v"]!.GetValue<string>()),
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
        RuleValue.DateTimeValue at => StringJson("datetime", RuleValues.CanonicalDateTime(at.V)),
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
        var unknownOp = rules.Evaluate("""{"op":"nope","args":[]}""", "{}");
        Assert.False(unknownOp.Ok);
        Assert.Equal("missing_function", unknownOp.Code);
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
        RuleFunctionAdapter.RegisterFunctions();
        Assert.Equal(
            ["add", "all", "and", "any", "count", "date_add", "date_diff", "div", "duration", "egx_money_round",
             "empty", "eq", "gt", "gte", "in", "is_null", "lt", "lte", "max", "min", "mul", "ne", "not", "or",
             "sub", "sum"],
            Module().Functions);
    }
}
