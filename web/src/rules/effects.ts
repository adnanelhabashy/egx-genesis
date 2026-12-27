import { canonicalRuleValue, type RuleDefinition } from './definition'
import type { RuleErrorCode } from './errorCodes'
import { evaluateRule } from './evaluator'
import { gridChildren, gridKeys, tagFormData, type RuleField, type RuleGridChild } from './formData'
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
const ROW_PATH = /^(.+)\[(\d+)\]\.(.+)$/

interface GridInfo {
  key: string
  children: RuleGridChild[]
}

interface GridTarget {
  gridKey: string
  childKey: string
  children: RuleGridChild[]
}

function gridInfos(fields: readonly RuleField[]): GridInfo[] {
  const keys = gridKeys(fields)
  return fields
    .filter((field) => field.type === 'datagrid')
    .map((field) => ({ key: field.key, children: gridChildren(field, fields, keys) }))
}

function gridTarget(target: string, grids: readonly GridInfo[]): GridTarget | null {
  for (const grid of grids) {
    if (!target.startsWith(`${grid.key}.`)) continue
    const childKey = target.slice(grid.key.length + 1)
    if (grid.children.some((child) => child.key === childKey))
      return { gridKey: grid.key, childKey, children: grid.children }
  }
  return null
}

function parseRowPath(path: string): { gridKey: string; index: number; childKey: string } | null {
  const match = ROW_PATH.exec(path)
  if (!match) return null
  return { gridKey: match[1], index: Number(match[2]), childKey: match[3] }
}

function rowPath(gridKey: string, index: number, childKey: string): string {
  return `${gridKey}[${index}].${childKey}`
}

function workingSnapshot(tagged: Record<string, TaggedValue>, hidden: ReadonlySet<string>,
  grids: readonly GridInfo[]): Record<string, TaggedValue> {
  const working: Record<string, TaggedValue> = { ...tagged }
  for (const key of hidden)
    if (parseRowPath(key) === null) working[key] = nullValue
  for (const grid of grids) {
    if (hidden.has(grid.key)) {
      working[grid.key] = nullValue
      continue
    }
    const value = working[grid.key]
    if (value?.t !== 'list') continue
    const cellsByRow = new Map<number, string[]>()
    for (const key of hidden) {
      const parsed = parseRowPath(key)
      if (parsed?.gridKey === grid.key)
        cellsByRow.set(parsed.index, [...(cellsByRow.get(parsed.index) ?? []), parsed.childKey])
    }
    if (cellsByRow.size === 0) continue
    const rows = value.v.map((row, index) => {
      const hiddenCells = cellsByRow.get(index)
      if (!hiddenCells || row.t !== 'row') return row
      const cells: Record<string, TaggedValue> = { ...row.v }
      for (const childKey of hiddenCells) cells[childKey] = nullValue
      return { t: 'row' as const, v: cells }
    })
    working[grid.key] = { t: 'list', v: rows }
  }
  return working
}

function rowCount(working: Record<string, TaggedValue>, gridKey: string): number {
  const value = working[gridKey]
  return value?.t === 'list' ? value.v.length : 0
}

function withRowData(working: Record<string, TaggedValue>, gridKey: string, index: number,
  children: readonly RuleGridChild[]): Record<string, TaggedValue> {
  const data: Record<string, TaggedValue> = { ...working }
  const list = working[gridKey]
  const row = list?.t === 'list' ? list.v[index] : undefined
  for (const child of children) {
    const cell = row?.t === 'row' ? row.v[child.key] ?? nullValue : nullValue
    data[`${gridKey}.${child.key}`] = cell
    if (child.type === 'localisedText') {
      const pair = cell.t === 'row' ? cell.v : undefined
      data[`${gridKey}.${child.key}.ar`] = pair?.ar ?? nullValue
      data[`${gridKey}.${child.key}.en`] = pair?.en ?? nullValue
    }
  }
  return data
}

/** Applies visibility, conditional-required and calculation Rules to Form data. Hidden
 * fields are evaluated as null, so a child of a hidden parent does not see stale data
 * (#159). Visibility and calculations iterate to a stable result; a Rule set that never
 * settles is an error and the server rejects the submission.
 * A visibility/required Rule may target a Detail List child (`lines.amount`); it runs once
 * per row, with `lines.<x>` meaning that row's cell and a plain key the header (#378). */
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
  const grids = gridInfos(fields)

  const visibility = rules.filter((rule) => rule.kind === 'visibility')
  const required = rules.filter((rule) => rule.kind === 'required')
  const calculations = rules.filter((rule) => rule.kind === 'calculation')
  const maxIterations = Math.max(2, rules.length + 1)

  let hidden = new Set<string>()
  let working: Record<string, TaggedValue> = {}
  let settled = false
  for (let iteration = 0; iteration < maxIterations && !settled; iteration++) {
    working = workingSnapshot(tagged.data, hidden, grids)

    if (!applyCalculations(calculations, working, hidden, effects)) return effects

    const nextHidden = new Set<string>()
    for (const rule of visibility) {
      const target = gridTarget(rule.target, grids)
      if (!target) {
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
        continue
      }
      for (let index = 0; index < rowCount(working, target.gridKey); index++) {
        const result = evaluateRule(rule.expression,
          withRowData(working, target.gridKey, index, target.children))
        if (!result.ok) {
          effects.errors.push({ rule: rule.key, code: result.code, message: result.message })
          return effects
        }
        if (result.value.t !== 'bool') {
          effects.errors.push({ rule: rule.key, code: 'type', message: 'visibility condition must produce a boolean' })
          return effects
        }
        if (!result.value.v) nextHidden.add(rowPath(target.gridKey, index, target.childKey))
      }
    }

    settled = sameKeys(nextHidden, hidden)
    hidden = nextHidden
  }
  if (!settled) {
    effects.errors.push({ rule: '$', code: 'invalid_definition', message: 'visibility and calculations do not settle' })
    return effects
  }

  effects.hidden = hidden
  for (const key of hidden) if (parseRowPath(key) === null) working[key] = nullValue

  // Calculations are read back from the settled snapshot, never re-evaluated here.
  for (const rule of calculations) {
    if (hidden.has(rule.target)) continue
    const value = working[rule.target]
    if (value !== undefined) effects.calculated.set(rule.target, value)
  }

  for (const rule of required) {
    const target = gridTarget(rule.target, grids)
    if (target) {
      if (hidden.has(target.gridKey)) continue
      for (let index = 0; index < rowCount(working, target.gridKey); index++) {
        const cellPath = rowPath(target.gridKey, index, target.childKey)
        if (hidden.has(cellPath)) continue
        const result = evaluateRule(rule.expression,
          withRowData(working, target.gridKey, index, target.children))
        if (!result.ok) {
          effects.errors.push({ rule: rule.key, code: result.code, message: result.message })
          return effects
        }
        if (result.value.t !== 'bool') {
          effects.errors.push({ rule: rule.key, code: 'type', message: 'required condition must produce a boolean' })
          return effects
        }
        if (result.value.v) effects.required.add(cellPath)
      }
      continue
    }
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
  if (componentType === 'localisedText' && value.t === 'row')
    return Object.values(value.v).every((language) => isMissingTagged(language, 'textfield'))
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
