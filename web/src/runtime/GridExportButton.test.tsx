import { cleanup, fireEvent, render, screen } from '@testing-library/react'
import { afterEach, expect, test, vi } from 'vitest'
import { LocaleProvider } from '../i18n/LocaleProvider'
import GridExportButton from './GridExportButton'

afterEach(() => {
  cleanup()
  vi.restoreAllMocks()
  vi.unstubAllGlobals()
})

test('Grid_export_limit_message', async () => {
  const calls: string[] = []
  vi.stubGlobal('fetch', vi.fn((url: string) => {
    calls.push(String(url))
    return Promise.resolve(new Response(
      JSON.stringify({ error: 'export_too_large', limit: 10000 }),
      { status: 400, headers: { 'Content-Type': 'application/json' } },
    ))
  }))
  render(
    <LocaleProvider initialLocale="en">
      <GridExportButton
        entity="Disclosure"
        query={{
          filters: [{ field: 'reason', op: 'eq', value: 'fees' }],
          sort: [{ field: 'amount', descending: true }],
          take: 50,
        }}
      />
    </LocaleProvider>,
  )

  fireEvent.click(screen.getByRole('button', { name: 'CSV' }))
  expect(await screen.findByText('Export is limited to 10 000 rows. Narrow the filters.')).toBeTruthy()
  expect(calls.at(-1)).toContain('/api/records/Disclosure/export?')
  expect(calls.at(-1)).toContain('format=csv')
  expect(calls.at(-1)).toContain('sort=amount%3Adesc')
  expect(calls.at(-1)).toContain('filter=reason%3Aeq%3Afees')

  vi.stubGlobal('fetch', vi.fn(async () => new Response(
    JSON.stringify({ error: 'unreadable_field', field: 'examinerNotes' }),
    { status: 400, headers: { 'Content-Type': 'application/json' } },
  )))
  fireEvent.click(screen.getByRole('button', { name: 'XLSX' }))
  expect(await screen.findByText('A selected column is not readable.')).toBeTruthy()
})
