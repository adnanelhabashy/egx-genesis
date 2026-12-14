// #178: the Runtime Start section's Entry Points. The list holds only the Entry Points the
// caller may start (the API filters by the Workflow start permission); choosing one opens its
// Form, and submitting posts it to /api/runtime/entry-points/{key}/start with a client-generated
// startId, so a double-click is one start.
import { useEffect, useRef, useState } from 'react'
import FormRenderer, { type FormRendererHandle } from '../forms/FormRenderer'
import { formFields, isFormSchema, type FormSchema } from '../forms/schema'
import type { ThemeTokens } from '../forms/themeTokens'
import { useLocale } from '../i18n/LocaleProvider'
import type { StringKey } from '../i18n/strings'
import { submissionValues } from '../forms/formValues'
import { Alert, AlertDescription, AlertTitle } from '../ui/components/alert'
import { Button } from '../ui/components/button'
import { Skeleton } from '../ui/components/skeleton'
import { StartRefusedError, type StartFieldError } from './startError'

export type EntryPoint = { key: string; formKey: string; workflowKey: string; recordEntity: string }
export type StartScreenProps = {
  entryPoints: EntryPoint[]
  theme?: ThemeTokens
  onStart: (key: string, data: Record<string, unknown>, startId: string)
    => Promise<{ startId: string; recordId: string }>
}

type Message = { key: StringKey; detail?: string }

function readContent(body: unknown): string | undefined {
  return typeof body === 'object' && body !== null && 'content' in body
    && typeof body.content === 'string' ? body.content : undefined
}

export function StartScreen({ entryPoints, theme, onStart }: StartScreenProps) {
  const { t } = useLocale()
  const [chosen, setChosen] = useState<EntryPoint | null>(null)
  const [form, setForm] = useState<FormSchema | null>(null)
  // #79: the start id is minted when the Entry Point is chosen, so an Attachment uploaded
  // from the Form and the started Workflow share it (a double-click is still one start).
  const [startId, setStartId] = useState<string | null>(null)
  const [message, setMessage] = useState<Message | null>(null)
  const [fieldErrors, setFieldErrors] = useState<StartFieldError[]>([])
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
    if (!chosen || !form) return
    setBusy(true)
    setMessage(null)
    setFieldErrors([])
    try {
      const outcome = await onStart(chosen.key,
        submissionValues(form, values.current?.data() ?? {}), startId ?? crypto.randomUUID())
      setMessage({ key: 'runtime.started', detail: outcome.recordId })
      setChosen(null)
      setForm(null)
      setStartId(null)
    } catch (error) {
      if (error instanceof StartRefusedError && error.errors.length > 0) setFieldErrors(error.errors)
      else setMessage({ key: 'runtime.startFailed' })
    } finally {
      setBusy(false)
    }
  }

  const labels = new Map(formFields(form?.components).map((field) => [field.key, field.label]))

  return (
    <div className="space-y-4">
      {entryPoints.length === 0 && <p className="text-sm text-muted-foreground">{t('runtime.noEntryPoints')}</p>}
      <ul className="grid gap-3 sm:grid-cols-2 lg:grid-cols-3">
        {entryPoints.map((entryPoint) => (
          <li key={entryPoint.key}>
            <Button
              type="button"
              variant={chosen?.key === entryPoint.key ? 'default' : 'outline'}
              className="h-auto min-h-12 w-full justify-start whitespace-normal py-3 text-start"
              aria-pressed={chosen?.key === entryPoint.key}
              onClick={() => {
                setChosen(entryPoint)
                setStartId(crypto.randomUUID())
                setMessage(null)
                setFieldErrors([])
              }}
            >
              {entryPoint.key}
            </Button>
          </li>
        ))}
      </ul>
      {message && (
        <Alert variant={message.key === 'runtime.startFailed' ? 'destructive' : 'default'}>
          <AlertDescription role="status" aria-live="polite">
            {t(message.key)}{message.detail ? ` (${message.detail})` : ''}
          </AlertDescription>
        </Alert>
      )}
      {fieldErrors.length > 0 && (
        <Alert variant="destructive">
          <AlertTitle>{t('runtime.startInvalid')}</AlertTitle>
          <AlertDescription>
            <ul className="list-disc space-y-1 ps-5">
              {fieldErrors.map((error) => (
                <li key={`${error.field}:${error.message}`}>
                  {labels.get(error.field) ?? error.field}: {error.message}
                </li>
              ))}
            </ul>
          </AlertDescription>
        </Alert>
      )}
      {chosen && (
        <section aria-labelledby="start-form-title" className="space-y-4">
          <h3 id="start-form-title" className="text-lg font-semibold">{chosen.key}</h3>
          {form === null && <Skeleton className="h-40 w-full" />}
          {form && (
            <>
              <FormRenderer schema={form} theme={theme} startId={startId ?? undefined}
                entity={chosen.recordEntity}
                onReady={(handle) => { values.current = handle }} />
              <Button type="button" disabled={busy} onClick={() => void submit()}>
                {t('runtime.start')}
              </Button>
            </>
          )}
        </section>
      )}
    </div>
  )
}

export default StartScreen
