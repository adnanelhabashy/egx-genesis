import type { Data } from '@puckeditor/core'

/** Facts the Playwright harness reads about the ECharts instance. */
export type ChartFacts = {
  locale: string
  categories: string[]
  yAxisPosition: string | null
  xAxisInverse: boolean
}

/** Window bridge for the offline harness (same pattern as the P4 spike). */
export type UiRtlSpikeHandle = {
  chart: ChartFacts | null
  puckData: Data | null
}

declare global {
  interface Window {
    __uiRtlSpike: UiRtlSpikeHandle
  }
}

const handle: UiRtlSpikeHandle = { chart: null, puckData: null }

if (typeof window !== 'undefined') {
  window.__uiRtlSpike = handle
}

/** Records the chart facts once the ECharts instance exists. */
export function setChartHandle(chart: ChartFacts): void {
  handle.chart = chart
}

/** Records the current Puck data so the harness can assert on it. */
export function setPuckData(data: Data): void {
  handle.puckData = data
}
