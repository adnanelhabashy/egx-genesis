/** A Form Definition's schema, as Form.io stores it (ADR-0003): the root object plus its
 * component tree. `entity` binds every input key to an Entity's Data Model fields (#69). */
export interface FormSchema {
  display?: string
  entity?: string
  components?: unknown[]
  [key: string]: unknown
}

export function isFormSchema(value: unknown): value is FormSchema {
  return typeof value === 'object' && value !== null && 'components' in value && Array.isArray(value.components)
}

const LAYOUT_TYPES = new Set(['columns', 'panel', 'fieldset', 'button'])

/** The component keys that carry data. Layout containers and buttons have no Data Model
 * field; mirror the Publish allowlist (EgxGenesis.Forms/FormioSchema.cs). */
export function inputKeys(components: unknown[] | undefined): Set<string> {
  const keys = new Set<string>()
  const walk = (node: unknown) => {
    if (Array.isArray(node)) {
      node.forEach(walk)
      return
    }
    if (typeof node !== 'object' || node === null) return
    if ('type' in node && typeof node.type === 'string' && !LAYOUT_TYPES.has(node.type)
      && 'key' in node && typeof node.key === 'string' && node.key.trim().length > 0)
      keys.add(node.key)
    for (const value of Object.values(node)) walk(value)
  }
  walk(components)
  return keys
}
