import { useEffect, useState } from 'react'
import {
  CheckCircle2Icon,
  ClockIcon,
  GitCompareArrowsIcon,
  RotateCcwIcon,
  SendIcon,
  UploadCloudIcon,
} from 'lucide-react'
import { csrfToken } from '../csrf'
import { languageInfo, t } from '../i18n/strings'
import { Alert, AlertDescription } from '../ui/components/alert'
import { Badge } from '../ui/components/badge'
import { Button } from '../ui/components/button'
import { Card, CardContent, CardHeader, CardTitle } from '../ui/components/card'
import { EmptyState, PageHeader } from '../ui/components/page-header'
import { Skeleton } from '../ui/components/skeleton'
import { StatusBadge } from '../ui/components/status-badge'
import { Textarea } from '../ui/components/textarea'
import { visible, workflowChanges, type Change } from './workflowChanges'

export type ReviewScreenProps = {
  application: string
  lang: 'ar' | 'en'
}

interface ReviewDefinition {
  kind: string
  key: string
  name: string
  draft: string | null
  active: string | null
}

interface ReviewReturn {
  kind: string
  key: string
  note: string
  returnedBy: string
  returnedAt: string
}

interface ReviewState {
  role: string
  definitions: ReviewDefinition[]
  returns: ReviewReturn[]
  submittedBy: string | null
  submittedAt: string | null
  workflowsUnavailable: boolean
}

function isObject(value: unknown): value is Record<string, unknown> {
  return typeof value === 'object' && value !== null && !Array.isArray(value)
}

function parse(json: string | null): unknown {
  if (json === null) return null
  try {
    return JSON.parse(json)
  } catch {
    return null
  }
}

function readReview(body: unknown): ReviewState | null {
  if (!isObject(body) || typeof body.role !== 'string'
    || !Array.isArray(body.definitions) || !Array.isArray(body.returns))
    return null
  return {
    role: body.role,
    definitions: body.definitions.filter(isObject).flatMap((definition) =>
      typeof definition.kind === 'string' && typeof definition.key === 'string'
        ? [{
            kind: definition.kind,
            key: definition.key,
            name: typeof definition.name === 'string' && definition.name ? definition.name : definition.key,
            draft: typeof definition.draft === 'string' ? definition.draft : null,
            active: typeof definition.active === 'string' ? definition.active : null,
          }]
        : []),
    returns: body.returns.filter(isObject).flatMap((entry) =>
      typeof entry.kind === 'string' && typeof entry.key === 'string' && typeof entry.note === 'string'
        ? [{
            kind: entry.kind,
            key: entry.key,
            note: entry.note,
            returnedBy: typeof entry.returnedBy === 'string' ? entry.returnedBy : '',
            returnedAt: typeof entry.returnedAt === 'string' ? entry.returnedAt : '',
          }]
        : []),
    submittedBy: typeof body.submittedBy === 'string' ? body.submittedBy : null,
    submittedAt: typeof body.submittedAt === 'string' ? body.submittedAt : null,
    workflowsUnavailable: body.workflowsUnavailable === true,
  }
}

// Data Model fields, Form components and RolePermissions rows are keyed collections; a
// change is named by the key, so a Reviewer reads it without comparing JSON by eye.
function keyedChanges(active: unknown, draft: unknown, listKey: string, itemKey: string): string[] {
  const items = (value: unknown): Map<string, unknown> | null => {
    if (!isObject(value) || !Array.isArray(value[listKey])) return null
    const map = new Map<string, unknown>()
    for (const item of value[listKey]) {
      if (!isObject(item) || typeof item[itemKey] !== 'string') continue
      map.set(item[itemKey] as string, item)
    }
    return map
  }
  const before = items(active)
  const after = items(draft)
  if (before === null && after === null) return []
  const changes: string[] = []
  for (const key of new Set([...(before?.keys() ?? []), ...(after?.keys() ?? [])])) {
    if (!before?.has(key) || !after?.has(key) || JSON.stringify(before.get(key)) !== JSON.stringify(after.get(key)))
      changes.push(`${listKey}.${key}`)
  }
  return changes.sort()
}

function permissionChanges(active: unknown, draft: unknown): string[] {
  const permissions = (value: unknown): Set<string> => {
    const set = new Set<string>()
    if (!isObject(value) || !Array.isArray(value.permissions)) return set
    for (const permission of value.permissions) {
      if (!isObject(permission) || typeof permission.action !== 'string'
        || typeof permission.entity !== 'string') continue
      const field = typeof permission.field === 'string' && permission.field ? `.${permission.field}` : ''
      set.add(`${permission.entity}:${permission.action}${field}`)
    }
    return set
  }
  const before = permissions(active)
  const after = permissions(draft)
  const changes = [...new Set([...before, ...after])]
    .filter((permission) => !before.has(permission) || !after.has(permission))
    .sort()
    .map((permission) => `permissions.${permission}`)
  if ((isObject(active) && active.partnerRole === true)
    !== (isObject(draft) && draft.partnerRole === true)) changes.push('partnerRole')
  return changes
}

function changesOf(definition: ReviewDefinition): Change[] {
  if (definition.kind === 'Workflow') return workflowChanges(parse(definition.active), parse(definition.draft))
  return changedPaths(definition).map((path) => ({ path }))
}

function changedPaths(definition: ReviewDefinition): string[] {
  const active = parse(definition.active)
  const draft = parse(definition.draft)
  if (JSON.stringify(active) === JSON.stringify(draft)) return []
  switch (definition.kind) {
    case 'DataModel':
      return keyedChanges(active, draft, 'fields', 'name')
    case 'Form':
      return keyedChanges(active, draft, 'components', 'key')
    case 'RolePermissions':
      return permissionChanges(active, draft)
    default:
      return ['content']
  }
}

function opensToNobody(definition: ReviewDefinition): boolean {
  const draft = parse(definition.draft)
  return definition.kind === 'Page' && isObject(draft) && !(Array.isArray(draft.roles) && draft.roles.length > 0)
}

function problemErrors(body: unknown): string[] {
  if (!isObject(body) || !Array.isArray(body.errors)) return []
  return body.errors.flatMap((error) => typeof error === 'string' ? [error]
    : isObject(error) && typeof error.message === 'string' ? [error.message] : [])
}

/** The server's reasons for a refusal that names no Definition. */
function refusalReasons(body: unknown): string[] {
  const errors = problemErrors(body)
  if (errors.length > 0 || !isObject(body)) return errors
  return [body.message, body.detail].filter((text): text is string => typeof text === 'string').slice(0, 1)
}

function rowId(definition: { kind: string; key: string }): string {
  return `${definition.kind}/${definition.key}`
}

function ChangeItem({ change, lang }: { change: Change; lang: 'ar' | 'en' }) {
  const values = ([['review.before', change.before], ['review.after', change.after]] as const)
    .filter(([, value]) => value !== undefined)
  return (
    <li className={values.length > 0 ? 'space-y-1.5 pb-2' : undefined}>
      <div className="flex flex-wrap items-center gap-2">
        <code className="rounded bg-muted px-1.5 py-0.5 text-xs text-foreground [overflow-wrap:anywhere]">{visible(change.path)}</code>
        {change.kind && <span className="text-xs">{t(lang, `review.${change.kind}`)}</span>}
        {change.language && <Badge variant="secondary">{visible(change.language)}</Badge>}
      </div>
      {values.length > 0 && (
        <dl className="space-y-1">
          {values.map(([label, value]) => (
            <div key={label} className="grid gap-1 sm:grid-cols-[4rem_1fr]">
              <dt className="text-xs">{t(lang, label)}</dt>
              <dd className="min-w-0">
                {value === null || value === undefined
                  ? <span className="text-xs italic">{t(lang, 'review.emptyValue')}</span>
                  : (
                    // Code reads left to right in both languages.
                    <pre dir={languageInfo.en.direction}
                      className="rounded bg-muted px-2 py-1 font-mono text-xs whitespace-pre-wrap text-foreground [overflow-wrap:anywhere]">{visible(value)}</pre>
                  )}
              </dd>
            </div>
          ))}
        </dl>
      )}
    </li>
  )
}

export default function ReviewScreen({ application, lang }: ReviewScreenProps) {
  const base = `/api/design/applications/${encodeURIComponent(application)}`
  const url = `${base}/review`
  const [review, setReview] = useState<ReviewState | null>(null)
  const [failed, setFailed] = useState(false)
  const [notes, setNotes] = useState<Record<string, string>>({})
  const [rowErrors, setRowErrors] = useState<Record<string, string[]>>({})
  const [status, setStatus] = useState('')
  const [reloadKey, setReloadKey] = useState(0)

  useEffect(() => {
    let active = true
    void fetch(url, { credentials: 'same-origin' })
      .then(async (response) => {
        if (!active) return
        if (!response.ok) {
          setFailed(true)
          return
        }
        const parsed = readReview(await response.json().catch(() => undefined))
        if (!parsed) {
          setFailed(true)
          return
        }
        setFailed(false)
        setReview(parsed)
      })
      .catch(() => { if (active) setFailed(true) })
    return () => { active = false }
  }, [url, reloadKey])

  function reload() {
    setReloadKey((version) => version + 1)
  }

  function post(path: string, body?: unknown): Promise<Response> {
    return csrfToken().then((token) => fetch(`${base}${path}`, {
      method: 'POST',
      credentials: 'same-origin',
      headers: { 'Content-Type': 'application/json', 'X-CSRF-Token': token },
      body: body === undefined ? undefined : JSON.stringify(body),
    }))
  }

  async function returnDraft(definition: ReviewDefinition) {
    const id = rowId(definition)
    const response = await post('/review/return', {
      kind: definition.kind,
      key: definition.key,
      note: notes[id] ?? '',
    })
    if (response.ok) {
      setStatus(t(lang, 'review.returned'))
      setRowErrors((previous) => Object.fromEntries(
        Object.entries(previous).filter(([key]) => key !== id)))
      reload()
      return
    }
    const body: unknown = await response.json().catch(() => undefined)
    const errors = problemErrors(body)
    if (isObject(body) && body.error === 'empty_note')
      setRowErrors((previous) => ({ ...previous, [id]: [t(lang, 'review.emptyNote')] }))
    else
      setRowErrors((previous) => ({ ...previous, [id]: errors.length > 0 ? errors : [t(lang, 'review.returnFailed')] }))
  }

  async function publish() {
    setStatus('')
    const response = await post('/publish')
    if (response.ok) {
      const body: unknown = await response.json().catch(() => undefined)
      const release = isObject(body) && typeof body.release === 'number' ? String(body.release) : ''
      setStatus(t(lang, 'review.published').replace('{release}', release))
      reload()
      return
    }
    const body: unknown = await response.json().catch(() => undefined)
    const errors = problemErrors(body)
    if (response.status === 400 && isObject(body) && typeof body.kind === 'string'
      && typeof body.key === 'string' && errors.length > 0) {
      const shown = body.error === 'storage_switch_started'
        ? [t(lang, 'review.switchStarted').replace('{entity}', body.key)] : errors
      const id = `${body.kind}/${body.key}`
      // A change elsewhere can break a Definition that did not change, such as a live Form that
      // uses a renamed field. It has no row here, so say it in the status.
      if (review?.definitions.some((definition) => rowId(definition) === id && changesOf(definition).length > 0))
        setRowErrors((previous) => ({ ...previous, [id]: shown }))
      else
        setStatus(`${t(lang, 'review.publishFailed')}: ${body.kind} · ${body.key}: ${shown.join('; ')}`)
      return
    }
    if (isObject(body) && body.error === 'workflow_start_step_unclear' && typeof body.workflow === 'string') {
      // The refusal carries the Workflow's name, not its key, so say it in the status.
      setStatus(t(lang, 'review.startStepUnclear').replace('{workflow}', body.workflow))
      return
    }
    setStatus([t(lang, 'review.publishFailed'), refusalReasons(body).join(' ')].filter(Boolean).join(': '))
  }

  async function submit() {
    const response = await post('/review/submit', {})
    if (response.ok) {
      setStatus(t(lang, 'review.submitted'))
      reload()
      return
    }
    setStatus(t(lang, 'review.submitFailed'))
  }

  if (!review) {
    return (
      <section aria-label={t(lang, 'review.title')} className="space-y-4">
        <PageHeader title={t(lang, 'review.title')} description={t(lang, 'review.description')} eyebrow={application} />
        {failed
          ? <Alert variant="destructive"><AlertDescription>{t(lang, 'review.loadFailed')}</AlertDescription></Alert>
          : (
            <div role="status" aria-label={t(lang, 'common.loading')} className="space-y-3">
              <p className="text-sm text-muted-foreground">{t(lang, 'common.loading')}</p>
              <Skeleton aria-hidden="true" className="h-24 w-full" />
            </div>
          )}
      </section>
    )
  }

  const rows = review.definitions.map((definition) => ({
    definition,
    changes: changesOf(definition),
    returned: review.returns.find((entry) => rowId(entry) === rowId(definition)),
  }))
  const changed = rows.filter((row) => row.changes.length > 0)
  const unchanged = rows.length - changed.length
  const reviewer = review.role === 'reviewer'

  return (
    <section aria-label={t(lang, 'review.title')} className="space-y-6">
      <PageHeader
        title={t(lang, 'review.title')}
        eyebrow={application}
        description={t(lang, 'review.description')}
        actions={review.submittedAt !== null ? (
          <StatusBadge tone="warning" icon={<ClockIcon aria-hidden="true" />}>
            {t(lang, 'review.waiting')}
          </StatusBadge>
        ) : undefined}
      />
      {status ? (
        <Alert variant="info">
          <AlertDescription role="status" aria-live="polite">{status}</AlertDescription>
        </Alert>
      ) : (
        <p role="status" aria-live="polite" className="sr-only" />
      )}
      {review.workflowsUnavailable && (
        <Alert variant="warning"><AlertDescription>{t(lang, 'review.workflowsUnavailable')}</AlertDescription></Alert>
      )}
      {changed.length === 0 && !review.workflowsUnavailable && (
        <EmptyState
          icon={<CheckCircle2Icon className="size-6" aria-hidden="true" />}
          title={t(lang, 'review.empty')}
          description={t(lang, 'review.emptyHint')}
        />
      )}
      <ul className="egx-review-changes space-y-4">
        {changed.map(({ definition, changes, returned }) => {
          const id = rowId(definition)
          const title = `${definition.kind} · ${definition.name}`
          return (
            <li key={id}>
              <Card>
                <CardHeader className="flex flex-row flex-wrap items-center justify-between gap-3 border-b border-border pb-4">
                  <CardTitle className="flex items-center gap-2 text-base font-semibold">
                    <GitCompareArrowsIcon className="size-4 text-primary" aria-hidden="true" />
                    <span>{title}</span>
                  </CardTitle>
                  <Badge variant="gold" className="egx-tabular">
                    {t(lang, 'review.changesCount').replace('{count}', String(changes.length))}
                  </Badge>
                </CardHeader>
                <CardContent className="space-y-4 pt-5">
                  <section aria-label={title} className="space-y-4">
                    <ul className="space-y-1.5 border-s-2 border-[var(--gold-border)] ps-4 text-sm text-muted-foreground">
                      {changes.map((change, index) => <ChangeItem key={index} change={change} lang={lang} />)}
                    </ul>
                    {opensToNobody(definition) && (
                      <Alert variant="warning"><AlertDescription>{t(lang, 'page.noRoles')}</AlertDescription></Alert>
                    )}
                    {returned && (
                      <Alert variant="warning">
                        <AlertDescription>{t(lang, 'review.noteFrom')} {returned.note}</AlertDescription>
                      </Alert>
                    )}
                    {reviewer && (
                      <div className="space-y-3 rounded-lg border border-border bg-muted/30 p-4">
                        <label className="block space-y-1.5 text-sm font-medium">
                          <span>{t(lang, 'review.noteFor').replace('{definition}', title)}</span>
                          <Textarea value={notes[id] ?? ''}
                            onChange={(event) => setNotes((previous) => ({ ...previous, [id]: event.target.value }))} />
                        </label>
                        <Button type="button" variant="outline" size="sm" onClick={() => void returnDraft(definition)}>
                          <RotateCcwIcon className="size-4" aria-hidden="true" />
                          <span>{t(lang, 'review.return')}</span>
                        </Button>
                      </div>
                    )}
                    {rowErrors[id]?.length ? (
                      <Alert variant="destructive"><AlertDescription>{rowErrors[id].join('; ')}</AlertDescription></Alert>
                    ) : null}
                  </section>
                </CardContent>
              </Card>
            </li>
          )
        })}
      </ul>
      {unchanged > 0 && (
        <p className="egx-tabular text-sm text-muted-foreground">
          {t(lang, 'review.unchanged').replace('{count}', String(unchanged))}
        </p>
      )}
      {((review.role === 'creator' && review.submittedAt === null) || reviewer) && (
        <div className="sticky bottom-3 z-20 flex flex-wrap items-center justify-end gap-2 rounded-xl border border-border bg-card/95 px-4 py-3 shadow-[var(--shadow-elevated)] backdrop-blur-md">
          {review.role === 'creator' && review.submittedAt === null && (
            <Button type="button" onClick={() => void submit()}>
              <SendIcon className="size-4" aria-hidden="true" />
              <span>{t(lang, 'review.submit')}</span>
            </Button>
          )}
          {reviewer && (
            <Button type="button" disabled={review.workflowsUnavailable} onClick={() => void publish()}>
              <UploadCloudIcon className="size-4" aria-hidden="true" />
              <span>{t(lang, 'review.publish')}</span>
            </Button>
          )}
        </div>
      )}
    </section>
  )
}
