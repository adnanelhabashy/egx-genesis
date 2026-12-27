import { Fragment, type JSX } from 'react'
import defaultRenderers from './defaultRenderers'
import type { PageDefinition } from './pageSchema'

export interface PageComponentContext {
  id: string
  pageKey: string
}

export type PageComponentRenderer = (
  props: Record<string, unknown>,
  context: PageComponentContext,
) => JSX.Element

export interface PageRendererProps {
  schema: PageDefinition
  pageKey?: string
  renderers?: Record<string, PageComponentRenderer>
}

const forbiddenProps: Record<string, true> = {
  html: true, innerHTML: true, dangerouslySetInnerHTML: true, css: true, style: true,
  className: true, script: true, template: true,
}

function safeProps(props: Record<string, unknown>): Record<string, unknown> {
  const picked: Record<string, unknown> = {}
  for (const [key, value] of Object.entries(props))
    if (!Object.hasOwn(forbiddenProps, key)) picked[key] = value
  return picked
}

export default function PageRenderer({ schema, pageKey = '', renderers = defaultRenderers }: PageRendererProps) {
  const nested = new Set<string>()
  for (const component of Object.values(schema.components))
    for (const child of component.children ?? []) nested.add(child)

  const seen = new Set<string>()
  const renderNode = (id: string): JSX.Element | null => {
    if (seen.has(id)) return null
    const component = schema.components[id]
    if (!component) return null
    seen.add(id)

    const type = typeof component.component === 'string' ? component.component : undefined
    const Renderer = type ? renderers[type] : undefined
    let body: JSX.Element
    if (!Renderer) {
      console.warn('Unknown page component: ' + type)
      body = <div role="note">Unknown component: {String(type)}</div>
    } else {
      body = Renderer(safeProps(component.props ?? {}), { id, pageKey })
    }
    const children = (component.children ?? [])
      .map(renderNode)
      .filter((child): child is JSX.Element => child !== null)
    return (
      <Fragment key={id}>
        {body}
        {children}
      </Fragment>
    )
  }

  const topLevel = Object.keys(schema.components).filter((id) => !nested.has(id))
  return <main className="mx-auto w-full max-w-6xl space-y-6 px-4 py-6 md:px-8 md:py-8">{topLevel.map(renderNode)}</main>
}
