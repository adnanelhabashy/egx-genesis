import { useEffect, useRef } from 'react'
import { Formio } from '@formio/js'
import { registerAttachmentComponent } from './attachment'
import { builderEditFormLockdown, builderPalette, editFormSettingKeys, enableNoEval, formioOptions } from './lockdown'
import { destroyInstance } from './spikeHandle'
import { sampleTheme, themeVariables } from './themeTokens'
import { runValidationCase } from './validationHarness'
import { renderProbe } from './renderProbe'
import 'bootstrap/dist/css/bootstrap.rtl.min.css'
import '@formio/js/dist/formio.builder.css'
import '@formio/js/dist/formio.form.css'
import './formArea.css'
import './themeBridge.css'

/**
 * Phase 0 gate P4 spike page: Form.io builder + renderer offline, in Arabic
 * RTL, themed through Bootstrap variables, with custom JS impossible.
 * The window handle drives the Playwright proof (web/tests/formio-offline.mjs).
 */

// The Form Creators see: benign Arabic schema in the supported subset, with
// the platform's own Attachment component (ADR-0050: no premium File).
const sampleForm = {
  display: 'form',
  components: [
    { type: 'textfield', key: 'name', label: 'الاسم', validate: { required: true } },
    { type: 'email', key: 'contact', label: 'البريد الإلكتروني', validate: { required: false } },
    { type: 'number', key: 'shares', label: 'عدد الأسهم', validate: { min: 100 } },
    { type: 'day', key: 'meeting', label: 'تاريخ الاجتماع', validate: { required: false } },
    { type: 'attachment', key: 'decisionDoc', label: 'مرفق القرار', input: true },
    { type: 'button', key: 'submit', label: 'إرسال', action: 'submit', showValidations: false },
  ],
}

// A schema that tries every disabled escape hatch, rendered offscreen. Under
// the global noeval kill switch none of it may execute; the harness asserts
// the canaries stay unset. Production Forms can never look like this: the
// Publish allowlist (ADR-0017 layer 3) rejects these keys server-side.
const maliciousSchema = {
  display: 'form',
  components: [
    {
      type: 'textfield',
      key: 'name',
      label: 'الاسم',
      calculateValue: 'window.__formioCanary = (window.__formioCanary || 0) + 1',
      validate: {
        required: true,
        custom: 'window.__formioCanary = (window.__formioCanary || 0) + 10; valid = true;',
      },
      customConditional: 'window.__formioCanary = (window.__formioCanary || 0) + 100; show = true;',
    },
  ],
}

export default function FormSpike() {
  const builderRef = useRef<HTMLDivElement>(null)
  const rendererRef = useRef<HTMLDivElement>(null)
  const maliciousRef = useRef<HTMLDivElement>(null)

  useEffect(() => {
    registerAttachmentComponent()
    enableNoEval()

    const builderPromise = Formio.builder(
      builderRef.current!,
      sampleForm,
      formioOptions({ builder: builderPalette, editForm: builderEditFormLockdown }),
    )
    const rendererPromise = Formio.createForm(rendererRef.current!, sampleForm, formioOptions())
    // Offscreen: its JS must never run; it only exists to prove that.
    maliciousRef.current!.setAttribute('style', 'position:absolute;left:-10000px;top:0;')
    const maliciousPromise = Formio.createForm(
      maliciousRef.current!,
      maliciousSchema,
      formioOptions(),
    )
    ;(window as Window & typeof globalThis).__formioSpike = {
      builder: builderPromise,
      form: rendererPromise,
      maliciousForm: maliciousPromise,
      theme: sampleTheme,
      runCase: runValidationCase,
      renderProbe,
      editFormSettingKeys,
    }

    return () => {
      void builderPromise.then(destroyInstance)
      void rendererPromise.then(destroyInstance)
      void maliciousPromise.then(destroyInstance)
    }
  }, [])

  const formAreaStyle = themeVariables(sampleTheme) as React.CSSProperties

  return (
    <main>
      <h1>
        {sampleTheme.nameArabic} · {sampleTheme.nameEnglish}
      </h1>
      <section className="form-area" dir="rtl" lang="ar" style={formAreaStyle}>
        <h2>منشئ النماذج (Builder)</h2>
        <div ref={builderRef} className="form-area-builder" />
      </section>
      <section className="form-area" dir="rtl" lang="ar" style={formAreaStyle}>
        <h2>عرض النموذج (Renderer)</h2>
        <div ref={rendererRef} className="form-area-renderer" />
      </section>
      <div ref={maliciousRef} aria-hidden="true" />
    </main>
  )
}
