import * as echarts from 'echarts'
import arLocale from 'echarts/i18n/langAR-obj.js'
import { useCallback, useEffect, useRef, useState, type JSX } from 'react'
import { formatNumber } from '../i18n/format'
import { useLocale } from '../i18n/LocaleProvider'
import { Alert, AlertDescription } from '../ui/components/alert'
import { Button } from '../ui/components/button'
import { Card, CardContent, CardHeader, CardTitle } from '../ui/components/card'

export type ChartCardProps = {
  /** A change loads the data again, and the old value stays until the new one is there (#530). */
  refreshKey?: number
  pageKey: string
  component: {
    id: string
    label: string
    entity: string
    groupBy: string
    valueField: string
    aggregate: 'count' | 'sum' | 'avg' | 'min' | 'max'
    chartType: 'bar' | 'line' | 'pie'
  }
}

type ChartData = {
  chartType: 'bar' | 'line' | 'pie'
  categories: string[]
  name: string
  values: number[]
}

type ChartState =
  | { status: 'loading' }
  | { status: 'error' }
  | { status: 'empty' }
  | { status: 'ready'; data: ChartData }

function isChartType(value: unknown): value is ChartData['chartType'] {
  return value === 'bar' || value === 'line' || value === 'pie'
}

function parseChart(body: unknown, fallbackType: ChartData['chartType']): ChartData | null {
  if (typeof body !== 'object' || body === null || !('categories' in body)) return null
  const categories = body.categories
  if (!Array.isArray(categories) || !categories.every((entry) => typeof entry === 'string')) return null
  const chartType = 'chartType' in body && isChartType(body.chartType) ? body.chartType : fallbackType
  if (categories.length === 0) return { chartType, categories: [], name: '', values: [] }
  if (!('series' in body) || !Array.isArray(body.series) || body.series.length === 0) return null
  const first: unknown = body.series[0]
  if (typeof first !== 'object' || first === null || !('values' in first) || !Array.isArray(first.values))
    return null
  const values: unknown[] = first.values
  if (!values.every((entry) => entry === null || typeof entry === 'number')) return null
  return {
    chartType,
    categories,
    name: 'name' in first && typeof first.name === 'string' ? first.name : '',
    values: categories.map((_, index) => {
      const entry = values[index]
      return typeof entry === 'number' ? entry : 0
    }),
  }
}

export function ChartCard({ pageKey, component, refreshKey = 0 }: ChartCardProps): JSX.Element {
  const { t, locale, dir } = useLocale()
  const [state, setState] = useState<ChartState>({ status: 'loading' })
  const container = useRef<HTMLDivElement | null>(null)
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
      const data = parseChart(body, component.chartType)
      if (!data) setState({ status: 'error' })
      else if (data.categories.length === 0) setState({ status: 'empty' })
      else setState({ status: 'ready', data })
    } catch {
      if (!controller.signal.aborted) setState({ status: 'error' })
    }
  }, [component.chartType, component.id, pageKey])

  useEffect(() => {
    void load(refreshKey > 0, refreshKey > 0)
    return () => controllerRef.current?.abort()
  }, [load, refreshKey])

  const description = state.status === 'ready'
    ? (() => {
        const items = state.data.categories.map((category, index) =>
          t('dashboard.chartItem')
            .replace('{category}', category)
            .replace('{value}', formatNumber(locale, state.data.values[index] ?? 0)))
        return t('dashboard.chartDescription')
          .replace('{label}', label)
          .replace('{items}', items.join(locale === 'ar' ? '، ' : ', '))
      })()
    : label

  useEffect(() => {
    const element = container.current
    if (state.status !== 'ready' || !element) return
    echarts.registerLocale('AR', arLocale)
    const chart = echarts.init(element, undefined, { renderer: 'canvas', locale: 'AR' })
    const data = state.data
    const option: echarts.EChartsOption = {
      textStyle: { fontFamily: "'Noto Sans Arabic', sans-serif" },
      aria: {
        enabled: true,
        // ECharts uses the first dimension as the category name; announce only the value.
        label: { data: { excludeDimensionId: [0] } },
      },
      animation: false,
      tooltip: data.chartType === 'pie' ? { trigger: 'item' } : { trigger: 'axis' },
      ...(data.chartType === 'pie'
        ? {
            legend: { type: 'scroll' },
            series: [{
              name: data.name,
              type: 'pie',
              data: data.categories.map((category, index) => ({
                name: category,
                value: data.values[index] ?? 0,
              })),
            }],
          }
        : {
            // RTL layout: the value axis sits on the right edge (ADR-0043).
            yAxis: { position: 'right' as const },
            xAxis: { type: 'category', inverse: true, data: data.categories },
            series: [{ name: data.name, type: data.chartType, data: data.values }],
          }),
    }
    chart.setOption(option)
    return () => chart.dispose()
  }, [state])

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
            <div
              ref={container}
              role="img"
              aria-label={description}
              data-testid={`chart-${component.id}`}
              className="h-80 w-full"
            />
          )}
        </CardContent>
      </Card>
    </section>
  )
}
