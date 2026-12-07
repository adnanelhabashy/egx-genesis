// Lockdown of the Form.io builder to the supported validation subset
// (ADR-0017): no custom JavaScript, no calculated values, no Form.io logic.
// Three layers exist in the product; this module is the builder layer.
//   1. the global evaluator kill switch below — the renderer never evaluates
//      JS, JSON logic or template functions at runtime;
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
    ],
  },
  {
    key: 'conditional',
    components: [
      // Advanced Conditions (JavaScript and JSONLogic) and its panel.
      { key: 'customConditionalPanel', ignore: true },
      { key: 'customConditional', ignore: true },
      { key: 'customConditional-js', ignore: true },
      { key: 'customConditional-json', ignore: true },
      { key: 'conditional.json', ignore: true },
    ],
  },
]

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
  'datetime',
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
  SUPPORTED_TYPES.map((type) => [type, LOCKDOWN_OVERRIDES]),
)

/** Sets the global evaluator kill switch (see the finding in the header). */
export function enableNoEval(): void {
  Utils.Evaluator.noeval = true
}

/** Options object shape Form.io accepts for form/builder creation. */
export type FormioOptions = Record<string, unknown>

/** Base options every Form.io instance in the platform is created with. */
export function formioOptions(extra: FormioOptions = {}): FormioOptions {
  return { noeval: true, ...extra }
}

/**
 * Builder palette (ADR-0017 subset + our Attachment + layout containers):
 * the Premium group (File, Nested Form — ADR-0050) and the Data group are
 * gone entirely; everything outside the subset is hidden per component.
 */
export const builderPalette: FormioOptions = {
  basic: {
    components: {
      password: false,
    },
  },
  advanced: {
    components: {
      phonenumber: false,
      url: false,
      tags: false,
      address: false,
      time: false,
      currency: false,
      survey: false,
      signature: false,
      htmlelement: false,
      content: false,
    },
  },
  layout: {
    components: {
      table: false,
      tabs: false,
      well: false,
      hidden: false,
      container: false,
      datamap: false,
      datagrid: false,
      editgrid: false,
    },
  },
  data: false,
  premium: false,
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
  if (edit?.components) walk(edit.components)
  return keys
}
