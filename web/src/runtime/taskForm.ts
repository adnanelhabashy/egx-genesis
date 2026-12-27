// #177: a Human Task step renders the Form Version pinned by its Release (#176). A field
// outside the caller's `writableFields` stays visible (an approver reads the amount) but is
// disabled in the renderer and never leaves the browser in a save or completion body.
// #378: a Detail List child is named `lines.<child>` and is writable only when the list is.
import type { FormSchema } from '../forms/schema'

const BUTTON = 'button'
const LAYOUT_TYPES: Record<string, true> = { columns: true, panel: true, fieldset: true, button: true }

function walk(node: unknown, writable: Set<string>, gridKey: string | null): unknown {
  if (Array.isArray(node)) return node.map((child) => walk(child, writable, gridKey)).filter((child) => child !== undefined)
  if (typeof node !== 'object' || node === null) return node
  const source = node as Record<string, unknown>
  const copy: Record<string, unknown> = {}
  const isDatagrid = source.type === 'datagrid' && typeof source.key === 'string'
  for (const [key, value] of Object.entries(source)) {
    if (isDatagrid && key === 'components' && Array.isArray(value)) {
      copy[key] = value
        .map((child) => walk(child, writable, source.key as string))
        .filter((child) => child !== undefined)
      continue
    }
    copy[key] = walk(value, writable, gridKey)
  }
  // The step's outcomes come from the task, not from buttons baked into the Form.
  if (copy.type === BUTTON) return undefined
  if (isDatagrid) {
    if (!writable.has(source.key as string)) copy.disabled = true
    return copy
  }
  const type = typeof copy.type === 'string' ? copy.type : undefined
  const key = typeof copy.key === 'string' ? copy.key : undefined
  if (type !== undefined && key !== undefined && !LAYOUT_TYPES[type]) {
    const path = gridKey === null ? key : `${gridKey}.${key}`
    const allowed = gridKey === null
      ? writable.has(key)
      : writable.has(gridKey) && writable.has(path)
    if (!allowed) copy.disabled = true
  }
  return copy
}

export function taskFormSchema(schema: FormSchema, writableFields: readonly string[]): FormSchema {
  const writable = new Set(writableFields)
  const components = Array.isArray(schema.components) ? walk(schema.components, writable, null) : []
  return { ...schema, components: Array.isArray(components) ? components : [] }
}

export function taskSubmission(data: Record<string, unknown>,
  writableFields: readonly string[]): Record<string, unknown> {
  const writable = new Set(writableFields)
  const body: Record<string, unknown> = {}
  for (const [key, value] of Object.entries(data)) {
    if (!writable.has(key)) continue
    if (!Array.isArray(value) || !value.some((row) => typeof row === 'object' && row !== null && !Array.isArray(row))) {
      body[key] = value
      continue
    }
    const prefix = `${key}.`
    const children = new Set(writableFields.filter((field) => field.startsWith(prefix)).map((field) => field.slice(prefix.length)))
    body[key] = value.map((row) => {
      if (typeof row !== 'object' || row === null || Array.isArray(row)) return row
      const cells: Record<string, unknown> = {}
      for (const [cellKey, cellValue] of Object.entries(row))
        if (cellKey === '_rowId' || children.has(cellKey)) cells[cellKey] = cellValue
      return cells
    })
  }
  return body
}
