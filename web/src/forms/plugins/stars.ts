// Stars (ADR-0056, issue #238): a Form component plugin rendered as a native radio
// group of five ratings plus a clear choice when the field is optional. Its value is an
// integer 1..5 or null. Everything it injects into HTML is escaped and local: no eval,
// no new Function, no network request, no external URL.
import { Components } from '@formio/js/form'
import { languageInfo, t, type Locale } from '../../i18n/strings'
import { paletteText } from '../paletteLocale'

interface StarsFieldBase {
  component: {
    key?: string
    label?: string
    hideLabel?: boolean
    disabled?: boolean
    validate?: { required?: unknown }
  }
  key: string
  dataValue: unknown
  disabled: boolean
  noField?: boolean
  options?: { lang?: Locale; language?: Locale; readOnly?: boolean }
  refs: Record<string, HTMLElement | NodeListOf<HTMLElement> | undefined>
  loadRefs(element: HTMLElement, refs: Record<string, 'single' | 'multiple'>): void
  addEventListener(element: HTMLElement | undefined, event: string,
    callback: (event?: Event) => void): void
  updateComponentValue(value: unknown, flags?: Record<string, unknown>): boolean
  attach(element: HTMLElement): Promise<unknown>
  setErrorClasses(elements: HTMLElement[], dirty: boolean, hasErrors: boolean, hasMessages: boolean,
    element?: HTMLElement): void
}

const TextFieldBase = Components.components
  .textfield as unknown as abstract new (
  component: unknown, options: unknown, data: unknown) => StarsFieldBase

const STARS_TITLE = { ar: 'تقييم', en: 'Stars' } as const

function escapeHtml(value: unknown): string {
  return String(value ?? '').replace(/&/g, '&amp;').replace(/"/g, '&quot;')
    .replace(/</g, '&lt;').replace(/>/g, '&gt;')
}

function starsValue(value: unknown): number | null {
  if (typeof value === 'number')
    return Number.isInteger(value) && value >= 1 && value <= 5 ? value : null
  if (typeof value === 'string' && value.trim() !== '') {
    const parsed = Number(value)
    return Number.isInteger(parsed) && parsed >= 1 && parsed <= 5 ? parsed : null
  }
  return null
}

export class StarsComponent extends TextFieldBase {
  constructor(component: unknown, options: unknown, data: unknown) {
    super(component, options, data)
    // Render our own fieldset/legend instead of Form.io's label-for-an-input wrapper.
    this.noField = true
  }

  static get builderInfo() {
    return {
      title: paletteText(STARS_TITLE),
      icon: 'bi-star',
      group: 'basic',
      weight: 80,
      schema: StarsComponent.schema(),
    }
  }

  static schema() {
    return {
      type: 'stars',
      input: true,
      key: 'stars',
      label: paletteText(STARS_TITLE),
      defaultValue: null,
    }
  }

  get emptyValue(): null {
    return null
  }

  renderElement(value: unknown): string {
    const locale: Locale = (this.options?.lang ?? this.options?.language) === 'en' ? 'en' : 'ar'
    const requiredValue = this.component.validate?.required
    const required = requiredValue === true || requiredValue === 'true'
    const id = escapeHtml(this.component.key ?? this.key)
    const label = escapeHtml(this.component.label ?? '')
    const selected = starsValue(value)
    const disabled = this.disabled ? ' disabled' : ''
    const option = (rating: number | null) => {
      const rawId = rating === null ? `${this.component.key ?? this.key}-none` : `${this.component.key ?? this.key}-${rating}`
      const optionId = escapeHtml(rawId)
      const optionValue = rating === null ? '' : String(rating)
      const optionName = rating === null
        ? t(locale, 'stars.none')
        : t(locale, 'stars.option').replace('{n}', String(rating))
      const checked = selected === rating ? ' checked' : ''
      return `<div class="form-check egx-star-option">
        <input class="form-check-input" ref="radio" type="radio" name="${id}" id="${optionId}" value="${optionValue}"${checked}${disabled}>
        <label class="form-check-label" for="${optionId}">${escapeHtml(optionName)}</label>
      </div>`
    }
    const options = [1, 2, 3, 4, 5].map((rating) => option(rating)).join('')
      + (required ? '' : option(null))
    const legendClass = this.component.hideLabel ? 'visually-hidden' : 'form-label'
    return `<fieldset class="egx-stars" ref="starsGroup" role="radiogroup" aria-required="${required}" dir="${languageInfo[locale].direction}" lang="${languageInfo[locale].tag}">
      <legend class="${legendClass}">${label}${required ? '<span class="required-star" aria-hidden="true">*</span>' : ''}</legend>
      <div class="egx-stars-options">${options}</div>
    </fieldset>`
  }

  attach(element: HTMLElement): Promise<unknown> {
    this.loadRefs(element, { starsGroup: 'single', radio: 'multiple' })
    const attached = super.attach(element)
    for (const radio of this.radioElements()) {
      this.addEventListener(radio, 'change', () => {
        if (!radio.checked) return
        this.updateValue(radio.value === '' ? null : Number(radio.value), { modified: true })
      })
    }
    this.syncRadios()
    return attached
  }

  // Form.io marks refs.input as invalid; Stars has none, so the radio group carries the state.
  setErrorClasses(elements: HTMLElement[], dirty: boolean, hasErrors: boolean, hasMessages: boolean,
    element?: HTMLElement): void {
    super.setErrorClasses(elements, dirty, hasErrors, hasMessages, element)
    const group = this.refs.starsGroup
    if (group instanceof HTMLElement) group.setAttribute('aria-invalid', String(hasErrors))
  }

  updateValue(value: unknown, flags: Record<string, unknown> = {}): boolean {
    const next = starsValue(value)
    const changed = this.updateComponentValue(next, { ...flags, resetValue: true })
    this.syncRadios()
    return changed
  }

  private radioElements(): HTMLInputElement[] {
    const ref = this.refs.radio
    return ref instanceof NodeList
      ? Array.from(ref).filter((element): element is HTMLInputElement =>
        element instanceof HTMLInputElement && element.type === 'radio')
      : []
  }

  private syncRadios(): void {
    const selected = starsValue(this.dataValue)
    for (const radio of this.radioElements()) {
      const rating = radio.value === '' ? null : Number(radio.value)
      radio.checked = rating === selected
      radio.disabled = this.disabled
    }
  }
}
