import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react'
import { afterEach, beforeAll, beforeEach, expect, test, vi } from 'vitest'
import SignPage from './SignPage'

const canvasContext = {
  beginPath: vi.fn(),
  moveTo: vi.fn(),
  lineTo: vi.fn(),
  stroke: vi.fn(),
  clearRect: vi.fn(),
  lineCap: '',
  lineJoin: '',
  lineWidth: 1,
  strokeStyle: '',
}

beforeAll(() => {
  HTMLCanvasElement.prototype.getContext = vi.fn(() =>
    canvasContext) as unknown as typeof HTMLCanvasElement.prototype.getContext
  HTMLCanvasElement.prototype.toDataURL = vi.fn(() => 'data:image/png;base64,ZHJhd24=')
  Element.prototype.setPointerCapture ??= () => {}
  if (typeof URL.createObjectURL !== 'function') {
    URL.createObjectURL = vi.fn(() => 'blob:preview')
    URL.revokeObjectURL = vi.fn()
  }
})

beforeEach(() => {
  window.history.replaceState(null, '', '/sign/token-value')
  vi.restoreAllMocks()
})

afterEach(() => {
  cleanup()
})

const sessionBody = {
  taskName: 'Sign disclosure',
  signature: { methods: ['draw', 'saved-image'], placementMode: 'tap' },
  signatureState: { state: 'ready', pageCount: 2 },
  outcomes: ['Approve', 'Reject'],
  savedImages: [{ id: '11111111-1111-1111-1111-111111111111', contentType: 'image/png', width: 120, height: 40 }],
  csrfToken: 'csrf-1',
  expiresAt: '2030-01-01T00:00:00Z',
}

const receiptBody = {
  outcome: 'Approve',
  decision: 'approve',
  completedAt: '2026-12-31T10:00:00Z',
  approverId: '22222222-2222-2222-2222-222222222222',
  method: 'draw',
  originalSha256: 'a'.repeat(64),
  signedSha256: 'b'.repeat(64),
  signedDocumentId: 7,
  signedFileId: 8,
}

function jsonResponse(status: number, body: unknown) {
  return new Response(JSON.stringify(body), {
    status,
    headers: { 'Content-Type': 'application/json' },
  })
}

test('TOTP is requested before any document and the URL is cleaned after verification', async () => {
  const requests: string[] = []
  const fetchMock = vi.spyOn(globalThis, 'fetch').mockImplementation(async (input, init) => {
    const url = String(input)
    requests.push(`${init?.method ?? 'GET'} ${url}`)
    if (url.endsWith('/verify')) return jsonResponse(200, { csrfToken: 'csrf-1', expiresAt: '2030-01-01T00:00:00Z' })
    if (url === '/api/sign/session') return jsonResponse(200, sessionBody)
    if (url.startsWith('/api/sign/session/pages/')) {
      return new Response(new Uint8Array([1, 2, 3]), { status: 200, headers: { 'Content-Type': 'image/png' } })
    }
    return jsonResponse(404, {})
  })

  render(<SignPage />)
  expect(screen.getByLabelText('Authenticator code')).toBeTruthy()
  expect(requests).toEqual([])
  expect(screen.queryByRole('img', { name: /Document page/ })).toBeNull()

  fireEvent.change(screen.getByLabelText('Authenticator code'), { target: { value: '123456' } })
  fireEvent.click(screen.getByRole('button', { name: 'Verify' }))

  await waitFor(() => expect(screen.getByText('Sign disclosure')).toBeTruthy())
  expect(window.location.pathname).toBe('/sign')
  expect(requests[0]).toBe('POST /api/sign/token-value/verify')
  expect(requests).toContain('GET /api/sign/session')
  expect(requests).toContain('GET /api/sign/session/pages/2')
  expect(fetchMock).toHaveBeenCalled()
})

test('Approve posts the drawn signature with the ticket CSRF token and shows the receipt', async () => {
  const decisions: { body: unknown; csrf: string | null }[] = []
  vi.spyOn(globalThis, 'fetch').mockImplementation(async (input, init) => {
    const url = String(input)
    if (url.endsWith('/verify')) return jsonResponse(200, { csrfToken: 'csrf-1', expiresAt: '2030-01-01T00:00:00Z' })
    if (url === '/api/sign/session') return jsonResponse(200, sessionBody)
    if (url.startsWith('/api/sign/session/pages/')) {
      return new Response(new Uint8Array([1, 2, 3]), { status: 200, headers: { 'Content-Type': 'image/png' } })
    }
    if (url === '/api/sign/session/decision') {
      decisions.push({
        body: JSON.parse(String(init?.body ?? '{}')),
        csrf: new Headers(init?.headers).get('X-Sign-CSRF'),
      })
      return jsonResponse(200, receiptBody)
    }
    return jsonResponse(404, {})
  })

  render(<SignPage />)
  fireEvent.change(screen.getByLabelText('Authenticator code'), { target: { value: '123456' } })
  fireEvent.click(screen.getByRole('button', { name: 'Verify' }))
  await waitFor(() => expect(screen.getByText('Sign disclosure')).toBeTruthy())

  const canvas = screen.getByRole('img', { name: 'Signature drawing canvas' }) as HTMLCanvasElement
  fireEvent.pointerDown(canvas, { clientX: 10, clientY: 10, pointerId: 1 })
  fireEvent.pointerMove(canvas, { clientX: 30, clientY: 30, pointerId: 1 })
  fireEvent.pointerUp(canvas, { pointerId: 1 })
  fireEvent.click(screen.getByRole('button', { name: 'Approve' }))

  await waitFor(() => expect(screen.getByText('Approved')).toBeTruthy())
  expect(decisions).toHaveLength(1)
  expect(decisions[0].csrf).toBe('csrf-1')
  expect(decisions[0].body).toMatchObject({
    outcome: 'Approve',
    signature: { method: 'draw', imageBase64: 'ZHJhd24=' },
  })
  expect(screen.getByText('b'.repeat(64))).toBeTruthy()
  expect(screen.queryByRole('img', { name: /Document page/ })).toBeNull()
})

test('Reject requires an outcome comment and submits it', async () => {
  let decisionBody: Record<string, unknown> | null = null
  vi.spyOn(globalThis, 'fetch').mockImplementation(async (input, init) => {
    const url = String(input)
    if (url.endsWith('/verify')) return jsonResponse(200, { csrfToken: 'csrf-1', expiresAt: '2030-01-01T00:00:00Z' })
    if (url === '/api/sign/session') return jsonResponse(200, sessionBody)
    if (url.startsWith('/api/sign/session/pages/')) {
      return new Response(new Uint8Array([1, 2, 3]), { status: 200, headers: { 'Content-Type': 'image/png' } })
    }
    if (url === '/api/sign/session/decision') {
      decisionBody = JSON.parse(String(init?.body ?? '{}'))
      return jsonResponse(200, { ...receiptBody, outcome: 'Reject', decision: 'reject', method: null })
    }
    return jsonResponse(404, {})
  })

  render(<SignPage />)
  fireEvent.change(screen.getByLabelText('Authenticator code'), { target: { value: '123456' } })
  fireEvent.click(screen.getByRole('button', { name: 'Verify' }))
  await waitFor(() => expect(screen.getByText('Sign disclosure')).toBeTruthy())

  fireEvent.click(screen.getByRole('button', { name: 'Reject' }))
  expect(screen.getByRole('alert').textContent).toContain('comment is required')
  expect(decisionBody).toBeNull()

  fireEvent.change(screen.getByLabelText('Outcome comment'), { target: { value: 'Missing annex' } })
  fireEvent.click(screen.getByRole('button', { name: 'Reject' }))
  await waitFor(() => expect(screen.getByText('Rejected')).toBeTruthy())
  expect(decisionBody).toMatchObject({ outcome: 'Reject', comment: 'Missing annex' })
})

test('Arabic toggles the page direction and an invalid link shows a generic message', async () => {
  window.history.replaceState(null, '', '/sign')
  vi.spyOn(globalThis, 'fetch').mockImplementation(async () => jsonResponse(401, { error: 'invalid_session' }))

  render(<SignPage />)
  await waitFor(() => expect(screen.getByRole('status').textContent).toContain('invalid'))
  fireEvent.click(screen.getByRole('button', { name: 'العربية' }))
  expect(document.documentElement.dir).toBe('rtl')
  expect(document.documentElement.lang).toBe('ar')
})
