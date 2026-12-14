import { createElement } from 'react'
import type { PageComponentRenderer } from './PageRenderer'

function safeHref(value: unknown): string | undefined {
  if (typeof value !== 'string' || value.length === 0) return undefined
  if (value.startsWith('/') && !value.startsWith('//')) return value
  if (/^https?:\/\//i.test(value)) return value
  return undefined
}

const text: PageComponentRenderer = ({ text, headingLevel }) => {
  const content = typeof text === 'string' ? text : ''
  const level = typeof headingLevel === 'number' && Number.isInteger(headingLevel)
    && headingLevel >= 1 && headingLevel <= 6 ? headingLevel : 0
  return level > 0 ? createElement(`h${level}`, null, content) : <p>{content}</p>
}

const action: PageComponentRenderer = ({ label, url }) => {
  const content = typeof label === 'string' ? label : ''
  const href = safeHref(url)
  return href
    ? <a href={href} className="text-primary underline-offset-4 hover:underline">{content}</a>
    : <span>{content}</span>
}

const placeholder = (name: string): PageComponentRenderer => () => <div role="note">{name}</div>

const defaultRenderers: Record<string, PageComponentRenderer> = {
  text,
  action,
  grid: placeholder('grid'),
  form: placeholder('form'),
  kpi: placeholder('kpi'),
  chart: placeholder('chart'),
  taskInbox: placeholder('taskInbox'),
  reportViewer: placeholder('reportViewer'),
}

export default defaultRenderers
