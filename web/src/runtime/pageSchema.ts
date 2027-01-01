// The Page schema's browser mirror (#203). The server's EgxGenesis.Pages/PageSchema.cs is the
// only reader and writer; the editor (#204) and the Runtime (#205) import these types so the
// contract cannot drift into Puck's format. Props render as text, never as markup.

export interface PageNode {
  component: string
  props: Record<string, unknown>
}

export interface PageComponent {
  component: string
  version: number
  props: Record<string, unknown>
  children: string[]
}

export interface PageDefinition {
  /** `children` is the order of the top-level Components: the server's jsonb storage sorts the
   * keys of `components` (#524). Absent in Pages saved before it existed. */
  root: PageNode & { children?: string[] }
  components: Record<string, PageComponent>
  roles: string[]
}

/** A Component registry entry (#204 reads the list; the server has the same eight built-ins). */
export interface ComponentDefinition {
  component: string
  version: number
  label: string
  props: {
    type: 'object'
    properties: Record<string, { type: string; enum?: unknown[] }>
  }
}

/** Mirrors EgxGenesis.Pages/ComponentRegistry.cs BuiltIn; keep in step with that table. */
export const builtInComponents: ComponentDefinition[] = [
  { component: 'text', version: 1, label: 'Text', props: { type: 'object', properties: { text: { type: 'localisedText' }, url: { type: 'url' }, headingLevel: { type: 'number', enum: [1, 2, 3, 4, 5, 6] } } } },
  { component: 'action', version: 1, label: 'Action', props: { type: 'object', properties: { label: { type: 'localisedText' }, url: { type: 'url' } } } },
  { component: 'grid', version: 1, label: 'Grid', props: { type: 'object', properties: { entity: { type: 'string' }, columns: { type: 'array' }, sort: { type: 'array' }, filters: { type: 'array' }, pageSize: { type: 'number' }, label: { type: 'localisedText' } } } },
  { component: 'form', version: 1, label: 'Form', props: { type: 'object', properties: { form: { type: 'string' } } } },
  { component: 'kpi', version: 1, label: 'KPI', props: { type: 'object', properties: { entity: { type: 'string' }, aggregate: { type: 'string', enum: ['count', 'sum', 'avg', 'min', 'max'] }, valueField: { type: 'string' }, filters: { type: 'array' }, label: { type: 'localisedText' } } } },
  { component: 'chart', version: 1, label: 'Chart', props: { type: 'object', properties: { entity: { type: 'string' }, groupBy: { type: 'string' }, valueField: { type: 'string' }, aggregate: { type: 'string', enum: ['count', 'sum', 'avg', 'min', 'max'] }, chartType: { type: 'string', enum: ['bar', 'line', 'pie'] }, filters: { type: 'array' }, label: { type: 'localisedText' } } } },
  { component: 'taskInbox', version: 1, label: 'Task Inbox', props: { type: 'object', properties: {} } },
  { component: 'reportViewer', version: 1, label: 'Report Viewer', props: { type: 'object', properties: { report: { type: 'string' } } } },
]

/** A text a Page shows, per language (#541). */
export interface LocalisedText {
  ar: string
  en: string
}

/** The stored text per language; an older single text counts for both, any other value is empty. */
export function readLocalisedText(value: unknown): LocalisedText {
  if (typeof value === 'string') return { ar: value, en: value }
  const { ar, en } = isRecord(value) ? value : {}
  return { ar: typeof ar === 'string' ? ar : '', en: typeof en === 'string' ? en : '' }
}

/** The text in the reader's language, or the other language when that one is blank. */
export function readerText(value: unknown, locale: keyof LocalisedText): string {
  const text = readLocalisedText(value)
  const other = locale === 'ar' ? text.en : text.ar
  return text[locale].trim().length > 0 ? text[locale] : other
}

/** The top-level Component ids in Page order; ids the stored order misses follow at the end. */
export function topLevelIds(page: PageDefinition): string[] {
  const nested = new Set(Object.values(page.components).flatMap((component) => component.children ?? []))
  const ids = Object.keys(page.components).filter((id) => !nested.has(id))
  const listed = (page.root.children ?? []).filter((id) => ids.includes(id))
  return [...new Set([...listed, ...ids])]
}

export function isPageDefinition(value: unknown): value is PageDefinition {
  if (!isRecord(value) || !isNode(value.root) || !isRecord(value.components) || !isStrings(value.roles)) {
    return false
  }
  if ('children' in value.root && !isStrings(value.root.children)) return false
  return Object.values(value.components).every(isComponent)
}

function isComponent(value: unknown): value is PageComponent {
  return (
    isRecord(value) &&
    typeof value.component === 'string' &&
    value.component.length > 0 &&
    typeof value.version === 'number' &&
    Number.isInteger(value.version) &&
    value.version > 0 &&
    isRecord(value.props) &&
    isStrings(value.children)
  )
}

function isNode(value: unknown): value is PageNode {
  return isRecord(value) && typeof value.component === 'string' && value.component.length > 0 && isRecord(value.props)
}

/** The one object guard for this schema; fields still narrow individually below. */
export function isRecord(value: unknown): value is Record<string, unknown> {
  return typeof value === 'object' && value !== null && !Array.isArray(value)
}

function isStrings(value: unknown): value is string[] {
  return Array.isArray(value) && value.every((entry) => typeof entry === 'string')
}
