/** Window bridge for the offline harness (same pattern as the P4 spike). */
export type UiRtlSpikeHandle = Record<string, never>

declare global {
  interface Window {
    __uiRtlSpike: UiRtlSpikeHandle
  }
}

/** The handle the page assigns facts to and the harness reads. */
export const spikeHandle: UiRtlSpikeHandle = {}

if (typeof window !== 'undefined') {
  window.__uiRtlSpike = spikeHandle
}
