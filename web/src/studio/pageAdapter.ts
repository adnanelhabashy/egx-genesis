import type { Content, Data } from '@puckeditor/core'
import { isRecord, type ComponentDefinition, type PageComponent, type PageDefinition } from '../runtime/pageSchema'

export const forbiddenProps = new Set([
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

export interface PageTitle {
  ar: string
  en: string
}

/** The stored title per language; an older text title counts for both, any other value is empty. */
export function readPageTitle(title: unknown): PageTitle {
  if (typeof title === 'string') return { ar: title, en: title }
  const { ar, en } = isRecord(title) ? title : {}
  return { ar: typeof ar === 'string' ? ar : '', en: typeof en === 'string' ? en : '' }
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

  function readItems(items: Content | undefined): string[] {
    const ids: string[] = []
    for (const item of items ?? []) {
      const definition = registry.get(item.type)
      if (!definition) continue
      const rawId = item.props.id
      const id = typeof rawId === 'string' && rawId.length > 0 ? rawId : `${item.type}-${++generated}`
      if (id in rebuilt) continue
      rebuilt[id] = { component: item.type, version: definition.version, props: {}, children: [] }
      ids.push(id)
      const childIds = readItems(data.zones?.[`${id}:children`])
      rebuilt[id] = {
        component: item.type,
        version: definition.version,
        props: pickProps(item.props, definition.props.properties),
        children: childIds,
      }
    }
    return ids
  }

  readItems(data.content)
  return {
    root: { component: 'page', props: pickProps(data.root?.props ?? {}) },
    components: rebuilt,
    roles: [],
  }
}

export function defaultPropsFor(definition: ComponentDefinition): Record<string, unknown> {
  const props: Record<string, unknown> = {}
  for (const [name, schema] of Object.entries(definition.props.properties)) {
    if (forbiddenProps.has(name)) continue
    if (name === 'headingLevel') props[name] = 2
    else if (schema.enum) props[name] = schema.enum[0]
    else if (name === 'pageSize') props[name] = 50
    else if (schema.type === 'number') props[name] = 0
    else if (schema.type === 'array') props[name] = []
    else props[name] = ''
  }
  return props
}
