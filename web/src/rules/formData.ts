import Decimal from 'decimal.js'
import type { JsonObject, TaggedValue } from './rule-format'

/** A Form field a Rule can read: the Form.io component key and type. Layout containers
 * and buttons are not fields. Mirrors EgxGenesis.Forms.FormioSchema. */
export interface RuleField {
  key: string
  type: string
}

export interface TaggedFormData {
  data: Record<string, TaggedValue>
  errors: { field: string; message: string }[]
}

export const NUMERIC_COMPONENT_TYPES: Record<string, true> = { number: true, integer: true }

const PLAIN_DECIMAL = /^-?\d+(\.\d+)?$/
// The .NET evaluator parses into System.Decimal (max 7.9e28, min positive 1e-28).
// The evaluator bounds every arithmetic result by these too, so the browser never
// shows a number the server rejects.
export const DECIMAL_MAX = new Decimal('79228162514264337593543950335')
export const DECIMAL_MIN = new Decimal('0.0000000000000000000000000001')

/**
 * Converts Form.io data to the typed Rule format, using the Form component types. The
 * .NET side does exactly the same (EgxGenesis.Forms/FormRules.cs), so a visibility result
 * in the browser and on the server is computed over the same tagged document.
 * Numbers use decimal strings, never JavaScript floating point.
 */
export function tagFormData(fields: readonly RuleField[], data: JsonObject): TaggedFormData {
  const tagged: Record<string, TaggedValue> = {}
  const errors: { field: string; message: string }[] = []
  for (const field of fields) {
    try {
      tagged[field.key] = tagFieldValue(field, data[field.key])
    } catch (error) {
      errors.push({ field: field.key, message: error instanceof Error ? error.message : String(error) })
    }
  }
  return { data: tagged, errors }
}

/** Tags one field value; missing and null are the same tagged null. */
export function tagFieldValue(field: RuleField, value: unknown): TaggedValue {
  if (value === undefined || value === null || value === '') {
    if (value === '' && field.type !== 'number' && field.type !== 'integer') {
      return { t: 'string', v: '' }
    }
    return { t: 'null' }
  }

  if (NUMERIC_COMPONENT_TYPES[field.type]) {
    if (typeof value !== 'number' && typeof value !== 'string') {
      throw new Error('a number field must hold a number')
    }
    try {
      // A string exponent is not the typed format the server parses; reject it rather
      // than silently normalising to a plain decimal the server never saw.
      if (typeof value === 'string' && !PLAIN_DECIMAL.test(value)) throw new Error('exponent')
      const parsed = new Decimal(value)
      const canonical = parsed.toFixed()
      if (!PLAIN_DECIMAL.test(canonical) || parsed.abs().gt(DECIMAL_MAX)
        || (!parsed.isZero() && parsed.abs().lt(DECIMAL_MIN))) {
        throw new Error('out of range')
      }
      return { t: 'decimal', v: canonical }
    } catch {
      throw new Error('a number field must hold a number')
    }
  }

  if (field.type === 'checkbox') {
    if (typeof value !== 'boolean') throw new Error('a checkbox field must hold a boolean')
    return { t: 'bool', v: value }
  }

  if (field.type === 'selectboxes') {
    const selected: string[] = []
    if (Array.isArray(value)) {
      for (const item of value) if (typeof item === 'string') selected.push(item)
    } else if (typeof value === 'object') {
      for (const [key, checked] of Object.entries(value)) if (checked === true) selected.push(key)
    } else {
      throw new Error('a selectboxes field must hold its selected options')
    }
    return { t: 'list', v: selected.map((item) => ({ t: 'string', v: item })) }
  }

  if (typeof value === 'string') return { t: 'string', v: value }
  if (typeof value === 'number') return { t: 'string', v: new Decimal(value).toFixed() }
  if (typeof value === 'boolean') return { t: 'bool', v: value }
  throw new Error(`cannot tag a ${field.type} field`)
}

/** The field keys referenced anywhere in a Rule expression. */
export function expressionFieldKeys(expression: unknown): string[] {
  const keys = new Set<string>()
  const walk = (node: unknown) => {
    if (Array.isArray(node)) {
      node.forEach(walk)
      return
    }
    if (typeof node !== 'object' || node === null) return
    const object = node as JsonObject
    if (typeof object.field === 'string') keys.add(object.field.split('.')[0])
    for (const value of Object.values(object)) walk(value)
  }
  walk(expression)
  return [...keys]
}
