// #177: one Human Task step in the Runtime (#176): the pinned Form Version on its Business
// Record, the fields the caller may write, the step's outcomes, save progress, release and
// reassign, and the "Completed, processing" poll until the Worker delivered the resume.
import { useEffect, useMemo, useRef, useState } from 'react'
import FormRenderer, { type FormRendererHandle } from '../forms/FormRenderer'
import type { FormSchema } from '../forms/schema'
import { csrfToken } from '../csrf'
import { useLocale } from '../i18n/LocaleProvider'
import type { StringKey } from '../i18n/strings'
import { Alert, AlertDescription } from '../ui/components/alert'
import { Badge } from '../ui/components/badge'
import { Button } from '../ui/components/button'
import { Card, CardContent, CardHeader, CardTitle } from '../ui/components/card'
import { Input } from '../ui/components/input'
import { Skeleton } from '../ui/components/skeleton'
import { taskFormSchema, taskSubmission } from './taskForm'
import { submissionValues } from '../forms/formValues'
import { taskStateKey } from './taskState'

interface TaskStepInfo {
  id: string
  applicationId: string
  name: string
  revision: number
  state: string
  formKey: string
  formVersion: number
  recordId: string
  allowedOutcomes: string[]
}

export interface TaskStep {
  task: TaskStepInfo
  formSchema: FormSchema
  record: { id: string; entity: string; revision: number; data: Record<string, unknown> }
  allowedOutcomes: string[]
  writableFields: string[]
  processing: boolean
}

export interface TaskScreenProps {
  taskId: string
  /** Present on an Application host; the task link also carries it for a refresh. */
  applicationId?: string
  theme?: import('../forms/themeTokens').ThemeTokens
  onReleased?: () => void
}

const POLL_MS = 2_000
const POLL_LIMIT_MS = 30_000

function problemMessages(body: unknown): string[] {
  if (typeof body !== 'object' || body === null || !('errors' in body)
    || typeof body.errors !== 'object' || body.errors === null)
    return []
  const messages: string[] = []
  for (const value of Object.values(body.errors))
    if (Array.isArray(value)) for (const message of value) if (typeof message === 'string') messages.push(message)
  return messages
}

export default function TaskScreen({ taskId, applicationId, theme, onReleased }: TaskScreenProps) {
  const { t } = useLocale()
  const [step, setStep] = useState<TaskStep | null>(null)
  const [message, setMessage] = useState<StringKey | null>('common.loading')
  const [notice, setNotice] = useState<string | null>(null)
  const [busy, setBusy] = useState(false)
  const [reloads, setReloads] = useState(0)
  const [target, setTarget] = useState<'user' | 'role'>('user')
  const [targetValue, setTargetValue] = useState('')
  const [reason, setReason] = useState('')
  const form = useRef<FormRendererHandle | null>(null)
  const hostApplicationId = applicationId
    ?? new URLSearchParams(location.search).get('applicationId')
    ?? ''
  const url = `/api/tasks/${encodeURIComponent(taskId)}?applicationId=${encodeURIComponent(hostApplicationId)}`

  // FormRenderer recreates the Form when the schema object changes. Keep it stable across a
  // normal Save (which only advances the revision) so the instance keeps the user's input.
  const formSchema = step?.formSchema
  const writableFields = step?.writableFields
  const stepSchema = useMemo(
    () => formSchema && writableFields ? taskFormSchema(formSchema, writableFields) : null,
    [formSchema, writableFields],
  )

  useEffect(() => {
    let active = true
    void (async () => {
      try {
        const response = await fetch(url, { credentials: 'same-origin' })
        if (!active) return
        if (response.status === 401) { setMessage('runtime.signIn'); return }
        if (response.status === 403) { setMessage('runtime.noAccess'); return }
        if (response.status === 404) { setMessage('runtime.taskNotFound'); return }
        if (!response.ok) { setMessage('runtime.openFailed'); return }
        setMessage(null)
        setStep((await response.json()) as TaskStep)
      } catch {
        if (active) setMessage('runtime.openFailed')
      }
    })()
    return () => { active = false }
  }, [url])

  // "Completed, processing" clears when the resume request is Delivered (2 s, up to 30 s).
  useEffect(() => {
    if (step?.task.state !== 'Completed' || !step.processing) return
    let active = true
    const started = Date.now()
    const timer = setInterval(() => {
      if (!active) return
      if (Date.now() - started >= POLL_LIMIT_MS) { clearInterval(timer); return }
      void (async () => {
        try {
          const response = await fetch(url, { credentials: 'same-origin' })
          if (!active || !response.ok) return
          const next = (await response.json()) as TaskStep
          setStep((current) => current ? { ...current, processing: next.processing } : next)
        } catch {
          // The next tick retries while the 30 s window lasts.
        }
      })()
    }, POLL_MS)
    return () => { active = false; clearInterval(timer) }
  }, [step?.task.state, step?.processing, url])

  if (message && step === null)
    return (
      <section aria-live="polite" className="space-y-4">
        <p role="status" className="text-sm text-muted-foreground">{t(message)}</p>
        {message === 'common.loading' && <Skeleton className="h-48 w-full" />}
        {message !== 'common.loading' && message !== 'runtime.signIn' && (
          <Alert variant="destructive"><AlertDescription>{t(message)}</AlertDescription></Alert>
        )}
        {message === 'runtime.signIn' && (
          <Button asChild>
            <a href={`/bff/login?returnUrl=${encodeURIComponent(location.pathname + location.search)}`}>
              {t('common.signIn')}
            </a>
          </Button>
        )}
      </section>
    )
  if (step === null) return null

  const values = () => submissionValues(step.formSchema,
    taskSubmission(form.current?.data() ?? step.record.data ?? {}, step.writableFields), 'null')

  // Checkpoint E3: a stale revision is refused with 409. Say so where the screen shows
  // notices, then replace the Form with the server's newer record (unsaved input is lost).
  const changed = async () => {
    setNotice(t('runtime.taskChanged'))
    try {
      const response = await fetch(url, { credentials: 'same-origin' })
      if (!response.ok) return
      setStep((await response.json()) as TaskStep)
      setReloads((count) => count + 1)
    } catch {
      // The notice stays; the next action tries again.
    }
  }

  const post = async (action: string, body: Record<string, unknown>) => {
    setBusy(true)
    setNotice(null)
    try {
      const response = await fetch(`/api/tasks/${encodeURIComponent(taskId)}/${action}`, {
        method: 'POST',
        credentials: 'same-origin',
        headers: { 'Content-Type': 'application/json', 'X-CSRF-Token': await csrfToken() },
        body: JSON.stringify({ applicationId: step.task.applicationId, revision: step.task.revision, ...body }),
      })
      const payload: unknown = await response.json().catch(() => undefined)
      return { response, payload }
    } finally {
      setBusy(false)
    }
  }

  const save = async () => {
    try {
      const { response, payload } = await post('save', { data: values() })
      if (response.status === 403) { setMessage('runtime.notAllowed'); return }
      if (response.status === 409) { await changed(); return }
      if (!response.ok) {
        setNotice(problemMessages(payload).join(' ') || t('runtime.saveFailed'))
        return
      }
      const revision = (payload as { revision?: number } | undefined)?.revision
      if (typeof revision === 'number')
        setStep((current) => current ? { ...current, task: { ...current.task, revision } } : current)
      setNotice(t('runtime.saved'))
    } catch {
      setNotice(t('runtime.saveFailed'))
    }
  }

  const complete = async (outcome: string) => {
    try {
      const { response, payload } = await post('complete', { outcome, data: values() })
      if (response.status === 403) { setMessage('runtime.notAllowed'); return }
      if (response.status === 409) { await changed(); return }
      if (!response.ok) {
        setNotice(problemMessages(payload).join(' ') || t('runtime.completeFailed'))
        return
      }
      const body = payload as { revision?: number; processing?: boolean } | undefined
      setStep((current) => current ? {
        ...current,
        task: { ...current.task, state: 'Completed', revision: body?.revision ?? current.task.revision },
        processing: body?.processing ?? false,
      } : current)
      setNotice(null)
    } catch {
      setNotice(t('runtime.completeFailed'))
    }
  }

  const release = async () => {
    try {
      const { response } = await post('release', {})
      if (response.status === 403) { setMessage('runtime.notAllowed'); return }
      if (response.status === 409) { await changed(); return }
      if (!response.ok) { setNotice(t('runtime.notAllowed')); return }
      onReleased?.()
    } catch {
      setNotice(t('runtime.notAllowed'))
    }
  }

  const reassign = async () => {
    try {
      const { response } = await post('reassign', {
        ...(target === 'user' ? { assigneeId: targetValue.trim() } : { assignmentRole: targetValue.trim() }),
        reason: reason.trim(),
      })
      if (response.status === 403) { setMessage('runtime.notAllowed'); return }
      if (response.status === 409) { await changed(); return }
      if (!response.ok) { setNotice(t('runtime.reassignFailed')); return }
      setNotice(t('runtime.reassignDone'))
    } catch {
      setNotice(t('runtime.reassignFailed'))
    }
  }

  const completed = step.task.state === 'Completed'
  return (
    <section aria-labelledby="task-title" className="space-y-6">
      <Card>
        <CardHeader className="flex flex-row flex-wrap items-center justify-between gap-3">
          <CardTitle>
            <h2 id="task-title" className="text-xl font-semibold tracking-tight">{step.task.name}</h2>
          </CardTitle>
          <Badge variant="secondary">
            {t('runtime.taskTitle')}: {taskStateKey(step.task.state)
              ? t(taskStateKey(step.task.state)!) : step.task.state}
          </Badge>
        </CardHeader>
        <CardContent className="space-y-4">
          {step.task.state === 'Completed' && step.processing && (
            <Alert>
              <AlertDescription role="status" aria-live="polite">{t('runtime.completedProcessing')}</AlertDescription>
            </Alert>
          )}
          {/* Only a 409 reload changes the key; a normal Save keeps this Form instance. */}
          {stepSchema && (
            <FormRenderer
              key={reloads}
              schema={stepSchema}
              theme={theme}
              initialData={step.record.data}
              recordId={step.task.recordId}
              onReady={(handle) => { form.current = handle }}
            />
          )}
          {notice && (
            <Alert>
              <AlertDescription role="status" aria-live="polite">{notice}</AlertDescription>
            </Alert>
          )}
          <div className="flex flex-wrap gap-2">
            <Button type="button" variant="outline" disabled={busy || completed} onClick={() => void save()}>
              {t('runtime.saveProgress')}
            </Button>
            {step.allowedOutcomes.map((outcome, index) => (
              <Button key={outcome} type="button" variant={index === 0 ? 'default' : 'secondary'}
                disabled={busy || completed}
                onClick={() => void complete(outcome)}>
                {outcome}
              </Button>
            ))}
            {step.task.state === 'Claimed' && (
              <Button type="button" variant="ghost" disabled={busy} onClick={() => void release()}>
                {t('runtime.release')}
              </Button>
            )}
          </div>
        </CardContent>
      </Card>

      <Card>
        <CardHeader>
          <CardTitle>
            <h3 className="text-base font-semibold">{t('runtime.reassign')}</h3>
          </CardTitle>
        </CardHeader>
        <CardContent>
          <fieldset className="grid gap-4 sm:grid-cols-2">
            <legend className="sr-only">{t('runtime.reassign')}</legend>
            <label className="inline-flex min-h-9 items-center gap-2 text-sm font-medium">
              <input type="radio" name="reassign-target" checked={target === 'user'}
                onChange={() => setTarget('user')} className="size-4 accent-primary" /> {t('runtime.reassignUser')}
            </label>
            <label className="inline-flex min-h-9 items-center gap-2 text-sm font-medium">
              <input type="radio" name="reassign-target" checked={target === 'role'}
                onChange={() => setTarget('role')} className="size-4 accent-primary" /> {t('runtime.reassignRole')}
            </label>
            <label className="space-y-1.5 text-sm font-medium">
              <span className="block">{target === 'user' ? t('runtime.reassignUser') : t('runtime.reassignRole')}</span>
              <Input type="text" value={targetValue} onChange={(event) => setTargetValue(event.target.value)} />
            </label>
            <label className="space-y-1.5 text-sm font-medium">
              <span className="block">{t('runtime.reason')}</span>
              <Input type="text" value={reason} onChange={(event) => setReason(event.target.value)} />
            </label>
            <div className="sm:col-span-2">
              <Button type="button" disabled={busy || targetValue.trim() === '' || reason.trim() === ''}
                onClick={() => void reassign()}>
                {t('runtime.reassign')}
              </Button>
            </div>
          </fieldset>
        </CardContent>
      </Card>
    </section>
  )
}
