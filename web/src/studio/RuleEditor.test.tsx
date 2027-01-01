import { cleanup, fireEvent, render, screen, within } from '@testing-library/react'
import { useState } from 'react'
import { afterEach, describe, expect, test } from 'vitest'
import {
  group, condition, conditionToExpression, expressionToRowsCalculation, rowsCalculationToExpression,
} from '../rules/condition'
import type { RuleDefinition } from '../rules/definition'
import type { FormFieldInfo } from '../forms/schema'
import RuleEditor from './RuleEditor'

const fields: FormFieldInfo[] = [
  { key: 'kind', label: 'Kind', type: 'select' },
  { key: 'amount', label: 'Amount', type: 'number' },
]

const invoiceFields: FormFieldInfo[] = [
  { key: 'total', label: 'Total', type: 'number' },
  { key: 'lines', label: 'Lines', type: 'datagrid' },
  { key: 'lines.item', label: 'Item', type: 'textfield', parent: 'lines', localKey: 'item' },
  { key: 'lines.amount', label: 'Amount', type: 'number', parent: 'lines', localKey: 'amount' },
]

function Harness({ initial, fields: formFields = fields }: { initial: RuleDefinition[]; fields?: FormFieldInfo[] }) {
  const [rules, setRules] = useState(initial)
  return (
    <>
      <RuleEditor rules={rules} fields={formFields} onChange={setRules} />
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

  test('builds the total of a column and tests it with rows', () => {
    render(<Harness initial={[]} fields={invoiceFields} />)
    fireEvent.click(screen.getByRole('button', { name: 'Add Rule' }))
    fireEvent.change(screen.getByLabelText(/Kind/, { selector: 'select' }), { target: { value: 'calculation' } })

    // The only number field is the target, so the calculation starts from the rows.
    expect((screen.getByLabelText('Calculate from') as HTMLSelectElement).value).toBe('rows')
    expect(savedRules()[0]).toMatchObject({ target: 'total', expression: { op: 'if', args: [
      { op: 'is_null', args: [{ field: 'lines' }] },
      { lit: { t: 'decimal', v: '0' } },
      { op: 'sum', args: [{ field: 'lines.amount' }] },
    ] } })

    fireEvent.click(screen.getByRole('button', { name: 'Add row' }))
    fireEvent.click(screen.getByRole('button', { name: 'Add row' }))
    const row = (number: number) => within(screen.getByRole('group', { name: `Lines Row ${number}` }))
    fireEvent.change(row(1).getByLabelText('Test value lines.amount'), { target: { value: '10.5' } })
    fireEvent.change(row(2).getByLabelText('Test value lines.amount'), { target: { value: '2' } })

    expect(savedRules()[0].tests[0]).toEqual({
      name: 'case 1',
      data: { lines: { t: 'list', v: [
        { t: 'row', v: { amount: { t: 'decimal', v: '10.5' } } },
        { t: 'row', v: { amount: { t: 'decimal', v: '2' } } },
      ] } },
      expect: { value: { t: 'decimal', v: '12.5' } },
    })

    fireEvent.click(screen.getByRole('button', { name: 'Remove row 1' }))
    expect(screen.getByText('Expected: 2')).toBeTruthy()
    expect(screen.queryByRole('alert')).toBeNull()
  })

  test('count reads the list itself, and sum goes back to a number column', () => {
    render(<Harness initial={[totalRule('lines.amount')]} fields={invoiceFields} />)
    const source = screen.getByLabelText('List or column') as HTMLSelectElement
    expect([...source.options].map((option) => option.value)).toEqual(['lines.amount'])

    fireEvent.change(screen.getByLabelText('Calculation over rows'), { target: { value: 'count' } })
    fireEvent.change(source, { target: { value: 'lines' } })
    expect(expressionToRowsCalculation(savedRules()[0].expression)).toEqual({ op: 'count', field: 'lines' })

    fireEvent.change(screen.getByLabelText('Calculation over rows'), { target: { value: 'sum' } })
    expect(expressionToRowsCalculation(savedRules()[0].expression)).toEqual({ op: 'sum', field: 'lines.amount' })
  })

  test('a list without a number column can only be counted', () => {
    render(<Harness initial={[]} fields={invoiceFields.filter((field) => field.key !== 'lines.amount')} />)
    fireEvent.click(screen.getByRole('button', { name: 'Add Rule' }))
    fireEvent.change(screen.getByLabelText(/Kind/, { selector: 'select' }), { target: { value: 'calculation' } })

    expect(expressionToRowsCalculation(savedRules()[0].expression)).toEqual({ op: 'count', field: 'lines' })
    expect((screen.getByRole('option', { name: 'sum' }) as HTMLOptionElement).disabled).toBe(true)
  })

  test('a total over a removed column says so', () => {
    render(<Harness initial={[totalRule('lines.price')]} fields={invoiceFields} />)

    expect(screen.getByRole('alert').textContent).toContain('"price" is not a column of "lines" on this Form')
    expect((screen.getByLabelText('List or column') as HTMLSelectElement).value).toBe('lines.price')
  })

  test('editing rows drops the one-value-per-column data of an older Draft', () => {
    const rule = totalRule('lines.amount')
    rule.tests[0].data = { 'lines.amount': { t: 'decimal', v: '3' } }
    render(<Harness initial={[rule]} fields={invoiceFields} />)

    fireEvent.click(screen.getByRole('button', { name: 'Add row' }))

    expect(savedRules()[0].tests[0].data).toEqual({ lines: { t: 'list', v: [{ t: 'row', v: {} }] } })
  })
})

function totalRule(field: string): RuleDefinition {
  return {
    key: 'total',
    kind: 'calculation',
    target: 'total',
    expression: rowsCalculationToExpression({ op: 'sum', field }),
    tests: [{ name: 'case 1', data: {}, expect: { value: { t: 'decimal', v: '0' } } }],
  }
}
