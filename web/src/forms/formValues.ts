// #184: a Form.io `day` submits MM/DD/YYYY (DD/MM/YYYY with `dayFirst`) and a `datetime`
// submits ISO-8601 with an offset. The Data Model's `date` takes YYYY-MM-DD and its
// `datetime` is UTC. Records canonicalises too when it has the Form, but the Start and
// Task endpoints and every Runtime Form submit must send Data Model values: the server
// stays strict and never guesses a field order.
import { formFields, type FormSchema } from './schema'

const ISO_DATE = /^\d{4}-\d{2}-\d{2}$/
const ISO_OFFSET = /(Z|[+-]\d{2}:\d{2})$/
const EMPTY_PART = /^0+$/
const DIGITS = /^\d+$/

/** Form.io data as the Data Model's wire values. An empty or partial day/datetime value
 * becomes null, which the server treats as absent (and a required field then fails Required). */
export function dataModelValues(schema: FormSchema,
  data: Record<string, unknown>): Record<string, unknown> {
  const values = { ...data }
  for (const field of formFields(schema.components)) {
    if (!(field.key in values)) continue
    if (field.type === 'day') values[field.key] = dayValue(values[field.key], field.dayFirst === true)
    else if (field.type === 'datetime') values[field.key] = dateTimeValue(values[field.key])
  }
  return values
}

function dayValue(value: unknown, dayFirst: boolean): unknown {
  if (value === null || value === undefined || value === '') return null
  if (typeof value !== 'string') return value
  // Already a wire value, or a datetime; both go to the server for the calendar check.
  if (ISO_DATE.test(value)) return value
  const parts = value.split('/')
  if (parts.length !== 3) return value
  // Form.io zero-fills an empty day part: 00/00/0000, or a partial 00/14/2026.
  if (parts.some((part) => part === '' || EMPTY_PART.test(part))) return null
  if (parts.some((part) => !DIGITS.test(part))) return value
  const day = parts[dayFirst ? 0 : 1]
  const month = parts[dayFirst ? 1 : 0]
  const year = parts[2]
  return `${year.padStart(4, '0')}-${month.padStart(2, '0')}-${day.padStart(2, '0')}`
}

function dateTimeValue(value: unknown): unknown {
  if (value === null || value === undefined || value === '') return null
  // No offset: leave it for the server to refuse rather than guess the browser's zone.
  if (typeof value !== 'string' || !ISO_OFFSET.test(value)) return value
  const parsed = new Date(value)
  if (Number.isNaN(parsed.getTime())) return value
  return parsed.toISOString().replace(/\.000Z$/, 'Z')
}
