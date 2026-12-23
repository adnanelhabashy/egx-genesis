using System.Text.Json.Nodes;
using EgxGenesis.Forms;
using EgxGenesis.Rules;

namespace EgxGenesis.Api.Tests;

/// <summary>
/// Issue #71 (ADR-0007): the Form Rule set at the schema root is validated at Publish,
/// its browser-recorded test cases must agree with the .NET evaluator, and the server
/// recomputes visibility, conditional required and calculations for every submission.
/// </summary>
public class FormRulesTests
{
    private const string Form = """
        {
          "display": "form",
          "components": [
            {"type": "select", "key": "kind"},
            {"type": "number", "key": "amount"},
            {"type": "number", "key": "fee"},
            {"type": "number", "key": "total"},
            {"type": "textfield", "key": "reason"},
            {"type": "checkbox", "key": "urgent"}
          ],
          "rules": [
            {
              "key": "amount-visible",
              "kind": "visibility",
              "target": "amount",
              "expression": {"op": "eq", "args": [
                {"field": "kind"}, {"lit": {"t": "string", "v": "senior"}}
              ]},
              "tests": [
                {"name": "senior", "data": {"kind": {"t": "string", "v": "senior"}},
                 "expect": {"value": {"t": "bool", "v": true}}},
                {"name": "clerk", "data": {"kind": {"t": "string", "v": "clerk"}},
                 "expect": {"value": {"t": "bool", "v": false}}}
              ]
            }
          ]
        }
        """;

    [Fact]
    public void A_rule_set_whose_browser_expectations_match_the_server_validates()
    {
        Assert.Empty(FormRules.Validate(Form));
    }

    [Fact]
    public void Publish_blocks_on_evaluator_disagreement()
    {
        var form = Form.Replace(
            "\"expect\": {\"value\": {\"t\": \"bool\", \"v\": false}}",
            "\"expect\": {\"value\": {\"t\": \"bool\", \"v\": true}}");

        var errors = FormRules.Validate(form);

        Assert.Contains(errors, error => error.Contains("evaluator disagreement")
            && error.Contains("amount-visible") && error.Contains("clerk"));
    }

    [Fact]
    public void Publish_requires_structural_tests_and_known_fields()
    {
        var noTests = Form.Replace("\"tests\": [", "\"unusedTests\": [");
        Assert.Contains(FormRules.Validate(noTests), error => error.Contains("tests must be an array"));

        var unknownField = Form.Replace("\"field\": \"kind\"", "\"field\": \"missing\"");
        Assert.Contains(FormRules.Validate(unknownField), error => error.Contains("\"missing\" is not a field"));
    }

    [Fact]
    public void Hidden_fields_are_removed_and_child_rules_see_the_parent_as_null()
    {
        const string form = """
            {
              "display": "form",
              "components": [
                {"type": "select", "key": "kind"},
                {"type": "number", "key": "amount"},
                {"type": "checkbox", "key": "urgent"}
              ],
              "rules": [
                {"key": "show-kind", "kind": "visibility", "target": "kind",
                 "expression": {"op": "is_null", "args": [{"field": "urgent"}]},
                 "tests": [{"name": "no urgent", "data": {"urgent": {"t": "null"}},
                            "expect": {"value": {"t": "bool", "v": true}}}]},
                {"key": "show-amount", "kind": "visibility", "target": "amount",
                 "expression": {"op": "eq", "args": [
                   {"field": "kind"}, {"lit": {"t": "string", "v": "senior"}}]},
                 "tests": [{"name": "senior", "data": {"kind": {"t": "string", "v": "senior"}},
                            "expect": {"value": {"t": "bool", "v": true}}}]}
              ]
            }
            """;

        var result = FormRules.Apply(form, JsonNode.Parse(
            """{"urgent": true, "kind": "senior", "amount": 500}""")!.AsObject());

        Assert.Empty(result.Errors);
        Assert.False(result.Data.ContainsKey("kind"));
        Assert.False(result.Data.ContainsKey("amount"));
        Assert.True(result.Data["urgent"]!.GetValue<bool>());
    }

    [Fact]
    public void Rules_tag_a_day_as_a_date_and_a_datetime_as_utc()
    {
        const string form = """
            {
              "display": "form",
              "components": [
                {"type": "day", "key": "eventDate", "dayFirst": true},
                {"type": "datetime", "key": "at"}
              ],
              "rules": [
                {"key": "day-visible", "kind": "visibility", "target": "eventDate",
                 "expression": {"op": "eq", "args": [
                   {"field": "eventDate"}, {"lit": {"t": "date", "v": "2026-03-15"}}]},
                 "tests": [{"name": "date", "data": {},
                            "expect": {"value": {"t": "bool", "v": true}}}]},
                {"key": "datetime-visible", "kind": "visibility", "target": "at",
                 "expression": {"op": "eq", "args": [
                   {"field": "at"}, {"lit": {"t": "datetime", "v": "2026-12-11T12:30:00Z"}}]},
                 "tests": [{"name": "utc", "data": {},
                            "expect": {"value": {"t": "bool", "v": true}}}]}
              ]
            }
            """;

        // 15/03/2026 is dd/MM/yyyy (dayFirst); the +02:00 datetime is the same UTC instant.
        var effects = FormRules.Effects(form, JsonNode.Parse(
            """{"eventDate": "15/03/2026", "at": "2026-12-11T14:30:00+02:00"}""")!.AsObject());

        Assert.Empty(effects.Errors);
        Assert.Empty(effects.Hidden);
    }

    [Fact]
    public void Calculations_are_exact_and_run_in_declaration_order()
    {
        const string form = """
            {
              "display": "form",
              "components": [
                {"type": "number", "key": "amount"},
                {"type": "number", "key": "fee"},
                {"type": "number", "key": "total"}
              ],
              "rules": [
                {"key": "total-markup", "kind": "calculation", "target": "total",
                 "expression": {"op": "mul", "args": [
                   {"op": "add", "args": [{"field": "amount"}, {"field": "fee"}]},
                   {"lit": {"t": "decimal", "v": "1.1"}}]},
                 "tests": [{"name": "markup", "data": {"amount": {"t": "decimal", "v": "0.1"},
                                                      "fee": {"t": "decimal", "v": "0.2"}},
                            "expect": {"value": {"t": "decimal", "v": "0.33"}}}]}
              ]
            }
            """;

        var result = FormRules.Apply(form, JsonNode.Parse(
            """{"amount": 0.1, "fee": 0.2, "total": 999}""")!.AsObject());

        Assert.Empty(result.Errors);
        Assert.Equal(0.33m, result.Data["total"]!.GetValue<decimal>());
    }

    [Fact]
    public void Conditional_required_rejects_a_missing_visible_field()
    {
        const string form = """
            {
              "display": "form",
              "components": [
                {"type": "number", "key": "amount"},
                {"type": "textfield", "key": "reason"}
              ],
              "rules": [
                {"key": "reason-required", "kind": "required", "target": "reason",
                 "expression": {"op": "gt", "args": [{"field": "amount"},
                                                      {"lit": {"t": "decimal", "v": "100"}}]},
                 "tests": [{"name": "large", "data": {"amount": {"t": "decimal", "v": "500"}},
                            "expect": {"value": {"t": "bool", "v": true}}}]}
              ]
            }
            """;

        var result = FormRules.Apply(form, JsonNode.Parse("""{"amount": 500}""")!.AsObject());

        var error = Assert.Single(result.Errors);
        Assert.Equal("reason", error.Field);
        Assert.Equal("Required.", error.Message);
    }

    [Fact]
    public void Number_fields_use_the_same_plain_decimal_rule_as_the_browser()
    {
        foreach (var amount in new[] { "\"1e3\"", "\"+5\"", "\"79228162514264337593543950336\"" })
        {
            var result = FormRules.Apply(Form, JsonNode.Parse(
                $$"""{"kind": "senior", "amount": {{amount}}}""")!.AsObject());
            Assert.Contains(result.Errors, error => error.Field == "amount");
        }

        var overflow = FormRules.Apply(Form, JsonNode.Parse(
            """{"kind": "senior", "amount": 1e29}""")!.AsObject());
        Assert.Contains(overflow.Errors, error => error.Field == "amount");
    }

    [Fact]
    public void Rule_ast_caps_expression_depth()
    {
        JsonNode expression = JsonNode.Parse("""{"lit":{"t":"bool","v":true}}""")!;
        for (var depth = 0; depth < 40; depth++)
            expression = new JsonObject { ["op"] = "not", ["args"] = new JsonArray(expression) };

        Assert.Contains(RuleAst.Validate(expression, ["amount"]), error => error.Contains("too deep"));
    }

    [Fact]
    public void Publish_rejects_unknown_operators_and_calculation_cycles()
    {
        var unknown = Form.Replace("\"op\": \"eq\"", "\"op\": \"nope\"");
        Assert.Contains(FormRules.Validate(unknown), error => error.Contains("unknown op \"nope\""));

        const string cycle = """
            {
              "display": "form",
              "components": [
                {"type": "number", "key": "a"},
                {"type": "number", "key": "b"}
              ],
              "rules": [
                {"key": "a-rule", "kind": "calculation", "target": "a",
                 "expression": {"op": "add", "args": [{"field": "b"}, {"lit": {"t": "decimal", "v": "1"}}]},
                 "tests": [{"name": "v", "data": {}, "expect": {"value": {"t": "decimal", "v": "1"}}}]},
                {"key": "b-rule", "kind": "calculation", "target": "b",
                 "expression": {"op": "add", "args": [{"field": "a"}, {"lit": {"t": "decimal", "v": "1"}}]},
                 "tests": [{"name": "v", "data": {}, "expect": {"value": {"t": "decimal", "v": "1"}}}]}
              ]
            }
            """;
        Assert.Contains(FormRules.Validate(cycle), error => error.Contains("calculation cycle"));
    }

    [Theory]
    // One past System.Decimal.MaxValue, then a 31-digit 1e30 written out plainly.
    [InlineData("79228162514264337593543950336")]
    [InlineData("1000000000000000000000000000000")]
    public void Publish_rejects_a_decimal_literal_outside_the_server_range(string literal)
    {
        var form = """
            {
              "display": "form",
              "components": [{"type": "select", "key": "kind"}],
              "rules": [
                {"key": "kind-is-huge", "kind": "visibility", "target": "kind",
                 "expression": {"op": "eq", "args": [
                   {"field": "kind"}, {"lit": {"t": "decimal", "v": "__LITERAL__"}}
                 ]},
                 "tests": [{"name": "any", "data": {},
                            "expect": {"value": {"t": "bool", "v": false}}}]}
              ]
            }
            """.Replace("__LITERAL__", literal);

        // decimal.js accepts the literal; System.Decimal cannot, so Publish must refuse the
        // Rule here instead of shipping one whose browser result has no server counterpart
        // (issue #269).
        var error = Assert.Single(FormRules.Validate(form));
        Assert.StartsWith("rules[0].expression", error);
        Assert.Contains("decimal value must be a plain decimal string", error);
    }

    [Fact]
    public void A_malformed_rule_set_fails_closed()
    {
        var form = Form.Replace("\"op\": \"eq\"", "\"op\": \"nope\"");

        var result = FormRules.Apply(form, JsonNode.Parse("""{"kind": "senior"}""")!.AsObject());

        Assert.NotEmpty(result.Errors);
        Assert.Empty(result.Data);
    }

    [Fact]
    public void An_untouched_text_field_is_an_empty_string_not_null()
    {
        const string form = """
            {
              "display": "form",
              "components": [
                {"type": "textfield", "key": "reason"},
                {"type": "number", "key": "amount"}
              ],
              "rules": [
                {"key": "amount-visible", "kind": "visibility", "target": "amount",
                 "expression": {"op": "is_null", "args": [{"field": "reason"}]},
                 "tests": [{"name": "missing", "data": {},
                            "expect": {"value": {"t": "bool", "v": true}}}]}
              ]
            }
            """;

        // Form.io submits an untouched text field as ""; that is a string, not null, so the
        // Rule hides amount. A number's empty string is null.
        var result = FormRules.Apply(form, JsonNode.Parse(
            """{"reason": "", "amount": 5}""")!.AsObject());

        Assert.Empty(result.Errors);
        Assert.False(result.Data.ContainsKey("amount"));
    }

    [Fact]
    public void Rule_test_data_may_use_names_that_are_forbidden_on_components()
    {
        // rules are validated separately; a test payload key called "logic" is data, not a
        // Form.io feature.
        var form = Form.Replace(
            "\"data\": {\"kind\": {\"t\": \"string\", \"v\": \"senior\"}}",
            "\"data\": {\"kind\": {\"t\": \"string\", \"v\": \"senior\"}, \"logic\": {\"t\": \"bool\", \"v\": true}}");

        Assert.Empty(FormioSchema.UnsupportedFeatures(form));
        Assert.Empty(FormRules.Validate(form));
    }

    [Fact]
    public void A_guarded_calculation_with_a_hidden_input_leaves_the_result_empty()
    {
        // What the visual editor writes for total = amount + fee (#71 review): a hidden or
        // empty input is null, and arithmetic on null is a Rule error, so the guard yields null.
        const string form = """
            {"display":"form","components":[
              {"type":"number","key":"amount"},{"type":"number","key":"fee"},
              {"type":"number","key":"total"},{"type":"checkbox","key":"hasFee"}],
             "rules":[
              {"key":"fee-visible","kind":"visibility","target":"fee",
               "expression":{"op":"eq","args":[{"field":"hasFee"},{"lit":{"t":"bool","v":true}}]},
               "tests":[{"name":"a","data":{"hasFee":{"t":"bool","v":true}},"expect":{"value":{"t":"bool","v":true}}}]},
              {"key":"total","kind":"calculation","target":"total",
               "expression":{"op":"if","args":[
                 {"op":"or","args":[{"op":"is_null","args":[{"field":"amount"}]},{"op":"is_null","args":[{"field":"fee"}]}]},
                 {"lit":{"t":"null"}},
                 {"op":"add","args":[{"field":"amount"},{"field":"fee"}]}]},
               "tests":[
                 {"name":"both","data":{"amount":{"t":"decimal","v":"1"},"fee":{"t":"decimal","v":"2"}},"expect":{"value":{"t":"decimal","v":"3"}}},
                 {"name":"no fee","data":{"amount":{"t":"decimal","v":"1"}},"expect":{"value":{"t":"null"}}}]}]}
            """;
        Assert.Empty(FormRules.Validate(form));

        var hidden = FormRules.Apply(form, JsonNode.Parse("""{"amount":10,"fee":5,"hasFee":false,"total":999}""")!.AsObject());
        Assert.Empty(hidden.Errors);
        Assert.False(hidden.Data.ContainsKey("fee"));
        Assert.False(hidden.Data.ContainsKey("total")); // the client's 999 is never kept

        var shown = FormRules.Apply(form, JsonNode.Parse("""{"amount":10,"fee":5,"hasFee":true}""")!.AsObject());
        Assert.Empty(shown.Errors);
        Assert.Equal(15m, shown.Data["total"]!.GetValue<decimal>());
    }

    [Fact]
    public void Stars_is_read_shown_hidden_required_and_never_a_calculation_target()
    {
        const string valid = """
            {"display":"form","components":[
              {"type":"stars","key":"rating"},{"type":"textfield","key":"reason"},
              {"type":"number","key":"total"}],
             "rules":[
              {"key":"show-reason","kind":"visibility","target":"reason",
               "expression":{"op":"gt","args":[{"field":"rating"},{"lit":{"t":"decimal","v":"3"}}]},
               "tests":[{"name":"four","data":{"rating":{"t":"decimal","v":"4"}},
                 "expect":{"value":{"t":"bool","v":true}}}]},
              {"key":"require-rating","kind":"required","target":"rating",
               "expression":{"op":"eq","args":[{"field":"reason"},{"lit":{"t":"string","v":"audit"}}]},
               "tests":[{"name":"audit","data":{"reason":{"t":"string","v":"audit"}},
                 "expect":{"value":{"t":"bool","v":true}}}]},
              {"key":"total","kind":"calculation","target":"total",
               "expression":{"op":"add","args":[{"field":"rating"},{"lit":{"t":"decimal","v":"1"}}]},
               "tests":[{"name":"four","data":{"rating":{"t":"decimal","v":"4"}},
                 "expect":{"value":{"t":"decimal","v":"5"}}}]}
             ]}
            """;
        Assert.Empty(FormRules.Validate(valid));

        var result = FormRules.Apply(valid, JsonNode.Parse("""{"rating":"4","reason":"other"}""")!.AsObject());
        Assert.Empty(result.Errors);
        Assert.Equal(5m, result.Data["total"]!.GetValue<decimal>());
        Assert.Equal("other", result.Data["reason"]!.GetValue<string>());

        var hidden = FormRules.Apply(valid, JsonNode.Parse("""{"rating":2,"reason":"hidden"}""")!.AsObject());
        Assert.Empty(hidden.Errors);
        Assert.False(hidden.Data.ContainsKey("reason"));

        const string invalid = """
            {"display":"form","components":[{"type":"stars","key":"rating"}],
             "rules":[{"key":"set-rating","kind":"calculation","target":"rating",
               "expression":{"op":"add","args":[{"field":"rating"},{"lit":{"t":"decimal","v":"1"}}]},
               "tests":[{"name":"one","data":{"rating":{"t":"decimal","v":"1"}},
                 "expect":{"value":{"t":"decimal","v":"2"}}}]}]}
            """;
        Assert.Contains(FormRules.Validate(invalid),
            error => error.Contains("must be a number field for a calculation"));
    }

    [Fact]
    public void Result_scale_cap_rejects_a_result_with_more_than_8_decimals()
    {
        const string wide = """
            {"display":"form","components":[{"type":"number","key":"total"}],
             "rules":[{"key":"total","kind":"calculation","target":"total",
               "expression":{"op":"mul","args":[{"lit":{"t":"decimal","v":"1.23456789"}},{"lit":{"t":"decimal","v":"1.23456789"}}]},
               "tests":[{"name":"v","data":{},"expect":{"value":{"t":"decimal","v":"1.5241578750190521"}}}]}]}
            """;
        Assert.Contains(FormRules.Validate(wide), error => error.Contains("result scale 16 exceeds 8"));

        const string narrow = """
            {"display":"form","components":[{"type":"number","key":"total"}],
             "rules":[{"key":"total","kind":"calculation","target":"total",
               "expression":{"op":"div","args":[{"lit":{"t":"decimal","v":"1"}},{"lit":{"t":"decimal","v":"3"}}]},
               "tests":[{"name":"v","data":{},"expect":{"value":{"t":"decimal","v":"0.33333333"}}}]}]}
            """;
        Assert.DoesNotContain(FormRules.Validate(narrow), error => error.Contains("result scale"));
    }

    [Fact]
    public void Publish_warns_when_a_visibility_rule_can_hide_a_required_data_model_field()
    {
        const string hidden = """
            {"display":"form","components":[{"type":"select","key":"kind"},{"type":"number","key":"amount"}],
             "rules":[{"key":"hide-amount","kind":"visibility","target":"amount",
               "expression":{"op":"eq","args":[{"field":"kind"},{"lit":{"t":"string","v":"clerk"}}]},
               "tests":[{"name":"clerk","data":{"kind":{"t":"string","v":"clerk"}},"expect":{"value":{"t":"bool","v":true}}}]}]}
            """;
        var warning = Assert.Single(FormRules.PublishWarnings(hidden, ["amount"]));
        Assert.Equal("hidden_required_field", warning.Code);
        Assert.Equal("hide-amount", warning.Rule);
        Assert.Equal("amount", warning.Field);

        // A constant false can never hide the field; a constant true always does.
        var never = hidden.Replace(
            """{"op":"eq","args":[{"field":"kind"},{"lit":{"t":"string","v":"clerk"}}]}""",
            """{"lit":{"t":"bool","v":false}}""");
        Assert.Empty(FormRules.PublishWarnings(never, ["amount"]));
        var always = never.Replace("""{"t":"bool","v":false}""", """{"t":"bool","v":true}""");
        Assert.Single(FormRules.PublishWarnings(always, ["amount"]));

        // A field that is not required in the Data Model is never a warning.
        Assert.Empty(FormRules.PublishWarnings(hidden, []));
    }
}
