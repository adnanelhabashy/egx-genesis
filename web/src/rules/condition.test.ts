import { describe, expect, test } from 'vitest'
import { calculationToExpression, condition, conditionToExpression, expressionToCalculation, expressionToCondition, group, type RuleCalculation } from './condition'
import { evaluateRule } from './evaluator'

describe('visual condition JSON', () => {
  test('ordered comparisons are wrapped in a null guard so a Creator cannot build a crash', () => {
    const node = condition('amount', 'gt', { t: 'decimal', v: '100' })

    const expression = conditionToExpression(node)

    expect(expression).toEqual({
      op: 'if',
      args: [
        { op: 'is_null', args: [{ field: 'amount' }] },
        { lit: { t: 'bool', v: false } },
        { op: 'gt', args: [{ field: 'amount' }, { lit: { t: 'decimal', v: '100' } }] },
      ],
    })
    expect(expressionToCondition(expression)).toEqual(node)
  })

  test('equality and groups round-trip', () => {
    const node = group('or', [
      condition('kind', 'eq', { t: 'string', v: 'senior' }),
      condition('reason', 'not_null'),
    ])

    expect(expressionToCondition(conditionToExpression(node))).toEqual(node)
  })

  test('the in-list operator round-trips', () => {
    const node = condition('kind', 'in', { t: 'list', v: [
      { t: 'string', v: 'senior' },
      { t: 'string', v: 'manager' },
    ] })

    expect(expressionToCondition(conditionToExpression(node))).toEqual(node)
  })

  test('an expression the visual editor cannot represent returns null', () => {
    expect(expressionToCondition({ op: 'add', args: [{ field: 'a' }, { field: 'b' }] })).toBeNull()
  })

  test('calculations are null-guarded so an empty or hidden input never blocks the Form', () => {
    const calculation: RuleCalculation = {
      op: 'div',
      left: { kind: 'field', field: 'amount' },
      right: { kind: 'field', field: 'count' },
    }

    const expression = calculationToExpression(calculation)

    expect(expression).toEqual({
      op: 'if',
      args: [
        { op: 'or', args: [
          { op: 'is_null', args: [{ field: 'amount' }] },
          { op: 'is_null', args: [{ field: 'count' }] },
          { op: 'eq', args: [{ field: 'count' }, { lit: { t: 'decimal', v: '0' } }] },
        ] },
        { lit: { t: 'null' } },
        { op: 'div', args: [{ field: 'amount' }, { field: 'count' }] },
      ],
    })
    expect(expressionToCalculation(expression)).toEqual(calculation)
    expect(evaluateRule(expression, { amount: { t: 'decimal', v: '1' } })).toEqual({ ok: true, value: { t: 'null' } })
  })
})
