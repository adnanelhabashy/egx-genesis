import Decimal from 'decimal.js'
import type { JsonObject, TaggedValue } from './rule-format'

/** A Form field a Rule can read: the Form.io component key and type. Layout containers
 * and buttons are not fields. Mirrors EgxGenesis.Forms.FormioSchema. */
export interface RuleField {
  key: string
  type: string
  /** A day component's day-first order; Form.io's default is month-first. */
  dayFirst?: boolean
  /** Form.io component children for a datagrid (the shared effects corpus's shape). */
  components?: readonly RuleField[]
  /** A Detail List child's parent grid key (schema.ts's flat formFields shape). */
  parent?: string
  /** A Detail List child's local key inside a row. */
  localKey?: string
}

export interface RuleGridChild {
  key: string
  type: string
  dayFirst?: boolean
}

export interface TaggedFormData {
  data: Record<string, TaggedValue>
  errors: { field: string; message: string }[]
}

export const NUMERIC_COMPONENT_TYPES: Record<string, true> = { number: true, integer: true, stars: true }

const PLAIN_DECIMAL = /^-?\d+(\.\d+)?$/
const DATE = /^(\d{4})-(\d{2})-(\d{2})$/
const DATETIME_OFFSET = /(Z|[+-]\d{2}:\d{2})$/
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
export function gridKeys(fields: readonly RuleField[]): Set<string> {
  return new Set(fields.filter((field) => field.type === 'datagrid').map((field) => field.key))
}

function isFlatChild(field: RuleField, gridKeysSet: ReadonlySet<string>): boolean {
  if (field.parent !== undefined) return true
  for (const key of gridKeysSet)
    if (key !== field.key && field.key.startsWith(`${key}.`)) return true
  return false
}

/** The child columns of one datagrid field, from either Form.io's nested components or
 * schema.ts's flat `lines.amount` entries. */
export function gridChildren(field: RuleField, fields: readonly RuleField[],
  gridKeysSet: ReadonlySet<string> = gridKeys(fields)): RuleGridChild[] {
  if (Array.isArray(field.components)) {
    return field.components
      .filter((child) => child.type !== 'columns' && child.type !== 'panel' && child.type !== 'fieldset'
        && child.type !== 'button')
      .map((child) => ({ key: child.key, type: child.type, dayFirst: child.dayFirst }))
  }
  const prefix = `${field.key}.`
  return fields
    .filter((child) => (child.parent === field.key || (child.key.startsWith(prefix) && !gridKeysSet.has(child.key)))
      && child.key !== field.key)
    .map((child) => ({
      key: child.localKey ?? child.key.slice(prefix.length),
      type: child.type,
      dayFirst: child.dayFirst,
    }))
}

export function tagFormData(fields: readonly RuleField[], data: JsonObject): TaggedFormData {
  const tagged: Record<string, TaggedValue> = {}
  const errors: { field: string; message: string }[] = []
  const grids = gridKeys(fields)
  for (const field of fields) {
    if (isFlatChild(field, grids)) continue
    try {
      // A Localised Text field is one record value but two tagged strings for Rules
      // (ADR-0038): key.ar and key.en. FormRules.TagData makes the same pair.
      if (field.type === 'localisedText') {
        const pair = (data[field.key] ?? {}) as { ar?: unknown; en?: unknown }
        tagged[`${field.key}.ar`] = tagFieldValue({ key: `${field.key}.ar`, type: 'textfield' }, pair.ar)
        tagged[`${field.key}.en`] = tagFieldValue({ key: `${field.key}.en`, type: 'textfield' }, pair.en)
        continue
      }
      if (field.type === 'datagrid') {
        tagged[field.key] = tagRows(data[field.key], gridChildren(field, fields, grids))
        continue
      }
      tagged[field.key] = tagFieldValue(field, data[field.key])
    } catch (error) {
      errors.push({ field: field.key, message: error instanceof Error ? error.message : String(error) })
    }
  }
  return { data: tagged, errors }
}

function tagRows(value: unknown, children: readonly RuleGridChild[]): TaggedValue {
  if (value === undefined || value === null) return { t: 'null' }
  if (!Array.isArray(value)) throw new Error('a datagrid field must hold an array of rows')
  return {
    t: 'list',
    v: value.map((row) => {
      if (typeof row !== 'object' || row === null || Array.isArray(row))
        throw new Error('a datagrid row must be an object')
      const cells: Record<string, TaggedValue> = {}
      for (const child of children) {
        const cell = (row as Record<string, unknown>)[child.key]
        if (child.type === 'localisedText') {
          const pair = typeof cell === 'object' && cell !== null ? cell as { ar?: unknown; en?: unknown } : {}
          cells[child.key] = {
            t: 'row',
            v: {
              ar: tagFieldValue({ key: `${child.key}.ar`, type: 'textfield' }, pair.ar),
              en: tagFieldValue({ key: `${child.key}.en`, type: 'textfield' }, pair.en),
            },
          }
        } else {
          cells[child.key] = tagFieldValue(child, cell)
        }
      }
      return { t: 'row', v: cells }
    }),
  }
}

/** Tags one field value; missing and null are the same tagged null. */
export function tagFieldValue(field: RuleField, value: unknown): TaggedValue {
  if (value === undefined || value === null || value === '') {
    if (value === '' && !NUMERIC_COMPONENT_TYPES[field.type]
      && field.type !== 'day' && field.type !== 'datetime') {
      return { t: 'string', v: '' }
    }
    return { t: 'null' }
  }

  if (field.type === 'day') {
    if (value === '00/00/0000') return { t: 'null' }
    const date = typeof value === 'string' ? dayToIso(value, field.dayFirst === true) : null
    if (date === null) throw new Error('a day field must hold a calendar date')
    return { t: 'date', v: date }
  }

  if (field.type === 'datetime') {
    const timestamp = typeof value === 'string' ? toUtcDateTime(value) : null
    if (timestamp === null) throw new Error('a datetime field must hold a date-time with a UTC offset')
    return { t: 'datetime', v: timestamp }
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

function isValidDate(value: string): boolean {
  const m = DATE.exec(value)
  if (!m) return false
  const year = Number(m[1])
  const month = Number(m[2])
  const day = Number(m[3])
  if (year < 1 || month < 1 || month > 12) return false
  const leap = (year % 4 === 0 && year % 100 !== 0) || year % 400 === 0
  const daysInMonth = [31, leap ? 29 : 28, 31, 30, 31, 30, 31, 31, 30, 31, 30, 31]
  return day >= 1 && day <= daysInMonth[month - 1]
}

/** dd/MM/yyyy (or MM/dd/yyyy when not day-first), or an already ISO calendar date. */
function dayToIso(value: string, dayFirst: boolean): string | null {
  if (isValidDate(value)) return value
  const parts = value.split('/')
  if (parts.length !== 3 || parts.some((part) => !/^\d+$/.test(part))) return null
  const day = Number(parts[dayFirst ? 0 : 1])
  const month = Number(parts[dayFirst ? 1 : 0])
  const year = Number(parts[2])
  const iso = `${String(year).padStart(4, '0')}-${String(month).padStart(2, '0')}-${String(day).padStart(2, '0')}`
  return isValidDate(iso) ? iso : null
}

/** An ISO-8601 text that names its offset, canonicalised to UTC. */
function toUtcDateTime(value: string): string | null {
  if (!DATETIME_OFFSET.test(value)) return null
  const date = value.slice(0, 10)
  if (!isValidDate(date)) return null
  const parsed = new Date(value)
  if (Number.isNaN(parsed.getTime())) return null
  const iso = parsed.toISOString()
  return iso.endsWith('.000Z') ? `${iso.slice(0, -5)}Z` : iso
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
