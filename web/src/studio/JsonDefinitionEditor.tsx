import { useEffect, useState } from 'react'
import { csrfToken } from '../csrf'
import { useLocale } from '../i18n/LocaleProvider'

export interface JsonDefinitionEditorProps {
  application: string
  kind: string
  definitionKey: string
  onSaved?: () => void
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
  const [loaded, setLoaded] = useState(false)
  const [saving, setSaving] = useState(false)
  const [errors, setErrors] = useState<string[]>([])
  const [notice, setNotice] = useState('')

  useEffect(() => {
    let active = true
    void fetch(url, { credentials: 'same-origin' })
      .then(async (response) => {
        if (!active) return
        if (!response.ok) {
          setErrors([`${t('studio.loadFailed')} (${response.status})`])
          return
        }
        const body: unknown = await response.json()
        if (typeof body === 'object' && body !== null) {
          setContent('content' in body && typeof body.content === 'string' ? body.content : '')
          setRevision('revision' in body && typeof body.revision === 'number' ? body.revision : 0)
          setCanEdit('canEdit' in body && body.canEdit === true)
        }
        setLoaded(true)
      })
      .catch((error: unknown) => { if (active) setErrors([String(error)]) })
    return () => { active = false }
  }, [url])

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
    <section>
      <p>
        <textarea aria-label={`${kind} ${definitionKey} JSON`} rows={16} style={{ inlineSize: '100%' }}
          value={content} disabled={!loaded || !canEdit}
          onChange={(event) => setContent(event.target.value)} />
      </p>
      {canEdit && (
        <button type="button" onClick={() => void save()} disabled={!loaded || saving}>
          {t('studio.saveDraft')}
        </button>
      )}
      <p role="status" aria-live="polite">{notice}</p>
      {errors.length > 0 && (
        <ul role="alert">
          {errors.map((error) => <li key={error}>{error}</li>)}
        </ul>
      )}
    </section>
  )
}
