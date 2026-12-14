import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react'
import { afterEach, expect, test, vi } from 'vitest'
import { LocaleProvider } from '../../i18n/LocaleProvider'
import { DataSourcesScreen } from './DataSourcesScreen'

afterEach(() => {
  cleanup()
  vi.restoreAllMocks()
})

const applicationId = '5b0f6a1e-5c55-4a1e-9b5e-0a4d0f9f1a11'

const row = {
  id: '33333333-3333-3333-3333-333333333333',
  applicationId,
  key: 'erp',
  name: 'ERP',
  kind: 'postgres',
  mode: 'read_only' as const,
  isProduction: false,
  secretReference: `bao://secret/data/applications/${applicationId}/erp`,
  allowedHosts: ['db.internal:5432'],
  settings: '{}',
}

function json(body: unknown, status = 200) {
  return new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } })
}

function renderScreen(canManage: boolean) {
  render(<LocaleProvider initialLocale="en"><DataSourcesScreen applicationId={applicationId} canManage={canManage} /></LocaleProvider>)
}

test('DataSourcesScreen', async () => {
  // No permission: the screen never asks the Admin routes.
  const denied = vi.fn(async (url: string | URL | Request) => String(url) === '/bff/user'
    ? json({ groups: [] }) : json({}, 403))
  vi.stubGlobal('fetch', denied)
  renderScreen(false)
  expect((await screen.findByRole('alert')).textContent).toBe('You do not have the Admin role.')
  expect(denied).not.toHaveBeenCalled()
  cleanup()

  // Loading, empty and load failure.
  vi.stubGlobal('fetch', vi.fn(async (url: string | URL | Request) => String(url).startsWith('/api/')
    ? new Promise<Response>(() => {}) : json({ token: 'test-token' })))
  renderScreen(true)
  expect((await screen.findByRole('status')).textContent).toBe('Loading…')
  cleanup()

  vi.stubGlobal('fetch', vi.fn(async (url: string | URL | Request) => String(url).startsWith('/api/')
    ? json({ items: [] }) : json({ token: 'test-token' })))
  renderScreen(true)
  expect(await screen.findByText('No Data Sources yet.')).toBeTruthy()
  cleanup()

  vi.stubGlobal('fetch', vi.fn(async (url: string | URL | Request) => String(url).startsWith('/api/')
    ? json({}, 500) : json({ token: 'test-token' })))
  renderScreen(true)
  expect((await screen.findByRole('alert')).textContent).toBe('Could not load the Admin data.')
  cleanup()

  // The full flow: list, test, create from a reference, rotate.
  type Call = { method: string; url: string; body?: Record<string, unknown> }
  const calls: Call[] = []
  let rows = [row]
  let testStatus = 200
  let testError = ''
  const fetcher = vi.fn(async (url: string | URL | Request, init?: RequestInit) => {
    const target = String(url)
    const method = init?.method ?? 'GET'
    const body: Record<string, unknown> | undefined = init?.body ? JSON.parse(String(init.body)) : undefined
    calls.push({ method, url: target, body })
    if (target === '/bff/csrf') return json({ token: 'test-token' })
    if (target.startsWith('/api/admin/data-sources?')) return json({ items: rows })
    if (target === '/api/admin/data-sources' && method === 'POST') {
      const created = { ...row, id: '44444444-4444-4444-4444-444444444444', key: 'crm', name: 'CRM' }
      rows = [...rows, created]
      return json(created, 201)
    }
    if (target.endsWith('/erp/test')) {
      return testStatus === 200 ? json({ result: 'ok', writesRefused: true }) : json({ error: testError }, testStatus)
    }
    if (target === '/api/admin/data-sources/erp' && method === 'PATCH') return json(row)
    return json({}, 404)
  })
  vi.stubGlobal('fetch', fetcher)
  renderScreen(true)

  // The list names only the reference; the secret itself is never part of the row.
  expect(await screen.findByText('erp')).toBeTruthy()
  expect(screen.getByText(row.secretReference)).toBeTruthy()

  fireEvent.click(screen.getByRole('button', { name: 'Test' }))
  expect(await screen.findByText('Test passed: the account cannot write.')).toBeTruthy()

  // A refused Test run maps the server error to its message.
  testStatus = 409
  testError = 'writable_account'
  fireEvent.click(screen.getByRole('button', { name: 'Test' }))
  expect((await screen.findByRole('alert')).textContent)
    .toBe('The account can write but the source is read-only.')

  // Create carries the Secret Reference and no secret value.
  fireEvent.change(screen.getByLabelText('Key'), { target: { value: 'crm' } })
  fireEvent.change(screen.getByLabelText('Name'), { target: { value: 'CRM' } })
  fireEvent.change(screen.getByLabelText('Secret reference'), { target: { value: 'bao://secret/data/applications/x/crm' } })
  fireEvent.change(screen.getByLabelText('Allowed hosts (comma separated)'), { target: { value: 'crm.internal:5432' } })
  fireEvent.click(screen.getByRole('button', { name: 'Add Data Source' }))
  await waitFor(() => expect(calls.some(call => call.method === 'POST'
    && call.url === '/api/admin/data-sources'
    && call.body?.secretReference === 'bao://secret/data/applications/x/crm'
    && !('secret' in (call.body ?? {})))).toBe(true))

  // Rotation reads the secret from the form and the value never reaches state or markup.
  fireEvent.change(screen.getAllByLabelText('New secret')[0], { target: { value: 'rotated-value' } })
  fireEvent.click(screen.getAllByRole('button', { name: 'Rotate secret' })[0])
  await waitFor(() => expect(calls.some(call => call.method === 'PATCH'
    && call.url === '/api/admin/data-sources/erp'
    && call.body?.secret === 'rotated-value')).toBe(true))
  expect(await screen.findByText('Secret rotated.')).toBeTruthy()
  expect(document.body.innerHTML).not.toContain('rotated-value')
})
