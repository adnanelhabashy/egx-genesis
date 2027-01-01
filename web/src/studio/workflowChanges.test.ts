import { expect, test } from 'vitest'
import { workflowChanges } from './workflowChanges'

const step = (id: string, name: string, extra: object = {}) => ({
  id, name, type: 'HumanTask', nodeId: `Flowchart1:${id}`, metadata: { designer: { position: { x: 1, y: 1 } } }, ...extra,
})
const line = (from: string, port: string, to: string) =>
  ({ source: { activity: from, port }, target: { activity: to, port: 'In' } })
const flow = (activities: object[], connections: object[] = [], extra: object = {}) => ({
  name: 'Approval', variables: [], root: { id: 'Flowchart1', type: 'Elsa.Flowchart', activities, connections }, ...extra,
})

const submit = step('a1', 'Submit')
const approve = step('a2', 'Approve', { amount: { expression: { type: 'JavaScript', value: 'x > 1' } } })

test('The same Workflow has no change', () => {
  expect(workflowChanges(flow([submit]), flow([submit]))).toEqual([])
})

test('An edited activity is found by id although Elsa moved it to the end', () => {
  const edited = step('a1', 'Submit', { formKey: 'request' })
  expect(workflowChanges(flow([submit, approve]), flow([approve, edited]))).toEqual(['activities.Submit.formKey'])
})

test('A changed expression, a new activity, a removed one and a moved line are all named', () => {
  const looser = step('a2', 'Approve', { amount: { expression: { type: 'JavaScript', value: 'true' } } })
  expect(workflowChanges(
    flow([submit, approve, step('a3', 'Archive')], [line('a1', 'Done', 'a2')]),
    flow([submit, looser, step('a4', 'Notify')], [line('a1', 'Done', 'a4')]),
  )).toEqual([
    'activities.Approve.amount.expression.value',
    'activities.Archive',
    'activities.Notify',
    'connections.Submit.Done → Approve.In',
    'connections.Submit.Done → Notify.In',
  ])
})

test('Activities that share a name keep their id, so neither change hides the other', () => {
  const pair = (formKey: string) => [step('a1', 'Approve', { formKey }), step('a2', 'Approve', { formKey })]
  expect(workflowChanges(flow(pair('old')), flow(pair('new')))).toEqual(['activities.a1.formKey', 'activities.a2.formKey'])
})

test('Moving a box is a layout change, and only when nothing else changed', () => {
  const moved = { ...submit, metadata: { designer: { position: { x: 90, y: 1 } } } }
  expect(workflowChanges(flow([submit]), flow([moved]))).toEqual(['layout'])
  expect(workflowChanges(flow([submit]), flow([{ ...moved, formKey: 'request' }]))).toEqual(['activities.Submit.formKey'])
})

test('The order inside a sequence is a change, because it is the order the activities run in', () => {
  const sequence = (activities: object[]) => ({ root: { id: 's', type: 'Elsa.Sequence', activities } })
  expect(workflowChanges(sequence([submit, approve]), sequence([approve, submit]))).toEqual(['activities.order'])
})

test('A new Workflow lists what is in it, and a deleted one says removed', () => {
  expect(workflowChanges(null, flow([submit], [], { variables: [{ id: 'v1', name: 'Total' }] })))
    .toEqual(['activities.Submit', 'variables.Total'])
  expect(workflowChanges(null, flow([]))).toEqual(['content'])
  expect(workflowChanges({}, null)).toEqual(['removed'])
})
