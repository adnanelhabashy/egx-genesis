import type { Data } from '@puckeditor/core'

/** Facts the Playwright harness reads about the ECharts instance. */
export type ChartFacts = {
  locale: string
  categories: string[]
  yAxisPosition: string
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

/** The handle the page assigns facts to and the harness reads. */
export const spikeHandle: UiRtlSpikeHandle = { chart: null, puckData: null }

if (typeof window !== 'undefined') {
  window.__uiRtlSpike = spikeHandle
}
