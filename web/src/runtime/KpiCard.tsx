import { useCallback, useEffect, useRef, useState, type JSX } from 'react'
import { formatNumber } from '../i18n/format'
import { useLocale } from '../i18n/LocaleProvider'
import { Alert, AlertDescription } from '../ui/components/alert'
import { Button } from '../ui/components/button'
import { Card, CardContent, CardHeader, CardTitle } from '../ui/components/card'

export type KpiCardProps = {
  /** A change loads the data again, and the old value stays until the new one is there (#530). */
  refreshKey?: number
  pageKey: string
  component: {
    id: string
    label: string
    entity: string
    valueField?: string
    aggregate: 'count' | 'sum' | 'avg' | 'min' | 'max'
  }
}

type KpiState =
  | { status: 'loading' }
  | { status: 'error' }
  | { status: 'empty' }
  | { status: 'ready'; value: number }

export function KpiCard({ pageKey, component, refreshKey = 0 }: KpiCardProps): JSX.Element {
  const { t, locale, dir } = useLocale()
  const [state, setState] = useState<KpiState>({ status: 'loading' })
  const controllerRef = useRef<AbortController | null>(null)
  const label = component.label ?? ''

  const load = useCallback(async (refresh: boolean, quiet = false) => {
    controllerRef.current?.abort()
    const controller = new AbortController()
    controllerRef.current = controller
    if (!quiet) setState({ status: 'loading' })
    try {
      const url = `/api/runtime/pages/${encodeURIComponent(pageKey)}/components/${encodeURIComponent(component.id)}/data${refresh ? '?refresh=1' : ''}`
      const response = await fetch(url, { credentials: 'same-origin', signal: controller.signal })
      if (controller.signal.aborted) return
      if (!response.ok) {
        setState({ status: 'error' })
        return
      }
      const body: unknown = await response.json()
      if (controller.signal.aborted) return
      if (typeof body !== 'object' || body === null || !('value' in body)) {
        setState({ status: 'error' })
        return
      }
      const value = body.value
      if (value === null) setState({ status: 'empty' })
      else if (typeof value === 'number') setState({ status: 'ready', value })
      else setState({ status: 'error' })
    } catch {
      if (!controller.signal.aborted) setState({ status: 'error' })
    }
  }, [component.id, pageKey])

  useEffect(() => {
    void load(refreshKey > 0, refreshKey > 0)
    return () => controllerRef.current?.abort()
  }, [load, refreshKey])

  return (
    <section aria-label={label} dir={dir}>
      <Card>
        <CardHeader className="flex flex-row items-center justify-between gap-3">
          <CardTitle>{label}</CardTitle>
          <Button type="button" size="sm" variant="outline" onClick={() => void load(true)}>
            {t('dashboard.refresh')}
          </Button>
        </CardHeader>
        <CardContent className="space-y-3">
          {state.status === 'loading' && (
            <p role="status" aria-live="polite" className="text-sm text-muted-foreground">
              {t('common.loading')}
            </p>
          )}
          {state.status === 'error' && (
            <div className="space-y-3">
              <Alert variant="destructive">
                <AlertDescription>{t('dashboard.error')}</AlertDescription>
              </Alert>
              <Button type="button" size="sm" variant="outline" onClick={() => void load(true)}>
                {t('dashboard.retry')}
              </Button>
            </div>
          )}
          {state.status === 'empty' && (
            <p className="text-sm text-muted-foreground">{t('dashboard.empty')}</p>
          )}
          {state.status === 'ready' && (
            <p className="text-3xl font-semibold tracking-tight">{formatNumber(locale, state.value)}</p>
          )}
        </CardContent>
      </Card>
    </section>
  )
}
