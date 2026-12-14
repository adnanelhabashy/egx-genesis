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
  root: PageNode
  components: Record<string, PageComponent>
  roles: string[]
}

/** A Component registry entry (#204 reads the list; the server has the same eight built-ins). */
export interface ComponentDefinition {
  component: string
  version: number
  props: Record<string, string>
}

export function isPageDefinition(value: unknown): value is PageDefinition {
  if (!isRecord(value) || !isNode(value.root) || !isRecord(value.components) || !isStrings(value.roles)) {
    return false
  }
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
