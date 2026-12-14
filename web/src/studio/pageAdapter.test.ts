import { expect, test } from 'vitest'
import { fromPuck, toPuck } from './pageAdapter'
import type { ComponentDefinition, PageDefinition } from '../runtime/pageSchema'

const registry: ComponentDefinition[] = [
  { component: 'text', version: 1, label: 'Text', props: { type: 'object', properties: { text: { type: 'string' }, headingLevel: { type: 'number', enum: [1, 2, 3, 4, 5, 6] } } } },
  { component: 'grid', version: 1, label: 'Grid', props: { type: 'object', properties: { entity: { type: 'string' }, columns: { type: 'array' } } } },
]
const page: PageDefinition = {
  root: { component: 'page', props: {} },
  components: {
    t1: { component: 'text', version: 1, props: { text: 'صافي الأرباح' }, children: [] },
    g1: { component: 'grid', version: 1, props: { entity: 'Disclosure', columns: [] }, children: [] },
  },
  roles: [],
}

test('Schema_round_trip', () => {
  const puck = toPuck(page)
  puck.content[0].props.html = '<b>ignored</b>' // dropped because html is not in registry
  expect(fromPuck(puck, registry)).toEqual(page)
})

test('Schema_nested_children_round_trip', () => {
  const nested: PageDefinition = {
    ...page,
    components: {
      ...page.components,
      g1: { component: 'grid', version: 1, props: { entity: 'Disclosure', columns: [] }, children: ['t1'] },
    },
  }
  const puck = toPuck(nested)
  expect(puck.content.map((item) => item.type)).toEqual(['grid'])
  expect(puck.zones?.['g1:children'].map((item) => item.type)).toEqual(['text'])
  expect(fromPuck(puck, registry)).toEqual(nested)
})

test('fromPuck_skips_unregistered_nested_children', () => {
  const puck = toPuck(page)
  puck.content.push({ type: 'unknown', props: { id: 'x1' } })
  expect(fromPuck(puck, registry)).toEqual(page)
})
