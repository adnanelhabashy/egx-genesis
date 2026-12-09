import { describe, expect, test } from 'vitest'
import { computeRuleEffects, isMissingTagged } from './effects'
import type { RuleDefinition } from './definition'
import { tagFieldValue, tagFormData, type RuleField } from './formData'

const fields: RuleField[] = [
  { key: 'kind', type: 'select' },
  { key: 'amount', type: 'number' },
  { key: 'fee', type: 'number' },
  { key: 'total', type: 'number' },
  { key: 'reason', type: 'textfield' },
  { key: 'urgent', type: 'checkbox' },
]

function visibility(key: string, target: string, expression: Record<string, unknown>): RuleDefinition {
  return { key, kind: 'visibility', target, expression, tests: [] }
}

describe('Rule effects', () => {
  test('hides a field and treats its submitted value as absent', () => {
    const rules = [
      visibility('show-amount', 'amount', {
        op: 'eq',
        args: [{ field: 'kind' }, { lit: { t: 'string', v: 'senior' } }],
      }),
    ]

    const senior = computeRuleEffects(rules, fields, { kind: 'senior', amount: 500 })
    const clerk = computeRuleEffects(rules, fields, { kind: 'clerk', amount: 500 })

    expect(senior.hidden.has('amount')).toBe(false)
    expect(clerk.hidden.has('amount')).toBe(true)
  })

  test('a hidden parent is null for a child Rule (#159)', () => {
    const rules = [
      visibility('show-parent', 'kind', { op: 'is_null', args: [{ field: 'urgent' }] }),
      visibility('show-amount', 'amount', {
        op: 'eq',
        args: [{ field: 'kind' }, { lit: { t: 'string', v: 'senior' } }],
      }),
    ]

    // urgent is true, so `kind` is hidden; amount must not see the submitted senior value.
    const effects = computeRuleEffects(rules, fields, { urgent: true, kind: 'senior', amount: 500 })

    expect(effects.hidden).toEqual(new Set(['kind', 'amount']))
  })

  test('calculations are exact decimals', () => {
    const rules: RuleDefinition[] = [
      {
        key: 'total-markup',
        kind: 'calculation',
        target: 'total',
        expression: {
          op: 'mul',
          args: [
            { op: 'add', args: [{ field: 'amount' }, { field: 'fee' }] },
            { lit: { t: 'decimal', v: '1.1' } },
          ],
        },
        tests: [],
      },
    ]

    const effects = computeRuleEffects(rules, fields, { amount: 0.1, fee: 0.2 })

    expect(effects.calculated.get('total')).toEqual({ t: 'decimal', v: '0.33' })
    expect(effects.errors).toEqual([])
  })

  test('conditional required applies only while the field is visible', () => {
    const rules: RuleDefinition[] = [
      {
        key: 'reason-required',
        kind: 'required',
        target: 'reason',
        expression: { op: 'gt', args: [{ field: 'amount' }, { lit: { t: 'decimal', v: '100' } }] },
        tests: [],
      },
      visibility('show-reason', 'reason', { op: 'eq', args: [{ field: 'urgent' }, { lit: { t: 'bool', v: true } }] }),
    ]

    const hidden = computeRuleEffects(rules, fields, { amount: 500 })
    const visible = computeRuleEffects(rules, fields, { amount: 500, urgent: true })

    expect(hidden.required.has('reason')).toBe(false)
    expect(visible.required.has('reason')).toBe(true)
  })

  test('a rule error fails the whole application instead of guessing', () => {
    const rules = [
      visibility('bad', 'amount', { op: 'unknown_op', args: [] }),
    ]

    const effects = computeRuleEffects(rules, fields, { amount: 1 })

    expect(effects.errors[0].rule).toBe('bad')
    expect(effects.hidden.size).toBe(0)
  })

  test('tagging uses decimal strings and selectbox lists', () => {
    const tagged = tagFormData(fields, { amount: 0.1, urgent: false, kind: 'senior' })

    expect(tagged.data.amount).toEqual({ t: 'decimal', v: '0.1' })
    expect(tagged.data.urgent).toEqual({ t: 'bool', v: false })
    expect(tagged.data.kind).toEqual({ t: 'string', v: 'senior' })
    expect(tagFormData(fields, { reason: '' }).data.reason).toEqual({ t: 'string', v: '' })
    expect(tagFormData(fields, { amount: '' }).data.amount).toEqual({ t: 'null' })
    expect(isMissingTagged({ t: 'string', v: '   ' }, 'textfield')).toBe(true)
    expect(isMissingTagged({ t: 'bool', v: false }, 'checkbox')).toBe(true)
  })

  test('number tagging accepts only the plain decimals System.Decimal parses', () => {
    const field = { key: 'amount', type: 'number' }
    expect(tagFieldValue(field, '0.1')).toEqual({ t: 'decimal', v: '0.1' })
    expect(tagFieldValue(field, 0.1)).toEqual({ t: 'decimal', v: '0.1' })
    for (const value of ['1e3', '+5', 'Infinity', 'NaN', '79228162514264337593543950336', 1e29])
      expect(() => tagFieldValue(field, value)).toThrow()
  })
})
