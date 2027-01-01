import { useEffect, useRef, useState } from 'react'
import { csrfToken } from '../csrf'
import { useLocale } from '../i18n/LocaleProvider'
import type { StringKey } from '../i18n/strings'

export interface AppDefinitionSummary {
  kind: string
  key: string
  draftRevision: number
  activeVersion: number | null
  differsFromActive: boolean
}

export interface ServerValidation {
  fieldErrors: Record<string, string>
  messages: string[]
}

export function parseServerErrors(body: unknown): ServerValidation {
  if (typeof body !== 'object' || body === null) return { fieldErrors: {}, messages: [] }
  const fieldErrors: Record<string, string> = {}
  const messages: string[] = []
  if ('errors' in body) {
    const raw = body.errors
    if (Array.isArray(raw)) {
      for (const item of raw) {
        if (typeof item === 'string' && item.trim() !== '') messages.push(item)
      }
    } else if (typeof raw === 'object' && raw !== null) {
      for (const [path, value] of Object.entries(raw)) {
        const first = Array.isArray(value)
          ? value.find((item): item is string => typeof item === 'string' && item.trim() !== '')
          : typeof value === 'string' && value.trim() !== '' ? value : undefined
        if (first) {
          fieldErrors[path] = first
          messages.push(first)
        }
      }
    }
  }
  if (messages.length === 0 && 'detail' in body && typeof body.detail === 'string' && body.detail.trim() !== '')
    messages.push(body.detail)
  else if (messages.length === 0 && 'title' in body && typeof body.title === 'string' && body.title.trim() !== '')
    messages.push(body.title)
  return { fieldErrors, messages }
}

export function findFieldError(fieldErrors: Record<string, string>, name: string): string | undefined {
  const target = name.toLowerCase()
  for (const [key, msg] of Object.entries(fieldErrors)) {
    const normalized = key.replace(/^\$\.?/, '').toLowerCase()
    if (normalized === target || normalized.endsWith(`.${target}`)) return msg
  }
  return undefined
}

/** Tells the Studio shell about unsaved edits, and has the browser ask before it closes the tab. */
export function useUnsavedWarning(isDirty: boolean, onDirtyChange?: (dirty: boolean) => void): void {
  useEffect(() => {
    onDirtyChange?.(isDirty)
  }, [isDirty, onDirtyChange])

  useEffect(() => {
    if (!isDirty) return
    const onBeforeUnload = (event: BeforeUnloadEvent) => {
      event.preventDefault()
      event.returnValue = ''
    }
    window.addEventListener('beforeunload', onBeforeUnload)
    return () => window.removeEventListener('beforeunload', onBeforeUnload)
  }, [isDirty])
}

export async function listAppDefinitions(
  application: string,
  signal?: AbortSignal,
): Promise<AppDefinitionSummary[]> {
  const response = await fetch(
    `/api/design/applications/${encodeURIComponent(application)}/definitions`,
    { credentials: 'same-origin', signal },
  )
  if (!response.ok) throw new Error(`definitions_failed_${response.status}`)
  const body: unknown = await response.json()
  if (typeof body !== 'object' || body === null || !('definitions' in body) || !Array.isArray(body.definitions))
    throw new Error('definitions_invalid')
  return body.definitions.filter((item): item is AppDefinitionSummary =>
    typeof item === 'object' && item !== null && typeof item.kind === 'string' && typeof item.key === 'string')
}

export async function fetchDefinitionJson(
  application: string,
  kind: string,
  key: string,
  signal?: AbortSignal,
): Promise<unknown | null> {
  const response = await fetch(
    `/api/design/applications/${encodeURIComponent(application)}/definitions/${encodeURIComponent(kind)}/${encodeURIComponent(key)}`,
    { credentials: 'same-origin', signal },
  )
  if (!response.ok) return null
  const body: unknown = await response.json().catch(() => undefined)
  if (typeof body !== 'object' || body === null || !('content' in body) || typeof body.content !== 'string')
    return null
  try {
    return JSON.parse(body.content) as unknown
  } catch {
    return null
  }
}

export interface UseDefinitionDraftOptions {
  application: string
  kind: string
  definitionKey: string
  currentSerialized: string
  onApplyContent: (rawContent: string | null) => string | null
  onSaved?: () => void
  onDeleted?: () => void
  onDirtyChange?: (dirty: boolean) => void
}

export function useDefinitionDraft({
  application,
  kind,
  definitionKey,
  currentSerialized,
  onApplyContent,
  onSaved,
  onDeleted,
  onDirtyChange,
}: UseDefinitionDraftOptions) {
  const { t } = useLocale()
  const url = `/api/design/applications/${encodeURIComponent(application)}/definitions/${encodeURIComponent(kind)}/${encodeURIComponent(definitionKey)}`
  const [loaded, setLoaded] = useState(false)
  const [isNew, setIsNew] = useState(false)
  const [revision, setRevision] = useState(0)
  const [canEdit, setCanEdit] = useState(false)
  const [hasActive, setHasActive] = useState(false)
  const [saving, setSaving] = useState(false)
  const [loadError, setLoadError] = useState<{ key: StringKey; detail?: string } | null>(null)
  const [notice, setNotice] = useState('')
  const [validation, setValidation] = useState<ServerValidation>({ fieldErrors: {}, messages: [] })
  const [baseline, setBaseline] = useState<string | null>(null)

  const applyRef = useRef(onApplyContent)
  useEffect(() => {
    applyRef.current = onApplyContent
  }, [onApplyContent])

  const isDirty = loaded && canEdit && baseline !== null && currentSerialized !== baseline

  useUnsavedWarning(isDirty, onDirtyChange)

  useEffect(() => {
    let active = true
    const controller = new AbortController()
    void (async () => {
      try {
        const response = await fetch(url, { credentials: 'same-origin', signal: controller.signal })
        if (!active) return
        if (response.status === 404) {
          const initial = applyRef.current(null)
          setIsNew(true)
          setRevision(0)
          setCanEdit(true)
          setHasActive(false)
          setBaseline(initial)
          setLoaded(true)
          return
        }
        if (!response.ok) {
          setLoadError({ key: 'studio.loadFailed', detail: `${response.status}` })
          return
        }
        const body: unknown = await response.json()
        const rawContent = typeof body === 'object' && body !== null && 'content' in body && typeof body.content === 'string'
          ? body.content : null
        const initial = applyRef.current(rawContent)
        if (initial === null) {
          setLoadError({ key: 'studio.invalidDraftJson' })
          return
        }
        const editable = typeof body === 'object' && body !== null && 'canEdit' in body && body.canEdit === true
        setIsNew(false)
        setRevision(typeof body === 'object' && body !== null && 'revision' in body && typeof body.revision === 'number'
          ? body.revision : 0)
        setCanEdit(editable)
        setBaseline(initial)
        if (editable) {
          const published = await fetch(`${url}/active`, {
            credentials: 'same-origin',
            signal: controller.signal,
          }).catch(() => undefined)
          if (!active) return
          setHasActive(published?.ok === true)
        } else {
          setHasActive(false)
        }
        setLoaded(true)
      } catch (error) {
        if (!active || (error instanceof DOMException && error.name === 'AbortError')) return
        setLoadError({ key: 'studio.loadFailed' })
      }
    })()
    return () => {
      active = false
      controller.abort()
    }
  }, [url])

  async function save(content: string) {
    setValidation({ fieldErrors: {}, messages: [] })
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
        const parsed = parseServerErrors(await response.json().catch(() => undefined))
        setValidation(parsed.messages.length > 0
          ? parsed
          : { fieldErrors: {}, messages: [`${t('studio.saveFailed')} (400)`] })
        return false
      }
      if (response.status === 409) {
        const body: unknown = await response.json().catch(() => undefined)
        const current = typeof body === 'object' && body !== null && 'currentRevision' in body
          ? ` (${String(body.currentRevision)})` : ''
        setValidation({ fieldErrors: {}, messages: [`${t('studio.conflict')}${current}`] })
        return false
      }
      if (!response.ok) {
        setValidation({ fieldErrors: {}, messages: [`${t('studio.saveFailed')} (${response.status})`] })
        return false
      }
      const body: unknown = await response.json().catch(() => undefined)
      if (typeof body === 'object' && body !== null && 'revision' in body && typeof body.revision === 'number')
        setRevision(body.revision)
      setIsNew(false)
      setBaseline(content)
      setNotice(t('studio.saved'))
      onSaved?.()
      return true
    } catch {
      setValidation({ fieldErrors: {}, messages: [t('studio.saveFailed')] })
      return false
    } finally {
      setSaving(false)
    }
  }

  async function discard() {
    setValidation({ fieldErrors: {}, messages: [] })
    setNotice('')
    setSaving(true)
    try {
      const published = await fetch(`${url}/active`, { credentials: 'same-origin' })
      if (published.status === 404) {
        setHasActive(false)
        return
      }
      if (!published.ok) {
        setValidation({ fieldErrors: {}, messages: [`${t('studio.loadFailed')} (${published.status})`] })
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
        setValidation({ fieldErrors: {}, messages: [`${t('studio.conflict')}${current}`] })
        return
      }
      if (!response.ok) {
        setValidation({ fieldErrors: {}, messages: [`${t('studio.saveFailed')} (${response.status})`] })
        return
      }
      const saved: unknown = await response.json().catch(() => undefined)
      const applied = applyRef.current(activeContent)
      if (applied !== null) setBaseline(applied)
      if (typeof saved === 'object' && saved !== null && 'revision' in saved && typeof saved.revision === 'number')
        setRevision(saved.revision)
      setNotice(t('studio.saved'))
      onSaved?.()
    } finally {
      setSaving(false)
    }
  }

  async function remove() {
    setValidation({ fieldErrors: {}, messages: [] })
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
        setValidation({
          fieldErrors: {},
          messages: [errorCode === 'unknown_application' ? `${t('studio.deleteFailed')} (404)` : t('studio.noDraft')],
        })
        return
      }
      if (!response.ok) {
        setValidation({ fieldErrors: {}, messages: [`${t('studio.deleteFailed')} (${response.status})`] })
        return
      }
      setBaseline(currentSerialized)
      onDirtyChange?.(false)
      setNotice(t('studio.deleteSuccess'))
      onDeleted?.()
    } catch {
      setValidation({ fieldErrors: {}, messages: [t('studio.deleteFailed')] })
    } finally {
      setSaving(false)
    }
  }

  function clearFeedback() {
    setNotice('')
    setValidation({ fieldErrors: {}, messages: [] })
  }

  return {
    loaded,
    isNew,
    revision,
    canEdit,
    hasActive,
    saving,
    loadError,
    notice,
    validation,
    isDirty,
    save,
    discard,
    remove,
    clearFeedback,
  }
}
