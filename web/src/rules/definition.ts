import Decimal from 'decimal.js'
import {
  evaluateRule,
  MAX_EXPRESSION_DEPTH,
  MAX_EXPRESSION_NODES,
  ruleFunctionInfo,
  type RuleResult,
  type RuleValue,
} from './evaluator'
import { expressionFieldKeys, gridChildren, gridKeys, type RuleField } from './formData'
import { isJsonObject, isTaggedValue, type JsonObject, type TaggedValue } from './rule-format'

export type RuleKind = 'visibility' | 'required' | 'calculation'

export const RULE_KINDS: Record<RuleKind, string> = {
  visibility: 'Visibility',
  required: 'Conditional required',
  calculation: 'Calculation',
}

export interface RuleTestExpectation {
  value?: TaggedValue
  error?: true
}

export interface RuleTestCase {
  name: string
  data: Record<string, TaggedValue>
  expect: RuleTestExpectation
}

/** One Rule Definition. `expression` is the typed Rule JSON; the editor never lets a
 * Creator type it. `tests` carry the browser evaluator's expected result, which Publish
 * re-runs through the .NET evaluator (ADR-0007). */
export interface RuleDefinition {
  key: string
  name?: string
  kind: RuleKind
  target: string
  expression: JsonObject
  tests: RuleTestCase[]
}

/** Re-exported: Publish validation (the editor) uses the evaluator's caps. */
export { MAX_EXPRESSION_DEPTH, MAX_EXPRESSION_NODES }

/** Canonical tagged JSON for storage: decimals are plain strings without trailing zeros. */
export function canonicalRuleValue(value: RuleValue): TaggedValue {
  switch (value.t) {
    case 'null':
      return { t: 'null' }
    case 'bool':
      return { t: 'bool', v: value.v }
    case 'decimal':
      return { t: 'decimal', v: value.v.toFixed() }
    case 'string':
      return { t: 'string', v: value.v }
    case 'date':
      return { t: 'date', v: value.v }
    case 'datetime':
      return { t: 'datetime', v: value.v }
    case 'list':
      return { t: 'list', v: value.v.map(canonicalRuleValue) }
    case 'row': {
      const fields: Record<string, TaggedValue> = {}
      for (const key of Object.keys(value.v).sort()) fields[key] = canonicalRuleValue(value.v[key])
      return { t: 'row', v: fields }
    }
  }
}

export function expectationFromResult(result: RuleResult): RuleTestExpectation {
  return result.ok ? { value: canonicalRuleValue(result.value) } : { error: true }
}

/** Runs one test case through the browser evaluator and compares it to the stored
 * expectation; this is what Publish re-runs on the server. */
export function runRuleTest(rule: RuleDefinition, test: RuleTestCase): {
  pass: boolean
  expected: RuleTestExpectation
  actual: RuleTestExpectation
} {
  const expected = test.expect
  const actual = expectationFromResult(evaluateRule(rule.expression, test.data))
  return { pass: sameExpectation(expected, actual), expected, actual }
}

/** Refreshes every test expectation from the browser evaluator. The editor calls this on
 * every change, so the JSON always records what the browser computed. */
export function withFreshExpectations(rule: RuleDefinition): RuleDefinition {
  return {
    ...rule,
    tests: rule.tests.map((test) => ({ ...test, expect: expectationFromResult(evaluateRule(rule.expression, test.data)) })),
  }
}

export function sameExpectation(a: RuleTestExpectation, b: RuleTestExpectation): boolean {
  if (a.error === true || b.error === true) return a.error === true && b.error === true
  return sameTaggedValue(a.value, b.value)
}

export function sameTaggedValue(a: TaggedValue | null | undefined, b: TaggedValue | null | undefined): boolean {
  if (!isTaggedValue(a) || !isTaggedValue(b)) return a === b
  if (a.t !== b.t) return false
  switch (a.t) {
    case 'null':
      return true
    case 'bool':
      return a.v === (b as { t: 'bool'; v: boolean }).v
    case 'decimal':
      return new Decimal(a.v).eq((b as { t: 'decimal'; v: string }).v)
    case 'string':
    case 'date':
    case 'datetime':
      return a.v === (b as { t: 'string' | 'date' | 'datetime'; v: string }).v
    case 'list': {
      const other = (b as { t: 'list'; v: TaggedValue[] }).v
      return a.v.length === other.length && a.v.every((item, index) => sameTaggedValue(item, other[index]))
    }
    case 'row': {
      if (b.t !== 'row') return false
      const other = b.v
      const aKeys = Object.keys(a.v).sort()
      const bKeys = Object.keys(other).sort()
      return aKeys.length === bKeys.length
        && aKeys.every((key, index) => key === bKeys[index] && sameTaggedValue(a.v[key], other[key]))
    }
  }
}

/** Structural validation of a Rule JSON expression: known operators and fields, arity,
 * literal shapes and the ADR-0007 depth/node caps. */
export function validateExpression(expression: unknown, fields: readonly RuleField[]): string[] {
  const keys = new Set(fields.map((field) => field.key))
  const grids = gridKeys(fields)
  const errors: string[] = []
  let nodes = 0

  const walk = (node: unknown, depth: number, path: string): void => {
    nodes++
    if (depth > MAX_EXPRESSION_DEPTH) {
      errors.push(`${path}: expression is too deep (max ${MAX_EXPRESSION_DEPTH})`)
      return
    }
    if (nodes > MAX_EXPRESSION_NODES) {
      errors.push(`${path}: expression has too many nodes (max ${MAX_EXPRESSION_NODES})`)
      return
    }
    if (!isJsonObject(node)) {
      errors.push(`${path}: a Rule node must be an object`)
      return
    }
    const variants = ['lit', 'field', 'op'].filter((key) => key in node)
    if (variants.length !== 1) {
      errors.push(`${path}: a Rule node must have exactly one of lit, field or op`)
      return
    }
    if (variants[0] === 'lit') {
      const literal = evaluateRule({ lit: node.lit }, {})
      if (!literal.ok) errors.push(`${path}: ${literal.message}`)
      return
    }
    if (variants[0] === 'field') {
      if (typeof node.field !== 'string' || node.field.length === 0) {
        errors.push(`${path}: field must be a non-empty string`)
        return
      }
      const [first, column] = node.field.split('.')
      if (!keys.has(first)) errors.push(`${path}: "${first}" is not a field on this Form`)
      else if (column !== undefined && grids.has(first)
        && !gridChildren(fields.find((field) => field.key === first)!, fields, grids).some((child) => child.key === column)) {
        errors.push(`${path}: "${column}" is not a column of "${first}" on this Form`)
      }
      return
    }

    const op = node.op
    const args = node.args
    if (typeof op !== 'string') {
      errors.push(`${path}: op must be a string`)
      return
    }
    if (!Array.isArray(args)) {
      errors.push(`${path}: op "${op}" requires an args array`)
      return
    }
    if (op === 'if') {
      if (args.length !== 3) errors.push(`${path}: op "if" requires exactly 3 args`)
    } else {
      const info = ruleFunctionInfo(op)
      if (!info) errors.push(`${path}: unknown op "${op}"`)
      else if (info.arity !== undefined && args.length !== info.arity) {
        errors.push(`${path}: op "${op}" requires exactly ${info.arity} arg${info.arity === 1 ? '' : 's'}`)
      }
    }
    args.forEach((arg, index) => walk(arg, depth + 1, `${path}.args[${index}]`))
  }

  walk(expression, 1, 'expression')
  return errors
}

/** Validates one Rule against the Form's fields. Key uniqueness is checked by
 * {@link validateRules}. */
export function validateRule(rule: RuleDefinition, fields: readonly RuleField[]): string[] {
  const errors: string[] = []
  const field = fields.find((candidate) => candidate.key === rule.target)
  if (!/^[A-Za-z0-9][A-Za-z0-9._-]*$/.test(rule.key)) {
    errors.push('key must start with a letter or digit and contain only letters, digits, dot, underscore or dash')
  }
  if (!(rule.kind in RULE_KINDS)) errors.push(`unknown kind "${String(rule.kind)}"`)
  if (!field) {
    errors.push(`target "${rule.target}" is not a field on this Form`)
  } else if (rule.kind === 'calculation' && field.parent !== undefined) {
    errors.push(`calculation target "${rule.target}" must be a header field, not a datagrid child`)
  } else if (rule.kind === 'calculation' && field.type !== 'number' && field.type !== 'integer') {
    errors.push(`calculation target "${rule.target}" must be a number field`)
  }
  errors.push(...validateExpression(rule.expression, fields))

  const referenced = expressionFieldKeys(rule.expression)
  if (rule.kind === 'calculation' && referenced.includes(rule.target)) {
    errors.push(`calculation "${rule.key}" reads its own target "${rule.target}"`)
  }
  if (rule.tests.length === 0) errors.push('a Rule needs at least one test case')
  else if (rule.tests.every((test) => test.expect.error === true)) errors.push('a Rule needs a test case that produces a value')
  for (const [index, test] of rule.tests.entries()) {
    if (!Object.values(test.data).every(isTaggedValue)) errors.push(`tests[${index}].data must hold tagged values`)
    if (!isRuleTestExpectation(test.expect)) {
      errors.push(`tests[${index}].expect must have exactly one of a tagged value or error`)
    }
  }
  return errors
}

/** Validates a Rule set and rejects duplicate keys. */
export function validateRules(rules: readonly RuleDefinition[], fields: readonly RuleField[]): Map<string, string[]> {
  const byKey = new Map<string, string[]>()
  const duplicates = new Set<string>()
  const calculationsByTarget = new Map<string, string[]>()
  for (const rule of rules) {
    if (rules.filter((candidate) => candidate.key === rule.key).length > 1) duplicates.add(rule.key)
    if (rule.kind === 'calculation') {
      calculationsByTarget.set(rule.target, [...(calculationsByTarget.get(rule.target) ?? []), rule.key])
    }
    byKey.set(rule.key, validateRule(rule, fields))
  }
  for (const key of duplicates)
    byKey.set(key, [...(byKey.get(key) ?? []), `key "${key}" is used by more than one Rule`])
  for (const [target, keys] of calculationsByTarget) {
    if (keys.length < 2) continue
    for (const key of keys)
      byKey.set(key, [...(byKey.get(key) ?? []), `field "${target}" has more than one calculation`])
  }
  return byKey
}

/** Parses the Rules stored at the Form schema root; null when the shape is not a Rule
 * set (the caller treats that as no Rules). */
export function readRuleSet(schema: Record<string, unknown>): RuleDefinition[] | null {
  const rules = schema.rules
  if (rules === undefined || rules === null) return []
  if (!Array.isArray(rules) || !rules.every(isRuleDefinition)) return null
  return rules
}

export function isRuleDefinition(value: unknown): value is RuleDefinition {
  if (!isJsonObject(value)) return false
  return typeof value.key === 'string'
    && typeof value.target === 'string'
    && (value.kind === 'visibility' || value.kind === 'required' || value.kind === 'calculation')
    && isJsonObject(value.expression)
    && Array.isArray(value.tests)
    && value.tests.every((test) => isJsonObject(test)
      && isJsonObject(test.data)
      && Object.values(test.data).every(isTaggedValue)
      && isRuleTestExpectation(test.expect))
}

export function isRuleTestExpectation(value: unknown): value is RuleTestExpectation {
  if (!isJsonObject(value)) return false
  const hasValue = value.value !== undefined
  const hasError = value.error === true
  if (hasValue === hasError) return false
  return !hasValue || isTaggedValue(value.value)
}

