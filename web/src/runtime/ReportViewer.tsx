import { lazy, Suspense, useEffect, useState } from 'react'
import { csrfToken } from '../csrf'
import { useLocale } from '../i18n/LocaleProvider'
import { Alert, AlertDescription } from '../ui/components/alert'
import { Button } from '../ui/components/button'
import { Card, CardContent, CardHeader, CardTitle } from '../ui/components/card'
import '../reporting/telerik-theme.css'

const TelerikViewer = lazy(() => import('./TelerikViewer'))

export interface ReportViewerProps {
  reportKey: string
  lang: 'ar' | 'en'
  parameters?: Record<string, string>
  onError?: (status: number) => void
}

interface ReportMetadata {
  key: string
  title: string
  parameters: { name: string; type: string; required: boolean }[]
  viewer: { serviceUrl: string; language: 'ar' | 'en' }
}

export default function ReportViewer({ reportKey, lang, parameters, onError }: ReportViewerProps) {
  const { t } = useLocale()
  const [metadata, setMetadata] = useState<ReportMetadata | null>(null)
  const [values, setValues] = useState<Record<string, string>>(() => ({ ...parameters }))
  const [csrf, setCsrf] = useState('')
  const [message, setMessage] = useState<string | null>(null)
  const [running, setRunning] = useState(false)
  const [viewer, setViewer] = useState<{ serviceUrl: string; parameters: Record<string, string> } | null>(null)

  useEffect(() => {
    let active = true
    void (async () => {
      try {
        const [response, token] = await Promise.all([
          fetch(`/api/runtime/reports/${encodeURIComponent(reportKey)}?lang=${lang}`, { credentials: 'same-origin' }),
          csrfToken(),
        ])
        if (!active) return
        if (!response.ok) {
          onError?.(response.status)
          setMessage(response.status === 404 ? t('error.notFound') : t('runtime.reportLoadFailed'))
          return
        }
        setCsrf(token)
        setMetadata(await response.json() as ReportMetadata)
      } catch {
        if (active) {
          onError?.(0)
          setMessage(t('runtime.reportLoadFailed'))
        }
      }
    })()
    return () => { active = false }
  }, [reportKey, lang, onError, t])

  const run = async (format: 'viewer' | 'pdf' | 'xlsx') => {
    setRunning(true)
    setMessage(null)
    try {
      const token = await csrfToken()
      const response = await fetch(`/api/runtime/reports/${encodeURIComponent(reportKey)}/run`, {
        method: 'POST',
        credentials: 'same-origin',
        headers: { 'Content-Type': 'application/json', 'X-CSRF-Token': token },
        body: JSON.stringify({ parameters: values, format, lang }),
      })
      if (!response.ok) {
        const body = await response.json().catch(() => undefined) as { error?: string; field?: string } | undefined
        onError?.(response.status)
        setMessage(body?.field
          ? t('runtime.reportParameterInvalid').replace('{field}', body.field)
          : response.status === 404 ? t('error.notFound') : t('runtime.reportRunFailed'))
        return
      }
      if (format === 'viewer') {
        const body = await response.json() as { serviceUrl: string }
        setViewer({ serviceUrl: body.serviceUrl, parameters: { ...values } })
        return
      }
      const blob = await response.blob()
      const url = URL.createObjectURL(blob)
      const link = document.createElement('a')
      link.href = url
      link.download = `${reportKey}.${format}`
      link.click()
      URL.revokeObjectURL(url)
    } catch {
      onError?.(0)
      setMessage(t('runtime.reportRunFailed'))
    } finally {
      setRunning(false)
    }
  }

  if (!metadata)
    return message
      ? <Alert variant="destructive"><AlertDescription>{message}</AlertDescription></Alert>
      : <p role="status" aria-live="polite">{t('common.loading')}</p>

  return (
    <section aria-labelledby="report-title" dir={lang === 'ar' ? 'rtl' : 'ltr'} className="egx-report-theme space-y-4">
      {message && <Alert variant="destructive"><AlertDescription>{message}</AlertDescription></Alert>}
      <Card>
        <CardHeader>
          <CardTitle id="report-title">{metadata.title}</CardTitle>
        </CardHeader>
        <CardContent className="space-y-4">
          {metadata.parameters.length > 0 && (
            <div className="grid gap-3 sm:grid-cols-2">
              {metadata.parameters.map((parameter) => (
                <label key={parameter.name} htmlFor={`report-param-${parameter.name}`} className="space-y-1 text-sm font-medium">
                  <span>{parameter.name}{parameter.required ? ' *' : ''}</span>
                  <input
                    id={`report-param-${parameter.name}`}
                    type={parameter.type === 'date' ? 'date' : parameter.type === 'number' ? 'number' : 'text'}
                    required={parameter.required}
                    value={values[parameter.name] ?? ''}
                    onChange={(event) => setValues((current) => ({ ...current, [parameter.name]: event.target.value }))}
                    className="block w-full rounded-md border border-input bg-background px-3 py-2 text-sm"
                  />
                </label>
              ))}
            </div>
          )}
          <div className="flex flex-wrap gap-2">
            <Button onClick={() => void run('viewer')} disabled={running}>{t('runtime.reportPreview')}</Button>
            <Button variant="outline" onClick={() => void run('pdf')} disabled={running}>
              {t('runtime.reportExportPdf')}
            </Button>
            <Button variant="outline" onClick={() => void run('xlsx')} disabled={running}>
              {t('runtime.reportExportExcel')}
            </Button>
          </div>
        </CardContent>
      </Card>
      {viewer && (
        <Suspense fallback={<p role="status">{t('common.loading')}</p>}>
          <TelerikViewer
            serviceUrl={viewer.serviceUrl}
            reportKey={metadata.key}
            lang={lang}
            csrf={csrf}
            parameters={viewer.parameters}
            onError={onError}
          />
        </Suspense>
      )}
    </section>
  )
}
