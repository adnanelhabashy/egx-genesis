import { expect, test } from 'vitest'
import { taskFormSchema, taskSubmission } from './taskForm'

const schema = {
  display: 'form',
  entity: 'Disclosure',
  components: [
    { type: 'textfield', key: 'title', label: 'Title' },
    { type: 'number', key: 'amount', label: 'Amount' },
    { type: 'textarea', key: 'decisionNote', label: 'Decision note' },
    { type: 'button', key: 'submit', label: 'Submit', action: 'submit' },
  ],
}

// #177 / acceptance: a read-only field is shown disabled and omitted from the body.
test('Read_only_fields_shown_and_omitted', () => {
  const step = taskFormSchema(schema, ['decisionNote'])
  const components = step.components as Array<Record<string, unknown>>

  const byKey = Object.fromEntries(components.map((component) => [component.key, component]))
  expect(byKey.title.disabled).toBe(true)
  expect(byKey.amount.disabled).toBe(true)
  expect(byKey.decisionNote.disabled).toBeUndefined()
  expect(components.some((component) => component.type === 'button')).toBe(false)

  const body = taskSubmission({ title: 'Kept', amount: 99, decisionNote: 'Accepted' }, ['decisionNote'])
  expect(body).toEqual({ decisionNote: 'Accepted' })
})

test('A Detail List child is writable only when the list and child are writable', () => {
  const schema = {
    display: 'form',
    entity: 'Invoice',
    components: [
      {
        type: 'datagrid', key: 'lines', label: 'Lines', components: [
          { type: 'textfield', key: 'sku', label: 'SKU' },
          { type: 'number', key: 'amount', label: 'Amount' },
        ],
      },
    ],
  }
  const partial = taskFormSchema(schema, ['lines', 'lines.amount'])
  const grid = (partial.components as Array<Record<string, unknown>>)[0]
  const children = grid.components as Array<Record<string, unknown>>
  expect(grid.disabled).toBeUndefined()
  expect(children[0].disabled).toBe(true)
  expect(children[1].disabled).toBeUndefined()

  const listOnly = taskFormSchema(schema, ['lines'])
  const listOnlyGrid = (listOnly.components as Array<Record<string, unknown>>)[0]
  expect(listOnlyGrid.disabled).toBeUndefined()
  expect((listOnlyGrid.components as Array<Record<string, unknown>>)[0].disabled).toBe(true)

  const childOnly = taskFormSchema(schema, ['lines.amount'])
  const childOnlyGrid = (childOnly.components as Array<Record<string, unknown>>)[0]
  expect(childOnlyGrid.disabled).toBe(true)
  expect((childOnlyGrid.components as Array<Record<string, unknown>>)[1].disabled).toBe(true)

  expect(taskSubmission(
    { lines: [{ _rowId: 'row-1', sku: 'A', amount: 5 }] },
    ['lines', 'lines.amount'],
  )).toEqual({ lines: [{ _rowId: 'row-1', amount: 5 }] })
  expect(taskSubmission(
    { lines: [{ _rowId: 'row-1', sku: 'A', amount: 5 }] },
    ['lines.amount'],
  )).toEqual({})
})
