// Form.io Rule adapter (ADR-0007, issue #71). Form.io never evaluates our Rules itself:
// this adapter runs the TypeScript evaluator on the current data and applies visibility,
// conditional required and calculations to the components. The server runs the same
// Rules over the submission, so clearing a hidden value here is convenience, not trust.
import { computeRuleEffects } from '../rules/effects'
import type { RuleDefinition } from '../rules/definition'
import type { TaggedValue } from '../rules/rule-format'
import { formFields, type FormFieldInfo, type FormSchema } from './schema'

interface RuleComponentSchema {
  hidden?: boolean
  validate?: { required?: boolean }
}

export interface RuleComponent {
  component?: RuleComponentSchema
  visible?: boolean
  getValue?: () => unknown
  setValue?: (value: unknown, flags?: { modified?: boolean; resetValue?: boolean }) => void
  redraw?: () => void
  rows?: Array<Record<string, RuleComponent> | undefined>
}

export interface RuleFormInstance {
  data?: Record<string, unknown>
  on?: (event: string, callback: () => void) => void
  off?: (event: string, callback: () => void) => void
  getComponent?: (key: string) => RuleComponent | undefined
  setAlert?: (type: string, message: string) => void
}

/** Mounts the adapter once; returns a detach function for cleanup. */
export function attachRuleAdapter(form: RuleFormInstance, schema: FormSchema, rules: readonly RuleDefinition[]): () => void {
  if (rules.length === 0) return () => {}
  const fields = formFields(schema.components)
  const grids: FormFieldInfo[] = fields.filter((field) => field.type === 'datagrid' && field.parent === undefined)
  const childrenByGrid = new Map<string, FormFieldInfo[]>()
  for (const grid of grids)
    childrenByGrid.set(grid.key, fields.filter((field) => field.parent === grid.key))
  const components = new Map<string, { component: RuleComponent; required: boolean }>()
  for (const field of fields) {
    if (field.parent !== undefined) continue
    const component = form.getComponent?.(field.key)
    if (component) components.set(field.key, { component, required: component.component?.validate?.required === true })
  }
  const rowStates = new WeakMap<RuleComponent, { component: RuleComponent; required: boolean }>()

  let applying = false
  const apply = () => {
    if (applying) return
    applying = true
    try {
      const effects = computeRuleEffects(rules, fields, form.data ?? {})
      if (effects.errors.length > 0) {
        form.setAlert?.('danger', effects.errors.map((error) => `${error.rule}: ${error.message}`).join(' '))
        return
      }
      for (const field of fields) {
        if (field.parent !== undefined) continue
        const mounted = components.get(field.key)
        if (!mounted) continue
        applyVisibility(mounted, !effects.hidden.has(field.key))
        applyRequired(mounted, effects.required.has(field.key))
      }
      for (const grid of grids) {
        const mounted = components.get(grid.key)
        const rows = mounted?.component.rows
        if (!rows) continue
        const children = childrenByGrid.get(grid.key) ?? []
        rows.forEach((row, index) => {
          if (!row) return
          for (const child of children) {
            const localKey = child.localKey ?? child.key.slice(grid.key.length + 1)
            const component = row[localKey]
            if (!component) continue
            let state = rowStates.get(component)
            if (!state) {
              state = { component, required: component.component?.validate?.required === true }
              rowStates.set(component, state)
            }
            const path = `${grid.key}[${index}].${localKey}`
            applyVisibility(state, !effects.hidden.has(path))
            applyRequired(state, effects.required.has(path))
          }
        })
      }
      for (const [key, value] of effects.calculated) {
        const mounted = components.get(key)
        if (mounted) applyValue(mounted.component, value, fields.find((field) => field.key === key)?.type ?? 'textfield')
      }
    } finally {
      applying = false
    }
  }

  form.on?.('change', apply)
  apply()
  return () => form.off?.('change', apply)
}

function applyVisibility(mounted: { component: RuleComponent }, visible: boolean): void {
  const { component } = mounted
  if (component.component) component.component.hidden = !visible
  if (component.visible !== visible) component.visible = visible
  if (!visible && hasValue(component.getValue?.())) component.setValue?.(null, { resetValue: true, modified: true })
}

function applyRequired(mounted: { component: RuleComponent; required: boolean }, ruleRequired: boolean): void {
  const schema = mounted.component.component
  if (!schema) return
  const required = mounted.required || ruleRequired
  const validate = schema.validate ?? (schema.validate = {})
  if (validate.required === required) return
  validate.required = required
  mounted.component.redraw?.()
}

function applyValue(component: RuleComponent, value: TaggedValue, componentType: string): void {
  const desired = toFormioValue(value, componentType)
  if (sameValue(component.getValue?.(), desired)) return
  component.setValue?.(desired, { modified: true })
}

function toFormioValue(value: TaggedValue, componentType: string): unknown {
  switch (value.t) {
    case 'null':
      return null
    case 'bool':
      return value.v
    case 'decimal':
      // Form.io number components hold a JS double. This value is display only: the
      // server recomputes calculations from the typed decimal and stores that (#71).
      return componentType === 'number' || componentType === 'integer' ? Number(value.v) : value.v
    case 'string':
    case 'date':
    case 'datetime':
      return value.v
    case 'list':
      return value.v.map((item) => (item.t === 'string' ? item.v : null))
    case 'row':
      return value.v
  }
}

function sameValue(current: unknown, desired: unknown): boolean {
  if (current === desired) return true
  if (current === null || current === undefined) return desired === null || desired === undefined
  if (desired === null || desired === undefined) return false
  return String(current) === String(desired)
}

function hasValue(value: unknown): boolean {
  if (value === null || value === undefined) return false
  if (typeof value === 'string') return value.length > 0
  if (Array.isArray(value)) return value.length > 0
  if (typeof value === 'object') return Object.keys(value).length > 0
  return true
}

