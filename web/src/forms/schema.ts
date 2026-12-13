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
  key: string
  label: string
  type: string
  dayFirst?: boolean
}

export function isFormSchema(value: unknown): value is FormSchema {
  return typeof value === 'object' && value !== null && 'components' in value && Array.isArray(value.components)
}

const LAYOUT_TYPES: Record<string, true> = { columns: true, panel: true, fieldset: true, button: true }

/** The data components in document order: what the Rule editor may target and the
 * renderer may submit. Layout containers and buttons have no Data Model field; mirror the
 * Publish allowlist (EgxGenesis.Forms/FormioSchema.cs). */
export function formFields(components: unknown[] | undefined): FormFieldInfo[] {
  const fields: FormFieldInfo[] = []
  const walk = (node: unknown) => {
    if (Array.isArray(node)) {
      node.forEach(walk)
      return
    }
    if (typeof node !== 'object' || node === null) return
    if ('type' in node && typeof node.type === 'string' && !LAYOUT_TYPES[node.type]
      && 'key' in node && typeof node.key === 'string' && node.key.trim().length > 0) {
      fields.push({
        key: node.key,
        type: node.type,
        dayFirst: node.type === 'day' ? 'dayFirst' in node && node.dayFirst === true : undefined,
        label: 'label' in node && typeof node.label === 'string' && node.label.trim().length > 0
          ? node.label
          : node.key,
      })
    }
    for (const value of Object.values(node)) walk(value)
  }
  walk(components)
  return fields
}

/** The component keys that carry data, for the Renderer's submission filter. */
export function inputKeys(components: unknown[] | undefined): Set<string> {
  return new Set(formFields(components).map((field) => field.key))
}
