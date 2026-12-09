import Decimal from 'decimal.js'
import type { JsonObject } from './rule-format'

// Semantics (ADR-0007, gate P5): docs/research/rule-evaluator-parity.md.
// Decimal precision 29 and half-even rounding mirror System.Decimal (28–29
// significant digits); div additionally quantizes to 8 dp, half-even.
Decimal.set({ precision: 29, rounding: Decimal.ROUND_HALF_EVEN })

export type RuleValue =
  | { t: 'null' }
  | { t: 'bool'; v: boolean }
  | { t: 'decimal'; v: Decimal }
  | { t: 'string'; v: string }
  | { t: 'date'; v: string }
  | { t: 'list'; v: RuleValue[] }

export type RuleResult = { ok: true; value: RuleValue } | { ok: false; error: string }

/**
 * Trusted Rule functions are pure: they receive already-evaluated arguments. The .NET
 * evaluator exposes the same registry (EgxGenesis.Rules/RuleFunctions.cs), and a function
 * added on one side must ship conformance cases that run against both (ADR-0007).
 */
export type RuleFunction = (args: RuleValue[]) => RuleValue

interface RuleFunctionDefinition {
  /** Exact argument count; omitted for variadic `and`/`or`. */
  arity?: number
  fn: RuleFunction
}

const functions = new Map<string, RuleFunctionDefinition>()

/** Registers a trusted function; names are lower snake case and cannot shadow a built-in. */
export function registerRuleFunction(name: string, arity: number | undefined, fn: RuleFunction): void {
  if (!/^[a-z][a-z0-9_]*$/.test(name)) throw new Error(`invalid rule function name: ${name}`)
  if (functions.has(name)) throw new Error(`rule function already registered: ${name}`)
  functions.set(name, { arity, fn })
}

/** The registered function names, sorted: the editor and Publish validate against this. */
export function ruleFunctionNames(): string[] {
  return [...functions.keys()].sort()
}

export interface RuleFunctionInfo {
  /** Exact argument count; omitted for variadic functions. */
  arity?: number
}

/** The registry entry for an operator, or null when no such function is registered. */
export function ruleFunctionInfo(name: string): RuleFunctionInfo | null {
  const definition = functions.get(name)
  return definition ? { arity: definition.arity } : null
}

export function evaluateRule(rule: unknown, data: JsonObject): RuleResult {
  try {
    return { ok: true, value: evalNode(rule, data) }
  } catch (error) {
    return { ok: false, error: error instanceof Error ? error.message : String(error) }
  }
}

function fail(message: string): never {
  throw new Error(message)
}

function evalNode(node: unknown, data: JsonObject): RuleValue {
  if (typeof node !== 'object' || node === null || Array.isArray(node)) {
    fail('rule node must be an object')
  }
  const n = node as JsonObject
  if ('lit' in n) return parseValue(n.lit)
  if (typeof n.field === 'string') return resolveField(data, n.field)
  if (typeof n.op === 'string') return evalOp(n.op, n.args, data)
  fail('rule node must have lit, field or op')
}

const DECIMAL_PATTERN = /^-?\d+(\.\d+)?$/
const DATE_PATTERN = /^(\d{4})-(\d{2})-(\d{2})$/

function parseValue(json: unknown): RuleValue {
  if (typeof json !== 'object' || json === null || Array.isArray(json)) fail('value must be an object')
  const v = json as JsonObject
  switch (v.t) {
    case 'null':
      return { t: 'null' }
    case 'bool':
      if (typeof v.v !== 'boolean') fail('bool value must be a boolean')
      return { t: 'bool', v: v.v }
    case 'decimal':
      if (typeof v.v !== 'string' || !DECIMAL_PATTERN.test(v.v)) fail('decimal value must be a plain decimal string')
      return { t: 'decimal', v: new Decimal(v.v) }
    case 'string':
      if (typeof v.v !== 'string') fail('string value must be a string')
      return { t: 'string', v: v.v }
    case 'date':
      if (typeof v.v !== 'string' || !isValidDate(v.v)) fail('date value must be a YYYY-MM-DD calendar date')
      return { t: 'date', v: v.v }
    case 'list':
      if (!Array.isArray(v.v)) fail('list value must be an array')
      return { t: 'list', v: v.v.map(parseValue) }
    default:
      fail(`unknown value type: ${String(v.t)}`)
  }
}

function isValidDate(s: string): boolean {
  const m = DATE_PATTERN.exec(s)
  if (!m) return false
  const year = Number(m[1])
  const month = Number(m[2])
  const day = Number(m[3])
  if (year < 1 || month < 1 || month > 12) return false
  const leap = (year % 4 === 0 && year % 100 !== 0) || year % 400 === 0
  const daysInMonth = [31, leap ? 29 : 28, 31, 30, 31, 30, 31, 31, 30, 31, 30, 31]
  return day >= 1 && day <= daysInMonth[month - 1]
}

// Intermediate path segments are plain JSON objects of tagged values; a
// missing key, an untagged or tagged null, or traversal through null yields
// null, while traversing through a scalar (tagged) value is an error.
function resolveField(data: JsonObject, path: string): RuleValue {
  let current: unknown = data
  for (const segment of path.split('.')) {
    if (current === null || isNullValue(current)) return { t: 'null' }
    if (typeof current !== 'object' || Array.isArray(current) || isTagged(current)) {
      fail(`cannot traverse field path "${path}" through a non-object`)
    }
    if (!(segment in current)) return { t: 'null' }
    current = (current as JsonObject)[segment]
  }
  if (current === null) return { t: 'null' }
  return parseValue(current)
}

const VALUE_TYPES = new Set(['null', 'bool', 'decimal', 'string', 'date', 'list'])

function isTagged(json: unknown): boolean {
  return (
    typeof json === 'object' &&
    json !== null &&
    typeof (json as JsonObject).t === 'string' &&
    VALUE_TYPES.has((json as JsonObject).t as string)
  )
}

function isNullValue(json: unknown): boolean {
  return isTagged(json) && (json as JsonObject).t === 'null'
}

function evalOp(op: string, args: unknown, data: JsonObject): RuleValue {
  if (!Array.isArray(args)) fail(`op "${op}" requires an args array`)
  if (op === 'if') {
    // Branches are lazy: only the taken branch is evaluated.
    if (args.length !== 3) fail('op "if" requires exactly 3 args')
    const cond = evalNode(args[0], data)
    return evalNode(asBool(cond) ? args[1] : args[2], data)
  }
  // Strict like `and`/`or`: every argument is evaluated before the function runs.
  const values = args.map((a) => evalNode(a, data))
  const definition = functions.get(op)
  if (!definition) fail(`unknown op: ${op}`)
  if (definition.arity !== undefined && values.length !== definition.arity) {
    fail(`op "${op}" requires exactly ${definition.arity} arg${definition.arity === 1 ? '' : 's'}`)
  }
  return definition.fn(values)
}

// Built-ins: the same names, arities and semantics as EgxGenesis.Rules/RuleFunctions.cs.
registerRuleFunction('eq', 2, (v) => ({ t: 'bool', v: compareEq(v[0], v[1]) }))
registerRuleFunction('ne', 2, (v) => ({ t: 'bool', v: !compareEq(v[0], v[1]) }))
registerRuleFunction('lt', 2, (v) => ({ t: 'bool', v: compareOrder('lt', v[0], v[1]) }))
registerRuleFunction('lte', 2, (v) => ({ t: 'bool', v: compareOrder('lte', v[0], v[1]) }))
registerRuleFunction('gt', 2, (v) => ({ t: 'bool', v: compareOrder('gt', v[0], v[1]) }))
registerRuleFunction('gte', 2, (v) => ({ t: 'bool', v: compareOrder('gte', v[0], v[1]) }))
registerRuleFunction('and', undefined, (v) => ({ t: 'bool', v: v.map(asBool).every(Boolean) }))
registerRuleFunction('or', undefined, (v) => ({ t: 'bool', v: v.map(asBool).some(Boolean) }))
registerRuleFunction('not', 1, (v) => ({ t: 'bool', v: !asBool(v[0]) }))
registerRuleFunction('is_null', 1, (v) => ({ t: 'bool', v: v[0].t === 'null' }))
registerRuleFunction('empty', 1, (v) => ({
  t: 'bool',
  v: v[0].t === 'null'
    || (v[0].t === 'string' && v[0].v.length === 0)
    || (v[0].t === 'list' && v[0].v.length === 0),
}))
registerRuleFunction('in', 2, (v) => {
  const item = v[0]
  const list = v[1]
  if (item.t === 'list' || list.t !== 'list') fail('op "in" requires a scalar item and a list')
  return { t: 'bool', v: list.v.some((element) => compareEq(item, element)) }
})
registerRuleFunction('add', 2, (v) => ({ t: 'decimal', v: asDecimal(v[0]).add(asDecimal(v[1])) }))
registerRuleFunction('sub', 2, (v) => ({ t: 'decimal', v: asDecimal(v[0]).sub(asDecimal(v[1])) }))
registerRuleFunction('mul', 2, (v) => ({ t: 'decimal', v: asDecimal(v[0]).mul(asDecimal(v[1])) }))
registerRuleFunction('div', 2, (v) => {
  const divisor = asDecimal(v[1])
  if (divisor.isZero()) fail('division by zero')
  return {
    t: 'decimal',
    v: asDecimal(v[0]).div(divisor).toDecimalPlaces(8, Decimal.ROUND_HALF_EVEN),
  }
})

// eq/ne are null-aware and never error on type mismatch: null equals only
// null, and values of different types are simply not equal.
function compareEq(a: RuleValue, b: RuleValue): boolean {
  if (a.t === 'list' || b.t === 'list') fail('eq/ne are not defined on lists')
  if (a.t === 'null' || b.t === 'null') return a.t === 'null' && b.t === 'null'
  if (a.t !== b.t) return false
  if (a.t === 'bool' && b.t === 'bool') return a.v === b.v
  if (a.t === 'decimal' && b.t === 'decimal') return a.v.eq(b.v)
  if ((a.t === 'string' || a.t === 'date') && (b.t === 'string' || b.t === 'date')) return a.v === b.v
  return false
}

// Ordered comparison requires the same non-null scalar type: decimal numeric,
// string ordinal (UTF-16 code units, no case folding), date chronological.
function compareOrder(op: string, a: RuleValue, b: RuleValue): boolean {
  if (a.t === 'null' || b.t === 'null') fail('ordered comparison with null')
  if (a.t !== b.t) fail('ordered comparison across different types')
  if (a.t === 'bool' || a.t === 'list') fail(`ordered comparison is not defined on ${a.t}`)
  const cmp = a.t === 'decimal' && b.t === 'decimal'
    ? a.v.cmp(b.v)
    : a.v < b.v ? -1 : a.v > b.v ? 1 : 0
  switch (op) {
    case 'lt':
      return cmp < 0
    case 'lte':
      return cmp <= 0
    case 'gt':
      return cmp > 0
    default:
      return cmp >= 0
  }
}

function asBool(v: RuleValue): boolean {
  if (v.t !== 'bool') fail(`expected bool, got ${v.t}`)
  return v.v
}

function asDecimal(v: RuleValue): Decimal {
  if (v.t !== 'decimal') fail(`expected decimal, got ${v.t}`)
  return v.v
}
