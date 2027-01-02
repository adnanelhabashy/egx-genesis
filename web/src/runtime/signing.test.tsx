import { afterEach, expect, test, vi } from 'vitest'
import type { PointerEvent } from 'react'
import { canvasPoint, loadSigningPage } from './signing'

const drawPdfPage = vi.hoisted(() => vi.fn(async () => 'data:image/png;base64,DRAWN'))
vi.mock('./pdfPage', () => ({ drawPdfPage }))

afterEach(() => {
  vi.useRealTimers()
  vi.unstubAllGlobals()
})

const at = (clientX: number, clientY: number, shown: { width: number; height: number }) => {
  const canvas = document.createElement('canvas')
  canvas.width = 420
  canvas.height = 160
  canvas.getBoundingClientRect = () => ({ left: 100, top: 50, ...shown }) as DOMRect
  return canvasPoint({ currentTarget: canvas, clientX, clientY } as unknown as PointerEvent<HTMLCanvasElement>)
}

test('The far corner of a canvas shown larger or smaller stays on its bitmap', () => {
  expect(at(940, 370, { width: 840, height: 320 })).toEqual({ x: 420, y: 160 })
  expect(at(310, 130, { width: 210, height: 80 })).toEqual({ x: 420, y: 160 })
  expect(at(100, 50, { width: 840, height: 320 })).toEqual({ x: 0, y: 0 })
})

const page = () => new Response(new Uint8Array([1, 2, 3]), { status: 200, headers: { 'X-Signature-Intent': 'intent-1' } })

test('A busy document store is retried until the page is ready', async () => {
  vi.useFakeTimers()
  const fetchMock = vi.fn()
    .mockResolvedValueOnce(new Response('{}', { status: 503 }))
    .mockResolvedValueOnce(new Response('{}', { status: 503 }))
    .mockImplementation(async () => page())
  vi.stubGlobal('fetch', fetchMock)
  const loading = loadSigningPage('/page/1', 1, () => true)
  await vi.advanceTimersByTimeAsync(3_000)
  vi.useRealTimers()
  expect(await loading).toEqual({ url: 'data:image/png;base64,AQID', intentId: 'intent-1' })
  expect(fetchMock).toHaveBeenCalledTimes(3)
})

test('A store that stays busy ends in a failure, and a refusal is not retried', async () => {
  vi.useFakeTimers()
  const busy = vi.fn(async () => new Response('{}', { status: 503 }))
  vi.stubGlobal('fetch', busy)
  const loading = loadSigningPage('/page/1', 1, () => true)
  await vi.advanceTimersByTimeAsync(10_000)
  expect(await loading).toBeNull()
  expect(busy).toHaveBeenCalledTimes(4)

  const refused = vi.fn(async () => new Response('{}', { status: 404 }))
  vi.stubGlobal('fetch', refused)
  expect(await loadSigningPage('/page/1', 1, () => true)).toBeNull()
  expect(refused).toHaveBeenCalledTimes(1)
})

test('A store that cannot draw pages sends the PDF, and the asked page is drawn here', async () => {
  vi.stubGlobal('fetch', vi.fn(async () => new Response(new Uint8Array([37, 80, 68, 70]), {
    headers: { 'Content-Type': 'application/pdf', 'X-Signature-Intent': 'intent-1' },
  })))
  expect(await loadSigningPage('/page/3', 3, () => true))
    .toEqual({ url: 'data:image/png;base64,DRAWN', intentId: 'intent-1' })
  expect(drawPdfPage).toHaveBeenCalledWith(new Uint8Array([37, 80, 68, 70]), 3)
})
