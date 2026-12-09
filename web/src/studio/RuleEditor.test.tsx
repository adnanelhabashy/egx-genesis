import { cleanup, fireEvent, render, screen } from '@testing-library/react'
import { useState } from 'react'
import { afterEach, describe, expect, test } from 'vitest'
import { group, condition, conditionToExpression } from '../rules/condition'
import type { RuleDefinition } from '../rules/definition'
import type { FormFieldInfo } from '../forms/schema'
import RuleEditor from './RuleEditor'

const fields: FormFieldInfo[] = [
  { key: 'kind', label: 'Kind', type: 'select' },
  { key: 'amount', label: 'Amount', type: 'number' },
]

function Harness({ initial }: { initial: RuleDefinition[] }) {
  const [rules, setRules] = useState(initial)
  return (
    <>
      <RuleEditor rules={rules} fields={fields} onChange={setRules} />
      <output data-testid="json">{JSON.stringify(rules)}</output>
    </>
  )
}

afterEach(cleanup)

function savedRules(): RuleDefinition[] {
  return JSON.parse(screen.getByTestId('json').textContent ?? '[]') as RuleDefinition[]
}

describe('Rule editor', () => {
  test('adds a Rule as JSON with a browser-computed test expectation', () => {
    render(<Harness initial={[]} />)

    fireEvent.click(screen.getByRole('button', { name: 'Add Rule' }))

    const [rule] = savedRules()
    expect(rule.kind).toBe('visibility')
    expect(rule.target).toBe('amount')
    expect(rule.expression).toEqual({
      op: 'and',
      args: [{ op: 'not', args: [{ op: 'is_null', args: [{ field: 'kind' }] }] }],
    })
    // The blank test data has no kind, so the Rule hides its target.
    expect(rule.tests[0].expect).toEqual({ value: { t: 'bool', v: false } })
  })

  test('switching to a calculation writes arithmetic JSON, never an expression string', () => {
    const rule: RuleDefinition = {
      key: 'show-amount',
      kind: 'visibility',
      target: 'amount',
      expression: conditionToExpression(group('and', [condition('kind', 'not_null')])),
      tests: [],
    }
    render(<Harness initial={[rule]} />)

    fireEvent.change(screen.getByLabelText(/Kind/, { selector: 'select' }), { target: { value: 'calculation' } })

    const [changed] = savedRules()
    expect(changed.kind).toBe('calculation')
    expect(changed.target).toBe('amount')
    expect(changed.expression).toEqual({
      op: 'if',
      args: [
        { op: 'is_null', args: [{ field: 'amount' }] },
        { lit: { t: 'null' } },
        { op: 'add', args: [{ field: 'amount' }, { lit: { t: 'decimal', v: '0' } }] },
      ],
    })
  })

  test('editing a visual condition rewrites the expression JSON', () => {
    const rule: RuleDefinition = {
      key: 'show-amount',
      kind: 'visibility',
      target: 'amount',
      expression: conditionToExpression(group('and', [condition('kind', 'not_null')])),
      tests: [],
    }
    render(<Harness initial={[rule]} />)

    fireEvent.change(screen.getByLabelText('Condition operator'), { target: { value: 'eq' } })
    fireEvent.change(screen.getByLabelText('Condition value'), { target: { value: 'senior' } })

    const [changed] = savedRules()
    expect(changed.expression).toEqual({
      op: 'and',
      args: [{ op: 'eq', args: [{ field: 'kind' }, { lit: { t: 'string', v: 'senior' } }] }],
    })
  })

  test('the in-list operator writes a typed list', () => {
    const rule: RuleDefinition = {
      key: 'kind-in',
      kind: 'visibility',
      target: 'amount',
      expression: conditionToExpression(group('and', [condition('kind', 'not_null')])),
      tests: [],
    }
    render(<Harness initial={[rule]} />)

    fireEvent.change(screen.getByLabelText('Condition operator'), { target: { value: 'in' } })
    fireEvent.change(screen.getByLabelText('Condition values'), { target: { value: 'senior, manager' } })

    expect(savedRules()[0].expression).toEqual({
      op: 'and',
      args: [{ op: 'in', args: [{ field: 'kind' }, { lit: { t: 'list', v: [
        { t: 'string', v: 'senior' },
        { t: 'string', v: 'manager' },
      ] } }] }],
    })
  })

  test('a decimal value can be typed through an intermediate state', () => {
    const rule: RuleDefinition = {
      key: 'show-amount',
      kind: 'visibility',
      target: 'amount',
      expression: conditionToExpression(group('and', [
        condition('amount', 'gt', { t: 'decimal', v: '0' }),
      ])),
      tests: [],
    }
    render(<Harness initial={[rule]} />)

    const input = screen.getByLabelText('Condition value')
    fireEvent.change(input, { target: { value: '1.' } })
    expect((input as HTMLInputElement).value).toBe('1.')
    fireEvent.change(input, { target: { value: '1.5' } })

    expect(savedRules()[0].expression).toMatchObject({
      op: 'and',
      args: [{
        op: 'if',
        args: [
          { op: 'is_null', args: [{ field: 'amount' }] },
          { lit: { t: 'bool', v: false } },
          { op: 'gt', args: [{ field: 'amount' }, { lit: { t: 'decimal', v: '1.5' } }] },
        ],
      }],
    })
  })

  test('a test value edit refreshes the recorded expectation', () => {
    const rule: RuleDefinition = {
      key: 'show-amount',
      kind: 'visibility',
      target: 'amount',
      expression: conditionToExpression(group('and', [
        condition('kind', 'eq', { t: 'string', v: 'senior' }),
      ])),
      tests: [{ name: 'case 1', data: {}, expect: { value: { t: 'bool', v: false } } }],
    }
    render(<Harness initial={[rule]} />)

    fireEvent.change(screen.getByLabelText('Test value kind'), { target: { value: 'senior' } })

    expect(savedRules()[0].tests[0]).toEqual({
      name: 'case 1',
      data: { kind: { t: 'string', v: 'senior' } },
      expect: { value: { t: 'bool', v: true } },
    })
    expect(screen.getByText('Expected: true')).toBeTruthy()
  })
})
