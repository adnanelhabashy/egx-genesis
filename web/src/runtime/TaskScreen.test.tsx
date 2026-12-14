import { act, cleanup, render, screen, waitFor } from '@testing-library/react'
import { afterEach, expect, test, vi } from 'vitest'
import { LocaleProvider } from '../i18n/LocaleProvider'
import TaskScreen from './TaskScreen'

vi.mock('../forms/FormRenderer', () => ({
  default: ({ initialData }: { initialData?: Record<string, unknown> }) => (
    <div data-testid="form-renderer" data-initial={JSON.stringify(initialData ?? {})} />
  ),
}))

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

// Checkpoint E3: a save from a second tab is refused with 409; the screen says so and
// reloads the newer revision, whose server data replaces the stale Form values.
test('Save_conflict_shows_the_notice_and_reloads_the_newer_revision', async () => {
  let gets = 0
  vi.stubGlobal('fetch', vi.fn(async (url: string, init?: RequestInit) => {
    if (url === '/bff/csrf')
      return new Response(JSON.stringify({ token: 'test-token' }), { status: 200 })
    if (init?.method === 'POST')
      return new Response(JSON.stringify({ error: 'stale_revision' }), { status: 409 })
    gets += 1
    const revision = gets === 1 ? 2 : 3
    return new Response(JSON.stringify({
      ...step(false),
      task: { ...step(false).task, state: 'Pending', revision },
      record: {
        id: '9a2f4b6c-1d3e-4f5a-8b7c-6d5e4f3a2b1c',
        entity: 'Disclosure',
        revision,
        data: { decisionNote: gets === 1 ? 'old' : 'new' },
      },
      writableFields: ['decisionNote'],
    }), { status: 200, headers: { 'Content-Type': 'application/json' } })
  }))

  render(
    <LocaleProvider initialLocale="en">
      <TaskScreen taskId={step(false).task.id} applicationId={step(false).task.applicationId} />
    </LocaleProvider>,
  )

  await waitFor(() => expect(screen.getByTestId('form-renderer').getAttribute('data-initial'))
    .toContain('old'))
  screen.getByRole('button', { name: 'Save progress' }).click()

  expect(await screen.findByText('The task changed; reloading…')).toBeTruthy()
  await waitFor(() => expect(gets).toBe(2))
  expect(screen.getByTestId('form-renderer').getAttribute('data-initial')).toContain('new')
})
