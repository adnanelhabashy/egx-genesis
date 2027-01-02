// #177: one Human Task step in the Runtime (#176): the pinned Form Version on its Business
// Record, the fields the caller may write, the step's outcomes, save progress, release and
// reassign, and the "Completed, processing" poll until the Worker delivered the resume.
import { useCallback, useEffect, useMemo, useRef, useState } from 'react'
import { CheckCircle2Icon, FileTextIcon, InfoIcon, RotateCcwIcon, SaveIcon } from 'lucide-react'
import { csrfToken } from '../csrf'
import FormRenderer, { type FormRendererHandle } from '../forms/FormRenderer'
import { fieldMessage } from '../forms/fieldMessage'
import { submissionValues } from '../forms/formValues'
import type { FormSchema } from '../forms/schema'
import type { ThemeTokens } from '../forms/themeTokens'
import { useLocale } from '../i18n/LocaleProvider'
import type { StringKey } from '../i18n/strings'
import { Alert, AlertDescription } from '../ui/components/alert'
import { Badge } from '../ui/components/badge'
import {
  Breadcrumb,
  BreadcrumbItem,
  BreadcrumbLink,
  BreadcrumbList,
  BreadcrumbPage,
  BreadcrumbSeparator,
} from '../ui/components/breadcrumb'
import { Button } from '../ui/components/button'
import { Card, CardContent, CardFooter, CardHeader, CardTitle } from '../ui/components/card'
import { Skeleton } from '../ui/components/skeleton'
import { StatusBadge, taskStateTone } from '../ui/components/status-badge'
import { Textarea } from '../ui/components/textarea'
import SignatureStep, {
  type SignatureInfo,
  type SignatureState,
  type SignatureSubmission,
} from './SignatureStep'
import { taskFormSchema, taskSubmission } from './taskForm'
import { TaskReassignCard } from './TaskReassignCard'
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
  commentRequiredOutcomes?: string[]
  signature?: SignatureInfo | null
}

export interface TaskPreviousCompletion {
  outcome: string
  comment: string | null
}

export interface TaskStep {
  task: TaskStepInfo
  formSchema: FormSchema
  record: { id: string; entity: string; revision: number; data: Record<string, unknown> }
  allowedOutcomes: string[]
  commentRequiredOutcomes?: string[]
  writableFields: string[]
  previousCompletion?: TaskPreviousCompletion | null
  processing: boolean
  signature?: SignatureInfo | null
  signatureState?: SignatureState | null
}

export interface TaskScreenProps {
  taskId: string
  /** Present on an Application host; the task link also carries it for a refresh. */
  applicationId?: string
  theme?: ThemeTokens
  onReleased?: () => void
}

const POLL_MS = 2_000
const POLL_LIMIT_MS = 30_000

/** "ReturnToSubmitter" reads as "Return to submitter"; one-word outcomes are unchanged. */
function outcomeLabel(outcome: string): string {
  const words = outcome.replace(/([a-z0-9])([A-Z])/g, '$1 $2').split(' ')
  return [words[0], ...words.slice(1).map((word) => word.toLowerCase())].join(' ')
}

function problemMessages(body: unknown): string[] {
  if (typeof body !== 'object' || body === null || !('errors' in body)
    || typeof body.errors !== 'object' || body.errors === null)
    return []
  const messages: string[] = []
  for (const value of Object.values(body.errors))
    if (Array.isArray(value)) for (const message of value) if (typeof message === 'string') messages.push(message)
  return messages
}

// T8: server signature refusals map to localized messages; the task stays open.
function signatureErrorKey(error: string | undefined): StringKey {
  switch (error) {
    case 'signature_non_pdf': return 'signature.nonPdfServer'
    case 'signature_method_not_allowed': return 'signature.methodNotAllowed'
    case 'signature_image_not_found': return 'signature.imageNotFound'
    case 'signature_placement_invalid': return 'signature.placementInvalid'
    case 'signature_required': return 'signature.required'
    case 'signature_image_invalid': return 'signature.imageInvalid'
    case 'signature_field_hidden': return 'signature.hidden'
    case 'signature_field_missing': return 'signature.missing'
    case 'document_store_unavailable': return 'signature.unavailable'
    default: return 'signature.refused'
  }
}

export default function TaskScreen({ taskId, applicationId, theme, onReleased }: TaskScreenProps) {
  const { t, locale } = useLocale()
  const [step, setStep] = useState<TaskStep | null>(null)
  const [comment, setComment] = useState('')
  const [message, setMessage] = useState<StringKey | null>('common.loading')
  const [notice, setNotice] = useState<string | null>(null)
  const [busy, setBusy] = useState(false)
  const [reloads, setReloads] = useState(0)
  const [signatureSubmission, setSignatureSubmission] = useState<SignatureSubmission | null>(null)
  const onSignatureChange = useCallback((submission: SignatureSubmission | null) => {
    setSignatureSubmission(submission)
  }, [])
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
        {message === 'common.loading' && <Skeleton className="h-56 w-full" />}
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

  // submissionValues runs before taskSubmission: an absent writable cell on a stored row
  // becomes null, then taskSubmission drops every cell this step cannot write (including
  // hidden/read-only cells), so only explicit writable clears reach the server.
  const values = () => taskSubmission(
    submissionValues(step.formSchema, form.current?.data() ?? step.record.data ?? {}, 'null'),
    step.writableFields)

  // Checkpoint E3: a stale revision is refused with 409. Say so where the screen shows
  // notices, then replace the Form with the server's newer record (unsaved input is lost).
  const changed = async () => {
    setNotice(t('runtime.taskChanged'))
    try {
      const response = await fetch(url, { credentials: 'same-origin' })
      if (!response.ok) return
      setStep((await response.json()) as TaskStep)
      setSignatureSubmission(null)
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

  // An Attachment that is not ready yet has no value, so sending now would drop the file.
  const attachmentPending = () => {
    if (!form.current?.pendingAttachment?.()) return false
    setNotice(t('attachment.wait'))
    return true
  }

  const save = async () => {
    if (attachmentPending()) return
    try {
      const { response, payload } = await post('save', { data: values() })
      if (response.status === 403) { setMessage('runtime.notAllowed'); return }
      if (response.status === 409) { await changed(); return }
      if (!response.ok) {
        setNotice(problemMessages(payload).map((text) => fieldMessage(locale, text)).join(' ') || t('runtime.saveFailed'))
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

  const commentRequiredOutcomes = step.commentRequiredOutcomes ?? step.task.commentRequiredOutcomes ?? []

  const signatureInfo = step.signature ?? step.task.signature ?? null
  const signatureEnabled = signatureInfo?.enabled === true
  const signsOutcome = (outcome: string) => signatureEnabled
    && outcome !== 'Reject' && outcome !== 'Return'
  const signatureReady = step.signatureState?.state === 'ready' && signatureSubmission !== null
    && Boolean(signatureSubmission.intentId)

  const complete = async (outcome: string) => {
    if (attachmentPending()) return
    if (commentRequiredOutcomes.includes(outcome) && comment.trim() === '') {
      setNotice(t('runtime.commentRequired'))
      return
    }
    if (signsOutcome(outcome)) {
      if (step.signatureState?.state !== 'ready') { setNotice(t('signature.notReady')); return }
      if (signatureSubmission === null || !signatureSubmission.intentId) {
        setNotice(t('signature.required'))
        return
      }
    }
    const completionBody: Record<string, unknown> = { outcome, data: values(), comment }
    if (signsOutcome(outcome) && signatureSubmission !== null)
      completionBody.signature = signatureSubmission
    try {
      const { response, payload } = await post('complete', completionBody)
      if (response.status === 403) { setMessage('runtime.notAllowed'); return }
      if (response.status === 409) { await changed(); return }
      if (!response.ok) {
        const error = (payload as { error?: string } | undefined)?.error
        if (error === 'comment_required') { setNotice(t('runtime.commentRequired')); return }
        if (error === 'comment_too_long') { setNotice(t('runtime.commentTooLong')); return }
        if (error?.startsWith('signature_') || error === 'document_store_unavailable') {
          setNotice(t(signatureErrorKey(error)))
          return
        }
        setNotice(problemMessages(payload).map((text) => fieldMessage(locale, text)).join(' ') || t('runtime.completeFailed'))
        return
      }
      const body = payload as { revision?: number; processing?: boolean } | undefined
      setStep((current) => current ? {
        ...current,
        task: { ...current.task, state: 'Completed', revision: body?.revision ?? current.task.revision },
        processing: body?.processing ?? false,
        signatureState: signsOutcome(outcome) && current.signatureState
          ? { ...current.signatureState, state: 'signed' }
          : current.signatureState,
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

  const reassign = async (target: { assigneeId?: string; assignmentRole?: string; reason: string }) => {
    try {
      const { response, payload } = await post('reassign', target)
      if (response.status === 403) { setMessage('runtime.notAllowed'); return false }
      if (response.status === 409) { await changed(); return false }
      if (!response.ok) { setNotice(t('runtime.reassignFailed')); return false }
      const revision = (payload as { revision?: number } | undefined)?.revision
      if (typeof revision === 'number')
        setStep((current) => current ? { ...current, task: { ...current.task, revision } } : current)
      setNotice(t('runtime.reassignDone'))
      return true
    } catch {
      setNotice(t('runtime.reassignFailed'))
      return false
    }
  }

  const completed = step.task.state === 'Completed'
  const stateLabel = taskStateKey(step.task.state) ? t(taskStateKey(step.task.state)!) : step.task.state
  const stateTone = taskStateTone(step.task.state)

  return (
    <section aria-labelledby="task-title" className="space-y-6">
      <header className="space-y-2 border-b border-border pb-4">
        <Breadcrumb>
          <BreadcrumbList>
            <BreadcrumbItem>
              <BreadcrumbLink href="/tasks">{t('runtime.myTasks')}</BreadcrumbLink>
            </BreadcrumbItem>
            <BreadcrumbSeparator />
            <BreadcrumbItem>
              <BreadcrumbPage>{step.task.name}</BreadcrumbPage>
            </BreadcrumbItem>
          </BreadcrumbList>
        </Breadcrumb>
        <div className="flex flex-wrap items-baseline justify-between gap-3">
          <h2 id="task-title" className="text-2xl font-semibold tracking-tight text-foreground">
            {step.task.name}
          </h2>
          <StatusBadge tone={stateTone.tone} icon={stateTone.icon} className="shrink-0">
            {t('runtime.taskTitle')}: {stateLabel}
          </StatusBadge>
        </div>
      </header>

      {step.task.state === 'Completed' && step.processing && (
        <Alert variant="info">
          <AlertDescription role="status" aria-live="polite">{t('runtime.completedProcessing')}</AlertDescription>
        </Alert>
      )}

      {step.previousCompletion && (
        <Alert variant="info">
          <AlertDescription>
            <p className="font-medium">
              {t('runtime.previousStepOutcome')}: {outcomeLabel(step.previousCompletion.outcome)}
            </p>
            {step.previousCompletion.comment && (
              <p dir="auto" className="mt-1 whitespace-pre-wrap break-words">
                {t('runtime.previousStepComment')}: {step.previousCompletion.comment}
              </p>
            )}
          </AlertDescription>
        </Alert>
      )}

      {notice && (
        <Alert variant={notice === t('runtime.saved') || notice === t('runtime.reassignDone') ? 'success' : 'warning'}>
          <AlertDescription role="status" aria-live="polite">{notice}</AlertDescription>
        </Alert>
      )}

      <div className="grid gap-6 lg:grid-cols-[minmax(0,1fr)_21rem] lg:items-stretch">
        <Card className="flex h-full flex-col gap-0 overflow-hidden py-0">
          <CardHeader className="flex flex-row items-center justify-between gap-3 border-b border-border px-6 py-4">
            <CardTitle className="flex items-center gap-2 text-sm font-semibold text-foreground">
              <FileTextIcon className="size-4 shrink-0 text-primary" aria-hidden="true" />
              <span>{step.record.entity}</span>
            </CardTitle>
            <Badge variant="outline" className="egx-tabular shrink-0">
              v{step.task.formVersion}
            </Badge>
          </CardHeader>

          <CardContent className="flex-1 p-6">
            {/* Only a 409 reload changes the key; a normal Save keeps this Form instance. */}
            {stepSchema && (
              <FormRenderer
                key={reloads}
                schema={stepSchema}
                theme={theme}
                initialData={step.record.data}
                recordId={step.task.recordId}
                taskId={taskId}
                onReady={(handle) => { form.current = handle }}
              />
            )}
            {signatureEnabled && signatureInfo && step.signatureState && (
              <div className="mt-6">
                {completed ? (
                  step.signatureState.state === 'signed' ? (
                    <Alert variant="success">
                      <AlertDescription>
                        <p>{t('signature.signedInfo')}</p>
                        <a
                          className="mt-1 inline-block text-primary underline-offset-4 hover:underline"
                          href={`/api/tasks/${encodeURIComponent(taskId)}/signed-copy?applicationId=${encodeURIComponent(step.task.applicationId)}`}
                        >
                          {t('signature.signedCopy')}
                        </a>
                      </AlertDescription>
                    </Alert>
                  ) : null
                ) : (
                  <SignatureStep
                    key={`${taskId}:${step.task.revision}:${reloads}`}
                    taskId={taskId}
                    applicationId={step.task.applicationId}
                    signature={signatureInfo}
                    state={step.signatureState}
                    onChange={onSignatureChange}
                  />
                )}
              </div>
            )}
            <div className="mt-6 space-y-2">
              <div className="flex items-center gap-1">
                <label htmlFor="outcome-comment" className="block text-sm font-medium text-foreground">
                  {t('runtime.outcomeComment')}
                </label>
                {commentRequiredOutcomes.length > 0 && (
                  <span aria-hidden="true" className="text-destructive">*</span>
                )}
              </div>
              <Textarea
                id="outcome-comment"
                value={comment}
                onChange={(event) => setComment(event.target.value)}
                disabled={busy || completed}
                aria-required={commentRequiredOutcomes.length > 0}
                rows={3}
                dir="auto"
              />
            </div>
          </CardContent>

          <CardFooter className="flex flex-wrap items-center justify-between gap-3 border-t border-border bg-muted/25 px-6 py-4 max-md:sticky max-md:bottom-0 max-md:z-20 max-md:bg-card/95 max-md:shadow-[var(--shadow-elevated)] max-md:backdrop-blur-md">
            <div className="flex flex-wrap items-center gap-2">
              <Button
                type="button"
                variant="outline"
                loading={busy}
                disabled={busy || completed}
                onClick={() => void save()}
                className="max-md:min-h-11"
              >
                <SaveIcon className="size-4" aria-hidden="true" />
                <span>{t('runtime.saveProgress')}</span>
              </Button>
              {step.task.state === 'Claimed' && (
                <Button
                  type="button"
                  variant="ghost"
                  disabled={busy}
                  onClick={() => void release()}
                  className="max-md:min-h-11"
                >
                  <RotateCcwIcon className="size-4" aria-hidden="true" />
                  <span>{t('runtime.release')}</span>
                </Button>
              )}
            </div>
            <div className="flex flex-wrap items-center gap-3">
              {step.allowedOutcomes.map((outcome, index) => {
                const needsSignature = signsOutcome(outcome)
                const blockedBySignature = needsSignature && !signatureReady
                return (
                  <Button
                    key={outcome}
                    type="button"
                    variant={index === 0 ? 'default' : 'secondary'}
                    disabled={busy || completed || blockedBySignature}
                    title={needsSignature && !signatureReady
                      ? t(step.signatureState?.state !== 'ready' ? 'signature.notReady' : 'signature.required')
                      : undefined}
                    onClick={() => void complete(outcome)}
                    className="max-md:min-h-11"
                  >
                    {index === 0 && <CheckCircle2Icon className="size-4" aria-hidden="true" />}
                    <span>{outcomeLabel(outcome)}</span>{' '}
                    {commentRequiredOutcomes.includes(outcome) && (
                      <span className="text-xs font-normal opacity-80">
                        ({t('runtime.commentRequiredMarker')})
                      </span>
                    )}
                    {needsSignature && (
                      <span className="sr-only"> {t('signature.required')}</span>
                    )}
                  </Button>
                )
              })}
            </div>
          </CardFooter>
        </Card>

        <aside className="flex h-full flex-col gap-6">
          <Card className="gap-0 py-0">
            <CardHeader className="flex flex-row items-center gap-2 border-b border-border px-6 py-4">
              <InfoIcon className="size-4 shrink-0 text-primary" aria-hidden="true" />
              <CardTitle>
                <h3 className="text-sm font-semibold">{t('runtime.taskContext')}</h3>
              </CardTitle>
            </CardHeader>
            <CardContent className="p-6">
              <dl className="divide-y divide-border text-sm">
                <div className="flex items-center justify-between gap-3 pb-3">
                  <dt className="text-muted-foreground">{t('runtime.formVersionLabel')}</dt>
                  <dd className="egx-tabular font-medium text-foreground">
                    {step.task.formKey} · v{step.task.formVersion}
                  </dd>
                </div>
                <div className="flex items-center justify-between gap-3 py-3">
                  <dt className="text-muted-foreground">{t('runtime.revisionLabel')}</dt>
                  <dd className="egx-tabular font-medium text-foreground">r{step.task.revision}</dd>
                </div>
                <div className="flex items-center justify-between gap-3 pt-3">
                  <dt className="text-muted-foreground">{t('runtime.recordIdLabel')}</dt>
                  <dd className="egx-brand max-w-44 truncate font-mono text-xs text-foreground">
                    <a
                      href={`/records/${encodeURIComponent(step.record.entity)}/${encodeURIComponent(step.task.recordId)}`}
                      title={step.task.recordId}
                      className="text-primary underline-offset-4 hover:underline"
                    >
                      {step.task.recordId}
                    </a>
                  </dd>
                </div>
              </dl>
            </CardContent>
          </Card>

          <TaskReassignCard
            taskId={taskId}
            applicationId={step.task.applicationId}
            busy={busy}
            completed={completed}
            onReassign={reassign}
          />
        </aside>
      </div>
    </section>
  )
}
