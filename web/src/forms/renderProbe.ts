// One-shot component render probe for the offline proof: renders a single
// component in an RTL container offscreen and reports what the browser sees.
import { Formio } from '@formio/js'
import { destroyInstance } from './spikeHandle'
import { formioOptions } from './lockdown'

const HOST_STYLE = 'position:absolute;left:-10000px;top:0;width:600px;direction:rtl;'

export interface RenderProbeResult {
  rendered: boolean
  label: string
  inputDirection: string
  inputBorderRadius: string
}

/** Renders `component` in an RTL container; returns layout facts for the AC. */
export async function renderProbe(surface: HTMLElement, component: unknown): Promise<RenderProbeResult> {
  const host = document.createElement('div')
  host.setAttribute('style', HOST_STYLE)
  host.setAttribute('dir', 'rtl')
  host.setAttribute('lang', 'ar')
  surface.appendChild(host)
  let form: unknown
  try {
    form = await Formio.createForm(host, { display: 'form', components: [component] }, formioOptions())
    const input = host.querySelector<HTMLInputElement>('input, select, textarea')
    const label = host.querySelector('label')?.textContent?.trim() ?? ''
    return {
      rendered: input !== null,
      label,
      inputDirection: input ? getComputedStyle(input).direction : '',
      inputBorderRadius: input ? getComputedStyle(input).borderRadius : '',
    }
  } finally {
    if (form) destroyInstance(form)
    host.remove()
  }
}
