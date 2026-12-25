import Decimal from 'decimal.js'
import type { RuleErrorCode } from './errorCodes'
import { DECIMAL_MAX, DECIMAL_MIN } from './formData'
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
  | { t: 'datetime'; v: string }
  | { t: 'list'; v: RuleValue[] }
  | { t: 'row'; v: Record<string, RuleValue> }

export type RuleResult = { ok: true; value: RuleValue } | { ok: false; code: RuleErrorCode; message: string }

/** ADR-0007 AST caps, enforced by both evaluators: the shared corpus pins the boundary. */
export const MAX_EXPRESSION_DEPTH = 32
export const MAX_EXPRESSION_NODES = 256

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
    return { ok: true, value: evalNode(rule, data, { nodes: 0 }, 1) }
  } catch (error) {
    if (error instanceof RuleFailure) return { ok: false, code: error.code, message: error.message }
    // An unexpected throw is still a rule error, never a value the server would not compute.
    return { ok: false, code: 'invalid_definition', message: error instanceof Error ? error.message : String(error) }
  }
}

class RuleFailure extends Error {
  readonly code: RuleErrorCode

  constructor(code: RuleErrorCode, message: string) {
    super(message)
    this.code = code
  }
}

function fail(code: RuleErrorCode, message: string): never {
  throw new RuleFailure(code, message)
}

interface EvaluationBudget {
  nodes: number
}

function evalNode(node: unknown, data: JsonObject, budget: EvaluationBudget, depth: number): RuleValue {
  budget.nodes++
  if (depth > MAX_EXPRESSION_DEPTH) fail('too_deep', `expression is too deep (max ${MAX_EXPRESSION_DEPTH})`)
  if (budget.nodes > MAX_EXPRESSION_NODES) fail('too_many_nodes', `expression has too many nodes (max ${MAX_EXPRESSION_NODES})`)
  if (typeof node !== 'object' || node === null || Array.isArray(node)) {
    fail('invalid_definition', 'rule node must be an object')
  }
  const n = node as JsonObject
  if ('lit' in n) return parseValue(n.lit)
  if (typeof n.field === 'string') return resolveField(data, n.field)
  if (typeof n.op === 'string') return evalOp(n.op, n.args, data, budget, depth)
  fail('invalid_definition', 'rule node must have lit, field or op')
}

const DECIMAL_PATTERN = /^-?\d+(\.\d+)?$/
const DATE_PATTERN = /^(\d{4})-(\d{2})-(\d{2})$/
// A datetime tagged value is UTC only (ADR-0007): the offset is the literal Z.
const DATETIME_PATTERN = /^(\d{4})-(\d{2})-(\d{2})T(\d{2}):(\d{2}):(\d{2})(?:\.\d{1,7})?Z$/
// `P[nD][T[nH][nM][n(.n)S]]`; years, months and weeks are rejected (issue #199).
const DURATION_PATTERN = /^P(?:(\d+)D)?(?:T(?:(\d+)H)?(?:(\d+)M)?(?:(\d+(?:\.\d{1,8})?)S)?)?$/

function parseValue(json: unknown): RuleValue {
  if (typeof json !== 'object' || json === null || Array.isArray(json)) fail('invalid_definition', 'value must be an object')
  const v = json as JsonObject
  switch (v.t) {
    case 'null':
      return { t: 'null' }
    case 'bool':
      if (typeof v.v !== 'boolean') fail('invalid_definition', 'bool value must be a boolean')
      return { t: 'bool', v: v.v }
    case 'decimal':
      if (typeof v.v !== 'string' || !DECIMAL_PATTERN.test(v.v)) fail('invalid_definition', 'decimal value must be a plain decimal string')
      return { t: 'decimal', v: new Decimal(v.v) }
    case 'string':
      if (typeof v.v !== 'string') fail('invalid_definition', 'string value must be a string')
      return { t: 'string', v: v.v }
    case 'date':
      if (typeof v.v !== 'string' || !isValidDate(v.v)) fail('invalid_definition', 'date value must be a YYYY-MM-DD calendar date')
      return { t: 'date', v: v.v }
    case 'datetime':
      if (typeof v.v !== 'string' || !isValidDateTime(v.v)) fail('invalid_definition', 'datetime value must be a UTC ISO-8601 date-time')
      return { t: 'datetime', v: canonicalDateTime(v.v) }
    case 'list':
      if (!Array.isArray(v.v)) fail('invalid_definition', 'list value must be an array')
      return { t: 'list', v: v.v.map(parseValue) }
    case 'row': {
      if (typeof v.v !== 'object' || v.v === null || Array.isArray(v.v)) fail('invalid_definition', 'row value must be an object')
      // The shape was checked above; entry values are validated by parseValue.
      const raw = v.v as JsonObject
      const fields: Record<string, RuleValue> = {}
      for (const [key, item] of Object.entries(raw)) fields[key] = parseValue(item)
      return { t: 'row', v: fields }
    }
    default:
      fail('invalid_definition', `unknown value type: ${String(v.t)}`)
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
// A path over a Detail List row list projects the remaining segment over every row.
function resolveField(data: JsonObject, path: string): RuleValue {
  // A Localised Text field is tagged as the flat keys `<key>.ar` and `<key>.en`
  // (ADR-0038), so a dotted path can name a key instead of a nested object.
  if (path in data) {
    const value = data[path]
    return value === null || isNullValue(value) ? { t: 'null' } : parseValue(value)
  }
  return resolvePath(data, path.split('.'), 0, path)
}

function resolvePath(node: unknown, segments: string[], index: number, path: string): RuleValue {
  if (node === null || node === undefined || isNullValue(node)) return { t: 'null' }
  if (index >= segments.length) return parseValue(node)
  if (isTagged(node)) {
    // isTagged checked the `t` tag; read the tagged payload once.
    const tagged = node as JsonObject
    if (tagged.t === 'list') {
      const items = tagged.v
      if (!Array.isArray(items)) fail('invalid_definition', 'list value must be an array')
      return { t: 'list', v: items.map((item) => resolvePath(item, segments, index, path)) }
    }
    if (tagged.t === 'row') {
      const row = tagged.v
      if (typeof row !== 'object' || row === null || Array.isArray(row)) {
        fail('invalid_definition', 'row value must be an object')
      }
      return resolvePath(row, segments, index, path)
    }
    fail('missing_field', `cannot traverse field path "${path}" through a non-object`)
  }
  if (typeof node !== 'object' || Array.isArray(node)) {
    fail('missing_field', `cannot traverse field path "${path}" through a non-object`)
  }
  const object = node as JsonObject
  const segment = segments[index]
  if (!(segment in object)) return { t: 'null' }
  return resolvePath(object[segment], segments, index + 1, path)
}

function isValidDateTime(s: string): boolean {
  const m = DATETIME_PATTERN.exec(s)
  if (!m) return false
  if (!isValidDate(`${m[1]}-${m[2]}-${m[3]}`)) return false
  return Number(m[4]) < 24 && Number(m[5]) < 60 && Number(m[6]) < 60
}

/** UTC ISO-8601 with the fractional trailing zeros trimmed, like System.DateTime (F7). */
function canonicalDateTime(value: string): string {
  const [whole, fraction] = value.slice(0, -1).split('.')
  const trimmed = fraction?.replace(/0+$/, '')
  return `${whole}${trimmed ? `.${trimmed}` : ''}Z`
}

const VALUE_TYPES = new Set(['null', 'bool', 'decimal', 'string', 'date', 'datetime', 'list', 'row'])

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

function evalOp(op: string, args: unknown, data: JsonObject, budget: EvaluationBudget, depth: number): RuleValue {
  if (!Array.isArray(args)) fail('invalid_definition', `op "${op}" requires an args array`)
  if (op === 'if') {
    // Branches are lazy: only the taken branch is evaluated.
    if (args.length !== 3) fail('arity', 'op "if" requires exactly 3 args')
    const cond = evalNode(args[0], data, budget, depth + 1)
    return evalNode(asBool(cond) ? args[1] : args[2], data, budget, depth + 1)
  }
  // Strict like `and`/`or`: every argument is evaluated before the function runs.
  const values = args.map((a) => evalNode(a, data, budget, depth + 1))
  const definition = functions.get(op)
  if (!definition) fail('missing_function', `unknown op: ${op}`)
  if (definition.arity !== undefined && values.length !== definition.arity) {
    fail('arity', `op "${op}" requires exactly ${definition.arity} arg${definition.arity === 1 ? '' : 's'}`)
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
  if (item.t === 'list' || list.t !== 'list') fail('type', 'op "in" requires a scalar item and a list')
  return { t: 'bool', v: list.v.some((element) => compareEq(item, element)) }
})
registerRuleFunction('add', 2, (v) => ({ t: 'decimal', v: applyBounds(asDecimal(v[0]).add(asDecimal(v[1]))) }))
registerRuleFunction('sub', 2, (v) => ({ t: 'decimal', v: applyBounds(asDecimal(v[0]).sub(asDecimal(v[1]))) }))
registerRuleFunction('mul', 2, (v) => ({ t: 'decimal', v: applyBounds(asDecimal(v[0]).mul(asDecimal(v[1]))) }))
registerRuleFunction('div', 2, (v) => {
  const divisor = asDecimal(v[1])
  if (divisor.isZero()) fail('divide_by_zero', 'division by zero')
  return {
    t: 'decimal',
    v: applyBounds(asDecimal(v[0]).div(divisor).toDecimalPlaces(8, Decimal.ROUND_HALF_EVEN)),
  }
})
registerRuleFunction('duration', 1, (v) => ({ t: 'decimal', v: durationSeconds(asString(v[0])) }))
registerRuleFunction('date_add', 2, (v) => {
  const seconds = asDecimal(v[1])
  if (!seconds.mod(86400).isZero()) fail('type', 'date_add requires a whole number of days')
  return { t: 'date', v: shiftDate(asDate(v[0]), seconds.div(86400).toNumber()) }
})
registerRuleFunction('date_diff', 2, (v) => ({
  t: 'decimal',
  v: new Decimal(dayNumber(asDate(v[1])) - dayNumber(asDate(v[0]))).mul(86400),
}))
registerRuleFunction('sum', 1, (v) => {
  let total = new Decimal(0)
  for (const item of asList(v[0]).v) {
    if (item.t === 'null') continue
    total = applyBounds(total.add(asDecimal(item)))
  }
  return { t: 'decimal', v: total }
})
registerRuleFunction('count', 1, (v) => ({
  t: 'decimal',
  v: new Decimal(asList(v[0]).v.filter((item) => item.t !== 'null').length),
}))
registerRuleFunction('min', 1, (v) => extreme(asList(v[0]), 'lt'))
registerRuleFunction('max', 1, (v) => extreme(asList(v[0]), 'gt'))
registerRuleFunction('any', 2, (v) => predicate(v, false))
registerRuleFunction('all', 2, (v) => predicate(v, true))

// System.Decimal rounds away results below its smallest scale and throws on overflow;
// the browser must fail or round identically or it shows a value the server rejects.
function applyBounds(value: Decimal): Decimal {
  if (value.isZero()) return value
  if (value.abs().gt(DECIMAL_MAX)) fail('decimal_overflow', 'decimal overflow')
  if (value.abs().lt(DECIMAL_MIN)) return new Decimal(0)
  return value
}

function durationSeconds(text: string): Decimal {
  const match = DURATION_PATTERN.exec(text)
  if (!match || match.slice(1).every((part) => part === undefined)) fail('type', `cannot parse duration "${text}"`)
  const [, days, hours, minutes, seconds] = match
  return applyBounds(
    new Decimal(days ?? 0).mul(86400)
      .add(new Decimal(hours ?? 0).mul(3600))
      .add(new Decimal(minutes ?? 0).mul(60))
      .add(seconds ?? 0),
  )
}

// Proleptic Gregorian day numbers (Hinnant's days_from_civil and civil_from_days): years
// below 1000 and the local time zone never enter date arithmetic, unlike Date.UTC.
const MIN_DAY = dayNumber('0001-01-01')
const MAX_DAY = dayNumber('9999-12-31')

function dayNumber(s: string): number {
  const [year, month, day] = s.split('-').map(Number)
  const y = month <= 2 ? year - 1 : year
  const era = Math.floor(y / 400)
  const yearOfEra = y - era * 400
  const dayOfYear = Math.floor((153 * (month + (month > 2 ? -3 : 9)) + 2) / 5) + day - 1
  const dayOfEra = yearOfEra * 365 + Math.floor(yearOfEra / 4) - Math.floor(yearOfEra / 100) + dayOfYear
  return era * 146097 + dayOfEra - 719468
}

function civilDate(days: number): string {
  const shifted = days + 719468
  const era = Math.floor(shifted / 146097)
  const dayOfEra = shifted - era * 146097
  const yearOfEra = Math.floor((dayOfEra - Math.floor(dayOfEra / 1460) + Math.floor(dayOfEra / 36524)
    - Math.floor(dayOfEra / 146096)) / 365)
  const dayOfYear = dayOfEra - (365 * yearOfEra + Math.floor(yearOfEra / 4) - Math.floor(yearOfEra / 100))
  const mp = Math.floor((5 * dayOfYear + 2) / 153)
  const day = dayOfYear - Math.floor((153 * mp + 2) / 5) + 1
  const month = mp + (mp < 10 ? 3 : -9)
  const year = yearOfEra + era * 400 + (month <= 2 ? 1 : 0)
  return `${String(year).padStart(4, '0')}-${String(month).padStart(2, '0')}-${String(day).padStart(2, '0')}`
}

function shiftDate(date: string, days: number): string {
  const shifted = dayNumber(date) + days
  if (shifted < MIN_DAY || shifted > MAX_DAY) fail('type', 'date arithmetic is outside years 0001-9999')
  return civilDate(shifted)
}

// eq/ne are null-aware and never error on type mismatch: null equals only
// null, and values of different types are simply not equal.
function compareEq(a: RuleValue, b: RuleValue): boolean {
  if (a.t === 'list' || b.t === 'list' || a.t === 'row' || b.t === 'row') fail('type', 'eq/ne are not defined on lists or rows')
  if (a.t === 'null' || b.t === 'null') return a.t === 'null' && b.t === 'null'
  if (a.t !== b.t) return false
  if (a.t === 'bool' && b.t === 'bool') return a.v === b.v
  if (a.t === 'decimal' && b.t === 'decimal') return a.v.eq(b.v)
  if (a.t === 'datetime' && b.t === 'datetime') return compareDateTime(a.v, b.v) === 0
  if ((a.t === 'string' || a.t === 'date') && (b.t === 'string' || b.t === 'date')) return a.v === b.v
  return false
}

// UTC instants compared exactly: the seconds text is fixed width, the fraction is
// zero-padded, so lexicographic order is chronological order to 7 digits.
function compareDateTime(a: string, b: string): number {
  const [aBase, aFraction = ''] = a.slice(0, -1).split('.')
  const [bBase, bFraction = ''] = b.slice(0, -1).split('.')
  if (aBase !== bBase) return aBase < bBase ? -1 : 1
  const aPadded = aFraction.padEnd(7, '0')
  const bPadded = bFraction.padEnd(7, '0')
  return aPadded === bPadded ? 0 : aPadded < bPadded ? -1 : 1
}

// Ordered comparison requires the same non-null scalar type: decimal numeric,
// string ordinal (UTF-16 code units, no case folding), date chronological.
function compareOrder(op: string, a: RuleValue, b: RuleValue): boolean {
  if (a.t === 'null' || b.t === 'null') fail('type', 'ordered comparison with null')
  if (a.t !== b.t) fail('type', 'ordered comparison across different types')
  if (a.t === 'bool' || a.t === 'list' || a.t === 'row') fail('type', `ordered comparison is not defined on ${a.t}`)
  const cmp = a.t === 'decimal' && b.t === 'decimal'
    ? a.v.cmp(b.v)
    : a.t === 'datetime' && b.t === 'datetime'
      ? compareDateTime(a.v, b.v)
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
  if (v.t !== 'bool') fail('type', `expected bool, got ${v.t}`)
  return v.v
}

export function asDecimal(v: RuleValue): Decimal {
  if (v.t !== 'decimal') fail('type', `expected decimal, got ${v.t}`)
  return v.v
}

function asList(v: RuleValue): { t: 'list'; v: RuleValue[] } {
  if (v.t !== 'list') fail('type', `expected list, got ${v.t}`)
  return v
}

function extreme(list: { v: RuleValue[] }, op: string): RuleValue {
  let best: RuleValue | null = null
  for (const item of list.v) {
    if (item.t === 'null') continue
    if (best === null || compareOrder(op, item, best)) best = item
  }
  return best ?? { t: 'null' }
}

function predicate(args: RuleValue[], all: boolean): RuleValue {
  const list = asList(args[0])
  const field = asString(args[1])
  let result = all
  for (const item of list.v) {
    if (item.t === 'null') continue
    if (item.t !== 'row') fail('type', `expected row, got ${item.t}`)
    const cell = item.v[field]
    if (cell === undefined || cell.t === 'null') continue
    const value = asBool(cell)
    result = all ? result && value : result || value
  }
  return { t: 'bool', v: result }
}

function asString(v: RuleValue): string {
  if (v.t !== 'string') fail('type', `expected string, got ${v.t}`)
  return v.v
}

function asDate(v: RuleValue): string {
  if (v.t !== 'date') fail('type', `expected date, got ${v.t}`)
  return v.v
}
