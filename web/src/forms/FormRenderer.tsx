// The Runtime's Form surface (ADR-0003, ADR-0017): the Form.io renderer under the global
// noeval kill switch. Runtime-only — @formio/js/form is the renderer build, without the
// builder (the Studio imports the full package). A Form bound to an Entity submits its
// validated `submission.data` through Records (#69, ADR-0047); Records re-validates it.
import { useEffect, useRef } from 'react'
import { Formio } from '@formio/js/form'
import { csrfToken } from '../csrf'
import { useLocale } from '../i18n/LocaleProvider'
import { t, type Locale } from '../i18n/strings'
import { readRuleSet } from '../rules/definition'
import { fieldMessage } from './fieldMessage'
import { formioTexts } from './formioTexts'
import { displayValues, submissionValues } from './formValues'
import { normalizeGridSchema, registerAccessibleGridComponent } from './accessibleGrid'
import { hasPendingAttachment, registerAttachmentComponent } from './attachment'
import { registerLocalisedTextComponent } from './localisedText'
import { registerLookupComponent, type LookupMap } from './lookup'
import { registerPluginComponents } from './pluginComponents'
import { enableNoEval, formioOptions } from './options'
import { attachRuleAdapter, type RuleFormInstance } from './ruleAdapter'
import { inputKeys, withWorkingSubmit, type FormSchema } from './schema'
import { defaultTheme, themeVariables, type ThemeTokens } from './themeTokens'
import '@fontsource/noto-sans-arabic/arabic-400.css'
import '@fontsource/noto-sans-arabic/latin-400.css'
import './bootstrap-layer.css'
import './formArea.css'
import './themeBridge.css'

// Form.io instances are library-typed `any`; only these members are used.
interface WebformInstance {
  destroy?: () => void
  on?: (event: string, callback: () => void) => void
  setAlert?: (type: string, message: string) => void
  submission?: { data?: Record<string, unknown> }
  getValue?: () => Record<string, unknown>
}

export type SubmissionError = { path?: string; message: string; fromServer: true }
export type SaveResult = { id: string } | { errors: SubmissionError[] }

function readId(body: unknown): string | undefined {
  return typeof body === 'object' && body !== null && 'id' in body && typeof body.id === 'string'
    ? body.id
    : undefined
}

// RFC 9457 ValidationProblem: { errors: { field: [messages] } }.
function readProblem(body: unknown, locale: Locale): SubmissionError[] {
  if (typeof body !== 'object' || body === null || !('errors' in body)
    || typeof body.errors !== 'object' || body.errors === null)
    return []
  const errors: SubmissionError[] = []
  for (const [field, messages] of Object.entries(body.errors)) {
    if (!Array.isArray(messages)) continue
    for (const message of messages)
      if (typeof message === 'string') errors.push({ path: field, message: fieldMessage(locale, message), fromServer: true })
  }
  return errors
}

export async function postRecord(entity: string, data: unknown, locale: Locale): Promise<SaveResult> {
  try {
    const response = await fetch(`/api/records/${encodeURIComponent(entity)}`, {
      method: 'POST',
      credentials: 'same-origin',
      headers: { 'Content-Type': 'application/json', 'X-CSRF-Token': await csrfToken() },
      body: JSON.stringify(data ?? {}),
    })
    if (response.status === 403)
      return { errors: [{ message: t(locale, 'forms.saveForbidden'), fromServer: true }] }

    const body: unknown = await response.json().catch(() => undefined)
    if (response.ok) {
      const id = readId(body)
      return id === undefined
        ? { errors: [{ message: t(locale, 'forms.noId'), fromServer: true }] }
        : { id }
    }

    const problem = readProblem(body, locale)
    if (problem.length > 0) return { errors: problem }
    return {
      errors: [{
        message: t(locale, response.status === 401 ? 'forms.signInToSave' : 'forms.saveFailed'),
        fromServer: true,
      }],
    }
  } catch {
    return { errors: [{ message: t(locale, 'forms.saveFailed'), fromServer: true }] }
  }
}

export interface FormRendererProps {
  schema: FormSchema
  theme?: ThemeTokens
  /** Initial submission data, e.g. the Business Record a Human Task step shows (#177). */
  initialData?: Record<string, unknown>
  /** Gives the caller the form's current values, for a Human Task save or completion (#177). */
  onReady?: (handle: FormRendererHandle) => void
  /** The Business Record an Attachment field uploads to (#79); absent on an Entry Point start. */
  recordId?: string
  /** The Entry Point start Form's client-generated id, before a record exists (#79, #178). */
  startId?: string
  /** The Entry Point's record Entity, which a start-Form Attachment upload authorizes against. */
  entity?: string
  /** The UI language the Attachment component labels itself in; defaults to the locale. */
  lang?: Locale
  /** Lookup input mappings from the active Release's Lookup Definitions (#159). */
  lookups?: LookupMap
  /** The Human Task this Form is a step of, so Attachment reads are task-pinned (ADR-0059). */
  taskId?: string
}

export interface FormRendererHandle {
  data: () => Record<string, unknown>
  /** True while an Attachment is not ready yet; its field is still empty then. */
  pendingAttachment?: () => boolean
}

export default function FormRenderer({ schema, theme = defaultTheme, initialData, onReady,
  recordId, startId, entity, lang, lookups, taskId }: FormRendererProps) {
  const host = useRef<HTMLDivElement>(null)
  const { locale, dir } = useLocale()
  const localeRef = useRef(locale)
  useEffect(() => { localeRef.current = locale }, [locale])
  const lookupsRef = useRef(lookups)
  useEffect(() => { lookupsRef.current = lookups }, [lookups])
  // A step loads once; the rendered Form.io instance must not be rebuilt by a new callback.
  const initialDataRef = useRef(initialData)
  const onReadyRef = useRef(onReady)
  useEffect(() => { initialDataRef.current = initialData; onReadyRef.current = onReady })

  useEffect(() => {
    enableNoEval()
    registerAttachmentComponent()
    registerLocalisedTextComponent()
    registerAccessibleGridComponent()
    registerLookupComponent()
    registerPluginComponents()
    const entity = typeof schema.entity === 'string' ? schema.entity.trim() : ''
    const dataKeys = inputKeys(schema.components)
    const rules = readRuleSet(schema) ?? []
    let savedId: string | undefined
    let form: WebformInstance | undefined
    let detachRules: (() => void) | undefined
    let cancelled = false

    // Form.io validates first; this hook owns the server write and returns RFC 9457 field
    // errors to Form.io's error display. No Form.io server is involved (ADR-0003).
    const options = formioOptions({
      language: localeRef.current,
      i18n: formioTexts,
      // #79: the Attachment component reads these; Form.io ignores unknown options.
      recordId,
      startId,
      entity,
      taskId,
      lang: lang ?? localeRef.current,
      lookups: lookupsRef.current ?? {},
      submission: { data: displayValues(schema, initialDataRef.current ?? {}) },
      hooks: {
        customValidation: (submission: unknown, done: (errors?: unknown) => void) => {
          savedId = undefined
          const submissionData = typeof submission === 'object' && submission !== null && 'data' in submission
            ? submission.data
            : undefined
          // Form.io adds button keys to the data; send only component keys that are fields.
          const data = typeof submissionData === 'object' && submissionData !== null
            ? Object.fromEntries(Object.entries(submissionData).filter(([key]) => dataKeys.has(key)))
            : {}
          void (async () => {
            if (!entity) {
              done([{ message: t(localeRef.current, 'forms.notBound'), fromServer: true }])
              return
            }
            if (hasPendingAttachment(host.current)) {
              done([{ message: t(localeRef.current, 'attachment.wait'), fromServer: true }])
              return
            }
            const result = await postRecord(entity, submissionValues(schema, data), localeRef.current)
            if ('errors' in result) {
              done(result.errors)
              return
            }
            savedId = result.id
            done()
          })()
        },
      },
    })

    void Formio.createForm(host.current!, withWorkingSubmit(normalizeGridSchema(schema)), options).then((created: unknown) => {
      if (cancelled) {
        const late = created as WebformInstance // library-typed `any`
        late.destroy?.()
        return
      }
      form = created as WebformInstance // library-typed `any`
      // The adapter drives visibility/required/calculations; Form.io does not evaluate
      // Rules and its conditional logic stays outside the Publish subset (ADR-0007).
      detachRules = attachRuleAdapter(form as unknown as RuleFormInstance, schema, rules)
      onReadyRef.current?.({
        data: () => form?.submission?.data ?? form?.getValue?.() ?? {},
        pendingAttachment: () => hasPendingAttachment(host.current),
      })
      form.on?.('submit', () => {
        if (savedId) form?.setAlert?.('success', t(localeRef.current, 'forms.saved').replace('{id}', savedId))
      })
    })
    return () => {
      cancelled = true
      detachRules?.()
      form?.destroy?.()
    }
  }, [schema, recordId, startId, entity, lang])

  return (
    <section
      className="form-area"
      dir={dir}
      lang={locale}
      data-bs-theme={theme.mode}
      data-density={theme.density}
      style={themeVariables(theme)}
    >
      <div ref={host} className="egx-renderer" />
    </section>
  )
}
