// #184: a Form.io `day` submits MM/DD/YYYY (DD/MM/YYYY with `dayFirst`) and a `datetime`
// submits ISO-8601 with an offset. The server validates those Form.io formats and Records
// canonicalises a day to a calendar date and a datetime to UTC, so the Runtime sends every
// non-empty value unchanged and only removes Form.io's empty placeholders.
import { formFields, type FormSchema } from './schema'

const EMPTY_PART = /^0+$/

/** What a cleared date field means: `omit` for a create (no field write is attempted and a
 * required field fails Required), `null` for an update (clears an optional field and a
 * required one fails Required). */
export type EmptyValue = 'omit' | 'null'

/** Form.io data as the server receives it. An empty or partial day/datetime value is not
 * sent as Form.io's 00/00/0000, 00/14/2026 or empty string; every other value is unchanged. */
export function submissionValues(schema: FormSchema, data: Record<string, unknown>,
  empty: EmptyValue = 'omit'): Record<string, unknown> {
  const values = { ...data }
  for (const field of formFields(schema.components)) {
    if (!(field.key in values)) continue
    if (field.type !== 'day' && field.type !== 'datetime') continue
    if (!isEmptyValue(field.type, values[field.key])) continue
    if (empty === 'omit') delete values[field.key]
    else values[field.key] = null
  }
  return values
}

function isEmptyValue(type: 'day' | 'datetime', value: unknown): boolean {
  if (value === null || value === undefined || value === '') return true
  if (type !== 'day' || typeof value !== 'string') return false
  // Form.io zero-fills an empty day part: 00/00/0000, or a partial 00/14/2026.
  const parts = value.split('/')
  return parts.length === 3 && parts.some((part) => part === '' || EMPTY_PART.test(part))
}

const ISO_DATE = /^(\d{4})-(\d{2})-(\d{2})(?:$|T)/

/** Records returns a day as an ISO date; a Form.io `day` shows only MM/DD/YYYY (DD/MM/YYYY
 * with `dayFirst`), so a stored date reads as empty without this. */
export function displayValues(schema: FormSchema, data: Record<string, unknown>): Record<string, unknown> {
  const values = { ...data }
  for (const field of formFields(schema.components)) {
    if (field.type !== 'day') continue
    const value = values[field.key]
    const match = typeof value === 'string' ? ISO_DATE.exec(value) : null
    if (!match) continue
    const [, year, month, day] = match
    values[field.key] = field.dayFirst ? `${day}/${month}/${year}` : `${month}/${day}/${year}`
  }
  return values
}
