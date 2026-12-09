import { describe, expect, test } from 'vitest'
import { condition, conditionToExpression, expressionToCondition, group } from './condition'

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
})
