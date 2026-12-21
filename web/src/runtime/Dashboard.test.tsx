import { act, cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react'
import { afterEach, expect, test, vi } from 'vitest'
import { LocaleProvider } from '../i18n/LocaleProvider'
import type { PageDefinition } from './pageSchema'
import PageRenderer from './PageRenderer'
import { ChartCard } from './ChartCard'
import { KpiCard } from './KpiCard'

const echartsMocks = vi.hoisted(() => {
  const mocks = {
    registerLocale: vi.fn(),
    setOption: vi.fn(),
    dispose: vi.fn(),
    init: vi.fn(),
  }
  mocks.init.mockImplementation(() => ({ setOption: mocks.setOption, dispose: mocks.dispose }))
  return mocks
})

vi.mock('echarts', () => ({
  registerLocale: echartsMocks.registerLocale,
  init: echartsMocks.init,
}))
vi.mock('echarts/i18n/langAR-obj.js', () => ({ default: { name: 'AR' } }))

afterEach(() => {
  cleanup()
  echartsMocks.init.mockClear()
  echartsMocks.setOption.mockClear()
  echartsMocks.dispose.mockClear()
  vi.unstubAllGlobals()
})

const kpiComponent = {
  id: 'open-cases',
  label: 'Open cases',
  entity: 'Disclosure',
  aggregate: 'count' as const,
}

const chartComponent = {
  id: 'by-reason',
  label: 'Amount by reason',
  entity: 'Disclosure',
  groupBy: 'reason',
  valueField: 'amount',
  aggregate: 'sum' as const,
  chartType: 'bar' as const,
}

const chartBody = {
  id: 'by-reason',
  type: 'chart',
  chartType: 'bar',
  categories: ['fees', 'licensing'],
  series: [{ name: 'amount', values: [4200.5, 5800] }],
}

function jsonResponse(body: unknown, status = 200) {
  return new Response(JSON.stringify(body), {
    status,
    headers: { 'Content-Type': 'application/json' },
  })
}

test('Kpi_and_chart_states', async () => {
  // KPI: loading then ready.
  let resolveKpi!: (response: Response) => void
  vi.stubGlobal('fetch', vi.fn(() => new Promise<Response>((resolve) => { resolveKpi = resolve })))
  const kpiRender = render(
    <LocaleProvider initialLocale="ar">
      <KpiCard pageKey="operations" component={kpiComponent} />
    </LocaleProvider>,
  )
  expect(screen.getByRole('status').textContent).toContain('جارٍ التحميل')
  await act(async () => {
    resolveKpi(jsonResponse({ id: 'open-cases', type: 'kpi', label: 'Open cases', value: 12 }))
  })
  expect(await screen.findByText('12')).toBeTruthy()
  kpiRender.unmount()

  // KPI: an empty value is an empty state, not an error.
  vi.stubGlobal('fetch', vi.fn(async () => jsonResponse({
    id: 'open-cases', type: 'kpi', label: 'Open cases', value: null,
  })))
  render(
    <LocaleProvider initialLocale="ar">
      <KpiCard pageKey="operations" component={kpiComponent} />
    </LocaleProvider>,
  )
  expect(await screen.findByText('لا توجد بيانات لعرضها.')).toBeTruthy()
  expect(screen.queryByText('تعذّر تحميل البيانات.')).toBeNull()
  cleanup()

  // KPI: error with retry.
  const kpiFetches: string[] = []
  let kpiCalls = 0
  vi.stubGlobal('fetch', vi.fn(async (input: RequestInfo | URL) => {
    kpiFetches.push(String(input instanceof Request ? input.url : input))
    kpiCalls += 1
    return kpiCalls === 1
      ? new Response('{}', { status: 500 })
      : jsonResponse({ id: 'open-cases', type: 'kpi', label: 'Open cases', value: 7 })
  }))
  render(
    <LocaleProvider initialLocale="ar">
      <KpiCard pageKey="operations" component={kpiComponent} />
    </LocaleProvider>,
  )
  expect(await screen.findByText('تعذّر تحميل البيانات.')).toBeTruthy()
  fireEvent.click(screen.getByRole('button', { name: 'إعادة المحاولة' }))
  expect(await screen.findByText('7')).toBeTruthy()
  expect(kpiFetches).toHaveLength(2)
  expect(kpiFetches[0]).toBe('/api/runtime/pages/operations/components/open-cases/data')
  cleanup()

  // Chart: loading then ready in Arabic, with the AR locale, aria option and description.
  let resolveChart!: (response: Response) => void
  vi.stubGlobal('fetch', vi.fn(() => new Promise<Response>((resolve) => { resolveChart = resolve })))
  render(
    <LocaleProvider initialLocale="ar">
      <ChartCard pageKey="operations" component={chartComponent} />
    </LocaleProvider>,
  )
  expect(screen.getByRole('status').textContent).toContain('جارٍ التحميل')
  await act(async () => {
    resolveChart(jsonResponse(chartBody))
  })
  const image = await screen.findByRole('img')
  expect(echartsMocks.registerLocale).toHaveBeenCalledWith('AR', expect.anything())
  expect(echartsMocks.init).toHaveBeenCalledWith(expect.any(HTMLElement), undefined, {
    renderer: 'canvas',
    locale: 'AR',
  })
  expect(echartsMocks.setOption).toHaveBeenCalledWith(expect.objectContaining({
    aria: expect.objectContaining({
      enabled: true,
      label: { data: { excludeDimensionId: [0] } },
    }),
    xAxis: expect.objectContaining({ data: ['fees', 'licensing'], inverse: true }),
    yAxis: expect.objectContaining({ position: 'right' }),
  }))
  const description = image.getAttribute('aria-label') ?? ''
  expect(description).toContain('هذا رسم بياني')
  expect(description).toContain('قيمة العنصر fees هي 4,200.5')
  expect(description).toContain('قيمة العنصر licensing هي 5,800')
  expect(image.getAttribute('role')).toBe('img')
  cleanup()

  // Chart: an empty series is an empty state, not an error, and draws no chart.
  vi.stubGlobal('fetch', vi.fn(async () => jsonResponse({
    id: 'by-reason',
    type: 'chart',
    chartType: 'bar',
    categories: [],
    series: [{ name: 'amount', values: [] }],
  })))
  render(
    <LocaleProvider initialLocale="ar">
      <ChartCard pageKey="operations" component={chartComponent} />
    </LocaleProvider>,
  )
  expect(await screen.findByText('لا توجد بيانات لعرضها.')).toBeTruthy()
  expect(screen.queryByRole('img')).toBeNull()
  expect(screen.queryByText('تعذّر تحميل البيانات.')).toBeNull()
  cleanup()

  // Chart: error with retry.
  let chartCalls = 0
  vi.stubGlobal('fetch', vi.fn(async () => {
    chartCalls += 1
    return chartCalls === 1 ? new Response('{}', { status: 500 }) : jsonResponse(chartBody)
  }))
  render(
    <LocaleProvider initialLocale="ar">
      <ChartCard pageKey="operations" component={chartComponent} />
    </LocaleProvider>,
  )
  expect(await screen.findByText('تعذّر تحميل البيانات.')).toBeTruthy()
  fireEvent.click(screen.getByRole('button', { name: 'إعادة المحاولة' }))
  expect(await screen.findByRole('img')).toBeTruthy()
})

test('Refresh_refetches', async () => {
  let kpiValue = 12
  let chartValues = [4200.5]
  const calls: string[] = []
  vi.stubGlobal('fetch', vi.fn(async (input: RequestInfo | URL) => {
    const url = String(input instanceof Request ? input.url : input)
    calls.push(url)
    if (url.includes('/components/open-cases/data'))
      return jsonResponse({ id: 'open-cases', type: 'kpi', label: 'Open cases', value: kpiValue })
    return jsonResponse({
      id: 'by-reason',
      type: 'chart',
      chartType: 'bar',
      categories: ['fees'],
      series: [{ name: 'amount', values: chartValues }],
    })
  }))
  const before = window.location.href
  render(
    <LocaleProvider initialLocale="ar">
      <KpiCard pageKey="operations" component={kpiComponent} />
      <ChartCard pageKey="operations" component={chartComponent} />
    </LocaleProvider>,
  )
  expect(await screen.findByText('12')).toBeTruthy()
  expect(await screen.findByRole('img')).toBeTruthy()

  const kpiRegion = screen.getByRole('region', { name: 'Open cases' })
  const chartRegion = screen.getByRole('region', { name: 'Amount by reason' })
  kpiValue = 13
  chartValues = [99]
  fireEvent.click(within(kpiRegion).getByRole('button', { name: 'تحديث' }))
  expect(await screen.findByText('13')).toBeTruthy()
  expect(calls.at(-1)).toBe('/api/runtime/pages/operations/components/open-cases/data?refresh=1')

  fireEvent.click(within(chartRegion).getByRole('button', { name: 'تحديث' }))
  await waitFor(() => {
    expect(calls.at(-1)).toBe('/api/runtime/pages/operations/components/by-reason/data?refresh=1')
    expect(echartsMocks.setOption).toHaveBeenLastCalledWith(expect.objectContaining({
      series: [expect.objectContaining({ data: [99] })],
    }))
  })
  expect(screen.getByText('13')).toBeTruthy()
  expect(window.location.href).toBe(before)
})

test('Dashboard_mounts_kpi_and_chart', async () => {
  const schema: PageDefinition = {
    root: { component: 'page', props: { title: 'Operations' } },
    components: {
      'open-cases': {
        component: 'kpi',
        version: 1,
        props: { label: 'Open cases', entity: 'Disclosure', aggregate: 'count', filters: [] },
        children: [],
      },
      'by-reason': {
        component: 'chart',
        version: 1,
        props: {
          label: 'Amount by reason',
          entity: 'Disclosure',
          groupBy: 'reason',
          valueField: 'amount',
          aggregate: 'sum',
          chartType: 'bar',
          filters: [],
        },
        children: [],
      },
    },
    roles: ['clerk'],
  }
  const urls: string[] = []
  vi.stubGlobal('fetch', vi.fn(async (input: RequestInfo | URL) => {
    const url = String(input instanceof Request ? input.url : input)
    urls.push(url)
    if (url.endsWith('/components/open-cases/data'))
      return jsonResponse({ id: 'open-cases', type: 'kpi', label: 'Open cases', value: 12 })
    return jsonResponse(chartBody)
  }))
  render(
    <LocaleProvider initialLocale="ar">
      <PageRenderer pageKey="operations" schema={schema} />
    </LocaleProvider>,
  )
  expect(await screen.findByText('12')).toBeTruthy()
  expect(await screen.findByRole('img')).toBeTruthy()
  expect(urls).toContain('/api/runtime/pages/operations/components/open-cases/data')
  expect(urls).toContain('/api/runtime/pages/operations/components/by-reason/data')
  expect(screen.queryByRole('note')).toBeNull()
})
