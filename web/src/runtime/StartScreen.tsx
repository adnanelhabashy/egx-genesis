// #178: the Runtime Start section's Entry Points. The list holds only the Entry Points the
// caller may start (the API filters by the Workflow start permission); choosing one opens its
// Form, and submitting posts it to /api/runtime/entry-points/{key}/start with a client-generated
// startId, so a double-click is one start.
import { useEffect, useRef, useState } from 'react'
import FormRenderer, { type FormRendererHandle } from '../forms/FormRenderer'
import { isFormSchema, type FormSchema } from '../forms/schema'
import { useLocale } from '../i18n/LocaleProvider'
import type { StringKey } from '../i18n/strings'

export type EntryPoint = { key: string; formKey: string; workflowKey: string; recordEntity: string }
export type StartScreenProps = {
  entryPoints: EntryPoint[]
  onStart: (key: string, data: Record<string, unknown>) => Promise<{ startId: string; recordId: string }>
}

type Message = { key: StringKey; detail?: string }

function readContent(body: unknown): string | undefined {
  return typeof body === 'object' && body !== null && 'content' in body
    && typeof body.content === 'string' ? body.content : undefined
}

export function StartScreen({ entryPoints, onStart }: StartScreenProps) {
  const { t } = useLocale()
  const [chosen, setChosen] = useState<EntryPoint | null>(null)
  const [form, setForm] = useState<FormSchema | null>(null)
  const [message, setMessage] = useState<Message | null>(null)
  const [busy, setBusy] = useState(false)
  const values = useRef<FormRendererHandle | null>(null)

  useEffect(() => {
    if (!chosen) return
    let active = true
    void (async () => {
      setForm(null)
      const response = await fetch(`/api/runtime/forms/${encodeURIComponent(chosen.formKey)}`, {
        credentials: 'same-origin',
      })
      if (!active) return
      if (!response.ok) { setMessage({ key: 'runtime.loadFailed', detail: `${response.status}` }); return }
      const content = readContent(await response.json())
      const parsed: unknown = content === undefined ? undefined : JSON.parse(content)
      if (!isFormSchema(parsed)) { setMessage({ key: 'runtime.invalidSchema' }); return }
      setMessage(null)
      setForm(parsed)
    })().catch(() => { if (active) setMessage({ key: 'runtime.loadFailed' }) })
    return () => { active = false }
  }, [chosen])

  const submit = async () => {
    if (!chosen) return
    setBusy(true)
    setMessage(null)
    try {
      const outcome = await onStart(chosen.key, values.current?.data() ?? {})
      setMessage({ key: 'runtime.started', detail: outcome.recordId })
      setChosen(null)
      setForm(null)
    } catch {
      setMessage({ key: 'runtime.startFailed' })
    } finally {
      setBusy(false)
    }
  }

  return (
    <div>
      {entryPoints.length === 0 && <p>{t('runtime.noEntryPoints')}</p>}
      <ul>
        {entryPoints.map((entryPoint) => (
          <li key={entryPoint.key}>
            <button type="button" onClick={() => { setChosen(entryPoint); setMessage(null) }}>
              {entryPoint.key}
            </button>
          </li>
        ))}
      </ul>
      {message && (
        <p role="status" aria-live="polite">
          {t(message.key)}{message.detail ? ` (${message.detail})` : ''}
        </p>
      )}
      {chosen && (
        <section aria-labelledby="start-form-title">
          <h3 id="start-form-title">{chosen.key}</h3>
          {form && (
            <>
              <FormRenderer schema={form} onReady={(handle) => { values.current = handle }} />
              <button type="button" disabled={busy} onClick={() => void submit()}>
                {t('runtime.start')}
              </button>
            </>
          )}
        </section>
      )}
    </div>
  )
}

export default StartScreen
