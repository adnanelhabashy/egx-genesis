import { useEffect, useState } from 'react'
import { csrfToken } from '../csrf'
import { useLocale } from '../i18n/LocaleProvider'
import type { StringKey } from '../i18n/strings'
import { Alert, AlertDescription } from '../ui/components/alert'
import { Button } from '../ui/components/button'
import { Card, CardContent } from '../ui/components/card'
import { Textarea } from '../ui/components/textarea'

export interface JsonDefinitionEditorProps {
  application: string
  kind: string
  definitionKey: string
  onSaved?: () => void
}

const templates: Record<string, string> = {
  RolePermissions: JSON.stringify({ permissions: [{ action: 'read', entity: '', field: '' }] }, null, 2),
  Endpoint: JSON.stringify({
    method: 'GET', path: '/items', mode: 'records',
    target: { entity: '', operation: 'list' }, async: false,
  }, null, 2),
  EntryPoint: JSON.stringify({ formKey: '', workflowKey: '', recordEntity: '' }, null, 2),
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

export default function JsonDefinitionEditor({ application, kind, definitionKey, onSaved }: JsonDefinitionEditorProps) {
  const { t } = useLocale()
  const url = `/api/design/applications/${encodeURIComponent(application)}/definitions/${encodeURIComponent(kind)}/${encodeURIComponent(definitionKey)}`
  const [content, setContent] = useState('')
  const [revision, setRevision] = useState(0)
  const [canEdit, setCanEdit] = useState(false)
  const [hasActive, setHasActive] = useState(false)
  const [loaded, setLoaded] = useState(false)
  const [saving, setSaving] = useState(false)
  const [errors, setErrors] = useState<string[]>([])
  const [loadError, setLoadError] = useState<{ key: StringKey; detail?: string } | null>(null)
  const [notice, setNotice] = useState('')

  useEffect(() => {
    let active = true
    void (async () => {
      try {
        const response = await fetch(url, { credentials: 'same-origin' })
        if (!active) return
        if (response.status === 404) {
          // A new Definition has no Draft yet: start from a template; the server still checks the Creator on save.
          setContent(templates[kind] ?? '{}')
          setRevision(0)
          setCanEdit(true)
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
          setContent('content' in body && typeof body.content === 'string' ? body.content : '')
          setRevision('revision' in body && typeof body.revision === 'number' ? body.revision : 0)
          setCanEdit(editable)
        }
        setLoaded(true)
        if (editable) {
          const published = await fetch(`${url}/active`, { credentials: 'same-origin' }).catch(() => undefined)
          if (active) setHasActive(published?.ok === true)
        }
      } catch {
        if (active) setLoadError({ key: 'studio.loadFailed' })
      }
    })()
    return () => { active = false }
  }, [url])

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
      if (typeof saved === 'object' && saved !== null && 'revision' in saved && typeof saved.revision === 'number')
        setRevision(saved.revision)
      setNotice(t('studio.saved'))
      onSaved?.()
    } finally {
      setSaving(false)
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
      setNotice(t('studio.saved'))
      onSaved?.()
    } finally {
      setSaving(false)
    }
  }

  return (
    <Card>
      <CardContent className="space-y-4 pt-6">
        <Textarea
          aria-label={`${kind} ${definitionKey} JSON`}
          rows={16}
          className="w-full font-mono text-sm"
          value={content}
          disabled={!loaded || !canEdit}
          onChange={(event) => setContent(event.target.value)}
        />
        {canEdit && (
          <div className="flex flex-wrap gap-2">
            <Button type="button" onClick={() => void save()} disabled={!loaded || saving}>
              {t('studio.saveDraft')}
            </Button>
            <Button variant="outline" type="button" onClick={() => void discard()} disabled={!loaded || saving || !hasActive}>
              {t('studio.discard')}
            </Button>
          </div>
        )}
        {notice && (
          <Alert>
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
  )
}
