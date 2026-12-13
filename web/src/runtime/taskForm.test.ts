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
