// Window handle the offline proof drives (web/tests/formio-offline.mjs).
// Form.io instances are `any`-typed by the library, so the handle stores them
// as unknown and this module narrows them on the way out.
import type { FormioOptions } from './lockdown'
import type { RenderProbeResult } from './renderProbe'

interface Destroyable {
  destroy?: () => void
}

function asDestroyable(instance: unknown): Destroyable {
  return instance as Destroyable // library-typed `any`; only destroy is used
}

export interface FormioSpikeHandle {
  builder: Promise<unknown>
  maliciousForm: Promise<unknown>
  form: Promise<unknown>
  theme: { nameArabic: string; nameEnglish: string; primary: string }
  runCase(component: unknown, value: unknown): Promise<string[]>
  renderProbe(component: unknown): Promise<RenderProbeResult>
  renderPalette(): Promise<void>
  supportedTypes: readonly string[]
  editFormSettingKeys(type: string): string[]
}

declare global {
  interface Window {
    __formioSpike: FormioSpikeHandle
  }
}

/** Destroys a Form.io instance if it exposes destroy (it always does). */
export function destroyInstance(instance: unknown): void {
  asDestroyable(instance).destroy?.()
}

export type { FormioOptions }
