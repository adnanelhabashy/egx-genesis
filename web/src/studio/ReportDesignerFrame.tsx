import { useCallback, useEffect, useRef, useState } from 'react'
import { EyeIcon, SaveIcon, SendIcon } from 'lucide-react'
import { csrfToken } from '../csrf'
import { useLocale } from '../i18n/LocaleProvider'
import { Alert, AlertDescription } from '../ui/components/alert'
import { Badge } from '../ui/components/badge'
import { Button } from '../ui/components/button'
import { Card, CardContent } from '../ui/components/card'
import { Skeleton } from '../ui/components/skeleton'
import type { ElsaStudioHost } from './StudioShell'

export interface ReportDesignerFrameProps {
  application: string
  definitionKey: string
  elsa?: ElsaStudioHost | null
  canEdit?: boolean
  onSaved?: () => void
  onSubmit: () => void
}

interface ReportDraft {
  title: string
  view: string
  revision: number
  canEdit: boolean
}

export default function ReportDesignerFrame({
  application, definitionKey, elsa, canEdit = true, onSaved, onSubmit,
}: ReportDesignerFrameProps) {
  const { t, locale, dir } = useLocale()
  const frameRef = useRef<HTMLIFrameElement | null>(null)
  const [draft, setDraft] = useState<ReportDraft | null>(null)
  const [error, setError] = useState(false)
  const [savedNotice, setSavedNotice] = useState(false)
  const [submitting, setSubmitting] = useState(false)
  const [mode, setMode] = useState(() => document.documentElement.classList.contains('dark') ? 'dark' : 'light')

  useEffect(() => {
    const observer = new MutationObserver(() => {
      setMode(document.documentElement.classList.contains('dark') ? 'dark' : 'light')
    })
    observer.observe(document.documentElement, { attributes: true, attributeFilter: ['class'] })
    return () => observer.disconnect()
  }, [])

  const load = useCallback(async () => {
    const base = `/api/design/applications/${encodeURIComponent(application)}/definitions/Report/${encodeURIComponent(definitionKey)}`
    try {
      const response = await fetch(base, { credentials: 'same-origin' })
      const payload = response.ok ? response : await fetch(`${base}/active`, { credentials: 'same-origin' })
      const body = await payload.json()
      const parsed = typeof body.content === 'string' ? JSON.parse(body.content) as { title?: string; view?: string } : {}
      setDraft({
        title: parsed.title ?? definitionKey,
        view: parsed.view ?? '',
        revision: typeof body.revision === 'number' ? body.revision : 0,
        canEdit: canEdit && body.canEdit !== false,
      })
    } catch {
      setError(true)
    }
  }, [application, definitionKey, canEdit])

  useEffect(() => { void load() }, [load])

  useEffect(() => {
    const onMessage = (event: MessageEvent) => {
      if (event.data?.type === 'egx-report-saved') {
        setSavedNotice(true)
        void load()
        onSaved?.()
      }
    }
    window.addEventListener('message', onMessage)
    return () => window.removeEventListener('message', onMessage)
  }, [load, onSaved])

  const encodedKey = encodeURIComponent(definitionKey)
  const designerBase = elsa
    ? `https://${encodeURIComponent(application)}.${elsa.platformDomain}:${elsa.port}`
    : ''
  const designerUrl = `${designerBase}/reports/${encodedKey}/designer?lang=${locale}&mode=${mode}`

  function requestSave() {
    frameRef.current?.contentWindow?.postMessage({ type: 'egx-save-report' }, designerBase || location.origin)
    setSavedNotice(true)
    window.setTimeout(() => {
      void load()
      onSaved?.()
    }, 800)
  }

  async function preview() {
    try {
      const response = await fetch(
        `/api/design/applications/${encodeURIComponent(application)}/reports/${encodedKey}/preview`,
        {
          method: 'POST',
          credentials: 'same-origin',
          headers: { 'Content-Type': 'application/json', 'X-CSRF-Token': await csrfToken() },
          body: JSON.stringify({ format: 'pdf' }),
        },
      )
      if (!response.ok) throw new Error(String(response.status))
      const url = URL.createObjectURL(await response.blob())
      window.open(url, '_blank', 'noopener')
    } catch {
      setError(true)
    }
  }

  async function submit() {
    setSubmitting(true)
    setError(false)
    try {
      const response = await fetch(`/api/design/applications/${encodeURIComponent(application)}/review/submit`, {
        method: 'POST',
        credentials: 'same-origin',
        headers: { 'Content-Type': 'application/json', 'X-CSRF-Token': await csrfToken() },
        body: '{}',
      })
      if (!response.ok) {
        setError(true)
        return
      }
      onSubmit()
    } catch {
      setError(true)
    } finally {
      setSubmitting(false)
    }
  }

  return (
    <div className="space-y-4">
      <Card>
        <CardContent className="flex flex-wrap items-center justify-between gap-3 pt-5">
          <div className="flex items-center gap-2">
            <h2 className="text-base font-semibold">{draft?.title ?? definitionKey}</h2>
            {draft && <Badge variant="outline" className="egx-tabular">{t('studio.draftRevision').replace('{revision}', String(draft.revision))}</Badge>}
          </div>
          <div className="flex flex-wrap items-center gap-2">
            <Button type="button" variant="outline" size="sm" onClick={() => void preview()}>
              <EyeIcon className="size-4" aria-hidden="true" />
              <span>{t('runtime.reportPreview')}</span>
            </Button>
            {draft?.canEdit && (
              <>
                <Button type="button" size="sm" onClick={requestSave}>
                  <SaveIcon className="size-4" aria-hidden="true" />
                  <span>{t('studio.saveDraft')}</span>
                </Button>
                <Button type="button" size="sm" variant="outline" onClick={() => void submit()} loading={submitting}>
                  <SendIcon className="size-4" aria-hidden="true" />
                  <span>{t('studio.submitForReview')}</span>
                </Button>
              </>
            )}
          </div>
        </CardContent>
      </Card>

      {savedNotice && (
        <Alert variant="success">
          <AlertDescription role="status" aria-live="polite">{t('studio.saved')}</AlertDescription>
        </Alert>
      )}
      {error && (
        <Alert variant="destructive">
          <AlertDescription role="alert">{t('studio.reportActionFailed')}</AlertDescription>
        </Alert>
      )}
      {!draft && !error ? (
        <Skeleton className="h-[70vh] w-full" />
      ) : (
        <iframe
          ref={frameRef}
          key={designerUrl}
          title={t('studio.designerFrameTitle')}
          src={designerUrl}
          dir={dir}
          className="h-[72vh] min-h-[520px] w-full rounded-[var(--card-radius)] border border-border bg-card"
        />
      )}
    </div>
  )
}
