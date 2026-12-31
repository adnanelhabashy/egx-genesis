import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react'
import { afterEach, beforeAll, expect, test, vi } from 'vitest'
import { LocaleProvider } from '../i18n/LocaleProvider'
import TaskScreen from './TaskScreen'

// Radix Select/other browser APIs jsdom lacks.
Element.prototype.hasPointerCapture ??= () => false
Element.prototype.releasePointerCapture ??= () => {}
Element.prototype.scrollIntoView ??= () => {}

vi.mock('../forms/FormRenderer', () => ({
  default: function FormRendererMock({ onReady }: { onReady?: (handle: { data: () => Record<string, unknown> }) => void }) {
    onReady?.({ data: () => ({}) })
    return <div data-testid="form-renderer" />
  },
}))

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
  HTMLCanvasElement.prototype.getContext = vi.fn(() => canvasContext) as unknown as typeof HTMLCanvasElement.prototype.getContext
  HTMLCanvasElement.prototype.toDataURL = vi.fn(() => 'data:image/png;base64,ZHJhd24=')
  URL.createObjectURL ??= vi.fn(() => 'blob:preview')
  URL.revokeObjectURL ??= vi.fn()
})

afterEach(() => {
  cleanup()
  vi.restoreAllMocks()
  canvasContext.beginPath.mockClear()
  canvasContext.moveTo.mockClear()
  canvasContext.lineTo.mockClear()
  canvasContext.stroke.mockClear()
})

const baseStep = (overrides: Partial<{
  signature: {
    enabled: boolean
    field: string
    methods: string[]
    placementMode: 'tap' | 'fixed' | 'last-page'
    page?: number | null
    x?: number | null
    y?: number | null
  }
  signatureState: {
    attachmentId?: string | null
    state: string
    pageCount?: number | null
    error?: string | null
    signedSha256?: string | null
    signedDocumentId?: number | null
  }
  state: string
  allowedOutcomes: string[]
  commentRequiredOutcomes: string[]
}> = {}) => ({
  task: {
    id: '5f0c9d2e-8b1a-4c3d-9e7f-1a2b3c4d5e6f',
    applicationId: '11111111-1111-1111-1111-111111111111',
    name: 'Sign disclosure',
    revision: 1,
    state: overrides.state ?? 'Pending',
    formKey: 'disclosure.review',
    formVersion: 1,
    recordId: '9a2f4b6c-1d3e-4f5a-8b7c-6d5e4f3a2b1c',
    allowedOutcomes: overrides.allowedOutcomes ?? ['Accept', 'Reject'],
    commentRequiredOutcomes: overrides.commentRequiredOutcomes ?? ['Reject'],
    signature: overrides.signature ?? {
      enabled: true,
      field: 'document',
      methods: ['draw', 'saved-image'],
      placementMode: 'tap',
    },
  },
  formSchema: { display: 'form', components: [] },
  record: { id: '9a2f4b6c-1d3e-4f5a-8b7c-6d5e4f3a2b1c', entity: 'Disclosure', revision: 1, data: {} },
  allowedOutcomes: overrides.allowedOutcomes ?? ['Accept', 'Reject'],
  commentRequiredOutcomes: overrides.commentRequiredOutcomes ?? ['Reject'],
  writableFields: [],
  processing: false,
  signatureState: overrides.signatureState ?? {
    attachmentId: '22222222-2222-2222-2222-222222222222',
    state: 'ready',
    pageCount: 2,
  },
})

const INTENT_ID = '33333333-3333-3333-3333-333333333333'

function stubFetch(step: unknown, extra?: (url: string, init?: RequestInit) => Response | undefined) {
  const posts: Array<Record<string, unknown>> = []
  const fetchMock = vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
    const url = String(input)
    if (url === '/bff/csrf')
      return new Response(JSON.stringify({ token: 'test-token' }), { status: 200 })
    if (url.includes('/assignable'))
      return new Response(JSON.stringify({ taskRole: 'approver', roles: ['approver'], role: 'approver', users: [] }), { status: 200 })
    if (extra) {
      const handled = extra(url, init)
      if (handled) return handled
    }
    if (url.includes('/signature/page/')) {
      return new Response(new Uint8Array([0x89, 0x50, 0x4E, 0x47]), {
        status: 200,
        headers: { 'Content-Type': 'image/png', 'X-Signature-Intent': INTENT_ID },
      })
    }
    if (init?.method === 'POST' && url.endsWith('/complete')) {
      posts.push(JSON.parse(String(init.body)) as Record<string, unknown>)
      return new Response(JSON.stringify({ id: 'task', revision: 2, outcome: 'Accept', state: 'Completed', processing: false }), {
        status: 200, headers: { 'Content-Type': 'application/json' },
      })
    }
    return new Response(JSON.stringify(step), { status: 200, headers: { 'Content-Type': 'application/json' } })
  })
  vi.stubGlobal('fetch', fetchMock)
  return { posts, fetchMock }
}

const draw = () => {
  const canvas = document.querySelector('canvas') as HTMLCanvasElement
  expect(canvas).toBeTruthy()
  fireEvent.pointerDown(canvas, { clientX: 10, clientY: 10, pointerId: 1 })
  fireEvent.pointerMove(canvas, { clientX: 40, clientY: 30, pointerId: 1 })
  fireEvent.pointerUp(canvas, { clientX: 40, clientY: 30, pointerId: 1 })
}

test('Draw_pointer_and_keyboard_placement_post_capture_data_only', async () => {
  const { posts, fetchMock } = stubFetch(baseStep({
    signature: { enabled: true, field: 'document', methods: ['draw'], placementMode: 'tap' },
  }))
  render(
    <LocaleProvider initialLocale="en">
      <TaskScreen taskId="5f0c9d2e-8b1a-4c3d-9e7f-1a2b3c4d5e6f" applicationId="11111111-1111-1111-1111-111111111111" />
    </LocaleProvider>,
  )

  expect(await screen.findByRole('heading', { name: 'Electronic signature' })).toBeTruthy()
  // The tap-mode placement controls are keyboard accessible with labels.
  const page = screen.getByLabelText('Signature page') as HTMLInputElement
  const x = screen.getByLabelText('Horizontal position (%)') as HTMLInputElement
  const y = screen.getByLabelText('Vertical position (%)') as HTMLInputElement
  expect(page.value).toBe('2')
  expect(x.value).toBe('50')
  expect(y.value).toBe('90')
  // Preview is a same-origin, task-authorized page asset fetched with its review intent.
  fireEvent.load(await screen.findByAltText('Document page 2 preview'))
  expect(fetchMock.mock.calls.some(([input]) =>
    String(input).includes('/api/tasks/5f0c9d2e-8b1a-4c3d-9e7f-1a2b3c4d5e6f/signature/page/2'))).toBe(true)

  // Approve is blocked until a signature exists.
  const accept = screen.getByRole('button', { name: /Accept/ }) as HTMLButtonElement
  expect(accept.disabled).toBe(true)
  expect(screen.getByRole('button', { name: /Reject/ })).toBeTruthy()

  draw()
  await waitFor(() => expect((screen.getByRole('button', { name: /Accept/ }) as HTMLButtonElement).disabled).toBe(false))

  fireEvent.change(page, { target: { value: '1' } })
  fireEvent.change(x, { target: { value: '25' } })
  fireEvent.change(y, { target: { value: '40' } })
  expect(await screen.findByText('Chosen placement: page 1, 25% across, 40% down.')).toBeTruthy()
  fireEvent.load(await screen.findByAltText('Document page 1 preview'))
  await waitFor(() => expect(fetchMock.mock.calls.some(([input]) =>
    String(input).includes('/signature/page/1'))).toBe(true))
  await waitFor(() => expect((screen.getByRole('button', { name: /Accept/ }) as HTMLButtonElement).disabled).toBe(false))

  fireEvent.click(screen.getByRole('button', { name: /Accept/ }))
  await waitFor(() => expect(posts).toHaveLength(1))
  expect(posts[0].outcome).toBe('Accept')
  expect(posts[0].signature).toEqual({
    method: 'draw',
    imageBase64: 'ZHJhd24=',
    page: 1,
    x: 0.25,
    y: 0.4,
    intentId: INTENT_ID,
  })
  expect(fetchMock).toHaveBeenCalled()
})

test('Tap_on_page_preview_sets_placement', async () => {
  stubFetch(baseStep({
    signature: { enabled: true, field: 'document', methods: ['draw'], placementMode: 'tap' },
  }))
  render(
    <LocaleProvider initialLocale="en">
      <TaskScreen taskId="5f0c9d2e-8b1a-4c3d-9e7f-1a2b3c4d5e6f" applicationId="11111111-1111-1111-1111-111111111111" />
    </LocaleProvider>,
  )
  const preview = await screen.findByAltText('Document page 2 preview')
  vi.spyOn(preview, 'getBoundingClientRect').mockReturnValue({
    x: 0, y: 0, left: 0, top: 0, right: 200, bottom: 200, width: 200, height: 200,
    toJSON: () => ({}),
  } as DOMRect)
  fireEvent.click(preview, { clientX: 160, clientY: 100 })
  expect(await screen.findByText('Chosen placement: page 2, 80% across, 50% down.')).toBeTruthy()
})

test('Saved_image_upload_select_and_apply_is_localized_RTL', async () => {
  const images: Array<Record<string, unknown>> = []
  const { posts } = stubFetch(baseStep({
    signature: { enabled: true, field: 'document', methods: ['saved-image'], placementMode: 'tap' },
  }), (url, init) => {
    if (url === '/api/signatures/images' && (!init?.method || init.method === 'GET'))
      return new Response(JSON.stringify({ images }), { status: 200, headers: { 'Content-Type': 'application/json' } })
    if (url === '/api/signatures/images' && init?.method === 'POST') {
      const uploaded = { id: 'img-uploaded', contentType: 'image/png', width: 2, height: 1, sizeBytes: 10, createdAt: '2026-01-01T00:00:00Z' }
      images.push(uploaded)
      return new Response(JSON.stringify(uploaded), { status: 201, headers: { 'Content-Type': 'application/json' } })
    }
    if (url === '/api/signatures/images/img-uploaded' && init?.method === 'DELETE')
      return new Response(null, { status: 204 })
    return undefined
  })
  render(
    <LocaleProvider initialLocale="ar">
      <TaskScreen taskId="5f0c9d2e-8b1a-4c3d-9e7f-1a2b3c4d5e6f" applicationId="11111111-1111-1111-1111-111111111111" />
    </LocaleProvider>,
  )
  expect(await screen.findByRole('heading', { name: 'التوقيع الإلكتروني' })).toBeTruthy()
  expect(screen.getByLabelText('صفحة التوقيع')).toBeTruthy()
  expect(await screen.findByText('لا توجد صور توقيع محفوظة.')).toBeTruthy()

  const upload = screen.getByLabelText('رفع صورة توقيع')
  const file = new File([new Uint8Array([0x89, 0x50, 0x4E, 0x47])], 'sign.png', { type: 'image/png' })
  fireEvent.change(upload, { target: { files: [file] } })
  const imageButton = await screen.findByRole('button', { name: /PNG 2×1/ })
  expect(imageButton.getAttribute('aria-pressed')).toBe('true')
  fireEvent.load(await screen.findByAltText('معاينة صفحة المستند 2'))
  const accept = screen.getByRole('button', { name: /Accept/ }) as HTMLButtonElement
  await waitFor(() => expect(accept.disabled).toBe(false))
  fireEvent.click(accept)
  await waitFor(() => expect(posts).toHaveLength(1))
  expect(posts[0].signature).toEqual({
    method: 'saved-image',
    savedImageId: 'img-uploaded',
    page: 2,
    x: 0.5,
    y: 0.9,
    intentId: INTENT_ID,
  })
})

test('Fixed_placement_hides_placement_controls_and_ignores_client_coordinates', async () => {
  const { posts, fetchMock } = stubFetch(baseStep({
    signature: {
      enabled: true, field: 'document', methods: ['draw'], placementMode: 'fixed', page: 1, x: 0.8, y: 0.15,
    },
  }))
  render(
    <LocaleProvider initialLocale="en">
      <TaskScreen taskId="5f0c9d2e-8b1a-4c3d-9e7f-1a2b3c4d5e6f" applicationId="11111111-1111-1111-1111-111111111111" />
    </LocaleProvider>,
  )
  expect(await screen.findByText(/fixed position chosen by the step Creator/)).toBeTruthy()
  expect(screen.queryByLabelText('Signature page')).toBeNull()
  fireEvent.load(await screen.findByAltText('Document page 1 preview'))
  expect(fetchMock.mock.calls.some(([input]) => String(input).includes('/signature/page/1'))).toBe(true)
  draw()
  const accept = screen.getByRole('button', { name: /Accept/ }) as HTMLButtonElement
  await waitFor(() => expect(accept.disabled).toBe(false))
  fireEvent.click(accept)
  await waitFor(() => expect(posts).toHaveLength(1))
  expect(posts[0].signature).toEqual({
    method: 'draw',
    imageBase64: 'ZHJhd24=',
    intentId: INTENT_ID,
  })
})

test('Last_page_mode_fetches_the_last_page_preview_and_completes_with_intent', async () => {
  const { posts, fetchMock } = stubFetch(baseStep({
    signature: { enabled: true, field: 'document', methods: ['draw'], placementMode: 'last-page' },
  }))
  render(
    <LocaleProvider initialLocale="en">
      <TaskScreen taskId="5f0c9d2e-8b1a-4c3d-9e7f-1a2b3c4d5e6f" applicationId="11111111-1111-1111-1111-111111111111" />
    </LocaleProvider>,
  )
  expect(await screen.findByText(/default box at the bottom of the last page/)).toBeTruthy()
  fireEvent.load(await screen.findByAltText('Document page 2 preview'))
  expect(fetchMock.mock.calls.some(([input]) => String(input).includes('/signature/page/2'))).toBe(true)
  draw()
  const accept = screen.getByRole('button', { name: /Accept/ }) as HTMLButtonElement
  await waitFor(() => expect(accept.disabled).toBe(false))
  fireEvent.click(accept)
  await waitFor(() => expect(posts).toHaveLength(1))
  expect(posts[0].signature).toEqual({
    method: 'draw',
    imageBase64: 'ZHJhd24=',
    intentId: INTENT_ID,
  })
})

test('Non_pdf_refuses_the_signature_ui_and_keeps_the_task_open', async () => {
  stubFetch(baseStep({
    signature: { enabled: true, field: 'document', methods: ['draw'], placementMode: 'tap' },
    signatureState: { attachmentId: '22222222-2222-2222-2222-222222222222', state: 'non_pdf', error: 'signature_non_pdf', pageCount: null },
  }))
  render(
    <LocaleProvider initialLocale="en">
      <TaskScreen taskId="5f0c9d2e-8b1a-4c3d-9e7f-1a2b3c4d5e6f" applicationId="11111111-1111-1111-1111-111111111111" />
    </LocaleProvider>,
  )
  expect(await screen.findByText('Cannot sign: the document is not a PDF.')).toBeTruthy()
  expect(document.querySelector('canvas')).toBeNull()
  expect((screen.getByRole('button', { name: /Accept/ }) as HTMLButtonElement).disabled).toBe(true)
  expect((screen.getByRole('button', { name: /Reject/ }) as HTMLButtonElement).disabled).toBe(false)
})

test('Completed_signature_step_shows_the_signed_copy_link', async () => {
  stubFetch(baseStep({
    state: 'Completed',
    signatureState: {
      attachmentId: '22222222-2222-2222-2222-222222222222',
      state: 'signed',
      signedSha256: 'abc',
      signedDocumentId: 101,
    },
  }))
  render(
    <LocaleProvider initialLocale="en">
      <TaskScreen taskId="5f0c9d2e-8b1a-4c3d-9e7f-1a2b3c4d5e6f" applicationId="11111111-1111-1111-1111-111111111111" />
    </LocaleProvider>,
  )
  const link = await screen.findByRole('link', { name: 'Download signed copy' })
  expect(link.getAttribute('href')).toBe(
    '/api/tasks/5f0c9d2e-8b1a-4c3d-9e7f-1a2b3c4d5e6f/signed-copy?applicationId=11111111-1111-1111-1111-111111111111')
  expect(document.querySelector('canvas')).toBeNull()
})

test('Preview_uses_a_CSP_safe_data_url_and_waits_for_load_before_approval', async () => {
  const createUrl = vi.spyOn(URL, 'createObjectURL')
  const { posts } = stubFetch(baseStep({
    signature: { enabled: true, field: 'document', methods: ['draw'], placementMode: 'tap' },
  }))
  render(
    <LocaleProvider initialLocale="en">
      <TaskScreen taskId="5f0c9d2e-8b1a-4c3d-9e7f-1a2b3c4d5e6f" applicationId="11111111-1111-1111-1111-111111111111" />
    </LocaleProvider>,
  )
  const preview = await screen.findByAltText('Document page 2 preview')
  // The API's CSP allows img-src 'self' data: only; a blob: preview would be blocked.
  expect(preview.getAttribute('src')).toBe('data:image/png;base64,iVBORw==')
  expect(createUrl).not.toHaveBeenCalled()

  draw()
  const accept = screen.getByRole('button', { name: /Accept/ }) as HTMLButtonElement
  expect(accept.disabled).toBe(true)
  fireEvent.load(preview)
  await waitFor(() => expect(accept.disabled).toBe(false))
  fireEvent.click(accept)
  await waitFor(() => expect(posts).toHaveLength(1))
  expect(posts[0].signature).toMatchObject({ method: 'draw', intentId: INTENT_ID })
})

test('Failed_preview_keeps_approval_blocked_and_emits_no_signature', async () => {
  const { posts } = stubFetch(baseStep({
    signature: { enabled: true, field: 'document', methods: ['draw'], placementMode: 'tap' },
  }), (url) => url.includes('/signature/page/')
    ? new Response(null, { status: 500 })
    : undefined)
  render(
    <LocaleProvider initialLocale="en">
      <TaskScreen taskId="5f0c9d2e-8b1a-4c3d-9e7f-1a2b3c4d5e6f" applicationId="11111111-1111-1111-1111-111111111111" />
    </LocaleProvider>,
  )
  expect(await screen.findByText('Page preview unavailable; use the position fields.')).toBeTruthy()
  draw()
  expect((screen.getByRole('button', { name: /Accept/ }) as HTMLButtonElement).disabled).toBe(true)
  expect(posts).toHaveLength(0)
})

test('Preview_image_error_gate_clears_a_readied_signature', async () => {
  const { posts } = stubFetch(baseStep({
    signature: { enabled: true, field: 'document', methods: ['draw'], placementMode: 'tap' },
  }))
  render(
    <LocaleProvider initialLocale="en">
      <TaskScreen taskId="5f0c9d2e-8b1a-4c3d-9e7f-1a2b3c4d5e6f" applicationId="11111111-1111-1111-1111-111111111111" />
    </LocaleProvider>,
  )
  const preview = await screen.findByAltText('Document page 2 preview')
  fireEvent.load(preview)
  draw()
  const accept = screen.getByRole('button', { name: /Accept/ }) as HTMLButtonElement
  await waitFor(() => expect(accept.disabled).toBe(false))
  fireEvent.error(preview)
  expect(await screen.findByText('Page preview unavailable; use the position fields.')).toBeTruthy()
  await waitFor(() => expect(accept.disabled).toBe(true))
  fireEvent.click(accept)
  expect(posts).toHaveLength(0)
})
