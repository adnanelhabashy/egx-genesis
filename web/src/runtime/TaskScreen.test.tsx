import { act, cleanup, render, screen } from '@testing-library/react'
import { afterEach, expect, test, vi } from 'vitest'
import { LocaleProvider } from '../i18n/LocaleProvider'
import TaskScreen from './TaskScreen'

vi.mock('../forms/FormRenderer', () => ({ default: () => <div data-testid="form-renderer" /> }))

afterEach(() => {
  cleanup()
  vi.useRealTimers()
  vi.restoreAllMocks()
})

const step = (processing: boolean) => ({
  task: {
    id: '5f0c9d2e-8b1a-4c3d-9e7f-1a2b3c4d5e6f',
    applicationId: '11111111-1111-1111-1111-111111111111',
    name: 'Review disclosure',
    revision: 2,
    state: 'Completed',
    formKey: 'disclosure.review',
    formVersion: 1,
    recordId: '9a2f4b6c-1d3e-4f5a-8b7c-6d5e4f3a2b1c',
    allowedOutcomes: ['Accept', 'Return'],
  },
  formSchema: { display: 'form', components: [] },
  record: { id: '9a2f4b6c-1d3e-4f5a-8b7c-6d5e4f3a2b1c', entity: 'Disclosure', revision: 2, data: {} },
  allowedOutcomes: ['Accept', 'Return'],
  writableFields: [],
  processing,
})

test('Processing_state_clears', async () => {
  vi.useFakeTimers()
  let polls = 0
  vi.stubGlobal('fetch', vi.fn(async () => {
    polls += 1
    return new Response(JSON.stringify(step(polls > 1 ? false : true)),
      { status: 200, headers: { 'Content-Type': 'application/json' } })
  }))

  render(
    <LocaleProvider initialLocale="en">
      <TaskScreen taskId={step(true).task.id} applicationId={step(true).task.applicationId} />
    </LocaleProvider>,
  )
  await act(async () => {})
  expect(screen.getByText('Completed, processing…')).toBeTruthy()

  await act(async () => { await vi.advanceTimersByTimeAsync(2_000) })
  expect(screen.queryByText('Completed, processing…')).toBeNull()

  // The poll stopped at the acknowledgement: 30 s of timers add no request.
  const calls = polls
  await act(async () => { await vi.advanceTimersByTimeAsync(30_000) })
  expect(polls).toBe(calls)
})
