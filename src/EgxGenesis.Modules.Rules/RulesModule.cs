using System.Text.Json;
using System.Text.Json.Nodes;
using EgxGenesis.Rules;
using Microsoft.Extensions.DependencyInjection;

namespace EgxGenesis.Modules.Rules;

/// <summary>The result of evaluating one Rule expression: the canonical tagged value, or
/// an error. Callers compare values; error messages are not part of the contract.</summary>
public sealed record RuleEvaluation(bool Ok, string? Value, string? Code, string? Error);

/// <summary>The Rules module seam (ADR-0001, ADR-0007). The evaluator itself is
/// EgxGenesis.Rules, shared with Publish validation and the browser conformance corpus.</summary>
public interface IRules
{
    /// <summary>Evaluates a Rule expression against tagged Rule data. Inputs and the
    /// result are JSON strings; the result is canonical tagged JSON.</summary>
    RuleEvaluation Evaluate(string ruleJson, string dataJson);

    /// <summary>The trusted function names both evaluators implement.</summary>
    IReadOnlyList<string> Functions { get; }
}

internal sealed class RulesModule : IRules
{
    public IReadOnlyList<string> Functions => RuleFunctions.Names;

    public RuleEvaluation Evaluate(string ruleJson, string dataJson)
    {
        try
        {
            var rule = JsonNode.Parse(ruleJson);
            var data = JsonNode.Parse(dataJson);
            if (rule is null || data is null)
                return new RuleEvaluation(false, null, null, "rule and data must be JSON values");
            var result = RuleEvaluator.Evaluate(rule, data);
            return result.Ok
                ? new RuleEvaluation(true, RuleValues.Canonical(result.Value!), null, null)
                : new RuleEvaluation(false, null, result.Code, result.Message);
        }
        catch (JsonException exception)
        {
            return new RuleEvaluation(false, null, null, $"invalid JSON: {exception.Message}");
        }
    }
}

public static class RulesModuleRegistration
{
    public static IServiceCollection AddRulesModule(this IServiceCollection services)
        => services.AddSingleton<IRules, RulesModule>();
}
