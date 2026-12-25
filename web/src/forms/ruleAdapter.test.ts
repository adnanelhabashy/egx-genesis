import { describe, expect, test } from 'vitest'
import { condition, conditionToExpression, group } from '../rules/condition'
import type { RuleDefinition } from '../rules/definition'
import { attachRuleAdapter, type RuleComponent, type RuleFormInstance } from './ruleAdapter'
import { tagFieldValue } from '../rules/formData'
import type { FormSchema } from './schema'

interface FakeComponent {
  component: { hidden?: boolean; validate?: { required?: boolean } }
  visible: boolean
  value: unknown
  getValue(): unknown
  setValue(value: unknown): void
  redraw(): void
}

function fakeForm(data: Record<string, unknown>) {
  const components = new Map<string, FakeComponent>()
  const alerts: Array<{ type: string; message: string }> = []
  const handlers: Array<() => void> = []
  for (const key of Object.keys(data)) {
    components.set(key, {
      component: { hidden: false, validate: { required: false } },
      visible: true,
      value: data[key],
      getValue() { return this.value },
      setValue(value: unknown) { this.value = value; data[key] = value },
      redraw() {},
    })
  }
  const form: RuleFormInstance & { trigger(): void; alerts: typeof alerts; components: typeof components } = {
    get data() { return data },
    getComponent: (key) => components.get(key),
    on: (_event, handler) => { handlers.push(handler) },
    off: (_event, handler) => {
      const index = handlers.indexOf(handler)
      if (index >= 0) handlers.splice(index, 1)
    },
    setAlert: (type, message) => { alerts.push({ type, message }) },
    trigger: () => { for (const handler of [...handlers]) handler() },
    alerts,
    components,
  }
  return form
}

const schema: FormSchema = {
  components: [
    { type: 'select', key: 'kind', label: 'Kind' },
    { type: 'number', key: 'amount', label: 'Amount' },
    { type: 'textfield', key: 'reason', label: 'Reason' },
    { type: 'number', key: 'total', label: 'Total' },
  ],
}

function rules(): RuleDefinition[] {
  return [
    {
      key: 'show-amount',
      kind: 'visibility',
      target: 'amount',
      expression: conditionToExpression(group('and', [
        condition('kind', 'eq', { t: 'string', v: 'senior' }),
      ])),
      tests: [],
    },
    {
      key: 'reason-required',
      kind: 'required',
      target: 'reason',
      expression: {
        op: 'if',
        args: [
          { op: 'is_null', args: [{ field: 'amount' }] },
          { lit: { t: 'bool', v: false } },
          { op: 'gt', args: [{ field: 'amount' }, { lit: { t: 'decimal', v: '100' } }] },
        ],
      },
      tests: [],
    },
    {
      key: 'total',
      kind: 'calculation',
      target: 'total',
      expression: {
        op: 'if',
        args: [
          { op: 'is_null', args: [{ field: 'amount' }] },
          { lit: { t: 'decimal', v: '0' } },
          { op: 'mul', args: [{ field: 'amount' }, { lit: { t: 'decimal', v: '2' } }] },
        ],
      },
      tests: [],
    },
  ]
}

describe('Form.io Rule adapter', () => {
  test('Rules tag a day as a date and a datetime as UTC', () => {
    expect(tagFieldValue({ key: 'eventDate', type: 'day', dayFirst: true }, '15/03/2026'))
      .toEqual({ t: 'date', v: '2026-03-15' })
    expect(tagFieldValue({ key: 'at', type: 'datetime' }, '2026-12-11T14:30:00+02:00'))
      .toEqual({ t: 'datetime', v: '2026-12-11T12:30:00Z' })
    expect(() => tagFieldValue({ key: 'at', type: 'datetime' }, '2026-12-11T14:30:00')).toThrow()
  })

  test('hides, clears, requires and calculates through the component API', () => {
    const data: Record<string, unknown> = { kind: 'clerk', amount: 500, reason: '', total: 0 }
    const form = fakeForm(data)
    attachRuleAdapter(form, schema, rules())

    const amount = form.components.get('amount')!
    expect(amount.component.hidden).toBe(true)
    expect(amount.visible).toBe(false)
    expect(amount.value).toBeNull()

    const reason = form.components.get('reason')!
    expect(reason.component.validate?.required).toBe(false) // amount was cleared, so no longer > 100
    expect(form.components.get('total')!.value).toBe(0)

    data.kind = 'senior'
    data.amount = 500
    form.components.get('amount')!.value = 500
    form.trigger()

    expect(amount.component.hidden).toBe(false)
    expect(amount.visible).toBe(true)
    expect(reason.component.validate?.required).toBe(true)
    expect(form.components.get('total')!.value).toBe(1000)
    expect(form.alerts).toEqual([])
  })

  test('a rule error surfaces an alert and leaves the form unchanged', () => {
    const data: Record<string, unknown> = { kind: 'clerk' }
    const form = fakeForm(data)
    const broken: RuleDefinition[] = [{
      key: 'broken',
      kind: 'visibility',
      target: 'kind',
      expression: { op: 'nope', args: [] },
      tests: [],
    }]
    attachRuleAdapter(form, schema, broken)

    expect(form.alerts).toHaveLength(1)
    expect(form.alerts[0].type).toBe('danger')
    expect(form.alerts[0].message).toContain('broken')
  })

  test('detaching stops applying the Rules', () => {
    const data: Record<string, unknown> = { kind: 'clerk', amount: 10 }
    const form = fakeForm(data)
    const detach = attachRuleAdapter(form, schema, rules())
    detach()
    data.kind = 'senior'
    data.amount = 500
    form.components.get('amount')!.value = 500
    form.trigger()

    expect(form.components.get('amount')!.value).toBe(500)
  })
})

test('applies per-row visibility and required Rules to grid child components', () => {
  const makeChild = () => ({
    component: { hidden: false, validate: { required: false } },
    visible: true,
    value: 10,
    getValue() { return this.value },
    setValue(value: unknown) { this.value = value as number },
    redraw() {},
  })
  const rowOneAmount = makeChild()
  const rowTwoAmount = makeChild()
  const grid: RuleComponent = {
    component: { hidden: false, validate: { required: false } },
    visible: true,
    rows: [
      { sku: makeChild(), amount: rowOneAmount },
      { sku: makeChild(), amount: rowTwoAmount },
    ],
  }
  const data = { lines: [{ sku: 'paid', amount: 10 }, { sku: 'free', amount: 20 }] }
  const form: RuleFormInstance & { trigger(): void } = {
    data,
    getComponent: (key) => key === 'lines' ? grid : undefined,
    on: () => {},
    off: () => {},
    setAlert: () => {},
    trigger: () => {},
  }
  const gridSchema: FormSchema = {
    components: [
      {
        type: 'datagrid', key: 'lines', label: 'Lines', components: [
          { type: 'textfield', key: 'sku', label: 'SKU' },
          { type: 'number', key: 'amount', label: 'Amount' },
        ],
      },
    ],
  }
  const perRowRules: RuleDefinition[] = [
    {
      key: 'show-paid-amount',
      kind: 'visibility',
      target: 'lines.amount',
      expression: { op: 'eq', args: [{ field: 'lines.sku' }, { lit: { t: 'string', v: 'paid' } }] },
      tests: [],
    },
    {
      key: 'require-paid-amount',
      kind: 'required',
      target: 'lines.amount',
      expression: { op: 'eq', args: [{ field: 'lines.sku' }, { lit: { t: 'string', v: 'paid' } }] },
      tests: [],
    },
  ]

  attachRuleAdapter(form, gridSchema, perRowRules)

  expect(rowOneAmount.component.hidden).toBe(false)
  expect(rowOneAmount.component.validate?.required).toBe(true)
  expect(rowTwoAmount.component.hidden).toBe(true)
  expect(rowTwoAmount.value).toBeNull()
  expect(rowTwoAmount.component.validate?.required).toBe(false)
})
