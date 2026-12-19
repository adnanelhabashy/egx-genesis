// Lookup (ADR-0003, issue #235): a Form.io select/radio carrying `"lookup": "<key>"` fetches
// its options from GET /api/lookups/{key}?q=&lang={language} and submits the key string only.
// Labels are display text; the server re-checks every submitted key against the Data Operation.
import { Components, Formio } from '@formio/js/form'
import { languageInfo, t, type Locale } from '../i18n/strings'

export interface LookupItem { value: string; label: string }

export type LookupInputDraft = {
  name: string
  from: 'field' | 'constant'
  source: string
  type: string
}

export type LookupMap = Record<string, LookupInputDraft[]>

export type LookupState =
  | { state: 'loading' }
  | { state: 'ready'; items: LookupItem[] }
  | { state: 'empty' }
  | { state: 'error'; message: string }

function isObject(value: unknown): value is Record<string, unknown> {
  return typeof value === 'object' && value !== null
}

/** Maps a GET /api/lookups/{key}?q=&lang={language} response to a render state. */
export function lookupState(status: number, body: unknown): LookupState {
  if (status !== 200)
    return {
      state: 'error',
      message: isObject(body) && typeof body.error === 'string'
        ? body.error
        : status === 403 ? 'forbidden' : status === 404 ? 'lookup_not_found' : 'lookup_unavailable',
    }
  if (!isObject(body) || !Array.isArray(body.items))
    return { state: 'error', message: 'lookup_unavailable' }
  const items: LookupItem[] = []
  for (const entry of body.items)
    if (isObject(entry) && typeof entry.value === 'string' && typeof entry.label === 'string')
      items.push({ value: entry.value, label: entry.label })
  return items.length === 0 ? { state: 'empty' } : { state: 'ready', items }
}

function inputValue(input: LookupInputDraft, values: Record<string, unknown>): string {
  const raw = input.from === 'constant' ? input.source : values[input.source]
  if (raw === null || raw === undefined) return ''
  if (typeof raw === 'boolean') return raw ? 'true' : 'false'
  if (typeof raw === 'object') return JSON.stringify(raw)
  return String(raw)
}

/** Builds the options URL from the declared inputs and current parent values (#159):
 * one encoded query parameter per input, never an expression, then q and lang. */
export function lookupUrl(
  key: string, inputs: LookupInputDraft[], values: Record<string, unknown>, q: string, lang: string,
): string {
  const params = inputs.map((input) =>
    `${encodeURIComponent(input.name)}=${encodeURIComponent(inputValue(input, values))}`)
  params.push(`q=${encodeURIComponent(q)}`, `lang=${encodeURIComponent(lang)}`)
  return `/api/lookups/${encodeURIComponent(key)}?${params.join('&')}`
}

/** Reads the active Form route's `lookups` map (Lookup key → declared inputs). */
export function readLookupMap(body: unknown): LookupMap {
  if (!isObject(body) || !isObject(body.lookups)) return {}
  const map: LookupMap = {}
  for (const [key, entries] of Object.entries(body.lookups)) {
    if (!Array.isArray(entries)) continue
    const inputs: LookupInputDraft[] = []
    for (const entry of entries) {
      if (!isObject(entry) || typeof entry.name !== 'string' || typeof entry.source !== 'string'
        || typeof entry.type !== 'string') continue
      const from = entry.from
      if (from !== 'field' && from !== 'constant') continue
      inputs.push({ name: entry.name, from, source: entry.source, type: entry.type })
    }
    map[key] = inputs
  }
  return map
}

/** Fetches items; 403, 404 and 503 become an error state, never a stale list. */
export async function fetchLookup(
  key: string, language: 'ar' | 'en', query: string,
  inputs: LookupInputDraft[], values: Record<string, unknown>, signal: AbortSignal,
): Promise<LookupState> {
  try {
    const response = await fetch(lookupUrl(key, inputs, values, query, language), {
      credentials: 'same-origin',
      signal,
    })
    const body: unknown = await response.json().catch(() => undefined)
    return lookupState(response.status, body)
  } catch {
    return { state: 'error', message: 'lookup_unavailable' }
  }
}

function escapeHtml(value: unknown): string {
  return String(value ?? '').replace(/&/g, '&amp;').replace(/"/g, '&quot;')
    .replace(/</g, '&lt;').replace(/>/g, '&gt;').replace(/'/g, '&#39;')
}

// @formio/js ships `any`-typed declarations, so the base class comes from the runtime
// registry under the members this component uses. Same unchecked cast as attachment.ts.
interface LookupFieldBase {
  component: { type?: string; key?: string; label?: string; lookup?: unknown }
  key: string
  dataValue: unknown
  data?: Record<string, unknown>
  root?: {
    data?: Record<string, unknown>
    on?: (event: string, callback: () => void) => void
    off?: (event: string, callback: () => void) => void
  }
  options?: { lang?: Locale; lookups?: LookupMap }
  refs: Record<string, HTMLElement | HTMLElement[] | undefined>
  loadRefs(element: HTMLElement, refs: Record<string, 'single' | 'multiple'>): void
  addEventListener(element: HTMLElement | undefined, event: string,
    callback: (event?: Event) => void): void
  on?(event: string, callback: () => void): void
  off?(event: string, callback: () => void): void
  updateValue(value: unknown, flags?: Record<string, unknown>): boolean
  attach(element: HTMLElement): Promise<unknown>
  destroy(): void
}

const TextFieldBase = Components.components
  .textfield as unknown as abstract new (
  component: unknown, options: unknown, data: unknown) => LookupFieldBase

type ComponentConstructor = new (
  component: unknown, options: unknown, data: unknown) => LookupFieldBase

function isLookupComponent(component: unknown): boolean {
  return isObject(component)
    && (component.type === 'select' || component.type === 'radio')
    && typeof component.lookup === 'string' && component.lookup.trim().length > 0
}

class LookupComponent extends TextFieldBase {
  private state: LookupState = { state: 'loading' }
  private controller?: AbortController
  private requestId = 0
  private lastInputSignature: string | null = null
  private readonly onRootChange = () => this.reload()

  private get lookupKey(): string {
    return typeof this.component.lookup === 'string' ? this.component.lookup.trim() : ''
  }

  private get locale(): Locale {
    return this.options?.lang === 'en' ? 'en' : 'ar'
  }

  private get isRadio(): boolean {
    return this.component.type === 'radio'
  }

  private get inputs(): LookupInputDraft[] {
    const declared = this.options?.lookups?.[this.lookupKey]
    return Array.isArray(declared) ? declared : []
  }

  private currentValues(): Record<string, unknown> {
    return this.root?.data ?? this.data ?? {}
  }

  private inputSignature(): string {
    const values = this.currentValues()
    return this.inputs
      .map((input) => `${input.name}\u0000${inputValue(input, values)}`)
      .join('\u0001')
  }

  get emptyValue(): string {
    return ''
  }

  isEmpty(value: unknown = this.dataValue): boolean {
    return value === '' || value === null || value === undefined
  }

  renderElement(value: unknown): string {
    const locale = this.locale
    return `<div ref="lookupRoot" class="egx-lookup" dir="${languageInfo[locale].direction}" lang="${languageInfo[locale].tag}" data-lookup-root data-lookup-state="${this.state.state}">${this.bodyMarkup(value)}</div>`
  }

  attach(element: HTMLElement): Promise<unknown> {
    this.loadRefs(element, { lookupRoot: 'single' })
    const attached = super.attach(element)
    const root = this.rootElement()
    if (!root) return attached
    this.addEventListener(root, 'change', (event) => {
      const target = event?.target as HTMLInputElement | HTMLSelectElement | undefined
      if (!target?.hasAttribute('data-lookup-input')) return
      this.updateValue(target.value, { modified: true })
    })
    if (this.root?.on) this.root.on('change', this.onRootChange)
    else this.on?.('change', this.onRootChange)
    this.reload(true)
    return attached
  }

  destroy(): void {
    this.controller?.abort()
    this.controller = undefined
    if (this.root?.off) this.root.off('change', this.onRootChange)
    else this.off?.('change', this.onRootChange)
    super.destroy()
  }

  private reload(force = false): void {
    const root = this.rootElement()
    if (!root) return
    const signature = this.inputSignature()
    if (!force && signature === this.lastInputSignature) return
    this.lastInputSignature = signature
    this.controller?.abort()
    this.controller = new AbortController()
    const controller = this.controller
    const requestId = ++this.requestId
    const inputs = this.inputs
    const values = this.currentValues()
    if (this.state.state !== 'loading') {
      this.state = { state: 'loading' }
      this.paint()
    }
    void fetchLookup(this.lookupKey, this.locale, '', inputs, values, controller.signal)
      .then((state) => {
        if (controller.signal.aborted || requestId !== this.requestId || !this.rootElement()) return
        this.applyState(state)
      })
  }

  private applyState(state: LookupState): void {
    this.state = state
    const current = this.dataValue
    if (!this.isEmpty(current)) {
      if (state.state === 'empty') super.updateValue(null, { resetValue: true, modified: true })
      else if (state.state === 'ready' && !state.items.some((item) => item.value === current))
        super.updateValue(null, { resetValue: true, modified: true })
    }
    this.paint()
  }

  updateValue(value: unknown, flags: Record<string, unknown> = {}): boolean {
    const changed = super.updateValue(value, flags)
    if (changed) this.paint()
    return changed
  }

  private rootElement(): HTMLElement | undefined {
    const value = this.refs.lookupRoot
    return value instanceof HTMLElement ? value : undefined
  }

  private paint(): void {
    const root = this.rootElement()
    if (!root) return
    const locale = this.locale
    root.setAttribute('dir', languageInfo[locale].direction)
    root.setAttribute('lang', languageInfo[locale].tag)
    root.setAttribute('data-lookup-state', this.state.state)
    root.innerHTML = this.bodyMarkup(this.dataValue)
  }

  private bodyMarkup(value: unknown): string {
    const locale = this.locale
    if (this.state.state === 'loading')
      return `<p role="status" data-lookup-status>${escapeHtml(t(locale, 'lookup.loading'))}</p>`
    if (this.state.state === 'empty')
      return `<p role="status" data-lookup-status>${escapeHtml(t(locale, 'lookup.empty'))}</p>`
    if (this.state.state === 'error')
      return `<p role="alert" data-lookup-status>${escapeHtml(t(locale, 'lookup.error'))}</p>`
    return this.isRadio ? this.radioMarkup(this.state.items, value) : this.selectMarkup(this.state.items, value)
  }

  private selectMarkup(items: LookupItem[], value: unknown): string {
    const current = typeof value === 'string' ? value : ''
    const id = escapeHtml(this.component.key ?? this.key)
    const options = items.map((item) =>
      `<option value="${escapeHtml(item.value)}"${item.value === current ? ' selected' : ''}>${escapeHtml(item.label)}</option>`)
      .join('')
    return `<select class="form-select" id="${id}" data-lookup-input><option value=""></option>${options}</select>`
  }

  private radioMarkup(items: LookupItem[], value: unknown): string {
    const current = typeof value === 'string' ? value : ''
    const id = escapeHtml(this.component.key ?? this.key)
    const options = items.map((item, index) => {
      const optionId = `${id}-${index}`
      return `<div class="form-check"><input class="form-check-input" type="radio" id="${optionId}" name="${id}" value="${escapeHtml(item.value)}" data-lookup-input${item.value === current ? ' checked' : ''}><label class="form-check-label" for="${optionId}">${escapeHtml(item.label)}</label></div>`
    }).join('')
    return `<div class="egx-lookup-options" role="radiogroup">${options}</div>`
  }
}

function lookupAware(original: ComponentConstructor): ComponentConstructor {
  const wrapper = function (component: unknown, options: unknown, data: unknown) {
    return isLookupComponent(component)
      ? new LookupComponent(component, options, data)
      : new original(component, options, data)
  }
  Object.setPrototypeOf(wrapper, original)
  return wrapper as unknown as ComponentConstructor
}

let registered = false

/** Registers the Lookup renderer for Form.io select and radio components with `"lookup"`. */
export function registerLookupComponent(): void {
  if (registered) return
  registered = true
  const select = Components.components.select as unknown as ComponentConstructor
  const radio = Components.components.radio as unknown as ComponentConstructor
  const plugin = { components: { select: lookupAware(select), radio: lookupAware(radio) } }
  // oxlint-disable-next-line react-hooks/rules-of-hooks -- Formio.use is Form.io's plugin API, not a React hook
  Formio.use(plugin)
}
