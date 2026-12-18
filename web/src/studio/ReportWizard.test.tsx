import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react'
import { afterEach, expect, test, vi } from 'vitest'
import { LocaleProvider } from '../i18n/LocaleProvider'
import ReportWizard from './ReportWizard'

afterEach(() => {
  cleanup()
  vi.unstubAllGlobals()
})

const json = (body: unknown, status = 200) =>
  new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } })

const readableViews = {
  views: [
    { key: 'orders_reader', entity: 'Order', role: 'reader', fields: [{ name: 'amount', type: 'number' }, { name: 'label', type: 'string' }] },
    { key: 'disclosures_reader', entity: 'Disclosure', role: 'reader', fields: [{ name: 'company', type: 'string' }] },
  ],
  roles: ['reader'],
}

test('ReportWizard creates a draft', async () => {
  const posts: Record<string, unknown>[] = []
  vi.stubGlobal('fetch', vi.fn(async (input: RequestInfo | URL, options?: RequestInit) => {
    const url = String(input)
    if (url === '/bff/csrf') return json({ token: 'csrf-token' })
    if (url === '/api/design/applications/claims/reporting-views') return json(readableViews)
    if (url === '/api/design/applications/claims/reports' && options?.method === 'POST') {
      posts.push(JSON.parse(String(options.body)) as Record<string, unknown>)
      return json({ key: 'company-disclosures', revision: 1 })
    }
    return Promise.reject(new Error(`unexpected ${url}`))
  }))
  Element.prototype.scrollIntoView = vi.fn()
  const onCreated = vi.fn()
  const onOpenChange = vi.fn()

  render(
    <LocaleProvider initialLocale="en">
      <ReportWizard application="claims" open onOpenChange={onOpenChange} onCreated={onCreated} />
    </LocaleProvider>,
  )

  // Step 1: only readable views are offered
  const viewTrigger = await screen.findByRole('combobox', { name: 'Reporting View' })
  fireEvent.click(viewTrigger)
  expect(await screen.findByRole('option', { name: /orders_reader/ })).toBeTruthy()
  expect(screen.queryByRole('option', { name: /other_role/ })).toBeNull()
  fireEvent.keyDown(viewTrigger, { key: 'Escape' })

  // Step 2: pick a template by keyboard (native radio inputs)
  fireEvent.click(screen.getByRole('button', { name: /Next/ }))
  const grouped = screen.getByRole('radio', { name: /Grouped list/ })
  fireEvent.click(grouped)
  expect((grouped as HTMLInputElement).checked).toBe(true)

  // Step 3: name and key
  fireEvent.click(screen.getByRole('button', { name: /Next/ }))
  const nameInput = screen.getByLabelText('Report name')
  fireEvent.change(nameInput, { target: { value: 'Company Disclosures' } })
  expect((screen.getByLabelText('Report key') as HTMLInputElement).value).toBe('Company-Disclosures')
  fireEvent.click(screen.getByRole('button', { name: /Create and open designer/ }))

  await waitFor(() => expect(onCreated).toHaveBeenCalledWith('company-disclosures'))
  expect(posts).toEqual([{
    view: 'orders_reader',
    template: 'GroupedList',
    title: 'Company Disclosures',
    key: 'Company-Disclosures',
    rightToLeft: false,
  }])
  expect(onOpenChange).toHaveBeenCalledWith(false)
})

test('ReportWizard renders in Arabic RTL', async () => {
  vi.stubGlobal('fetch', vi.fn(async (input: RequestInfo | URL) => {
    if (String(input) === '/api/design/applications/claims/reporting-views') return json(readableViews)
    return Promise.reject(new Error('unexpected'))
  }))

  render(
    <LocaleProvider initialLocale="ar">
      <ReportWizard application="claims" open onOpenChange={vi.fn()} onCreated={vi.fn()} />
    </LocaleProvider>,
  )

  expect((await screen.findByRole('dialog')).getAttribute('dir')).toBe('rtl')
  expect(screen.getByText('تقرير جديد · اختر عرض التقرير')).toBeTruthy()
})
