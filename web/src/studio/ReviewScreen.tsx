import { useEffect, useState } from 'react'
import { csrfToken } from '../csrf'
import { t } from '../i18n/strings'
import { Alert, AlertDescription } from '../ui/components/alert'
import { Badge } from '../ui/components/badge'
import { Button } from '../ui/components/button'
import { Card, CardContent, CardHeader, CardTitle } from '../ui/components/card'
import { Skeleton } from '../ui/components/skeleton'
import { Textarea } from '../ui/components/textarea'

export type ReviewScreenProps = {
  application: string
  lang: 'ar' | 'en'
}

interface ReviewDefinition {
  kind: string
  key: string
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

// ADR-0026: a Workflow is reviewed like any Definition, so the walk names every changed
// JSON path — expressions.* included — instead of hiding it behind one row.
function walkChanges(active: unknown, draft: unknown, path: string, changes: string[]): void {
  if (JSON.stringify(active) === JSON.stringify(draft)) return
  if (isObject(active) && isObject(draft)) {
    for (const key of [...new Set([...Object.keys(active), ...Object.keys(draft)])].sort())
      walkChanges(active[key], draft[key], path ? `${path}.${key}` : key, changes)
    return
  }
  changes.push(path || 'content')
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
  return [...new Set([...before, ...after])]
    .filter((permission) => !before.has(permission) || !after.has(permission))
    .sort()
    .map((permission) => `permissions.${permission}`)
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
    case 'Workflow': {
      const changes: string[] = []
      walkChanges(active, draft, '', changes)
      return changes
    }
    case 'RolePermissions':
      return permissionChanges(active, draft)
    default:
      return ['content']
  }
}

function problemErrors(body: unknown): string[] {
  if (!isObject(body) || !Array.isArray(body.errors)) return []
  return body.errors.filter((error): error is string => typeof error === 'string')
}

function rowId(definition: { kind: string; key: string }): string {
  return `${definition.kind}/${definition.key}`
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
      setRowErrors((previous) => ({ ...previous, [`${body.kind}/${body.key}`]: errors }))
      return
    }
    setStatus(t(lang, 'review.publishFailed'))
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
        <h2 className="text-xl font-semibold tracking-tight">{t(lang, 'review.title')}</h2>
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
    changes: changedPaths(definition),
    returned: review.returns.find((entry) => rowId(entry) === rowId(definition)),
  }))
  const changed = rows.filter((row) => row.changes.length > 0)
  const unchanged = rows.length - changed.length
  const reviewer = review.role === 'reviewer'

  return (
    <section aria-label={t(lang, 'review.title')} className="space-y-6">
      <div className="flex flex-wrap items-center justify-between gap-3">
        <h2 className="text-xl font-semibold tracking-tight">{t(lang, 'review.title')}</h2>
        {review.submittedAt !== null && <Badge variant="secondary">{t(lang, 'review.waiting')}</Badge>}
      </div>
      {status ? (
        <Alert>
          <AlertDescription role="status" aria-live="polite">{status}</AlertDescription>
        </Alert>
      ) : (
        <p role="status" aria-live="polite" className="sr-only" />
      )}
      {changed.length === 0 && <p className="py-4 text-center text-sm text-muted-foreground">{t(lang, 'review.empty')}</p>}
      <ul className="egx-review-changes space-y-4">
        {changed.map(({ definition, changes, returned }) => {
          const id = rowId(definition)
          return (
            <li key={id}>
              <Card>
                <CardHeader>
                  <CardTitle><h3 className="text-base font-semibold">{definition.kind} · {definition.key}</h3></CardTitle>
                </CardHeader>
                <CardContent className="space-y-4">
                  <section aria-label={`${definition.kind} · ${definition.key}`} className="space-y-4">
                    <ul className="list-disc space-y-1 ps-6 text-sm text-muted-foreground">
                      {changes.map((path) => <li key={path}><code className="text-xs">{path}</code></li>)}
                    </ul>
                    {returned && (
                      <Alert>
                        <AlertDescription>{t(lang, 'review.noteFrom')} {returned.note}</AlertDescription>
                      </Alert>
                    )}
                    {reviewer && (
                      <div className="space-y-3">
                        <label className="block space-y-1.5 text-sm font-medium">
                          <span>{t(lang, 'review.noteFor').replace('{definition}', `${definition.kind} · ${definition.key}`)}</span>
                          <Textarea value={notes[id] ?? ''}
                            onChange={(event) => setNotes((previous) => ({ ...previous, [id]: event.target.value }))} />
                        </label>
                        <Button type="button" variant="outline" onClick={() => void returnDraft(definition)}>
                          {t(lang, 'review.return')}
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
      {unchanged > 0 && <p className="text-sm text-muted-foreground">{t(lang, 'review.unchanged').replace('{count}', String(unchanged))}</p>}
      <div className="flex flex-wrap gap-2">
        {review.role === 'creator' && review.submittedAt === null && (
          <Button type="button" onClick={() => void submit()}>{t(lang, 'review.submit')}</Button>
        )}
        {reviewer && <Button type="button" onClick={() => void publish()}>{t(lang, 'review.publish')}</Button>}
      </div>
    </section>
  )
}
