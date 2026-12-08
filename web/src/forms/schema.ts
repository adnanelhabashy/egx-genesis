/** A Form Definition's schema, as Form.io stores it (ADR-0003): the root object plus its
 * component tree. */
export interface FormSchema {
  display?: string
  components?: unknown[]
  [key: string]: unknown
}

export function isFormSchema(value: unknown): value is FormSchema {
  return typeof value === 'object' && value !== null && 'components' in value && Array.isArray(value.components)
}
