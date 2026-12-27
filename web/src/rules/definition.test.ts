import { describe, expect, test } from 'vitest'
import {
  expectationFromResult,
  isRuleDefinition,
  isRuleTestExpectation,
  readRuleSet,
  runRuleTest,
  sameExpectation,
  sameTaggedValue,
  validateExpression,
  validateRules,
  withFreshExpectations,
  type RuleDefinition,
} from './definition'
import { evaluateRule, registerRuleFunction, ruleFunctionNames } from './evaluator'
import type { RuleField } from './formData'
import './pluginFunctions'

const fields: RuleField[] = [
  { key: 'amount', type: 'number' },
  { key: 'kind', type: 'select' },
  { key: 'urgent', type: 'checkbox' },
]

function visibilityRule(): RuleDefinition {
  return {
    key: 'amount-visible',
    name: 'Show amount',
    kind: 'visibility',
    target: 'amount',
    expression: {
      op: 'eq',
      args: [{ field: 'kind' }, { lit: { t: 'string', v: 'senior' } }],
    },
    tests: [
      { name: 'senior', data: { kind: { t: 'string', v: 'senior' } }, expect: { value: { t: 'bool', v: true } } },
      { name: 'clerk', data: { kind: { t: 'string', v: 'clerk' } }, expect: { value: { t: 'bool', v: false } } },
    ],
  }
}

describe('Rule Definitions', () => {
  test('the function name grammar matches the .NET side', () => {
    expect(() => registerRuleFunction('2b', 0, () => ({ t: 'null' }))).toThrow()
  })

  test('the function registry matches the .NET side', () => {
    expect(ruleFunctionNames()).toEqual([
      'add', 'all', 'and', 'any', 'count', 'date_add', 'date_diff', 'div', 'duration', 'egx_money_round',
      'empty', 'eq', 'gt', 'gte', 'in', 'is_null', 'lt', 'lte', 'max', 'min', 'mul', 'ne', 'not', 'or',
      'sub', 'sum',
    ])
  })

  test('a valid Rule set has no errors', () => {
    expect(validateRules([visibilityRule()], fields).get('amount-visible')).toEqual([])
  })

  test('an expression outside the Form and an unknown op are rejected', () => {
    const rule = visibilityRule()
    rule.expression = { op: 'nope', args: [{ field: 'missing' }] }

    const errors = validateRules([rule], fields).get('amount-visible')!

    expect(errors.some((error) => error.includes('unknown op "nope"'))).toBe(true)
    expect(errors.some((error) => error.includes('"missing" is not a field'))).toBe(true)
  })

  test('a calculation may not read its own target, and needs a number target', () => {
    const rule: RuleDefinition = {
      key: 'double-amount',
      kind: 'calculation',
      target: 'amount',
      expression: { op: 'mul', args: [{ field: 'amount' }, { lit: { t: 'decimal', v: '2' } }] },
      tests: [],
    }

    const errors = validateRules([rule], fields).get('double-amount')!

    expect(errors).toContain('calculation "double-amount" reads its own target "amount"')
    expect(errors).toContain('a Rule needs at least one test case')

    rule.target = 'kind'
    rule.expression = { op: 'add', args: [{ field: 'amount' }, { lit: { t: 'decimal', v: '1' } }] }
    expect(validateRules([rule], fields).get('double-amount')!)
      .toContain('calculation target "kind" must be a number field')
  })

  test('a stars field may be read and shown but never be a calculation target', () => {
    const starFields: RuleField[] = [
      { key: 'rating', type: 'stars' },
      { key: 'kind', type: 'select' },
    ]
    const visibility: RuleDefinition = {
      key: 'show-rating',
      kind: 'visibility',
      target: 'rating',
      expression: { op: 'eq', args: [{ field: 'kind' }, { lit: { t: 'string', v: 'senior' } }] },
      tests: [
        { name: 'senior', data: { kind: { t: 'string', v: 'senior' } }, expect: { value: { t: 'bool', v: true } } },
        { name: 'clerk', data: { kind: { t: 'string', v: 'clerk' } }, expect: { value: { t: 'bool', v: false } } },
      ],
    }
    expect(validateRules([visibility], starFields).get('show-rating')).toEqual([])

    const calculation: RuleDefinition = {
      key: 'double-rating',
      kind: 'calculation',
      target: 'rating',
      expression: { op: 'add', args: [{ field: 'rating' }, { lit: { t: 'decimal', v: '1' } }] },
      tests: [],
    }
    expect(validateRules([calculation], starFields).get('double-rating')!)
      .toContain('calculation target "rating" must be a number field')
  })

  test('duplicate keys are rejected', () => {
    expect(validateRules([visibilityRule(), visibilityRule()], fields).get('amount-visible'))
      .toContain('key "amount-visible" is used by more than one Rule')
  })

  test('the depth and node caps stop oversized expressions', () => {
    let expression: unknown = { lit: { t: 'null' } }
    for (let index = 0; index < 40; index++) expression = { op: 'not', args: [expression] }

    const errors = validateExpression(expression, fields)

    expect(errors.some((error) => error.includes('too deep'))).toBe(true)
  })

  test('a malformed expectation never loads into the editor or crashes comparison', () => {
    const rule = { ...visibilityRule(), tests: [{ name: 'bad', data: {}, expect: { value: null } }] }

    expect(isRuleDefinition(rule)).toBe(false)
    expect(isRuleTestExpectation({ value: null })).toBe(false)
    expect(readRuleSet({ rules: [rule] })).toBeNull()
    expect(sameTaggedValue(null, { t: 'bool', v: true })).toBe(false)
  })

  test('the browser evaluator fresh expectations are what a test case records', () => {
    const rule = visibilityRule()
    const fresh = withFreshExpectations({
      ...rule,
      tests: [{ name: 'unclassified', data: { kind: { t: 'string', v: 'clerk' } }, expect: {} }],
    })

    expect(fresh.tests[0].expect).toEqual({ value: { t: 'bool', v: false } })
    expect(runRuleTest(fresh, fresh.tests[0]).pass).toBe(true)
    expect(expectationFromResult(evaluateRule(rule.expression, { kind: { t: 'string', v: 'senior' } })))
      .toEqual({ value: { t: 'bool', v: true } })
    expect(sameExpectation({ error: true }, { error: true })).toBe(true)
  })
})
