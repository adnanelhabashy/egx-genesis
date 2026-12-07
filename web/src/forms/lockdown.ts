// Lockdown of the Form.io builder to the supported validation subset
// (ADR-0017): no custom JavaScript, no calculated values, no Form.io logic.
// Three layers exist in the product; this module is the builder layer.
//   1. the global evaluator kill switch below — blocks dynamic JavaScript. Form.io has
//      separate declarative logic paths, so the builder and Publish must
//      restrict their schema keys as well;
//   2. builder edit-form overrides (below, Form.io's supported mechanism,
//      applied per component type through `options.editForm`) — the edit
//      forms offer no editor for `customConditional`, `calculateValue`,
//      `customDefaultValue`, `validate.custom`, `validate.json` or the
//      Logic tab;
//   3. Publish allowlist — server-side, out of scope for this spike.
//
// Phase 0 findings (@formio/js 5.7.3):
// - The per-form `options.noeval` does NOT reach Evaluator.evaluate on the
//   direct-import path (Component.evaluate in @formio/core passes no options
//   through), so the global singleton flag is the only reliable kill switch.
//   Both are set; the harness proves they hold.
// - Monkey-patching `editForm` statics does NOT survive: `Formio.use`
//   re-registers component classes and wipes own properties. The supported
//   per-type `editForm` overrides (merged via Components.EditFormUtils,
//   entries with `ignore: true` are dropped) are the durable mechanism.
// - Hiding palette items needs `builder.<group>.components.<type> = false`
//   (or `builder.<group> = false` for a whole group); a flat
//   `builder.<type>: false` is silently ignored.
import { Components, Utils } from '@formio/js'

/**
 * Edit-form entries removed from every component. Applied as builder
 * `editForm.<type>` overrides: entries merge by key with the built-in panels
 * and `ignore: true` drops them from the modal.
 */
const LOCKDOWN_OVERRIDES = [
  {
    key: 'display',
    components: [
      // Description/Tooltip ship as ACE HTML source editors and Input/Display
      // Mask as ACE JSON editors — CDN dependencies (offline breakers) and
      // markup/mask features outside the ADR-0017 subset. Edit-form overrides
      // can only add or ignore properties, so the fields are removed.
      { key: 'description', ignore: true },
      { key: 'tooltip', ignore: true },
      { key: 'inputMask', ignore: true },
      { key: 'displayMask', ignore: true },
      // Widget Settings is an ACE JSON editor (CDN) and widgets are outside
      // the subset; the Widget Type selector goes with it.
      { key: 'widget', ignore: true },
      { key: 'widget.type', ignore: true },
      { key: 'customClass', ignore: true },
    ],
  },
  // Logic tab in full: triggers with JS/JSONLogic actions.
  { key: 'logic', ignore: true },
  {
    key: 'data',
    components: [
      // Custom Default Value (JavaScript or JSONLogic) and its panel.
      { key: 'customDefaultValuePanel', ignore: true },
      { key: 'customDefaultValue', ignore: true },
      { key: 'customDefaultValue-js', ignore: true },
      { key: 'customDefaultValue-json', ignore: true },
      // Calculated Value (JavaScript or JSONLogic) and its panel.
      { key: 'calculateValuePanel', ignore: true },
      { key: 'calculateValue', ignore: true },
      { key: 'calculateValue-js', ignore: true },
      { key: 'calculateValue-json', ignore: true },
      { key: 'calculateServer', ignore: true },
      { key: 'allowCalculateOverride', ignore: true },
      // Form.io-server-side settings override JSON; we run no Form.io server.
      { key: 'serverOverride', ignore: true },
      // The spike supports locally defined choices and scalar input values.
      ...ignore('dataSrc', 'data.custom', 'data.json', 'data.url', 'data.resource', 'template', 'multiple'),
    ],
  },
  {
    key: 'validation',
    components: [
      // Custom Validation (JavaScript) and JSONLogic Validation.
      { key: 'custom-validation-js', ignore: true },
      { key: 'json-validation-json', ignore: true },
      { key: 'validate.custom', ignore: true },
      { key: 'validate.json', ignore: true },
      ...ignore('unique', 'validate.unique', 'validateWhenHidden', 'validateOn',
        'fields.day.required', 'fields.month.required', 'fields.year.required', 'minDate', 'maxDate'),
    ],
  },
  { key: 'conditional', ignore: true },
]

const DAY_OVERRIDES = [
  { key: 'day', components: ignore('fields.day.hide') },
  { key: 'month', components: ignore('fields.month.hide') },
  { key: 'year', components: ignore('fields.year.hide', 'fields.year.minYear', 'fields.year.maxYear') },
]

function ignore(...keys: string[]) {
  return keys.map((key) => ({ key, ignore: true }))
}

/** Component types Creators may place on Forms (ADR-0017 subset + ours). */
export const SUPPORTED_TYPES = [
  // Basic inputs.
  'textfield',
  'textarea',
  'number',
  'checkbox',
  'select',
  'selectboxes',
  'radio',
  'email',
  'day',
  'button',
  // Our own components.
  'attachment',
  // Layout containers for the supported subset.
  'columns',
  'fieldset',
  'panel',
]

/** `editForm` option: the same lockdown for every supported component type. */
export const builderEditFormLockdown: Record<string, unknown> = Object.fromEntries(
  SUPPORTED_TYPES.map((type) => [type, type === 'day' ? [...LOCKDOWN_OVERRIDES, ...DAY_OVERRIDES] : LOCKDOWN_OVERRIDES]),
)

/** Sets the global evaluator kill switch (see the finding in the header). */
export function enableNoEval(): void {
  Utils.Evaluator.noeval = true
}

/** Options object shape Form.io accepts for form/builder creation. */
export type FormioOptions = Record<string, unknown>

/** Base options every Form.io instance in the platform is created with. */
export function formioOptions(extra: FormioOptions = {}): FormioOptions {
  return { ...extra, noeval: true }
}

/** Only the explicit P4 palette is registered in the builder sidebar. */
export const builderPalette: FormioOptions = {
  basic: false,
  advanced: false,
  layout: false,
  data: false,
  premium: false,
  resource: false,
  supported: {
    title: 'مكوّنات النموذج',
    weight: 0,
    default: true,
    components: Object.fromEntries(SUPPORTED_TYPES.map((type) => [type, true])),
  },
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
        walk(candidate.components.filter((child) => (child as { ignore?: unknown }).ignore !== true))
      }
    }
  }
  const overrides = builderEditFormLockdown[type] as unknown[]
  const edit = registered[type]?.editForm?.(structuredClone(overrides))
  if (!edit?.components) throw new Error(`No edit form for ${type}`)
  walk(edit.components)
  return keys
}
