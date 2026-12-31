import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react'
import type { ReactNode } from 'react'
import { afterEach, expect, test, vi } from 'vitest'
import { LocaleProvider } from '../../i18n/LocaleProvider'
import EmailDesigner from './EmailDesigner'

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
          <div key={index}>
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

  // The Puck canvas renders the English blocks of the published design.
  expect(await screen.findByText('Approval requested')).toBeTruthy()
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

test('Designer_sends_the_test_email_to_the_admin_own_address', async () => {
  const calls: { url: string; method: string; csrf?: string | null }[] = []
  vi.stubGlobal('fetch', vi.fn(async (url: string, init?: RequestInit) => {
    calls.push({
      url,
      method: init?.method ?? 'GET',
      csrf: (init?.headers as Record<string, string> | undefined)?.['X-CSRF-Token'],
    })
    if (url === '/bff/csrf') return json({ token: 'csrf-token' })
    if (url.replace(/\/$/, '') === '/api/admin/email-designer')
      return json({ items: [{ status: 'Published', document: published, updatedAt: '2026-12-31T00:00:00Z' }] })
    if (url === '/api/admin/email-designer/test-send') return json({}, 202)
    return json({}, 404)
  }))

  renderScreen()
  await screen.findByText('Review and sign')

  fireEvent.click(screen.getByRole('button', { name: 'Send test to me' }))
  await waitFor(() => expect(calls.some((call) => call.url === '/api/admin/email-designer/test-send'
    && call.method === 'POST' && call.csrf === 'csrf-token')).toBe(true))
})
