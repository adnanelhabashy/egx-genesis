import type { Data } from '@puckeditor/core'

/** Facts the Playwright harness reads about the ECharts instance. */
export type ChartFacts = {
  firstCategory: string
  yAxisPosition: string
  firstCategoryIsRightmost: boolean
}

/** Window bridge for the offline harness (same pattern as the P4 spike). */
export type UiRtlSpikeHandle = {
  readChart: (() => ChartFacts) | null
  puckData: Data | null
}

declare global {
  interface Window {
    __uiRtlSpike: UiRtlSpikeHandle
  }
}

/** The handle the page assigns facts to and the harness reads. */
export const spikeHandle: UiRtlSpikeHandle = { readChart: null, puckData: null }

if (typeof window !== 'undefined') {
  window.__uiRtlSpike = spikeHandle
}
