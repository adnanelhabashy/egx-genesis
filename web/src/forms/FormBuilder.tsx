// The Studio's Form surface (ADR-0003, ADR-0017): the Form.io builder, locked down to the
// supported subset. Studio-only — the Runtime bundle imports the renderer, never this.
import { useEffect, useRef } from 'react'
import { Formio } from '@formio/js'
import { useLocale } from '../i18n/LocaleProvider'
import { dir as localeDir } from '../i18n/strings'
import { registerAttachmentComponent } from './attachment'
import { builderEditFormLockdown, builderPalette } from './builder'
import { registerLocalisedTextComponent } from './localisedText'
import { enableNoEval, formioOptions } from './options'
import { isFormSchema, type FormSchema } from './schema'
import { defaultTheme, themeVariables, type ThemeTokens } from './themeTokens'
import '@fontsource/noto-sans-arabic/arabic-400.css'
import '@fontsource/noto-sans-arabic/latin-400.css'
import 'bootstrap/dist/css/bootstrap.rtl.min.css'
import '@formio/js/dist/formio.builder.css'
import '@formio/js/dist/formio.form.css'
import './formArea.css'
import './themeBridge.css'

// Form.io instances are library-typed `any`; only these members are used.
interface BuilderInstance {
  destroy?: () => void
  on?: (event: string, callback: (schema: unknown) => void) => void
}

export interface FormBuilderProps {
  schema: FormSchema
  onChange?: (schema: FormSchema) => void
  theme?: ThemeTokens
}

/** Mounts the builder once per schema; edits report through `onChange`. */
export default function FormBuilder({ schema, onChange, theme = defaultTheme }: FormBuilderProps) {
  const host = useRef<HTMLDivElement>(null)
  const change = useRef(onChange)
  const { locale, dir } = useLocale()
  const localeRef = useRef(locale)
  useEffect(() => { change.current = onChange }, [onChange])
  useEffect(() => { localeRef.current = locale }, [locale])

  useEffect(() => {
    enableNoEval()
    registerAttachmentComponent()
    registerLocalisedTextComponent()
    let builder: BuilderInstance | undefined
    let cancelled = false
    // The settings dialog is moved to document.body, so it carries the Theme itself.
    const dialogStyle = Object.entries(themeVariables(theme))
      .map(([property, value]) => `${property}:${value}`)
      .join(';')
    void Formio.builder(host.current!, schema, formioOptions({
      language: localeRef.current,
      builder: builderPalette,
      editForm: builderEditFormLockdown,
      dialogAttr: { class: 'egx-form-dialog', dir: localeDir(localeRef.current), lang: localeRef.current, style: `${dialogStyle};font-family:${theme.font}` },
    })).then((created: unknown) => {
      if (cancelled) {
        const late = created as BuilderInstance // library-typed `any`
        late.destroy?.()
        return
      }
      builder = created as BuilderInstance // library-typed `any`
      builder.on?.('change', (changed) => {
        if (isFormSchema(changed)) change.current?.(changed)
      })
    })
    return () => {
      cancelled = true
      builder?.destroy?.()
    }
  }, [schema, theme])

  return (
    <section className="form-area" dir={dir} lang={locale} style={themeVariables(theme)}>
      <div ref={host} className="egx-builder" />
    </section>
  )
}
