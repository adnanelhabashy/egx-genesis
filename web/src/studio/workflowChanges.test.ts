import { expect, test } from 'vitest'
import { visible, workflowChanges } from './workflowChanges'

const paths = (active: unknown, draft: unknown) => workflowChanges(active, draft).map((change) => change.path)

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
  expect(paths(flow([submit]), flow([submit]))).toEqual([])
})

test('An edited activity is found by id although Elsa moved it to the end', () => {
  const edited = step('a1', 'Submit', { formKey: 'request' })
  expect(paths(flow([submit, approve]), flow([approve, edited]))).toEqual(['activities.Submit.formKey'])
})

test('A changed expression, a new activity, a removed one and a moved line are all named', () => {
  const looser = step('a2', 'Approve', { amount: { expression: { type: 'JavaScript', value: 'true' } } })
  expect(paths(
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
  expect(paths(flow(pair('old')), flow(pair('new')))).toEqual(['activities.a1.formKey', 'activities.a2.formKey'])
})

test('Moving a box is a layout change, and only when nothing else changed', () => {
  const moved = { ...submit, metadata: { designer: { position: { x: 90, y: 1 } } } }
  expect(paths(flow([submit]), flow([moved]))).toEqual(['layout'])
  expect(paths(flow([submit]), flow([{ ...moved, formKey: 'request' }]))).toEqual(['activities.Submit.formKey'])
})

test('The order inside a sequence is a change, because it is the order the activities run in', () => {
  const sequence = (activities: object[]) => ({ root: { id: 's', type: 'Elsa.Sequence', activities } })
  expect(paths(sequence([submit, approve]), sequence([approve, submit]))).toEqual(['activities.order'])
})

test('A new Workflow lists what is in it, and a deleted one says removed', () => {
  expect(paths(null, flow([submit], [], { variables: [{ id: 'v1', name: 'Total' }] })))
    .toEqual(['activities.Submit', 'variables.Total'])
  expect(paths(null, flow([]))).toEqual(['content'])
  expect(paths({}, null)).toEqual(['removed'])
})

const code = (type: string, value: unknown) => ({ typeName: 'String', expression: { type, value } })

test('A changed expression shows its language and the code before and after', () => {
  const edited = step('a2', 'Approve', { amount: code('JavaScript', 'true') })
  expect(workflowChanges(flow([step('a2', 'Approve', { amount: code('JavaScript', 'x > 1') })]), flow([edited]))).toEqual([
    { path: 'activities.Approve.amount.expression.value', kind: 'changed', language: 'JavaScript', before: 'x > 1', after: 'true' },
  ])
})

test('Changing only the language is a change', () => {
  expect(workflowChanges(flow([step('a1', 'S', { m: code('Literal', 'x') })]), flow([step('a1', 'S', { m: code('CSharp', 'x') })])))
    .toEqual([{ path: 'activities.S.m.expression.type', kind: 'changed', language: undefined, before: 'Literal', after: 'CSharp' }])
})

test('A new activity shows the code it brings, at any depth, and skips its empty inputs', () => {
  const inner = step('b1', 'Inner', { script: code('CSharp', 'Delete()') })
  const added = step('a3', 'Loop', {
    items: code('Liquid', '{{ x }}'), note: code('Literal', ''), body: { id: 's', type: 'Sequence', activities: [inner] },
    cases: [{ label: 'big', condition: { type: 'JavaScript', value: 'n > 9' } }],
  })
  expect(workflowChanges(flow([submit]), flow([submit, added])).map(({ path, language, after }) => [path, language, after])).toEqual([
    ['activities.Loop', undefined, 'HumanTask'],
    ['activities.Loop.body.activities.Inner.script.expression.value', 'CSharp', 'Delete()'],
    ['activities.Loop.cases.1.condition.value', 'JavaScript', 'n > 9'],
    ['activities.Loop.items.expression.value', 'Liquid', '{{ x }}'],
  ])
})

test('An input filled for the first time shows its code, and a list without names shows both sides', () => {
  expect(workflowChanges(flow([step('a1', 'S')]), flow([step('a1', 'S', { amount: code('JavaScript', 'f()') })]))).toEqual([
    { path: 'activities.S.amount.expression.value', kind: 'added', language: 'JavaScript', after: 'f()' },
  ])
  const cases = (value: string) => flow([step('a1', 'S', { cases: [{ condition: { type: 'JavaScript', value } }] })])
  const [change] = workflowChanges(cases('one()'), cases('two()'))
  expect(change.before).toContain('one()')
  expect(change.after).toContain('two()')
})

test('A new Workflow that is one scripted activity shows that script', () => {
  expect(workflowChanges(null, { root: { id: 'r', type: 'RunJavaScript', script: code('JavaScript', 'run()') } }))
    .toEqual([{ path: 'script.expression.value', kind: 'added', language: 'JavaScript', after: 'run()' }])
})

test('A new and a removed line say which they are, and a new order is readable', () => {
  expect(workflowChanges(flow([submit, approve], [line('a1', 'Done', 'a2')]), flow([submit, approve], [line('a1', 'No', 'a2')]))).toEqual([
    { path: 'connections.Submit.Done → Approve.In', kind: 'removed' },
    { path: 'connections.Submit.No → Approve.In', kind: 'added' },
  ])
  const sequence = (activities: object[]) => ({ root: { id: 's', type: 'Elsa.Sequence', activities } })
  expect(workflowChanges(sequence([submit, approve]), sequence([approve, submit]))[0])
    .toMatchObject({ before: 'Submit\nApprove', after: 'Approve\nSubmit' })
})

test('Two changes with the same path are both kept', () => {
  const twin = (value: string) => flow([step('a1', 'S', { m: code('Literal', value) }), step('x', 'a1', { m: code('Literal', value) }), step('a2', 'S')])
  expect(paths(twin('1'), twin('2'))).toEqual(['activities.a1.m.expression.value', 'activities.a1.m.expression.value'])
})

test('Characters that hide or reorder code are written out; Arabic text stays as it is', () => {
  expect(visible('ok\u202E\u2066x\u200B')).toBe('ok⟨U+202E⟩⟨U+2066⟩x⟨U+200B⟩')
  expect(visible('موافقة')).toBe('موافقة')
})
