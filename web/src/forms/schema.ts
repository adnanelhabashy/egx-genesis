/** A Form Definition's schema, as Form.io stores it (ADR-0003): the root object plus its
 * component tree. `entity` binds every input key to an Entity's Data Model fields (#69),
 * `rules` carries the typed Rules (ADR-0007, issue #71). */
export interface FormSchema {
  display?: string
  entity?: string
  components?: unknown[]
  rules?: unknown[]
  [key: string]: unknown
}

export interface FormFieldInfo {
  /** Top-level key, or `lines.<child>` for a Detail List cell (#378). */
  key: string
  label: string
  type: string
  dayFirst?: boolean
  /** Present on a Detail List child: the grid's top-level key. */
  parent?: string
  /** Present on a Detail List child: the local key inside a row. */
  localKey?: string
}

export function isFormSchema(value: unknown): value is FormSchema {
  return typeof value === 'object' && value !== null && 'components' in value && Array.isArray(value.components)
}

const LAYOUT_TYPES: Record<string, true> = { columns: true, panel: true, fieldset: true, button: true }

type Node = Record<string, unknown>

function asNode(value: unknown): Node | null {
  return typeof value === 'object' && value !== null && !Array.isArray(value) ? value as Node : null
}

function fieldInfo(node: Node, key: string, type: string, parent?: string, localKey?: string): FormFieldInfo {
  const label = typeof node.label === 'string' && node.label.trim().length > 0 ? node.label : (localKey ?? key)
  return {
    key,
    type,
    dayFirst: type === 'day' ? node.dayFirst === true : undefined,
    label,
    ...(parent === undefined ? {} : { parent }),
    ...(localKey === undefined ? {} : { localKey }),
  }
}

/** The data components in document order: top-level fields plus a Detail List's children
 * at their dotted paths (`lines.amount`), so a cell never collides with a header field of
 * the same key. Layout containers and buttons carry no Data Model field; mirror the
 * Publish allowlist (EgxGenesis.Forms/FormioSchema.cs). */
export function formFields(components: unknown[] | undefined): FormFieldInfo[] {
  const fields: FormFieldInfo[] = []
  const walk = (node: unknown) => {
    if (Array.isArray(node)) {
      node.forEach(walk)
      return
    }
    const component = asNode(node)
    if (!component || typeof component.type !== 'string') return
    const type = component.type
    if (LAYOUT_TYPES[type]) {
      if (type === 'columns' && Array.isArray(component.columns)) {
        for (const column of component.columns) {
          const columnObject = asNode(column)
          if (columnObject) walk(columnObject.components)
        }
      }
      walk(component.components)
      return
    }
    if (typeof component.key !== 'string' || component.key.trim().length === 0) return
    const key = component.key
    fields.push(fieldInfo(component, key, type))
    if (type !== 'datagrid' || !Array.isArray(component.components)) return
    for (const child of component.components) {
      const childObject = asNode(child)
      if (!childObject || typeof childObject.type !== 'string' || LAYOUT_TYPES[childObject.type]) continue
      if (typeof childObject.key !== 'string' || childObject.key.trim().length === 0) continue
      fields.push(fieldInfo(childObject, `${key}.${childObject.key}`, childObject.type, key, childObject.key))
    }
  }
  walk(components)
  return fields
}

/** The top-level component keys that carry data, for the Renderer's submission filter.
 * A Detail List's cells travel inside their grid's rows, so only `lines` is a top-level key. */
export function inputKeys(components: unknown[] | undefined): Set<string> {
  return new Set(formFields(components).filter((field) => field.parent === undefined).map((field) => field.key))
}

/** The Form without its own buttons, for a screen that submits with its own (#542). A Form.io
 * Submit button saves the record by itself, so beside a Start button it would skip the Workflow. */
export function withoutButtons(schema: FormSchema): FormSchema {
  return mapButtons(schema, () => [])
}

/** #530: Form.io's Submit turns itself off while the Form is invalid and says nothing. Here it
 * stays on: pressing it shows every error, also in cells nobody has touched. */
export function withWorkingSubmit(schema: FormSchema): FormSchema {
  return mapButtons(schema, (button) => [{ ...button, disableOnInvalid: false }])
}

function mapButtons(schema: FormSchema, map: (button: Record<string, unknown>) => unknown[]): FormSchema {
  const walk = (nodes: unknown[]): unknown[] => nodes.flatMap((node) => {
    const component = asNode(node)
    if (!component) return [node]
    if (component.type === 'button') return map(component)
    return [{
      ...component,
      ...(Array.isArray(component.components) ? { components: walk(component.components) } : {}),
      ...(Array.isArray(component.columns) ? { columns: walk(component.columns) } : {}),
    }]
  })
  return { ...schema, components: walk(schema.components ?? []) }
}
