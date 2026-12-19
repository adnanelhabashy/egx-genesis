// Localised Text (ADR-0038, issue #81): a Form.io component holding one record value
// `{ar, en}` and rendering one labelled input per language, Arabic right-to-left and
// English left-to-right. Registered like the Attachment component (Formio.use).
import { Components, Formio } from '@formio/js/form'
import { languageInfo, type Locale } from '../i18n/strings'
import { paletteText } from './paletteLocale'

// @formio/js ships `any`-typed declarations, so the base class comes from the runtime
// registry under the members this component uses. Same unchecked cast as attachment.ts.
interface LocalisedTextFieldBase {
  component: { key?: string; label?: string }
  key: string
  dataValue: unknown
  // loadRefs(..., 'single') stores the element itself, not a list.
  refs: Record<string, HTMLInputElement | undefined>
  loadRefs(element: HTMLElement, refs: Record<string, 'single' | 'multiple'>): void
  addEventListener(element: HTMLElement | undefined, event: string, callback: () => void): void
  updateComponentValue(value: unknown, flags?: Record<string, unknown>): boolean
  updateValue(value: unknown, flags?: Record<string, unknown>): boolean
  attach(element: HTMLElement): Promise<unknown>
}

const TextFieldBase = Components.components
  .textfield as unknown as abstract new (
  component: unknown, options: unknown, data: unknown) => LocalisedTextFieldBase

interface LocalisedValue { ar: string; en: string }

function escapeHtml(value: unknown): string {
  return String(value ?? '').replace(/&/g, '&amp;').replace(/"/g, '&quot;')
    .replace(/</g, '&lt;').replace(/>/g, '&gt;')
}

class LocalisedTextComponent extends TextFieldBase {
  static get builderInfo() {
    return {
      title: paletteText({ ar: 'نص ثنائي اللغة', en: 'Localised text' }),
      icon: 'bi-translate',
      group: 'basic',
      weight: 60,
      schema: { type: 'localisedText' },
    }
  }

  static schema() {
    return {
      type: 'localisedText',
      input: true,
      key: 'localisedText',
      label: paletteText({ ar: 'نص ثنائي اللغة', en: 'Localised text' }),
      requiredLanguages: 'both',
      defaultValue: { ar: '', en: '' },
    }
  }

  get emptyValue(): LocalisedValue {
    return { ar: '', en: '' }
  }

  // Multivalue.render wraps this in the field label, so the two inputs stay a single
  // Form.io component while each language keeps its own accessible label and direction.
  renderElement(value: unknown): string {
    const pair = value && typeof value === 'object' ? value as Partial<LocalisedValue> : this.emptyValue
    const id = escapeHtml(this.component.key ?? this.key)
    const arabic: Locale = 'ar'
    const english: Locale = 'en'
    return `<div class="row">
      <div class="col-md-6">
        <label class="form-label" for="${id}-ar">العربية (Arabic)</label>
        <input ref="arInput" id="${id}-ar" class="form-control" dir="${languageInfo[arabic].direction}" lang="${languageInfo[arabic].tag}" value="${escapeHtml(pair.ar)}">
      </div>
      <div class="col-md-6">
        <label class="form-label" for="${id}-en">English (الإنجليزية)</label>
        <input ref="enInput" id="${id}-en" class="form-control" dir="${languageInfo[english].direction}" lang="${languageInfo[english].tag}" value="${escapeHtml(pair.en)}">
      </div>
    </div>`
  }

  attach(element: HTMLElement): Promise<unknown> {
    this.loadRefs(element, { arInput: 'single', enInput: 'single' })
    const attach = super.attach(element)
    const update = () => this.updateValue(this.readInputs(), { modified: true })
    this.addEventListener(this.refs.arInput, 'input', update)
    this.addEventListener(this.refs.enInput, 'input', update)
    this.updateValue(this.dataValue, { noUpdateEvent: true })
    return attach
  }

  updateValue(value: unknown, flags: Record<string, unknown> = {}): boolean {
    const pair = value && typeof value === 'object'
      ? { ar: String((value as Partial<LocalisedValue>).ar ?? ''), en: String((value as Partial<LocalisedValue>).en ?? '') }
      : this.emptyValue
    const changed = this.updateComponentValue(pair, flags)
    this.syncInputs(pair)
    return changed
  }

  isEmpty(value: unknown = this.dataValue): boolean {
    const pair = value && typeof value === 'object' ? value as Partial<LocalisedValue> : {}
    return !pair.ar && !pair.en
  }

  private readInputs(): LocalisedValue {
    return {
      ar: this.refs.arInput?.value ?? '',
      en: this.refs.enInput?.value ?? '',
    }
  }

  private syncInputs(value: LocalisedValue): void {
    if (this.refs.arInput) this.refs.arInput.value = value.ar
    if (this.refs.enInput) this.refs.enInput.value = value.en
  }
}

/** Registers the Localised Text component platform-wide (ADR-0003 custom pattern). */
export function registerLocalisedTextComponent(): void {
  const plugin = { components: { localisedText: LocalisedTextComponent } }
  // oxlint-disable-next-line react-hooks/rules-of-hooks -- Formio.use is Form.io's plugin API, not a React hook
  Formio.use(plugin)
}
