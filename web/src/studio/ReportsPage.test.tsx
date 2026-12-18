import { cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react'
import { afterEach, expect, test, vi } from 'vitest'
import { LocaleProvider } from '../i18n/LocaleProvider'
import ReportsPage from './ReportsPage'

afterEach(() => {
  cleanup()
  vi.unstubAllGlobals()
  vi.restoreAllMocks()
})

const json = (body: unknown, status = 200) =>
  new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } })

const reports = [
  { key: 'orders-draft', title: 'Orders Draft', view: 'orders_reader', roles: ['reader'], state: 'draft', draftRevision: 2, activeVersion: null },
  { key: 'orders-live', title: 'Orders Live', view: 'orders_reader', roles: ['reader', 'manager'], state: 'published', draftRevision: 1, activeVersion: 3 },
  { key: 'orders-review', title: 'Orders Review', view: 'orders_reader', roles: ['reader'], state: 'inReview', draftRevision: 4, activeVersion: 1 },
]

test('ReportsPage lists drafts and published', async () => {
  const calls: string[] = []
  vi.stubGlobal('fetch', vi.fn(async (input: RequestInfo | URL, options?: RequestInit) => {
    const url = String(input)
    if (url === '/bff/csrf') return json({ token: 't' })
    if (url === '/api/design/applications/claims/reports') return json({ reports, canEdit: true })
    if (url === '/api/design/applications/claims/reports/orders-draft/duplicate' && options?.method === 'POST') {
      calls.push(`duplicate:${JSON.parse(String(options.body)).key}`)
      return json({ key: 'orders-draft-copy', revision: 1 })
    }
    if (url === '/api/design/applications/claims/definitions/Report/orders-draft' && options?.method === 'DELETE') {
      calls.push('delete:orders-draft')
      return new Response(null, { status: 204 })
    }
    return Promise.reject(new Error(`unexpected ${url}`))
  }))
  const onOpen = vi.fn()

  render(
    <LocaleProvider initialLocale="en">
      <ReportsPage application="claims" onOpen={onOpen} />
    </LocaleProvider>,
  )

  expect(await screen.findByText('Orders Draft')).toBeTruthy()
  expect(screen.getByText('Orders Live')).toBeTruthy()
  expect(screen.getByText('Orders Review')).toBeTruthy()
  expect(screen.getByText('Draft')).toBeTruthy()
  expect(screen.getByText('Published')).toBeTruthy()
  expect(screen.getByText('In review')).toBeTruthy()
  expect(screen.getByText('manager')).toBeTruthy()

  fireEvent.click(screen.getByRole('button', { name: /Duplicate: Orders Draft/ }))
  await waitFor(() => expect(calls).toContain('duplicate:orders-draft-copy'))

  fireEvent.click(screen.getByRole('button', { name: /Delete draft: Orders Draft/ }))
  const dialog = await screen.findByRole('dialog')
  fireEvent.click(within(dialog).getByRole('button', { name: 'Delete' }))
  await waitFor(() => expect(calls).toContain('delete:orders-draft'))

  fireEvent.click(screen.getByRole('button', { name: 'Orders Draft' }))
  expect(onOpen).toHaveBeenCalledWith('orders-draft')
})
