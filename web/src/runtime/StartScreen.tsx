// #178: the Runtime Start section's Entry Points. The list holds only the Entry Points the
// caller may start (the API filters by the Workflow start permission); choosing one opens its
// Form, and submitting posts it to /api/runtime/entry-points/{key}/start with a client-generated
// startId, so a double-click is one start.
import { useEffect, useRef, useState } from 'react'
import { ArrowRightIcon, CompassIcon, PlayCircleIcon } from 'lucide-react'
import FormRenderer, { type FormRendererHandle } from '../forms/FormRenderer'
import { readLookupMap, type LookupMap } from '../forms/lookup'
import { formFields, isFormSchema, withoutButtons, type FormSchema } from '../forms/schema'
import type { ThemeTokens } from '../forms/themeTokens'
import { useLocale } from '../i18n/LocaleProvider'
import type { StringKey } from '../i18n/strings'
import { fieldMessage } from '../forms/fieldMessage'
import { submissionValues } from '../forms/formValues'
import { Alert, AlertDescription, AlertTitle } from '../ui/components/alert'
import { Button } from '../ui/components/button'
import { Card, CardContent, CardHeader, CardTitle } from '../ui/components/card'
import { EmptyState } from '../ui/components/page-header'
import { Skeleton } from '../ui/components/skeleton'
import { cn } from '../ui/lib/utils'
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
  const { t, locale } = useLocale()
  const [chosen, setChosen] = useState<EntryPoint | null>(null)
  const [form, setForm] = useState<FormSchema | null>(null)
  const [lookups, setLookups] = useState<LookupMap>({})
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
      const body: unknown = await response.json()
      const content = readContent(body)
      const parsed: unknown = content === undefined ? undefined : JSON.parse(content)
      if (!isFormSchema(parsed)) { setMessage({ key: 'runtime.invalidSchema' }); return }
      setMessage(null)
      setLookups(readLookupMap(body))
      // The Form's own Submit button would save the record without starting the Workflow (#542).
      setForm(withoutButtons(parsed))
    })().catch(() => { if (active) setMessage({ key: 'runtime.loadFailed' }) })
    return () => { active = false }
  }, [chosen])

  const submit = async () => {
    if (!chosen || !form) return
    if (values.current?.pendingAttachment?.()) { setMessage({ key: 'attachment.wait' }); return }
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
    <div className="space-y-5">
      {entryPoints.length === 0 && (
        <EmptyState
          icon={<CompassIcon className="size-6" aria-hidden="true" />}
          title={t('runtime.noEntryPoints')}
        />
      )}
      {entryPoints.length > 0 && (
        <ul className="grid gap-3 sm:grid-cols-2 lg:grid-cols-3">
          {entryPoints.map((entryPoint) => {
            const active = chosen?.key === entryPoint.key
            return (
              <li key={entryPoint.key}>
                <button
                  type="button"
                  aria-pressed={active}
                  onClick={() => {
                    setChosen(entryPoint)
                    setStartId(crypto.randomUUID())
                    setMessage(null)
                    setFieldErrors([])
                  }}
                  className={cn(
                    'group flex min-h-16 w-full items-center justify-between gap-3 rounded-xl border px-4 py-3.5 text-start',
                    'shadow-[var(--shadow-xs)] transition-[border-color,background-color,box-shadow,transform] duration-150',
                    'hover:-translate-y-0.5 hover:border-[var(--primary-border)] hover:shadow-[var(--shadow-card)]',
                    'focus-visible:outline-none focus-visible:ring-[3px] focus-visible:ring-[var(--ring-soft)]',
                    active
                      ? 'border-primary bg-[var(--primary-soft)] text-primary ring-1 ring-primary/20'
                      : 'border-border bg-card text-card-foreground',
                  )}
                >
                  <span className="flex min-w-0 items-center gap-3">
                    <span
                      aria-hidden="true"
                      className={cn(
                        'flex size-9 shrink-0 items-center justify-center rounded-lg border',
                        active
                          ? 'border-primary/30 bg-primary text-primary-foreground'
                          : 'border-[var(--primary-border)] bg-[var(--primary-soft)] text-primary',
                      )}
                    >
                      <PlayCircleIcon className="size-4" />
                    </span>
                    <span className="min-w-0">
                      <span className="block truncate text-sm font-semibold">{entryPoint.key}</span>
                      <span aria-hidden="true" className="block truncate text-xs text-muted-foreground">
                        {entryPoint.recordEntity}
                      </span>
                    </span>
                  </span>
                  <ArrowRightIcon
                    aria-hidden="true"
                    className="size-4 shrink-0 text-muted-foreground transition-transform duration-150 group-hover:translate-x-0.5 group-hover:text-primary rtl:rotate-180 rtl:group-hover:-translate-x-0.5"
                  />
                </button>
              </li>
            )
          })}
        </ul>
      )}
      {message && (
        <Alert variant={message.key === 'runtime.startFailed' ? 'destructive'
          : message.key === 'attachment.wait' ? 'warning' : 'success'}>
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
                  {labels.get(error.field) ?? error.field}: {fieldMessage(locale, error.message)}
                </li>
              ))}
            </ul>
          </AlertDescription>
        </Alert>
      )}
      {chosen && (
        <Card>
          <CardHeader className="border-b border-border pb-4">
            <CardTitle>
              <h3 id="start-form-title" className="text-lg font-semibold tracking-tight">{chosen.key}</h3>
            </CardTitle>
          </CardHeader>
          <CardContent className="space-y-4 pt-5" aria-labelledby="start-form-title">
            {form === null && <Skeleton className="h-40 w-full" />}
            {form && (
              <>
                <FormRenderer schema={form} theme={theme} startId={startId ?? undefined}
                  entity={chosen.recordEntity} lookups={lookups}
                  onReady={(handle) => { values.current = handle }} />
                <div className="flex justify-end border-t border-border pt-4">
                  <Button type="button" loading={busy} disabled={busy} onClick={() => void submit()}>
                    {t('runtime.start')}
                  </Button>
                </div>
              </>
            )}
          </CardContent>
        </Card>
      )}
    </div>
  )
}

export default StartScreen
