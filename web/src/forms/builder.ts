// Form.io builder lockdown (ADR-0017), the browser layer that sits under the Publish
// allowlist (EgxGenesis.Forms/FormioSchema.cs). No custom JavaScript, calculated values,
// Form.io logic, templates, widgets or external data sources are offered by the builder.
//
// Phase 0 findings (@formio/js 5.7.3):
// - The per-form `options.noeval` does NOT reach Evaluator.evaluate on the direct-import
//   path (Component.evaluate in @formio/core passes no options through), so the global
//   singleton flag is the only reliable kill switch; `enableNoEval` sets it.
// - Monkey-patching `editForm` statics does NOT survive: `Formio.use` re-registers
//   component classes and wipes own properties. The supported per-type `editForm`
//   overrides (merged via Components.EditFormUtils, entries with `ignore: true` dropped)
//   are the durable mechanism. Overrides add or remove properties, never replace them.
// - Hiding palette items needs `builder.<group>.components.<type> = false` (or
//   `builder.<group> = false`); a flat `builder.<type>: false` is silently ignored.
import { Components } from '@formio/js'
import type { FormioOptions } from './options'
import { paletteText, setPaletteLocale, type PaletteLocale } from './paletteLocale'
import { PLUGIN_COMPONENT_TYPES } from './pluginComponents'

/**
 * Edit-form entries removed from every component: Description/Tooltip and the input and
 * display masks are ACE editors that load from cdn.form.io (an offline breaker) and are
 * outside the ADR-0017 subset; Widget Settings, custom CSS, Logic and Conditional tabs and
 * every JavaScript/JSONLogic field go with them.
 */
function lockdownOverrides(extraDisplay: string[] = [], extraValidation: string[] = []): unknown[] {
  return [
    {
      key: 'display',
      components: [
        { key: 'description', ignore: true },
        { key: 'tooltip', ignore: true },
        { key: 'inputMask', ignore: true },
        { key: 'displayMask', ignore: true },
        { key: 'widget', ignore: true },
        { key: 'widget.type', ignore: true },
        { key: 'customClass', ignore: true },
        { key: 'conditionalAddButton', ignore: true },
        { key: 'enableRowGroups', ignore: true },
        { key: 'rowGroups', ignore: true },
        { key: 'groupToggle', ignore: true },
        // The renderer keeps Submit on, so this switch would do nothing (#530).
        { key: 'disableOnInvalid', ignore: true },
        ...ignore(...extraDisplay),
      ],
    },
    { key: 'logic', ignore: true },
    {
      key: 'data',
      components: [
        { key: 'customDefaultValuePanel', ignore: true },
        { key: 'customDefaultValue', ignore: true },
        { key: 'customDefaultValue-js', ignore: true },
        { key: 'customDefaultValue-json', ignore: true },
        { key: 'calculateValuePanel', ignore: true },
        { key: 'calculateValue', ignore: true },
        { key: 'calculateValue-js', ignore: true },
        { key: 'calculateValue-json', ignore: true },
        { key: 'calculateServer', ignore: true },
        { key: 'allowCalculateOverride', ignore: true },
        { key: 'serverOverride', ignore: true },
        ...ignore('dataSrc', 'data.custom', 'data.json', 'data.url', 'data.resource', 'template', 'multiple'),
      ],
    },
    {
      key: 'validation',
      components: [
        { key: 'custom-validation-js', ignore: true },
        { key: 'json-validation-json', ignore: true },
        { key: 'validate.custom', ignore: true },
        { key: 'validate.json', ignore: true },
        ...ignore('unique', 'validate.unique', 'validateWhenHidden', 'validateOn',
          'fields.day.required', 'fields.month.required', 'fields.year.required', 'minDate', 'maxDate'),
        ...ignore(...extraValidation),
      ],
    },
    { key: 'conditional', ignore: true },
  ]
}

const LOCKDOWN_OVERRIDES = lockdownOverrides()
const STARS_OVERRIDES = lockdownOverrides(
  ['prefix', 'suffix', 'placeholder'],
  ['validate.minLength', 'validate.maxLength', 'validate.pattern', 'validate.minWords', 'validate.maxWords'],
)

const DAY_OVERRIDES = [
  { key: 'day', components: ignore('fields.day.hide') },
  { key: 'month', components: ignore('fields.month.hide') },
  { key: 'year', components: ignore('fields.year.hide', 'fields.year.minYear', 'fields.year.maxYear') },
]

function isIgnored(node: unknown): boolean {
  return typeof node === 'object' && node !== null && 'ignore' in node && node.ignore === true
}

function ignore(...keys: string[]) {
  return keys.map((key) => ({ key, ignore: true }))
}

/** Component types Creators may place on Forms. Keep in step with the Publish allowlist in
 * EgxGenesis.Forms/FormioSchema.cs. */
export const SUPPORTED_TYPES = [
  'textfield', 'textarea', 'number', 'checkbox', 'select', 'selectboxes', 'radio',
  'email', 'day', 'datetime', 'button', 'attachment', 'localisedText', 'datagrid',
  'columns', 'fieldset', 'panel',
]

/** `editForm` option: the same lockdown for every supported and plugin component type. */
export const builderEditFormLockdown: Record<string, unknown> = Object.fromEntries(
  [...SUPPORTED_TYPES, ...PLUGIN_COMPONENT_TYPES].map((type) => [
    type,
    type === 'day' ? [...LOCKDOWN_OVERRIDES, ...DAY_OVERRIDES]
      : type === 'stars' ? STARS_OVERRIDES
        : LOCKDOWN_OVERRIDES,
  ]),
)

/** Only the explicit palette is registered in the builder sidebar (premium File excluded,
 * ADR-0050; layout containers for the supported subset included). The enabled plugin types
 * are added only for an Application where the server says they are enabled. */
export function builderPaletteFor(locale: PaletteLocale,
  enabledComponents: readonly string[] = []): FormioOptions {
  setPaletteLocale(locale)
  const plugins = enabledComponents.filter((type) => PLUGIN_COMPONENT_TYPES.includes(type))
  return {
    basic: false,
    advanced: false,
    layout: false,
    data: false,
    premium: false,
    resource: false,
    supported: {
      title: paletteText({ ar: 'مكوّنات النموذج', en: 'Form components' }),
      weight: 0,
      default: true,
      components: Object.fromEntries([...SUPPORTED_TYPES, ...plugins].map((type) => [type, true])),
    },
  }
}

/** Every setting key the locked-down edit modal offers for a component type. */
export function editFormSettingKeys(type: string): string[] {
  const registered = Components.components as Record<
    string,
    { editForm?: (...args: unknown[]) => { components?: unknown[] } }
  >
  const keys: string[] = []
  const walk = (nodes: unknown[]) => {
    for (const node of nodes) {
      if (typeof node !== 'object' || node === null) continue
      const candidate = node as { key?: unknown; components?: unknown; ignore?: unknown }
      if (typeof candidate.key === 'string') keys.push(candidate.key)
      if (Array.isArray(candidate.components) && candidate.ignore !== true) {
        walk(candidate.components.filter((child) => !isIgnored(child)))
      }
    }
  }
  const overrides = builderEditFormLockdown[type] as unknown[]
  const edit = registered[type]?.editForm?.(structuredClone(overrides))
  if (!edit?.components) throw new Error(`No edit form for ${type}`)
  walk(edit.components)
  return keys
}
