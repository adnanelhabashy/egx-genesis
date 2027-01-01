import { useEffect, useRef, useState } from 'react'
import { FileCodeIcon, RotateCcwIcon, SaveIcon, Trash2Icon } from 'lucide-react'
import { csrfToken } from '../csrf'
import type { LookupInputDraft } from '../forms/lookup'
import { formFields } from '../forms/schema'
import { useLocale } from '../i18n/LocaleProvider'
import type { StringKey } from '../i18n/strings'
import { Alert, AlertDescription } from '../ui/components/alert'
import { Badge } from '../ui/components/badge'
import { Button } from '../ui/components/button'
import { Card, CardContent, CardHeader, CardTitle } from '../ui/components/card'
import { Skeleton } from '../ui/components/skeleton'
import { Textarea } from '../ui/components/textarea'
import { fetchDefinitionJson, listAppDefinitions, useUnsavedWarning } from './definitionDraft'
import { DeleteDraftDialog, type DraftActionMode } from './DeleteDraftDialog'
import { LookupEditor } from './LookupEditor'

export interface JsonDefinitionEditorProps {
  application: string
  kind: string
  definitionKey: string
  onSaved?: () => void
  onDeleted?: () => void
  onDirtyChange?: (dirty: boolean) => void
}

const templates: Record<string, string> = {
  RolePermissions: JSON.stringify({ permissions: [{ action: 'read', entity: '', field: '' }] }, null, 2),
  Endpoint: JSON.stringify({
    method: 'GET', path: '/items', mode: 'records',
    target: { entity: '', operation: 'list' }, async: false,
  }, null, 2),
  EntryPoint: JSON.stringify({ formKey: '', workflowKey: '', recordEntity: '' }, null, 2),
  Lookup: JSON.stringify({
    operationKey: '', entity: '', valueColumn: '', labelAr: '', labelEn: '',
    external: false, cacheSeconds: 60, inputs: [],
  }, null, 2),
}

function lookupInputsFrom(content: string): LookupInputDraft[] {
  try {
    const parsed: unknown = JSON.parse(content)
    if (typeof parsed !== 'object' || parsed === null || !('inputs' in parsed) || !Array.isArray(parsed.inputs))
      return []
    const inputs: LookupInputDraft[] = []
    for (const entry of parsed.inputs) {
      if (typeof entry !== 'object' || entry === null) continue
      const item = entry as Record<string, unknown>
      const from = item.from
      if (typeof item.name !== 'string' || typeof item.source !== 'string' || typeof item.type !== 'string'
        || (from !== 'field' && from !== 'constant')) continue
      inputs.push({ name: item.name, from, source: item.source, type: item.type })
    }
    return inputs
  } catch {
    return []
  }
}

function bindsLookup(components: unknown, lookupKey: string): boolean {
  let found = false
  const walk = (node: unknown) => {
    if (found) return
    if (Array.isArray(node)) { node.forEach(walk); return }
    if (typeof node !== 'object' || node === null) return
    if ('lookup' in node && node.lookup === lookupKey) { found = true; return }
    for (const value of Object.values(node)) walk(value)
  }
  walk(components)
  return found
}

function problemMessages(body: unknown): string[] {
  if (typeof body !== 'object' || body === null || !('errors' in body)) return []
  const raw = body.errors
  if (Array.isArray(raw)) return raw.filter((item): item is string => typeof item === 'string')
  if (typeof raw === 'object' && raw !== null) {
    return Object.values(raw).flatMap((value) =>
      Array.isArray(value) ? value.filter((item): item is string => typeof item === 'string')
        : typeof value === 'string' ? [value] : [])
  }
  return []
}

export default function JsonDefinitionEditor({ application, kind, definitionKey, onSaved, onDeleted, onDirtyChange }: JsonDefinitionEditorProps) {
  const { t } = useLocale()
  const url = `/api/design/applications/${encodeURIComponent(application)}/definitions/${encodeURIComponent(kind)}/${encodeURIComponent(definitionKey)}`
  const [content, setContent] = useState('')
  const [savedContent, setSavedContent] = useState('')
  const [revision, setRevision] = useState(0)
  const [canEdit, setCanEdit] = useState(false)
  const [hasActive, setHasActive] = useState(false)
  const [loaded, setLoaded] = useState(false)
  const [saving, setSaving] = useState(false)
  const [errors, setErrors] = useState<string[]>([])
  const [loadError, setLoadError] = useState<{ key: StringKey; detail?: string } | null>(null)
  const [notice, setNotice] = useState('')
  const [pendingAction, setPendingAction] = useState<DraftActionMode | null>(null)
  const [lookupForms, setLookupForms] = useState<Array<{ key: string; fields: Array<{ key: string; type: string }> }>>([])
  const [lookupFormKey, setLookupFormKey] = useState('')
  const actionButtonRef = useRef<HTMLButtonElement | null>(null)

  useUnsavedWarning(loaded && canEdit && content !== savedContent, onDirtyChange)

  useEffect(() => {
    let active = true
    void (async () => {
      try {
        const response = await fetch(url, { credentials: 'same-origin' })
        if (!active) return
        if (response.status === 404) {
          // A new Definition has no Draft yet: start from a template; the server still checks the Creator on save.
          setContent(templates[kind] ?? '{}')
          setSavedContent(templates[kind] ?? '{}')
          setRevision(0)
          setCanEdit(true)
          setHasActive(false)
          setLoaded(true)
          return
        }
        if (!response.ok) {
          setLoadError({ key: 'studio.loadFailed', detail: `${response.status}` })
          return
        }
        const body: unknown = await response.json()
        const editable = typeof body === 'object' && body !== null && 'canEdit' in body && body.canEdit === true
        if (typeof body === 'object' && body !== null) {
          const draft = 'content' in body && typeof body.content === 'string' ? body.content : ''
          setContent(draft)
          setSavedContent(draft)
          setRevision('revision' in body && typeof body.revision === 'number' ? body.revision : 0)
          setCanEdit(editable)
        }
        if (editable) {
          const published = await fetch(`${url}/active`, { credentials: 'same-origin' }).catch(() => undefined)
          if (!active) return
          setHasActive(published?.ok === true)
        }
        setLoaded(true)
      } catch {
        if (active) setLoadError({ key: 'studio.loadFailed' })
      }
    })()
    return () => { active = false }
  }, [url])

  useEffect(() => {
    if (kind !== 'Lookup') return
    let active = true
    const controller = new AbortController()
    void (async () => {
      try {
        const definitions = await listAppDefinitions(application, controller.signal)
        const formKeys = definitions.filter((item) => item.kind === 'Form').map((item) => item.key).sort()
        const forms = await Promise.all(formKeys.map(async (formKey) => {
          const json = await fetchDefinitionJson(application, 'Form', formKey, controller.signal).catch(() => null)
          if (typeof json !== 'object' || json === null || !('components' in json)) return null
          const components = json.components
          if (!bindsLookup(components, definitionKey)) return null
          return {
            key: formKey,
            fields: formFields(Array.isArray(components) ? components : [])
              .map((field) => ({ key: field.key, type: field.type })),
          }
        }))
        if (!active) return
        const bound = forms.filter((form): form is NonNullable<typeof form> => form !== null)
        setLookupForms(bound)
        setLookupFormKey((current) => bound.some((form) => form.key === current) ? current : bound[0]?.key ?? '')
      } catch {
        if (active) setLookupForms([])
      }
    })()
    return () => { active = false; controller.abort() }
  }, [application, definitionKey, kind])

  function changeLookupInputs(next: LookupInputDraft[]) {
    try {
      const parsed: unknown = JSON.parse(content)
      if (typeof parsed !== 'object' || parsed === null || Array.isArray(parsed)) return
      setContent(JSON.stringify({ ...parsed, inputs: next }, null, 2))
    } catch {
      // Malformed JSON stays in the textarea until fixed there.
    }
  }

  const lookupInputs = lookupInputsFrom(content)
  const lookupFields = lookupForms.find((form) => form.key === lookupFormKey)?.fields ?? []

  async function discard() {
    setErrors([])
    setNotice('')
    setSaving(true)
    try {
      const published = await fetch(`${url}/active`, { credentials: 'same-origin' })
      if (published.status === 404) {
        setHasActive(false)
        return
      }
      if (!published.ok) {
        setErrors([`${t('studio.loadFailed')} (${published.status})`])
        return
      }
      const body: unknown = await published.json()
      const activeContent = typeof body === 'object' && body !== null && 'content' in body && typeof body.content === 'string'
        ? body.content : null
      if (activeContent === null) return
      const response = await fetch(url, {
        method: 'PUT',
        credentials: 'same-origin',
        headers: { 'Content-Type': 'application/json', 'X-CSRF-Token': await csrfToken() },
        body: JSON.stringify({ content: activeContent, expectedRevision: revision }),
      })
      if (response.status === 409) {
        const conflict: unknown = await response.json().catch(() => undefined)
        const current = typeof conflict === 'object' && conflict !== null && 'currentRevision' in conflict
          ? ` (${String(conflict.currentRevision)})` : ''
        setErrors([`${t('studio.conflict')}${current}`])
        return
      }
      if (!response.ok) {
        setErrors([`${t('studio.saveFailed')} (${response.status})`])
        return
      }
      const saved: unknown = await response.json()
      setContent(activeContent)
      setSavedContent(activeContent)
      if (typeof saved === 'object' && saved !== null && 'revision' in saved && typeof saved.revision === 'number')
        setRevision(saved.revision)
      setNotice(t('studio.saved'))
      onSaved?.()
    } finally {
      setSaving(false)
      setPendingAction(null)
    }
  }

  async function deleteDraft() {
    setErrors([])
    setNotice('')
    setSaving(true)
    try {
      const response = await fetch(url, {
        method: 'DELETE',
        credentials: 'same-origin',
        headers: { 'X-CSRF-Token': await csrfToken() },
      })
      if (response.status === 404) {
        const body: unknown = await response.json().catch(() => undefined)
        const errorCode = typeof body === 'object' && body !== null && 'error' in body ? body.error : undefined
        setErrors([errorCode === 'unknown_application' ? `${t('studio.deleteFailed')} (404)` : t('studio.noDraft')])
        return
      }
      if (!response.ok) {
        setErrors([`${t('studio.deleteFailed')} (${response.status})`])
        return
      }
      setNotice(t('studio.deleteSuccess'))
      onDeleted?.()
    } catch {
      setErrors([t('studio.deleteFailed')])
    } finally {
      setSaving(false)
      setPendingAction(null)
    }
  }

  async function save() {
    setErrors([])
    setNotice('')
    setSaving(true)
    try {
      const response = await fetch(url, {
        method: 'PUT',
        credentials: 'same-origin',
        headers: { 'Content-Type': 'application/json', 'X-CSRF-Token': await csrfToken() },
        body: JSON.stringify({ content, expectedRevision: revision }),
      })
      if (response.status === 400) {
        const messages = problemMessages(await response.json().catch(() => undefined))
        setErrors(messages.length > 0 ? messages : [`${t('studio.saveFailed')} (400)`])
        return
      }
      if (response.status === 409) {
        const body: unknown = await response.json().catch(() => undefined)
        const current = typeof body === 'object' && body !== null && 'currentRevision' in body
          ? ` (${String(body.currentRevision)})` : ''
        setErrors([`${t('studio.conflict')}${current}`])
        return
      }
      if (!response.ok) {
        setErrors([`${t('studio.saveFailed')} (${response.status})`])
        return
      }
      const body: unknown = await response.json()
      if (typeof body === 'object' && body !== null && 'revision' in body && typeof body.revision === 'number')
        setRevision(body.revision)
      setSavedContent(content)
      setNotice(t('studio.saved'))
      onSaved?.()
    } finally {
      setSaving(false)
      setPendingAction(null)
    }
  }

  return (
    <div className="space-y-5">
      <Card>
        <CardHeader className="flex flex-row flex-wrap items-center justify-between gap-3 border-b border-border pb-4">
          <CardTitle className="flex items-center gap-2 text-base font-semibold">
            <FileCodeIcon className="size-4 text-primary" aria-hidden="true" />
            <span>{kind} · {definitionKey}</span>
          </CardTitle>
          <div className="flex items-center gap-2">
            <Badge variant="outline" className="egx-tabular">
              {t('studio.draftRevision').replace('{revision}', String(revision))}
            </Badge>
            {loaded && !canEdit && (
              <Badge variant="secondary">{t('designer.readOnly')}</Badge>
            )}
          </div>
        </CardHeader>
        <CardContent className="space-y-4 pt-5">
          {!loaded && !loadError ? (
            <div role="status" aria-label={t('common.loading')} className="space-y-2.5">
              <Skeleton aria-hidden="true" className="h-64 w-full" />
            </div>
          ) : (
            <>
              {kind === 'Lookup' && (
                <fieldset disabled={!canEdit} className="space-y-3">
                  {lookupForms.length > 1 && (
                    <label className="flex min-w-56 flex-col gap-1.5 text-sm font-medium">
                      <span>{t('lookupEditor.form')}</span>
                      <select
                        aria-label={t('lookupEditor.form')}
                        className="h-10 rounded-lg border border-[var(--control-border)] bg-background px-3 text-sm shadow-[var(--shadow-xs)] outline-none transition-[border-color,box-shadow] duration-150 focus-visible:border-ring focus-visible:ring-[3px] focus-visible:ring-[var(--ring-soft)]"
                        value={lookupFormKey}
                        onChange={(event) => setLookupFormKey(event.target.value)}
                      >
                        {lookupForms.map((form) => (
                          <option key={form.key} value={form.key}>{form.key}</option>
                        ))}
                      </select>
                    </label>
                  )}
                  <LookupEditor inputs={lookupInputs} fields={lookupFields} onChange={changeLookupInputs} />
                </fieldset>
              )}
              <Textarea
                aria-label={`${kind} ${definitionKey} JSON`}
                rows={16}
                className="w-full font-mono text-sm leading-relaxed"
                value={content}
                disabled={!loaded || !canEdit}
                onChange={(event) => setContent(event.target.value)}
              />
            </>
          )}
          {notice && (
            <Alert variant="success">
              <AlertDescription role="status" aria-live="polite">{notice}</AlertDescription>
            </Alert>
          )}
          {loadError && (
            <Alert variant="destructive">
              <AlertDescription>{t(loadError.key)}{loadError.detail ? ` (${loadError.detail})` : ''}</AlertDescription>
            </Alert>
          )}
          {errors.length > 0 && (
            <Alert variant="destructive">
              <AlertDescription>
                <ul className="list-disc space-y-1 ps-5">
                  {errors.map((error) => <li key={error}>{error}</li>)}
                </ul>
              </AlertDescription>
            </Alert>
          )}
        </CardContent>
      </Card>
      {canEdit && (
        <>
          <div className="sticky bottom-3 z-20 flex flex-wrap items-center justify-between gap-3 rounded-xl border border-border bg-card/95 px-4 py-3 shadow-[var(--shadow-elevated)] backdrop-blur-md">
            <p className="text-xs text-muted-foreground">{t('studio.unsavedHint')}</p>
            <div className="flex flex-wrap items-center gap-2">
              {hasActive ? (
                <Button ref={actionButtonRef} variant="outline" type="button" onClick={() => setPendingAction('discard')} disabled={!loaded || saving}>
                  <RotateCcwIcon className="size-4" aria-hidden="true" />
                  <span>{t('studio.discard')}</span>
                </Button>
              ) : (
                <Button ref={actionButtonRef} variant="destructive" type="button" onClick={() => setPendingAction('delete')} disabled={!loaded || saving}>
                  <Trash2Icon className="size-4" aria-hidden="true" />
                  <span>{t('studio.deleteDraft')}</span>
                </Button>
              )}
              <Button type="button" onClick={() => void save()} disabled={!loaded || saving} loading={saving}>
                <SaveIcon className="size-4" aria-hidden="true" />
                <span>{t('studio.saveDraft')}</span>
              </Button>
            </div>
          </div>
          <DeleteDraftDialog
            open={pendingAction !== null}
            mode={pendingAction ?? 'delete'}
            definitionLabel={`${kind} · ${definitionKey}`}
            busy={saving}
            triggerRef={actionButtonRef}
            onOpenChange={(open) => {
              if (!open && !saving) setPendingAction(null)
            }}
            onConfirm={() => {
              void (pendingAction === 'discard' ? discard() : deleteDraft())
            }}
          />
        </>
      )}
    </div>
  )
}
