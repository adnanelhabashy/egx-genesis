// #542: a Form placed on a Page. When the Form belongs to an Entry Point the reader may start,
// submitting starts that Workflow; a Form without an Entry Point saves its Business Record. When
// it has Entry Points but the reader may start none, nothing is offered: saving the record would
// skip the Workflow. The server decides which case applies, and checks every submit again.
import { useEffect, useMemo, useRef, useState } from 'react'
import { ExternalLinkIcon, RotateCcwIcon } from 'lucide-react'
import FormRenderer, { postRecord, type FormRendererHandle } from '../forms/FormRenderer'
import { fieldMessage } from '../forms/fieldMessage'
import { submissionValues } from '../forms/formValues'
import { readLookupMap, type LookupMap } from '../forms/lookup'
import { formFields, isFormSchema, withoutButtons, type FormSchema } from '../forms/schema'
import type { ThemeTokens } from '../forms/themeTokens'
import { useLocale } from '../i18n/LocaleProvider'
import type { StringKey } from '../i18n/strings'
import { Alert, AlertDescription, AlertTitle } from '../ui/components/alert'
import { Button } from '../ui/components/button'
import { Card, CardContent } from '../ui/components/card'
import { Skeleton } from '../ui/components/skeleton'
import { readFormSubmission, type FormSubmission, type FormTarget } from './formSubmission'
import { startEntryPoint, StartRefusedError } from './startError'

interface LoadedForm { schema: FormSchema; lookups: LookupMap; submission: FormSubmission }
interface Problem { field?: string; message: string }

const loadErrors: Record<number, StringKey> = {
  401: 'runtime.signIn', 403: 'runtime.notAllowed', 404: 'runtime.formNotPublished',
}

export default function PageForm({ formKey, theme, onOpenRecord, onSubmitted }: {
  formKey: string
  theme?: ThemeTokens
  onOpenRecord: (entity: string, id: string) => void
  onSubmitted?: (started: boolean) => void
}) {
  const { t, locale } = useLocale()
  const [form, setForm] = useState<LoadedForm | null>(null)
  const [loadError, setLoadError] = useState<StringKey | null>(null)
  // One id per filled-in Form: its Attachments and its start share it, and a double click is one start.
  const [startId, setStartId] = useState(() => crypto.randomUUID())
  const [problems, setProblems] = useState<Problem[]>([])
  const [busy, setBusy] = useState(false)
  const [done, setDone] = useState<{ entity: string; recordId: string; started: boolean } | null>(null)
  const values = useRef<FormRendererHandle | null>(null)
  const result = useRef<HTMLDivElement>(null)

  useEffect(() => {
    let active = true
    void (async () => {
      const response = await fetch(`/api/runtime/forms/${encodeURIComponent(formKey)}`, { credentials: 'same-origin' })
      if (!active) return
      if (!response.ok) { setLoadError(loadErrors[response.status] ?? 'runtime.loadFailed'); return }
      const body: unknown = await response.json()
      const content = typeof body === 'object' && body !== null && 'content' in body ? body.content : undefined
      const schema: unknown = typeof content === 'string' ? JSON.parse(content) : undefined
      const submission = readFormSubmission(body)
      if (!active) return
      if (!isFormSchema(schema) || !submission) { setLoadError('runtime.invalidSchema'); return }
      setForm({ schema: withoutButtons(schema), lookups: readLookupMap(body), submission })
    })().catch(() => { if (active) setLoadError('runtime.loadFailed') })
    return () => { active = false }
  }, [formKey])

  // The button that had the focus is gone; the result takes it, which also announces it.
  useEffect(() => { if (done) result.current?.focus() }, [done])

  const labels = useMemo(
    () => new Map(formFields(form?.schema.components).map((field) => [field.key, field.label])), [form])

  if (loadError)
    return <Alert variant="destructive"><AlertDescription role="status">{t(loadError)}</AlertDescription></Alert>
  if (!form) return <Skeleton className="h-40 w-full" role="status" aria-label={t('common.loading')} />
  if (form.submission.startDenied)
    return <Alert><AlertDescription role="status">{t('runtime.formStartDenied')}</AlertDescription></Alert>

  const { schema, lookups, submission } = form
  const boundEntity = typeof schema.entity === 'string' ? schema.entity.trim() : ''

  const submit = async (target: FormTarget | null) => {
    setBusy(true)
    setProblems([])
    try {
      const data = submissionValues(schema, values.current?.data() ?? {})
      if (target) {
        const started = await startEntryPoint(target.key, data, startId)
        setDone({ entity: target.recordEntity, recordId: started.recordId, started: true })
        onSubmitted?.(true)
        return
      }
      const saved = await postRecord(boundEntity, data, locale)
      if ('id' in saved) {
        setDone({ entity: boundEntity, recordId: saved.id, started: false })
        onSubmitted?.(false)
      } else setProblems(saved.errors.map((error) => ({ field: error.path, message: error.message })))
    } catch (error) {
      if (error instanceof StartRefusedError && error.errors.length > 0) setProblems(error.errors)
      else {
        const denied = error instanceof StartRefusedError && error.status === 403
        setProblems([{ message: t(denied ? 'runtime.formStartDenied' : 'runtime.startFailed') }])
      }
    } finally {
      setBusy(false)
    }
  }

  if (done)
    return (
      <Alert variant="success" ref={result} tabIndex={-1}>
        <AlertTitle>{done.started ? t('runtime.started') : t('forms.saved').replace('{id}', done.recordId)}</AlertTitle>
        <AlertDescription className="mt-3 flex flex-wrap gap-2">
          <Button type="button" size="sm" variant="outline" onClick={() => onOpenRecord(done.entity, done.recordId)}>
            <ExternalLinkIcon className="size-3.5" aria-hidden="true" />
            <span>{t('runtime.openRecord')}</span>
          </Button>
          <Button type="button" size="sm" variant="outline" onClick={() => { setStartId(crypto.randomUUID()); setDone(null) }}>
            <RotateCcwIcon className="size-3.5" aria-hidden="true" />
            <span>{t('runtime.formAgain')}</span>
          </Button>
        </AlertDescription>
      </Alert>
    )

  const targets: (FormTarget | null)[] = submission.entryPoints.length > 0 ? submission.entryPoints : [null]
  return (
    <Card>
      <CardContent className="space-y-4 pt-5">
        <FormRenderer key={startId} schema={schema} theme={theme} lookups={lookups}
          startId={submission.entryPoints.length > 0 ? startId : undefined}
          entity={submission.entryPoints[0]?.recordEntity}
          onReady={(handle) => { values.current = handle }} />
        {problems.length > 0 && (
          <Alert variant="destructive">
            <AlertTitle>{t('runtime.formInvalid')}</AlertTitle>
            <AlertDescription>
              <ul className="list-disc space-y-1 ps-5">
                {problems.map(({ field, message }) => (
                  <li key={`${field}:${message}`}>{field && field !== '$' ? `${labels.get(field) ?? field}: ` : ''}{fieldMessage(locale, message)}</li>
                ))}
              </ul>
            </AlertDescription>
          </Alert>
        )}
        <div className="flex flex-wrap justify-end gap-2 border-t border-border pt-4">
          {/* A Form that several Entry Points use gets one button each, never a silent choice. */}
          {targets.map((target) => (
            <Button key={target?.key ?? ''} type="button" disabled={busy} onClick={() => void submit(target)}>
              {target && targets.length > 1
                ? t('runtime.formSubmitTo').replace('{name}', target.key)
                : t('runtime.formSubmit')}
            </Button>
          ))}
        </div>
      </CardContent>
    </Card>
  )
}
