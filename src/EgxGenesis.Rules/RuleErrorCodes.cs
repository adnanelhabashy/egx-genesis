namespace EgxGenesis.Rules;

/// <summary>
/// Stable Rule error codes shared with the TypeScript evaluator (web/src/rules/errorCodes.ts).
/// rules/conformance-cases.json pins one case per code, so a divergence fails CI (ADR-0007).
/// </summary>
public static class RuleErrorCodes
{
    public const string Type = "type";
    public const string MissingField = "missing_field";
    public const string MissingFunction = "missing_function";
    public const string Arity = "arity";
    public const string DecimalOverflow = "decimal_overflow";
    public const string DivideByZero = "divide_by_zero";
    public const string TooDeep = "too_deep";
    public const string TooManyNodes = "too_many_nodes";
    public const string InvalidDefinition = "invalid_definition";
}
