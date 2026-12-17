import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react'
import { afterEach, expect, test, vi } from 'vitest'
import { formatDate } from '../../i18n/format'
import { LocaleProvider } from '../../i18n/LocaleProvider'
import AuditScreen from './AuditScreen'

afterEach(() => {
  cleanup()
  vi.restoreAllMocks()
})

const row = {
  seq: 419,
  occurredAt: '2026-12-11T09:15:00Z',
  eventType: 'record.updated',
  actor: '3f1c2b9e-0000-0000-0000-000000000001',
  actorName: 'Sara Adel',
  applicationName: 'Human Resources',
  details: {
    application: '11111111-1111-1111-1111-111111111111',
    application_slug: 'hr',
    kind: 'Form',
    key: 'main',
    revision: '3',
    username: 'nour',
    scopes: ['records:read', 'records:write'],
  },
}

function json(body: unknown, status = 200) {
  return new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } })
}

function renderScreen() {
  render(<LocaleProvider initialLocale="en"><AuditScreen /></LocaleProvider>)
}

test('Audit_screen_renders', async () => {
  // Loading until the first page answers.
  vi.stubGlobal('fetch', vi.fn(() => new Promise<Response>(() => {})))
  renderScreen()
  expect((await screen.findByRole('status')).textContent).toBe('Loading…')
  cleanup()

  // A page of events: local time for the reader, the stored UTC value in dateTime.
  const calls: string[] = []
  vi.stubGlobal('fetch', vi.fn(async (url: string) => {
    calls.push(url)
    if (url.startsWith('/api/admin/audit/verify')) return json({ breaks: [] })
    if (url.startsWith('/api/admin/audit?')) return json({ items: [row], nextBeforeSeq: row.seq })
    return json({}, 404)
  }))
  renderScreen()
  const when = await screen.findByText(new Date(row.occurredAt).toLocaleString())
  expect(when.tagName).toBe('TIME')
  expect(when.getAttribute('dateTime')).toBe(row.occurredAt)
  // The event is humanised, its raw type stays in the row's accessible text.
  const eventCell = screen.getByText('Record updated')
  const tableRow = eventCell.closest('tr')!
  expect(tableRow.textContent).toContain('record.updated')
  expect(tableRow.textContent).toContain('Sara Adel')
  // The Details column is a one-line plain-language summary, never JSON.
  expect(tableRow.textContent).toContain('Kind: Form · Key: main · Revision: 3')
  expect(tableRow.textContent).not.toContain('{')
  expect(tableRow.textContent).not.toContain('"')

  // An intact chain is a status.
  fireEvent.click(screen.getByRole('button', { name: 'Verify chain' }))
  expect(await screen.findByText('The audit chain is intact.')).toBeTruthy()

  // Older pages on with the cursor, keeping the filters the current page was read with:
  // the unsubmitted form edit must not ride along.
  fireEvent.change(screen.getByLabelText('Application (id)'), { target: { value: 'unsubmitted' } })
  fireEvent.click(screen.getByRole('button', { name: 'Older' }))
  await waitFor(() => expect(calls).toContain('/api/admin/audit?take=50&before_seq=419'))

  // The filter form re-queries the server with the filters it was given.
  fireEvent.change(screen.getByLabelText('Application (id)'),
    { target: { value: '11111111-1111-1111-1111-111111111111' } })
  fireEvent.change(screen.getByLabelText('Event'), { target: { value: 'record.updated' } })
  fireEvent.click(screen.getByRole('button', { name: 'Search' }))
  await waitFor(() => expect(calls).toContain(
    '/api/admin/audit?take=50&application=11111111-1111-1111-1111-111111111111&event=record.updated'))
  cleanup()

  // Empty, then an error carrying the status code.
  vi.stubGlobal('fetch', vi.fn(async () => json({ items: [], nextBeforeSeq: null })))
  renderScreen()
  expect(await screen.findByText('No audit events match these filters.')).toBeTruthy()
  cleanup()

  vi.stubGlobal('fetch', vi.fn(async () => json({}, 500)))
  renderScreen()
  expect((await screen.findByRole('alert')).textContent).toBe('Could not load the audit (500)')
  cleanup()

  // The server refused: the message replaces the filter form.
  vi.stubGlobal('fetch', vi.fn(async () => json({}, 403)))
  renderScreen()
  expect((await screen.findByRole('alert')).textContent).toBe('You do not have access to the audit.')
  expect(screen.queryByLabelText('Application (id)')).toBeNull()
  cleanup()

  // A broken chain is an error state, not a crash.
  vi.stubGlobal('fetch', vi.fn(async (url: string) => url === '/api/admin/audit/verify'
    ? json({ breaks: [{ seq: 37, reason: 'hash-mismatch' }] })
    : json({ items: [], nextBeforeSeq: null })))
  renderScreen()
  await screen.findByText('No audit events match these filters.')
  fireEvent.click(screen.getByRole('button', { name: 'Verify chain' }))
  expect((await screen.findByRole('alert')).textContent)
    .toContain('The audit chain is broken at seq 37: hash-mismatch')
  cleanup()

  // Arabic: the shell's direction applies; the screen sets none of its own.
  vi.stubGlobal('fetch', vi.fn(async () => json({ items: [], nextBeforeSeq: null })))
  render(<LocaleProvider initialLocale="ar"><AuditScreen /></LocaleProvider>)
  expect(await screen.findByText('لا توجد أحداث تدقيق تطابق هذه المرشّحات.')).toBeTruthy()
  expect(document.documentElement.dir).toBe('rtl')
})

test('Audit_row_opens_detail_with_keyboard_and_returns_focus', async () => {
  vi.stubGlobal('fetch', vi.fn(async (url: string) => url.startsWith('/api/admin/audit/verify')
    ? json({ breaks: [] })
    : json({ items: [row], nextBeforeSeq: null })))
  renderScreen()
  const tableRow = (await screen.findByText('Record updated')).closest('tr')!
  expect(tableRow.tabIndex).toBe(0)

  // Enter opens the detail dialog: name, app name, local+UTC time, labels and friendly values.
  tableRow.focus()
  fireEvent.keyDown(tableRow, { key: 'Enter' })
  const dialog = await screen.findByRole('dialog')
  expect(dialog.textContent).toContain('Record updated')
  expect(dialog.textContent).toContain('record.updated')
  expect(dialog.textContent).toContain('Sara Adel')
  expect(dialog.textContent).toContain('Human Resources')
  expect(dialog.textContent).toContain(formatDate('en', row.occurredAt))
  expect(dialog.textContent).toContain('2026-12-11 09:15:00 UTC')
  expect(dialog.textContent).toContain('Kind')
  expect(dialog.textContent).toContain('Revision')
  expect(dialog.textContent).toContain('Username')
  expect(dialog.textContent).toContain('nour')
  // Nested values render as lists; no JSON anywhere.
  expect(dialog.textContent).toContain('records:read')
  expect(dialog.textContent).toContain('records:write')
  expect(dialog.textContent).not.toContain('{')
  expect(dialog.textContent).not.toContain('"')

  // Escape closes and returns focus to the row.
  fireEvent.keyDown(dialog, { key: 'Escape' })
  await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull())
  expect(document.activeElement).toBe(tableRow)

  // Space also opens; the close button returns focus to the row.
  fireEvent.keyDown(tableRow, { key: ' ' })
  await screen.findByRole('dialog')
  fireEvent.click(screen.getByRole('button', { name: 'Close' }))
  await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull())
  expect(document.activeElement).toBe(tableRow)

  // A plain click opens too.
  fireEvent.click(tableRow)
  expect(await screen.findByRole('dialog')).toBeTruthy()
})
