import { cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react'
import { afterEach, expect, test, vi } from 'vitest'
import { LocaleProvider } from '../i18n/LocaleProvider'
import MyDisclosures, { type DisclosureRow } from './MyDisclosures'
import RuntimeApp from './RuntimeApp'

afterEach(() => {
  cleanup()
  vi.restoreAllMocks()
  window.history.replaceState(null, '', '/runtime.html')
})

function makeRow(index: number, overrides: Partial<DisclosureRow> = {}): DisclosureRow {
  return {
    id: `6f1c2a44-3b7e-4b0e-9a2f-${String(index).padStart(12, '0')}`,
    reference: `DISC-2026-${String(index).padStart(6, '0')}`,
    title: `Disclosure ${index}`,
    submittedAt: '2026-12-11T09:00:00Z',
    status: 'Submitted',
    receipt: {
      submissionNo: index,
      submittedAt: '2026-12-11T09:00:00Z',
      contentHash: `sha256:${String(index).padStart(64, 'a')}`,
    },
    returnNote: null,
    ...overrides,
  }
}

test('MyDisclosures_component', async () => {
  const page1 = Array.from({ length: 10 }, (_, idx) => makeRow(idx + 1))
  const page2 = Array.from({ length: 10 }, (_, idx) => makeRow(idx + 11))
  const page3 = [makeRow(21)]
  const calls: { url: string; credentials?: RequestCredentials }[] = []

  vi.stubGlobal('fetch', vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
    const url = input instanceof Request ? input.url : String(input)
    calls.push({ url, credentials: init?.credentials })
    if (url.includes('skip=0')) return new Response(JSON.stringify({ items: page1 }), { status: 200 })
    if (url.includes('skip=10')) return new Response(JSON.stringify({ items: page2 }), { status: 200 })
    if (url.includes('skip=20')) return new Response(JSON.stringify({ items: page3 }), { status: 200 })
    return new Response(JSON.stringify({ items: [] }), { status: 200 })
  }))

  render(<LocaleProvider initialLocale="en"><MyDisclosures /></LocaleProvider>)

  // Loading state first.
  expect(screen.getByRole('status').textContent).toBe('Loading…')

  // Table renders columns and first page rows; Reference links to /records/Disclosure/{id}.
  expect(await screen.findByText('Board meeting minutes', { exact: false }).catch(() => null)).toBeNull()
  expect(await screen.findByText('DISC-2026-000001')).toBeTruthy()
  expect(calls[0]).toEqual({ url: '/api/records/disclosure/mine?take=10&skip=0', credentials: 'same-origin' })

  const headers = screen.getAllByRole('columnheader').map((th) => th.textContent)
  expect(headers).toEqual(['Reference', 'Title', 'Submitted', 'Status', 'Receipt'])

  const refLink = screen.getByRole('link', { name: 'DISC-2026-000001' })
  expect(refLink.getAttribute('href')).toBe(`/records/Disclosure/${page1[0].id}`)
  expect(screen.getByRole('button', { name: 'Receipt #1 — DISC-2026-000001' })).toBeTruthy()

  // Load more fetches skip=10, then skip=20, and stops before skip >= 25.
  fireEvent.click(screen.getByRole('button', { name: 'Load more' }))
  expect(await screen.findByText('DISC-2026-000011')).toBeTruthy()
  expect(calls[1].url).toBe('/api/records/disclosure/mine?take=10&skip=10')

  fireEvent.click(screen.getByRole('button', { name: 'Load more' }))
  expect(await screen.findByText('DISC-2026-000021')).toBeTruthy()
  expect(calls[2].url).toBe('/api/records/disclosure/mine?take=10&skip=20')
  expect(screen.queryByRole('button', { name: 'Load more' })).toBeNull()
  cleanup()

  // Empty state.
  vi.stubGlobal('fetch', vi.fn(async () => new Response(JSON.stringify({ items: [] }), { status: 200 })))
  render(<LocaleProvider initialLocale="en"><MyDisclosures /></LocaleProvider>)
  expect(await screen.findByText('No Disclosures yet.')).toBeTruthy()
  cleanup()

  // Error state.
  vi.stubGlobal('fetch', vi.fn(async () => new Response(JSON.stringify({ error: 'boom' }), { status: 500 })))
  render(<LocaleProvider initialLocale="en"><MyDisclosures /></LocaleProvider>)
  expect((await screen.findByRole('alert')).textContent).toBe('Could not load your Disclosures (500).')
  cleanup()

  // Mounted by RuntimeApp at "/" when partnerMode is "partner".
  window.history.replaceState(null, '', '/')
  vi.stubGlobal('fetch', vi.fn(async (input: RequestInfo | URL) => {
    const url = input instanceof Request ? input.url : String(input)
    if (url.endsWith('/api/runtime/context')) {
      return new Response(JSON.stringify({
        applicationId: 'a', userId: 'u', slug: 'disclosure', name: 'Disclosure', partnerMode: 'partner',
      }))
    }
    if (url.startsWith('/api/records/disclosure/mine')) {
      return new Response(JSON.stringify({ items: [makeRow(1)] }))
    }
    return new Response('{}')
  }))
  render(<LocaleProvider initialLocale="en"><RuntimeApp /></LocaleProvider>)
  expect(await screen.findByText('DISC-2026-000001')).toBeTruthy()
})

test('Receipt_reopens_same_submission', async () => {
  const row = makeRow(2, {
    reference: 'DISC-2026-000777',
    title: 'Board meeting minutes',
    status: 'Returned',
    returnNote: 'Upload signed Arabic resolution',
    receipt: {
      submissionNo: 2,
      submittedAt: '2026-12-11T09:00:00Z',
      contentHash: 'sha256:5f0c1e6f0f6e1c9c2a6b7c8d9e0f1a2b3c4d5e6f7a8b9c0d1e2f3a4b5c6d7e8f',
    },
  })
  const fetchMock = vi.fn(async () => new Response(JSON.stringify({ items: [row] }), { status: 200 }))
  vi.stubGlobal('fetch', fetchMock)

  render(<LocaleProvider initialLocale="en"><MyDisclosures /></LocaleProvider>)

  const receiptBtn = await screen.findByRole('button', { name: /Receipt #2/i })
  expect(fetchMock).toHaveBeenCalledTimes(1)

  // Opening the Receipt fetches nothing and shows no edit controls.
  fireEvent.click(receiptBtn)
  const dialog = await screen.findByRole('dialog')
  expect(fetchMock).toHaveBeenCalledTimes(1)
  expect(within(dialog).getByText('DISC-2026-000777')).toBeTruthy()
  expect(within(dialog).getByText('#2')).toBeTruthy()
  expect(within(dialog).getByText(row.receipt!.contentHash)).toBeTruthy()
  expect(within(dialog).getByText('Upload signed Arabic resolution')).toBeTruthy()
  expect(dialog.querySelectorAll('input, textarea, select')).toHaveLength(0)

  // Closing and reopening shows the exact same immutable Receipt without re-fetching.
  fireEvent.click(within(dialog).getAllByRole('button', { name: 'Close' })[0])
  await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull())
  fireEvent.click(screen.getByRole('button', { name: /Receipt #2/i }))
  const reopened = await screen.findByRole('dialog')
  expect(within(reopened).getByText(row.receipt!.contentHash)).toBeTruthy()
  expect(fetchMock).toHaveBeenCalledTimes(1)
})
