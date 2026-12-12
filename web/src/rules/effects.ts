import { canonicalRuleValue, type RuleDefinition } from './definition'
import type { RuleErrorCode } from './errorCodes'
import { evaluateRule } from './evaluator'
import { tagFormData, type RuleField } from './formData'
import type { JsonObject, TaggedValue } from './rule-format'

export interface RuleEffectError {
  rule: string
  /** Stable Rule error code; the shared effects corpus compares this, never the message. */
  code: RuleErrorCode
  message: string
}

/** What the Rules decide for one data snapshot. The Form.io adapter applies this; the
 * server computes the same result to filter a submission (ADR-0007). */
export interface RuleEffects {
  hidden: Set<string>
  required: Set<string>
  calculated: Map<string, TaggedValue>
  errors: RuleEffectError[]
}

const nullValue: TaggedValue = { t: 'null' }

/** Applies visibility, conditional-required and calculation Rules to Form data. Hidden
 * fields are evaluated as null, so a child of a hidden parent does not see stale data
 * (#159). Visibility and calculations iterate to a stable result; a Rule set that never
 * settles is an error and the server rejects the submission. */
export function computeRuleEffects(
  rules: readonly RuleDefinition[],
  fields: readonly RuleField[],
  submitted: JsonObject,
): RuleEffects {
  const effects: RuleEffects = { hidden: new Set(), required: new Set(), calculated: new Map(), errors: [] }
  if (rules.length === 0) return effects

  const tagged = tagFormData(fields, submitted)
  if (tagged.errors.length > 0) {
    effects.errors.push(...tagged.errors.map((error): RuleEffectError => ({ rule: error.field, code: 'invalid_definition', message: error.message })))
    return effects
  }

  const visibility = rules.filter((rule) => rule.kind === 'visibility')
  const required = rules.filter((rule) => rule.kind === 'required')
  const calculations = rules.filter((rule) => rule.kind === 'calculation')
  const maxIterations = Math.max(2, rules.length + 1)

  let hidden = new Set<string>()
  let working: Record<string, TaggedValue> = {}
  let settled = false
  for (let iteration = 0; iteration < maxIterations && !settled; iteration++) {
    working = { ...tagged.data }
    for (const key of hidden) working[key] = nullValue

    if (!applyCalculations(calculations, working, hidden, effects)) return effects

    const nextHidden = new Set<string>()
    for (const rule of visibility) {
      const result = evaluateRule(rule.expression, working)
      if (!result.ok) {
        effects.errors.push({ rule: rule.key, code: result.code, message: result.message })
        return effects
      }
      if (result.value.t !== 'bool') {
        effects.errors.push({ rule: rule.key, code: 'type', message: 'visibility condition must produce a boolean' })
        return effects
      }
      if (!result.value.v) nextHidden.add(rule.target)
    }

    settled = sameKeys(nextHidden, hidden)
    hidden = nextHidden
  }
  if (!settled) {
    effects.errors.push({ rule: '$', code: 'invalid_definition', message: 'visibility and calculations do not settle' })
    return effects
  }

  effects.hidden = hidden
  for (const key of hidden) working[key] = nullValue

  // Calculations are read back from the settled snapshot, never re-evaluated here.
  for (const rule of calculations) {
    if (hidden.has(rule.target)) continue
    const value = working[rule.target]
    if (value !== undefined) effects.calculated.set(rule.target, value)
  }

  for (const rule of required) {
    if (hidden.has(rule.target)) continue
    const result = evaluateRule(rule.expression, working)
    if (!result.ok) {
      effects.errors.push({ rule: rule.key, code: result.code, message: result.message })
      return effects
    }
    if (result.value.t !== 'bool') {
      effects.errors.push({ rule: rule.key, code: 'type', message: 'required condition must produce a boolean' })
      return effects
    }
    if (result.value.v) effects.required.add(rule.target)
  }

  return effects
}

function applyCalculations(
  rules: readonly RuleDefinition[],
  working: Record<string, TaggedValue>,
  hidden: ReadonlySet<string>,
  effects: RuleEffects,
): boolean {
  for (const rule of rules) {
    if (hidden.has(rule.target)) {
      working[rule.target] = nullValue
      continue
    }
    const result = evaluateRule(rule.expression, working)
    if (!result.ok) {
      effects.errors.push({ rule: rule.key, code: result.code, message: result.message })
      return false
    }
    // Null is a guarded "cannot compute yet" (an empty or hidden input): the field stays empty.
    if (result.value.t !== 'decimal' && result.value.t !== 'null') {
      effects.errors.push({ rule: rule.key, code: 'type', message: 'calculation must produce a decimal or null' })
      return false
    }
    working[rule.target] = canonicalRuleValue(result.value)
  }
  return true
}

/** Required-ish emptiness, matching the server: null, blank text, an empty list or an
 * unchecked checkbox has no value. */
export function isMissingTagged(value: TaggedValue | undefined, componentType: string): boolean {
  if (value === undefined || value.t === 'null') return true
  if (value.t === 'string') {
    if (componentType === 'day' && value.v === '00/00/0000') return true
    return value.v.trim().length === 0
  }
  if (value.t === 'list') return value.v.length === 0
  if (value.t === 'bool') return componentType === 'checkbox' && !value.v
  return false
}

function sameKeys(left: ReadonlySet<string>, right: ReadonlySet<string>): boolean {
  if (left.size !== right.size) return false
  for (const key of left) if (!right.has(key)) return false
  return true
}
