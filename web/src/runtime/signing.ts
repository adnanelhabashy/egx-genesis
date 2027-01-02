// Shared by the in-app Signature Step and the Email Approval page (ADR-0060, ADR-0061).
import type { PointerEvent } from 'react'

/** A pointer position in the canvas's own pixels. CSS sizes the canvas to its container, so a
 * position in screen pixels would shift the ink and cut off whatever passes the bitmap's edge. */
export function canvasPoint(event: PointerEvent<HTMLCanvasElement>): { x: number; y: number } {
  const canvas = event.currentTarget
  const rect = canvas.getBoundingClientRect()
  return {
    x: (event.clientX - rect.left) * (rect.width > 0 ? canvas.width / rect.width : 1),
    y: (event.clientY - rect.top) * (rect.height > 0 ? canvas.height / rect.height : 1),
  }
}

/** Waits between attempts while the document store is still rendering a just-stored page. */
const RETRY_DELAYS_MS = [1_000, 2_000, 4_000]

/** One signing preview page and the review intent its response carries, or null when it cannot
 * be shown. Only 503 (the store is busy) is retried; a refusal is final. A store that cannot draw
 * pages sends the PDF, and the page is drawn here. */
export async function loadSigningPage(url: string, pageNumber: number, isActive: () => boolean):
Promise<{ url: string; intentId: string } | null> {
  for (let attempt = 0; ; attempt++) {
    const response = await fetch(url, { credentials: 'same-origin' })
    if (response.status === 503 && attempt < RETRY_DELAYS_MS.length && isActive()) {
      await new Promise((resolve) => setTimeout(resolve, RETRY_DELAYS_MS[attempt]))
      if (!isActive()) return null
      continue
    }
    const intentId = response.headers.get('X-Signature-Intent')
    if (!response.ok || !intentId) return null
    const bytes = new Uint8Array(await (await response.blob()).arrayBuffer())
    if (response.headers.get('Content-Type')?.startsWith('application/pdf')) {
      const { drawPdfPage } = await import('./pdfPage')
      return { url: await drawPdfPage(bytes, pageNumber), intentId }
    }
    // A data URL stays inside the page's img-src 'self' data: CSP without a blob allowance.
    const binary = Array.from(bytes, (byte) => String.fromCharCode(byte)).join('')
    return { url: `data:image/png;base64,${btoa(binary)}`, intentId }
  }
}
