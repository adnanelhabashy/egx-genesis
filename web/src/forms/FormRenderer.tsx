// The Runtime's Form surface (ADR-0003, ADR-0017): the Form.io renderer under the global
// noeval kill switch. Runtime-only — @formio/js/form is the renderer build, without the
// builder (the Studio imports the full package).
import { useEffect, useRef } from 'react'
import { Formio } from '@formio/js/form'
import { registerAttachmentComponent } from './attachment'
import { enableNoEval, formioOptions } from './options'
import type { FormSchema } from './schema'
import { defaultTheme, themeVariables, type ThemeTokens } from './themeTokens'
import '@fontsource/noto-sans-arabic/arabic-400.css'
import '@fontsource/noto-sans-arabic/latin-400.css'
import 'bootstrap/dist/css/bootstrap.rtl.min.css'
import '@formio/js/dist/formio.form.css'
import './formArea.css'
import './themeBridge.css'

// Form.io instances are library-typed `any`; only these members are used.
interface WebformInstance {
  destroy?: () => void
  on?: (event: string, callback: () => void) => void
  setAlert?: (type: string, message: string) => void
}


export interface FormRendererProps {
  schema: FormSchema
  theme?: ThemeTokens
}

export default function FormRenderer({ schema, theme = defaultTheme }: FormRendererProps) {
  const host = useRef<HTMLDivElement>(null)

  useEffect(() => {
    enableNoEval()
    registerAttachmentComponent()
    let form: WebformInstance | undefined
    let cancelled = false
    void Formio.createForm(host.current!, schema, formioOptions()).then((created: unknown) => {
      if (cancelled) {
        const late = created as WebformInstance // library-typed `any`
        late.destroy?.()
        return
      }
      form = created as WebformInstance // library-typed `any`
      // shortcut: submissions are not wired until Records binding (AC3, after #63); keep
      // Form.io's "complete" alert from claiming a save that did not happen.
      form.on?.('submit', () => {
        form?.setAlert?.('warning', 'Saving this Form is not available yet.')
      })
    })
    return () => {
      cancelled = true
      form?.destroy?.()
    }
  }, [schema])

  return (
    <section className="form-area" dir="rtl" lang="ar" style={themeVariables(theme)}>
      <div ref={host} className="egx-renderer" />
    </section>
  )
}
