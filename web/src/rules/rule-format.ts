// JSON shapes shared by the Rule evaluator, the conformance corpus and the
// .NET evaluator (rules/conformance-cases.json).
export type JsonObject = { [key: string]: unknown }

/** A tagged value as it travels in Rule JSON and tagged Form data. Decimal values are
 * plain decimal strings (no exponent); the evaluator parses them exactly. */
export type TaggedValue =
  | { t: 'null' }
  | { t: 'bool'; v: boolean }
  | { t: 'decimal'; v: string }
  | { t: 'string'; v: string }
  | { t: 'date'; v: string }
  | { t: 'datetime'; v: string }
  | { t: 'list'; v: TaggedValue[] }
  | { t: 'row'; v: Record<string, TaggedValue> }

export function isJsonObject(value: unknown): value is JsonObject {
  return typeof value === 'object' && value !== null && !Array.isArray(value)
}

export function isTaggedValue(value: unknown): value is TaggedValue {
  if (!isJsonObject(value) || typeof value.t !== 'string') return false
  switch (value.t) {
    case 'null':
      return true
    case 'bool':
      return typeof value.v === 'boolean'
    case 'decimal':
      return typeof value.v === 'string' && /^-?\d+(\.\d+)?$/.test(value.v)
    case 'string':
    case 'date':
    case 'datetime':
      return typeof value.v === 'string'
    case 'list':
      return Array.isArray(value.v) && value.v.every(isTaggedValue)
    case 'row':
      return isJsonObject(value.v) && Object.values(value.v).every(isTaggedValue)
    default:
      return false
  }
}
