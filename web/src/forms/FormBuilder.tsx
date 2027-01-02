// The Studio's Form surface (ADR-0003, ADR-0017): the Form.io builder, locked down to the
// supported subset. Studio-only — the Runtime bundle imports the renderer, never this.
import { useEffect, useRef } from 'react'
import { Formio } from '@formio/js'
import { useLocale } from '../i18n/LocaleProvider'
import { dir as localeDir } from '../i18n/strings'
import { registerAccessibleGridComponent } from './accessibleGrid'
import { registerAttachmentComponent } from './attachment'
import { builderEditFormLockdown, builderPaletteFor } from './builder'
import { registerLocalisedTextComponent } from './localisedText'
import { registerPluginComponents } from './pluginComponents'
import { enableNoEval, formioOptions } from './options'
import { isFormSchema, type FormSchema } from './schema'
import { defaultTheme, themeVariables, type ThemeTokens } from './themeTokens'
import '@fontsource/noto-sans-arabic/arabic-400.css'
import '@fontsource/noto-sans-arabic/latin-400.css'
import './bootstrap-layer.css'
import './builder-layer.css'
import './formArea.css'
import './themeBridge.css'
import './builderTheme.css'

// Form.io instances are library-typed `any`; only these members are used.
interface BuilderInstance {
  destroy?: () => void
  form?: unknown
  on?: (event: string, callback: (schema: unknown) => void) => void
}

export interface FormBuilderProps {
  schema: FormSchema
  onChange?: (schema: FormSchema) => void
  /** The schema as the builder first holds it: Form.io adds a Submit button and defaults of its own. */
  onLoaded?: (schema: FormSchema) => void
  theme?: ThemeTokens
  enabledComponents?: readonly string[]
}

const NO_PLUGINS: readonly string[] = []

// Form.io copies a Data Grid's columns when its settings open and forgets the copy only on Save, so
// after a Cancel the next Save of any grid would put the old columns back (#530). It calls this hook
// as the builder, before each settings dialog opens.
function forgetGridColumns(this: { originalDefaultValue?: unknown }): void {
  this.originalDefaultValue = null
}

/** Mounts the builder once per schema; edits report through `onChange`. */
export default function FormBuilder({ schema, onChange, onLoaded, theme = defaultTheme,
  enabledComponents = NO_PLUGINS }: FormBuilderProps) {
  const host = useRef<HTMLDivElement>(null)
  const change = useRef(onChange)
  const loaded = useRef(onLoaded)
  const { locale, dir } = useLocale()
  const localeRef = useRef(locale)
  // The latest edit, so a language switch rebuilds the palette without losing unsaved work.
  const edited = useRef<{ from: FormSchema; value: FormSchema } | null>(null)
  useEffect(() => { change.current = onChange }, [onChange])
  useEffect(() => { loaded.current = onLoaded }, [onLoaded])
  useEffect(() => { localeRef.current = locale }, [locale])

  useEffect(() => {
    enableNoEval()
    registerAttachmentComponent()
    registerLocalisedTextComponent()
    registerAccessibleGridComponent()
    registerPluginComponents()
    let builder: BuilderInstance | undefined
    let cancelled = false
    // The settings dialog is moved to document.body, so it carries the Theme itself.
    const dialogStyle = Object.entries(themeVariables(theme))
      .map(([property, value]) => `${property}:${value}`)
      .join(';')
    const initial = edited.current?.from === schema ? edited.current.value : schema
    void Formio.builder(host.current!, initial, formioOptions({
      language: localeRef.current,
      builder: builderPaletteFor(localeRef.current, enabledComponents),
      editForm: builderEditFormLockdown,
      hooks: { editComponentParentInstance: forgetGridColumns },
      dialogAttr: { class: 'egx-form-dialog form-area', dir: localeDir(localeRef.current), lang: localeRef.current, style: `${dialogStyle};font-family:${theme.font}` },
    })).then((created: unknown) => {
      if (cancelled) {
        const late = created as BuilderInstance // library-typed `any`
        late.destroy?.()
        return
      }
      builder = created as BuilderInstance // library-typed `any`
      // Not after a language switch over edits; Form.io edits `schema` itself, so comparing objects cannot tell.
      if (edited.current?.from !== schema && isFormSchema(builder.form)) loaded.current?.(builder.form)
      builder.on?.('change', (changed) => {
        if (!isFormSchema(changed)) return
        edited.current = { from: schema, value: changed }
        change.current?.(changed)
      })
    })
    return () => {
      cancelled = true
      builder?.destroy?.()
    }
  }, [schema, theme, locale, enabledComponents])

  return (
    <section className="form-area" dir={dir} lang={locale} style={themeVariables(theme)}>
      <div ref={host} className="egx-builder" />
    </section>
  )
}
