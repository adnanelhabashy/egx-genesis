import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react'
import { afterEach, expect, test, vi } from 'vitest'
import { formatDate } from '../../i18n/format'
import { LocaleProvider } from '../../i18n/LocaleProvider'
import { IncidentsPage, IncidentsScreen, type IncidentRow } from './IncidentsScreen'

afterEach(() => {
  cleanup()
  vi.restoreAllMocks()
})

function incident(id: string, openedAt: string, state = 'open'): IncidentRow {
  return {
    id,
    kind: 'data_operation',
    state,
    attempt: 1,
    workflowInstanceId: '9a4f2b7d-1e8c-3a51-6f1c-2a4e6c1f4c9e',
    dataOperationKey: 'invoices.create',
    openedAt,
    detail: { outcome: 'outcome_uncertain', errorCode: 'source_error' },
  }
}

function json(body: unknown, status = 200) {
  return new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } })
}

test('IncidentsScreen', async () => {
  const rows = [
    incident('newer', '2026-12-11T10:00:00Z'),
    incident('older', '2026-12-11T09:00:00Z'),
  ]
  const onAction = vi.fn(async () => {})
  render(
    <LocaleProvider initialLocale="en">
      <IncidentsScreen applicationSlug="hr" canHandle incidents={rows} nextAfter={null}
        onAction={onAction} />
    </LocaleProvider>,
  )

  // Oldest first, with only outcome and errorCode from detail — never record values.
  expect(screen.getAllByText('data_operation')).toHaveLength(2)
  expect(screen.getAllByText('outcome_uncertain')).toHaveLength(2)
  expect(screen.getAllByText('source_error')).toHaveLength(2)
  expect(screen.getAllByText('invoices.create')).toHaveLength(2)

  // Every action requires a reason; the trimmed reason reaches onAction.
  const buttons = screen.getAllByRole('button', { name: 'Resolve' })
  expect((buttons[0] as HTMLButtonElement).disabled).toBe(true)
  fireEvent.change(screen.getByLabelText('Reason'), { target: { value: '  Checked at source  ' } })
  fireEvent.click(buttons[0])
  await waitFor(() => expect(onAction).toHaveBeenCalledWith(
    'older', 'resolve', 'Checked at source'))

  fireEvent.change(screen.getByLabelText('Reason'), { target: { value: 'Retry now' } })
  fireEvent.click(screen.getAllByRole('button', { name: 'Retry' })[0])
  await waitFor(() => expect(onAction).toHaveBeenCalledWith('older', 'retry', 'Retry now'))
})

test.each(['ar', 'en'] as const)('IncidentsScreen shows a local date and the full instance id in %s', locale => {
  const row = incident('one', '2026-12-29T12:20:05.821758+00:00')
  const { container } = render(
    <LocaleProvider initialLocale={locale}>
      <IncidentsScreen applicationSlug="hr" canHandle incidents={[row]} nextAfter={null}
        onAction={vi.fn(async () => {})} />
    </LocaleProvider>,
  )
  const time = container.querySelector('time')!
  expect(time.dateTime).toBe(row.openedAt)
  expect(time.textContent).toBe(formatDate(locale, row.openedAt))
  expect(screen.getByText(row.workflowInstanceId!)).toBeTruthy()
})

test('IncidentsScreen_empty_and_no_permission', async () => {
  const { rerender } = render(
    <LocaleProvider initialLocale="en">
      <IncidentsScreen applicationSlug="hr" canHandle incidents={[]} nextAfter={null}
        onAction={vi.fn(async () => {})} />
    </LocaleProvider>,
  )
  expect(screen.getByText('No Incidents.')).toBeTruthy()

  rerender(
    <LocaleProvider initialLocale="en">
      <IncidentsScreen applicationSlug="hr" canHandle={false} incidents={[]} nextAfter={null}
        onAction={vi.fn(async () => {})} />
    </LocaleProvider>,
  )
  expect(screen.getByRole('alert').textContent)
    .toBe('You do not have permission to handle Incidents.')
})

test('IncidentsScreen_action_error', async () => {
  const onAction = vi.fn(async () => { throw new Error('failed') })
  render(
    <LocaleProvider initialLocale="en">
      <IncidentsScreen applicationSlug="hr" canHandle
        incidents={[incident('one', '2026-12-11T09:00:00Z')]} nextAfter={null}
        onAction={onAction} />
    </LocaleProvider>,
  )
  fireEvent.change(screen.getByLabelText('Reason'), { target: { value: 'Checked' } })
  fireEvent.click(screen.getByRole('button', { name: 'Retry' }))
  expect((await screen.findByRole('alert')).textContent)
    .toBe('The action could not be completed.')
})

test('IncidentsPage_loading_and_forbidden', async () => {
  vi.stubGlobal('fetch', vi.fn(async () => new Promise<Response>(() => {})))
  render(<LocaleProvider initialLocale="en"><IncidentsPage applicationSlug="hr" /></LocaleProvider>)
  expect((await screen.findByRole('status')).textContent).toBe('Loading…')
  cleanup()

  vi.stubGlobal('fetch', vi.fn(async () => json({ error: 'forbidden' }, 403)))
  render(<LocaleProvider initialLocale="en"><IncidentsPage applicationSlug="hr" /></LocaleProvider>)
  expect((await screen.findByText('You do not have permission to handle Incidents.'))).toBeTruthy()
  cleanup()

  vi.stubGlobal('fetch', vi.fn(async () => json({}, 500)))
  render(<LocaleProvider initialLocale="en"><IncidentsPage applicationSlug="hr" /></LocaleProvider>)
  expect((await screen.findByRole('alert')).textContent).toBe('Could not load Incidents.')
})
