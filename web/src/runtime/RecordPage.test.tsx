import { cleanup, render, screen, within } from '@testing-library/react'
import { afterEach, expect, test, vi } from 'vitest'
import { LocaleProvider } from '../i18n/LocaleProvider'
import RecordPage from './RecordPage'

afterEach(() => {
  cleanup()
  vi.restoreAllMocks()
})

const entity = 'Disclosure'
const recordId = '9a2f4b6c-1d3e-4f5a-8b7c-6d5e4f3a2b1c'
const at = '2026-12-11T08:15:00Z'
const arabic: 'ar' = 'ar'
const english: 'en' = 'en'

const record = {
  id: recordId,
  entity,
  revision: 2,
  dataModelVersion: 1,
  data: { amount: 1200, note: 'Filed', reason: { ar: 'سرّي', en: 'Confidential' } },
}

const history = {
  entries: [
    { at: '2026-12-11T08:00:00Z', step: 'Preparer', actor: 'aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa', outcome: 'Submit' },
    { at, step: 'Examiner', actor: 'bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb', outcome: 'Return' },
  ],
}

function stub(status = 200) {
  const calls: string[] = []
  vi.stubGlobal('fetch', vi.fn(async (url: string) => {
    calls.push(url)
    const body = url.endsWith('/history') ? history : record
    return new Response(JSON.stringify(status === 200 ? body : { error: 'record_not_found' }), { status })
  }))
  return calls
}

test('Record_page_renders', async () => {
  const calls = stub()
  render(
    <LocaleProvider initialLocale="ar">
      <RecordPage entity={entity} id={recordId} lang={arabic} />
    </LocaleProvider>,
  )

  // Readable fields and the ordered steps; localised text follows the page language.
  expect(await screen.findByText('1200')).toBeTruthy()
  expect(screen.getByText('سرّي')).toBeTruthy()
  const rows = screen.getAllByRole('row').slice(1)
  expect(rows.map((row) => within(row).getAllByRole('cell')[0].textContent))
    .toEqual(['Preparer', 'Examiner'])
  expect(within(rows[1]).getByText('Return')).toBeTruthy()
  expect(screen.getByRole('region', { name: 'السجل' }).getAttribute('dir')).toBe('rtl')
  expect(calls).toContain(`/api/records/${entity}/${recordId}`)
  expect(calls).toContain(`/api/records/${entity}/${recordId}/history`)
})

test('Record_page_shows_local_time', async () => {
  stub()
  render(
    <LocaleProvider initialLocale="en">
      <RecordPage entity={entity} id={recordId} lang={english} />
    </LocaleProvider>,
  )

  const expected = new Date(at).toLocaleString('en-GB', { dateStyle: 'medium', timeStyle: 'short' })
  expect(await screen.findByText(expected)).toBeTruthy()
  expect(screen.queryByText(at)).toBeNull()
})
