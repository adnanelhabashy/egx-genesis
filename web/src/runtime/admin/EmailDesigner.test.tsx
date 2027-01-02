import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react'
import type { ReactNode } from 'react'
import { afterEach, expect, test, vi } from 'vitest'
import { LocaleProvider } from '../../i18n/LocaleProvider'
import EmailDesigner, { ImageField } from './EmailDesigner'

// Puck 0.24's drag-and-drop hooks read layout measurements jsdom cannot provide
// ("Cannot read properties of null (reading 'position')" in useOutlineRowDnd). Stub the
// editor chrome and render blocks through the config's own render functions, so these tests
// exercise the designer's data mapping and save payloads; real Puck rendering is covered by
// PageEditor.test and manual QA.
vi.mock('@puckeditor/core', async () => {
  const actual = await vi.importActual<typeof import('@puckeditor/core')>('@puckeditor/core')
  return {
    ...actual,
    Puck: ({ config, data }: {
      config: { components: Record<string, { render?: (props: never) => ReactNode }> }
      data: { content?: { type: string; props: Record<string, unknown> }[] }
      onChange: (next: unknown) => void
    }) => (
      <div data-testid="puck-canvas">
        {(data.content ?? []).map((item, index) => (
          <div key={index} data-puck-id={String(item.props.id ?? '')}>
            {config.components[item.type]?.render?.(item.props as never)}
          </div>
        ))}
      </div>
    ),
  }
})

afterEach(() => {
  cleanup()
  vi.restoreAllMocks()
})

const published = {
  blocks: {
    en: [
      { type: 'heading', text: 'Approval requested' },
      { type: 'button', text: 'Review and sign' },
    ],
    ar: [
      { type: 'heading', text: 'طلب موافقة' },
      { type: 'button', text: 'راجع ووقّع' },
    ],
  },
  colours: {
    background: '#ffffff', text: '#1f2937', buttonBackground: '#0f766e', buttonText: '#ffffff',
  },
}

function json(body: unknown, status = 200) {
  return new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } })
}

function renderScreen() {
  render(<LocaleProvider initialLocale="en"><EmailDesigner /></LocaleProvider>)
}

test('Designer_loads_the_published_design_and_saves_the_draft', async () => {
  const calls: { url: string; method: string; csrf?: string | null; body?: unknown }[] = []
  vi.stubGlobal('fetch', vi.fn(async (url: string, init?: RequestInit) => {
    calls.push({
      url,
      method: init?.method ?? 'GET',
      csrf: (init?.headers as Record<string, string> | undefined)?.['X-CSRF-Token'],
      body: init?.body ? JSON.parse(String(init.body)) : undefined,
    })
    if (url === '/bff/csrf') return json({ token: 'csrf-token' })
    if (url.replace(/\/$/, '') === '/api/admin/email-designer' && (init?.method ?? 'GET') === 'GET')
      return json({ items: [{ status: 'Published', document: published, updatedAt: '2026-12-31T00:00:00Z' }] })
    if (url === '/api/admin/email-designer/draft') return json({}, 204)
    return json({}, 404)
  }))

  renderScreen()

  // The Puck canvas renders the English blocks of the published design, each with the
  // stable id Puck needs (T24/#138: missing ids crashed the real editor on loaded drafts).
  expect(await screen.findByText('Approval requested')).toBeTruthy()
  const items = window.document.querySelectorAll('[data-puck-id]')
  expect(items.length).toBeGreaterThan(0)
  for (const item of items) expect(item.getAttribute('data-puck-id')).toMatch(/^en-\d+$/)
  expect(screen.getByText('Review and sign')).toBeTruthy()

  // Saving the draft PUTs the document with the CSRF header.
  fireEvent.click(screen.getByRole('button', { name: 'Save draft' }))
  await waitFor(() => expect(calls.some((call) => call.url === '/api/admin/email-designer/draft'
    && call.method === 'PUT')).toBe(true))
  const save = calls.find((call) => call.url === '/api/admin/email-designer/draft')!
  expect(save.csrf).toBe('csrf-token')
  const document = JSON.parse((save.body as { document: string }).document)
  expect(document.blocks.en).toHaveLength(2)
})

test('Designer_sends_the_test_email_in_the_selected_locale_with_the_current_document', async () => {
  const calls: { url: string; method: string; csrf?: string | null; body?: unknown }[] = []
  vi.stubGlobal('fetch', vi.fn(async (url: string, init?: RequestInit) => {
    const record: { url: string; method: string; csrf?: string | null; body?: unknown } = {
      url,
      method: init?.method ?? 'GET',
      csrf: (init?.headers as Record<string, string> | undefined)?.['X-CSRF-Token'],
    }
    if (init?.body) record.body = JSON.parse(String(init.body))
    calls.push(record)
    if (url === '/bff/csrf') return json({ token: 'csrf-token' })
    if (url.replace(/\/$/, '') === '/api/admin/email-designer')
      return json({ items: [{ status: 'Published', document: published, updatedAt: '2026-12-31T00:00:00Z' }] })
    if (url === '/api/admin/email-designer/test-send') return json({}, 202)
    return json({}, 404)
  }))

  renderScreen()
  await screen.findByText('Review and sign')

  // Switch to the Arabic render and test-send: the editor's locale and document go with it.
  fireEvent.click(screen.getByRole('button', { name: 'العربية' }))
  fireEvent.click(screen.getByRole('button', { name: 'Send test to me' }))
  await waitFor(() => expect(calls.some((call) => call.url === '/api/admin/email-designer/test-send'
    && call.method === 'POST' && call.csrf === 'csrf-token')).toBe(true))
  const send = calls.find((call) => call.url === '/api/admin/email-designer/test-send')!
  expect((send.body as { locale: string }).locale).toBe('ar')
  const document = JSON.parse((send.body as { document: string }).document)
  expect(document.blocks.ar).toHaveLength(2)
})

test('ImageField_embeds_a_small_png_and_refuses_an_oversized_file', async () => {
  const onChange = vi.fn()
  render(<LocaleProvider initialLocale="en"><ImageField value={null} onChange={onChange} /></LocaleProvider>)
  const input = screen.getByLabelText(/Choose image/)

  const png = new File(['tiny-png-bytes'], 'logo.png', { type: 'image/png' })
  fireEvent.change(input, { target: { files: [png] } })
  await waitFor(() => expect(onChange).toHaveBeenCalledWith(
    expect.objectContaining({ contentType: 'image/png' })))

  const big = new File([new Uint8Array(256 * 1024 + 1)], 'big.png', { type: 'image/png' })
  Object.defineProperty(big, 'size', { value: 256 * 1024 + 1 })
  fireEvent.change(input, { target: { files: [big] } })
  expect((await screen.findByRole('alert')).textContent).toContain('256 KB')
})
