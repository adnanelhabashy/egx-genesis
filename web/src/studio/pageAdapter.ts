import type { ComponentData, Content, Data } from '@puckeditor/core'
import type { ComponentDefinition, PageComponent, PageDefinition } from '../runtime/pageSchema'

const forbiddenProps = new Set([
  'html', 'innerHTML', 'dangerouslySetInnerHTML', 'css', 'style', 'js', 'script', 'className', 'template',
])

function pickProps(
  props: Record<string, unknown>,
  allowed?: Record<string, { type: string }>,
): Record<string, unknown> {
  const picked: Record<string, unknown> = {}
  for (const [key, value] of Object.entries(props)) {
    if (forbiddenProps.has(key)) continue
    if (!allowed || key in allowed) picked[key] = value
  }
  return picked
}

export function toPuck(page: PageDefinition): Data {
  const nested = new Set(Object.values(page.components).flatMap((component) => component.children))
  const zones: Record<string, Content> = {}
  for (const [id, component] of Object.entries(page.components)) {
    const children = component.children.filter((childId) => childId in page.components)
    if (children.length > 0) {
      zones[`${id}:children`] = children.map((childId) => ({
        type: page.components[childId].component,
        props: { id: childId, ...page.components[childId].props },
      }))
    }
  }
  return {
    root: { props: page.root.props },
    content: Object.entries(page.components)
      .filter(([id]) => !nested.has(id))
      .map(([id, component]) => ({ type: component.component, props: { id, ...component.props } })),
    zones,
  }
}

export function fromPuck(data: Data, components: ComponentDefinition[]): PageDefinition {
  const registry = new Map(components.map((definition) => [definition.component, definition]))
  const rebuilt: Record<string, PageComponent> = {}
  let generated = 0

  function readItems(items: Content | undefined) {
    for (const item of items ?? []) {
      const definition = registry.get(item.type)
      if (!definition) continue
      const rawId = item.props.id
      const id = typeof rawId === 'string' && rawId.length > 0 ? rawId : `${item.type}-${++generated}`
      if (id in rebuilt) continue
      rebuilt[id] = { component: item.type, version: definition.version, props: {}, children: [] }
      const childIds: string[] = []
      readZone(data.zones?.[`${id}:children`], childIds)
      rebuilt[id] = {
        component: item.type,
        version: definition.version,
        props: pickProps(item.props, definition.props.properties),
        children: childIds,
      }
    }
  }

  function readZone(items: Content | undefined, into: string[]) {
    for (const item of items ?? []) {
      const rawId = item.props.id
      const id = typeof rawId === 'string' && rawId.length > 0 ? rawId : `${item.type}-${++generated}`
      into.push(id)
    }
    readItems(items)
  }

  readItems(data.content)
  return {
    root: { component: 'page', props: pickProps(data.root?.props ?? {}) },
    components: rebuilt,
    roles: [],
  }
}
