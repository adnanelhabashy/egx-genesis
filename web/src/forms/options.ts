// Form.io options shared by both bundles (ADR-0017): evaluation of JavaScript is off
// everywhere, at the global singleton (the per-form `noeval` option is not reliable — see
// the Phase 0 finding in builder.ts).
import { Utils } from '@formio/js/form'

/** Options object shape Form.io accepts for form/builder creation. */
export type FormioOptions = Record<string, unknown>

/** Sets the global evaluator kill switch; call before creating any Form.io instance. */
export function enableNoEval(): void {
  Utils.Evaluator.noeval = true
}

/** Base options every Form.io instance in the platform is created with. */
export function formioOptions(extra: FormioOptions = {}): FormioOptions {
  return { ...extra, noeval: true }
}
