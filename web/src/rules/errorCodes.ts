/** Stable Rule error codes shared with the .NET evaluator (EgxGenesis.Rules/RuleErrorCodes.cs).
 * rules/conformance-cases.json pins one case per code, so a divergence fails CI (ADR-0007). */
export type RuleErrorCode =
  | 'type'
  | 'missing_field'
  | 'missing_function'
  | 'arity'
  | 'decimal_overflow'
  | 'divide_by_zero'
  | 'too_deep'
  | 'too_many_nodes'
  | 'invalid_definition'
