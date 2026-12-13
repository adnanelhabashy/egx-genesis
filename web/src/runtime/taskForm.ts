// #177: a Human Task step renders the Form Version pinned by its Release (#176). A field
// outside the caller's `writableFields` stays visible (an approver reads the amount) but is
// disabled in the renderer and never leaves the browser in a save or completion body.
import type { FormSchema } from '../forms/schema'

const BUTTON = 'button'

function walk(node: unknown, writable: Set<string>): unknown {
  if (Array.isArray(node)) return node.map((child) => walk(child, writable)).filter((child) => child !== undefined)
  if (typeof node !== 'object' || node === null) return node
  const copy: Record<string, unknown> = {}
  for (const [key, value] of Object.entries(node)) copy[key] = walk(value, writable)
  // The step's outcomes come from the task, not from buttons baked into the Form.
  if (copy.type === BUTTON) return undefined
  if (typeof copy.type === 'string' && typeof copy.key === 'string' && !writable.has(copy.key))
    copy.disabled = true
  return copy
}

export function taskFormSchema(schema: FormSchema, writableFields: readonly string[]): FormSchema {
  const writable = new Set(writableFields)
  const components = Array.isArray(schema.components) ? walk(schema.components, writable) : []
  return { ...schema, components: Array.isArray(components) ? components : [] }
}

export function taskSubmission(data: Record<string, unknown>,
  writableFields: readonly string[]): Record<string, unknown> {
  const writable = new Set(writableFields)
  return Object.fromEntries(Object.entries(data).filter(([key]) => writable.has(key)))
}
