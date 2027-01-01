import { isJsonObject as isObject, isTaggedValue, type JsonObject, type TaggedValue } from './rule-format'

export type ComparisonOp = 'eq' | 'ne' | 'lt' | 'lte' | 'gt' | 'gte' | 'in' | 'is_null' | 'not_null' | 'empty'

export interface RuleCondition {
  kind: 'condition'
  field: string
  op: ComparisonOp
  value?: TaggedValue
}

export interface RuleGroup {
  kind: 'group'
  op: 'and' | 'or'
  children: ConditionNode[]
}

export type ConditionNode = RuleCondition | RuleGroup

export const COMPARISON_OPS: Record<ComparisonOp, string> = {
  eq: 'equals',
  ne: 'does not equal',
  lt: 'is less than',
  lte: 'is less than or equal to',
  gt: 'is greater than',
  gte: 'is greater than or equal to',
  in: 'is one of',
  is_null: 'is empty',
  not_null: 'is not empty',
  empty: 'is blank',
}

export function condition(field: string, op: ComparisonOp, value?: TaggedValue): RuleCondition {
  return { kind: 'condition', field, op, value }
}

export function group(op: 'and' | 'or', children: ConditionNode[]): RuleGroup {
  return { kind: 'group', op, children }
}

/** Writes the visual condition as the Rule JSON expression. */
export function conditionToExpression(node: ConditionNode): JsonObject {
  if (node.kind === 'group') {
    return { op: node.op, args: node.children.map(conditionToExpression) }
  }
  const field = { field: node.field }
  switch (node.op) {
    case 'is_null':
    case 'empty':
      return { op: node.op, args: [field] }
    case 'not_null':
      return { op: 'not', args: [{ op: 'is_null', args: [field] }] }
    case 'lt':
    case 'lte':
    case 'gt':
    case 'gte':
      // Ordered comparison with null is a Rule error by design; the visual editor
      // writes the null guard so a Creator cannot accidentally build a crashing Rule.
      return {
        op: 'if',
        args: [
          { op: 'is_null', args: [field] },
          { lit: { t: 'bool', v: false } },
          { op: node.op, args: [field, { lit: node.value ?? { t: 'null' } }] },
        ],
      }
    default:
      return { op: node.op, args: [field, { lit: node.value ?? { t: 'null' } }] }
  }
}

/** Reads a Rule JSON expression made by the visual editor. Null when the expression uses
 * anything outside the editor's subset, so the UI can show it without overwriting it. */
export function expressionToCondition(expression: unknown): ConditionNode | null {
  if (!isObject(expression)) return null
  const op = expression.op
  const args = expression.args
  if (!Array.isArray(args)) return null

  if (op === 'and' || op === 'or') {
    const children = args.map(expressionToCondition)
    if (children.every((child) => child !== null)) return group(op, children)
  }

  if ((op === 'is_null' || op === 'empty') && args.length === 1 && isField(args[0])) {
    return condition(args[0].field, op)
  }

  if (op === 'not' && args.length === 1 && isObject(args[0])) {
    const inner = args[0]
    if (inner.op === 'is_null' && Array.isArray(inner.args) && inner.args.length === 1 && isField(inner.args[0])) {
      return condition(inner.args[0].field, 'not_null')
    }
    return null
  }

  if (typeof op === 'string' && isComparisonOp(op) && args.length === 2 && isField(args[0]) && isObject(args[1])) {
    const literal = args[1].lit
    if (!isTaggedValue(literal)) return null
    return condition(args[0].field, op, literal)
  }

  if (op === 'if' && args.length === 3 && isObject(args[0]) && isObject(args[1]) && isObject(args[2])) {
    const guard = args[0]
    const guardArgs = guard.args
    const field = Array.isArray(guardArgs) && guardArgs.length === 1 ? guardArgs[0] : undefined
    const fallback = args[1].lit
    const comparison = args[2]
    const comparisonArgs = comparison.args
    const left = Array.isArray(comparisonArgs) && comparisonArgs.length === 2 ? comparisonArgs[0] : undefined
    const right = Array.isArray(comparisonArgs) && comparisonArgs.length === 2 ? comparisonArgs[1] : undefined
    const literal = isObject(right) ? right.lit : undefined
    if (guard.op === 'is_null' && isField(field)
      && isTaggedValue(fallback) && fallback.t === 'bool' && !fallback.v
      && typeof comparison.op === 'string' && ORDERED_OPS[comparison.op] === true
      && isField(left) && left.field === field.field
      && isTaggedValue(literal)) {
      return condition(field.field, comparison.op as 'lt' | 'lte' | 'gt' | 'gte', literal)
    }
  }

  return null
}

const ORDERED_OPS: Record<string, true> = { lt: true, lte: true, gt: true, gte: true }

function isComparisonOp(value: string): value is Exclude<ComparisonOp, 'not_null'> {
  return value in COMPARISON_OPS && value !== 'not_null'
}

function isField(value: unknown): value is { field: string } {
  return isObject(value) && typeof value.field === 'string'
}

export type CalculationOp = 'add' | 'sub' | 'mul' | 'div'

export const CALCULATION_OPS: Record<CalculationOp, string> = {
  add: 'plus',
  sub: 'minus',
  mul: 'times',
  div: 'divided by',
}

export interface CalculationOperandField {
  kind: 'field'
  field: string
}

export interface CalculationOperandLiteral {
  kind: 'literal'
  value: string
}

export interface RuleCalculation {
  op: CalculationOp
  left: CalculationOperandField
  right: CalculationOperandField | CalculationOperandLiteral
}

export function calculationToExpression(calculation: RuleCalculation): JsonObject {
  const left = { field: calculation.left.field }
  const right = calculation.right.kind === 'field'
    ? { field: calculation.right.field }
    : { lit: { t: 'decimal', v: calculation.right.value } }
  // Arithmetic on null is a Rule error by design (P5 corpus), and an empty or hidden input
  // is null (#159). The guard leaves the result empty instead of blocking the whole Form;
  // a zero field divisor is guarded the same way.
  const guards: JsonObject[] = [{ op: 'is_null', args: [left] }]
  if (calculation.right.kind === 'field') {
    guards.push({ op: 'is_null', args: [right] })
    if (calculation.op === 'div') guards.push({ op: 'eq', args: [right, { lit: { t: 'decimal', v: '0' } }] })
  }
  return {
    op: 'if',
    args: [
      guards.length === 1 ? guards[0] : { op: 'or', args: guards },
      { lit: { t: 'null' } },
      { op: calculation.op, args: [left, right] },
    ],
  }
}

/** Reads the calculation subset the editor writes (guarded, or unguarded from older
 * Drafts); null for anything else. */
export function expressionToCalculation(expression: unknown): RuleCalculation | null {
  if (isObject(expression) && expression.op === 'if' && Array.isArray(expression.args) && expression.args.length === 3) {
    const [, otherwise, body] = expression.args as unknown[]
    if (isObject(otherwise) && isObject(otherwise.lit) && otherwise.lit.t === 'null') expression = body
  }
  if (!isObject(expression) || typeof expression.op !== 'string' || !(expression.op in CALCULATION_OPS)) return null
  const args = expression.args
  if (!Array.isArray(args) || args.length !== 2 || !isField(args[0])) return null
  const right = args[1]
  if (isField(right)) {
    return {
      op: expression.op as CalculationOp,
      left: { kind: 'field', field: args[0].field },
      right: { kind: 'field', field: right.field },
    }
  }
  if (isObject(right) && isObject(right.lit) && right.lit.t === 'decimal' && typeof right.lit.v === 'string') {
    return {
      op: expression.op as CalculationOp,
      left: { kind: 'field', field: args[0].field },
      right: { kind: 'literal', value: right.lit.v },
    }
  }
  return null
}

export type AggregateOp = 'sum' | 'count' | 'min' | 'max'

export const AGGREGATE_OPS: readonly AggregateOp[] = ['sum', 'count', 'min', 'max']

/** A calculation over the rows of a Detail List: `field` is one of its columns
 * (`lines.amount`), or for `count` also the list itself (`lines`). */
export interface RowsCalculation {
  op: AggregateOp
  field: string
}

// A list that was never filled in, or is hidden, is null, and an aggregate over null is a
// Rule error that blocks the whole Form. The guard gives it the result of an empty list.
function emptyListResult(op: AggregateOp): JsonObject {
  return op === 'sum' || op === 'count' ? { t: 'decimal', v: '0' } : { t: 'null' }
}

export function rowsCalculationToExpression({ op, field }: RowsCalculation): JsonObject {
  return {
    op: 'if',
    args: [
      { op: 'is_null', args: [{ field: field.split('.')[0] }] },
      { lit: emptyListResult(op) },
      { op, args: [{ field }] },
    ],
  }
}

/** Reads a calculation over rows, guarded as the editor writes it or bare; null for
 * anything else, so a hand-written guard with another result is never overwritten. */
export function expressionToRowsCalculation(expression: unknown): RowsCalculation | null {
  if (!isObject(expression) || !Array.isArray(expression.args)) return null
  const args = expression.args as unknown[]
  if (expression.op === 'if' && args.length === 3) {
    const [guard, otherwise, body] = args
    const calculation = expressionToRowsCalculation(body)
    if (!calculation || (body as JsonObject).op === 'if') return null
    const guarded = isObject(guard) && guard.op === 'is_null' && Array.isArray(guard.args) && guard.args.length === 1
      && isField(guard.args[0]) && guard.args[0].field === calculation.field.split('.')[0]
    const empty = emptyListResult(calculation.op)
    const sameResult = isObject(otherwise) && isObject(otherwise.lit)
      && otherwise.lit.t === empty.t && otherwise.lit.v === empty.v
    return guarded && sameResult ? calculation : null
  }
  const op = AGGREGATE_OPS.find((candidate) => candidate === expression.op)
  return op && args.length === 1 && isField(args[0]) ? { op, field: args[0].field } : null
}
