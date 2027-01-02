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
    { at: '2026-12-11T08:00:00Z', step: 'Preparer', actor: 'aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa', outcome: 'Submit', comment: null },
    { at, step: 'Examiner', actor: 'bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb', actorName: 'Mona Examiner', outcome: 'Return', comment: 'Fix the amount' },
  ],
}

function stub(status = 200, submissions: unknown = { items: [] }) {
  const calls: string[] = []
  vi.stubGlobal('fetch', vi.fn(async (url: string) => {
    calls.push(url)
    const body = url.endsWith('/history') ? history : url.endsWith('/submissions') ? submissions : record
    return new Response(JSON.stringify(status === 200 ? body : { error: 'record_not_found' }), { status })
  }))
  return calls
}

const submissions = {
  items: [
    {
      submissionNo: 3,
      submittedAt: '2026-12-11T09:30:00Z',
      receipt: {
        receiptRef: 'EGX-66666666-2026-000003',
        contentSha256: '9f2c4e7a1b3d5f6081a2c3e4d5f60718293a4b5c6d7e8f90a1b2c3d4e5f60718',
      },
      attachments: [
        {
          id: '0b7a0f1e-8a44-4c1d-9f0e-2a6f2f8d1c33',
          fileName: 'board-decision.pdf',
          size: 184320,
          contentType: 'application/pdf',
          downloadUrl: '/api/attachments/0b7a0f1e-8a44-4c1d-9f0e-2a6f2f8d1c33',
        },
      ],
    },
    {
      submissionNo: 2,
      submittedAt: '2026-12-10T09:30:00Z',
      receipt: {
        receiptRef: 'EGX-66666666-2026-000002',
        contentSha256: 'a3f1c2e4d5b60718293a4b5c6d7e8f909f2c4e7a1b3d5f6081a2c3e4d5f60718',
      },
      attachments: [],
    },
  ],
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
  expect(within(rows[1]).getByText('Fix the amount')).toBeTruthy()
  expect(within(rows[0]).getByText('—')).toBeTruthy()
  expect(screen.getByRole('columnheader', { name: 'التعليق' })).toBeTruthy()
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

test('Record_page_submissions', async () => {
  const calls = stub(200, submissions)
  render(
    <LocaleProvider initialLocale="en">
      <RecordPage entity={entity} id={recordId} lang={english} />
    </LocaleProvider>,
  )

  // Newest first: the number, the local time, the Receipt reference and hash, and one link
  // per Attachment, using the downloadUrl the server returned.
  expect(await screen.findByText('EGX-66666666-2026-000003')).toBeTruthy()
  const list = screen.getAllByRole('list')[0].textContent ?? ''
  expect(list.indexOf('#3')).toBeLessThan(list.indexOf('#2'))
  const submitted = new Date('2026-12-11T09:30:00Z')
    .toLocaleString('en-GB', { dateStyle: 'medium', timeStyle: 'short' })
  expect(screen.getByText(submitted)).toBeTruthy()
  expect(screen.getByText('9f2c4e7a1b3d5f6081a2c3e4d5f60718293a4b5c6d7e8f90a1b2c3d4e5f60718')).toBeTruthy()
  expect(screen.getByRole('link', { name: 'board-decision.pdf' }).getAttribute('href'))
    .toBe('/api/attachments/0b7a0f1e-8a44-4c1d-9f0e-2a6f2f8d1c33')
  expect(calls).toContain(`/api/records/${entity}/${recordId}/submissions`)
})

test('Unclean_file_not_rendered', async () => {
  // The API test proves the server omits a non-Clean Attachment; the page renders only the
  // links it receives, never a disabled or greyed row for the missing one.
  stub(200, { items: [{ ...submissions.items[0] }] })
  render(
    <LocaleProvider initialLocale="en">
      <RecordPage entity={entity} id={recordId} lang={english} />
    </LocaleProvider>,
  )

  expect(await screen.findByRole('link', { name: 'board-decision.pdf' })).toBeTruthy()
  expect(screen.queryByText('infected.pdf')).toBeNull()
  expect(screen.getAllByRole('link')).toHaveLength(1)
  expect(document.querySelectorAll('[aria-disabled], [disabled]')).toHaveLength(0)
})

test('Steps_name_the_person_and_keep_the_id_only_without_a_name', async () => {
  stub()
  render(<LocaleProvider initialLocale={english}><RecordPage entity={entity} id={recordId} lang={english} /></LocaleProvider>)
  expect(await screen.findByText('Mona Examiner')).toBeTruthy()
  expect(screen.queryByText('bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb')).toBeNull()
  expect(screen.getByText('aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa')).toBeTruthy()
})
