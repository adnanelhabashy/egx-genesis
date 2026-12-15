import { cleanup, render, screen, waitFor } from '@testing-library/react'
import { afterEach, expect, test, vi } from 'vitest'
import { LocaleProvider } from '../i18n/LocaleProvider'
import TaskInbox, { isOverdue } from './TaskInbox'

afterEach(() => {
  cleanup()
  vi.restoreAllMocks()
})

const task = {
  id: '5f0c9d2e-8b1a-4c3d-9e7f-1a2b3c4d5e6f',
  applicationId: '11111111-1111-1111-1111-111111111111',
  name: 'Review disclosure',
  revision: 3,
  state: 'Queued',
  assignmentRule: 'role',
  assigneeId: null,
  assignmentRole: 'examiner',
  claimedBy: null,
  onBehalfOf: null,
  dueAt: null,
}

test('TaskInbox_component_renders', async () => {
  const calls: string[] = []
  vi.stubGlobal('fetch', vi.fn(async (url: string) => {
    calls.push(url)
    if (url === '/bff/csrf')
      return new Response(JSON.stringify({ token: 'test-token' }),
        { status: 200, headers: { 'Content-Type': 'application/json' } })
    if (url.includes('/claim')) return new Response('{}', { status: 200 })
    return new Response(JSON.stringify([task]), { status: 200, headers: { 'Content-Type': 'application/json' } })
  }))
  const opened: string[] = []
  render(
    <LocaleProvider initialLocale="en">
      <TaskInbox applicationId={task.applicationId} onOpenTask={(id) => opened.push(id)} />
    </LocaleProvider>,
  )

  expect(await screen.findByText('Review disclosure')).toBeTruthy()
  expect(screen.getByRole('cell', { name: 'Queued' })).toBeTruthy()
  expect(calls[0]).toContain('/api/tasks?take=50&skip=0')

  // A Queued task is not readable until claimed, so its name is not a link.
  expect(screen.queryByRole('link', { name: 'Review disclosure' })).toBeNull()

  screen.getByRole('button', { name: 'Claim' }).click()
  await waitFor(() => expect(calls.filter((url) => url.includes('/claim')).length).toBe(1))
  expect(calls.filter((url) => url.startsWith('/api/tasks?')).length).toBeGreaterThan(1)
  // Claiming takes the claimant straight to the task.
  await waitFor(() => expect(opened).toEqual([task.id]))
})

test('Badge_renders', async () => {
  const overdue = { ...task, id: 'overdue', name: 'Overdue review', dueAt: '2026-01-15T09:00:00Z' }
  const upcoming = { ...task, id: 'upcoming', name: 'Upcoming review', dueAt: '2026-01-15T11:00:00Z' }
  const undated = { ...task, id: 'undated', name: 'Undated review' }
  vi.stubGlobal('fetch', vi.fn(async () =>
    new Response(JSON.stringify([overdue, upcoming, undated]),
      { status: 200, headers: { 'Content-Type': 'application/json' } })))
  render(
    <LocaleProvider initialLocale="en">
      <TaskInbox applicationId={task.applicationId} onOpenTask={() => {}}
        now={new Date('2026-01-15T10:00:00Z')} />
    </LocaleProvider>,
  )

  expect(await screen.findByText('Overdue review')).toBeTruthy()
  // Only the past, open task wears the badge; the due time itself is shown when configured.
  expect(screen.getAllByText('Overdue')).toHaveLength(1)
  expect(screen.getByText(new Date(overdue.dueAt).toLocaleString('en'))).toBeTruthy()
  expect(isOverdue(overdue, new Date('2026-01-15T10:00:00Z'))).toBe(true)
  expect(isOverdue(upcoming, new Date('2026-01-15T10:00:00Z'))).toBe(false)
  expect(isOverdue(undated, new Date('2026-01-15T10:00:00Z'))).toBe(false)
  expect(isOverdue({ ...overdue, state: 'Completed' }, new Date('2026-01-15T10:00:00Z'))).toBe(false)
})

test('TaskInbox_names_the_delegator_on_behalf_of', async () => {
  const delegated = {
    ...task,
    assignmentRule: 'delegation',
    assigneeId: task.applicationId,
    onBehalfOf: 'aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa',
  }
  vi.stubGlobal('fetch', vi.fn(async () =>
    new Response(JSON.stringify([delegated]), { status: 200, headers: { 'Content-Type': 'application/json' } })))
  render(
    <LocaleProvider initialLocale="en">
      <TaskInbox applicationId={task.applicationId} onOpenTask={() => {}} />
    </LocaleProvider>,
  )

  expect(await screen.findByText(/on behalf of aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa/)).toBeTruthy()
})

test('Links_open_record_page', async () => {
  const recordId = '9a2f4b6c-1d3e-4f5a-8b7c-6d5e4f3a2b1c'
  vi.stubGlobal('fetch', vi.fn(async () =>
    new Response(JSON.stringify([{ ...task, entity: 'Disclosure', recordId }]),
      { status: 200, headers: { 'Content-Type': 'application/json' } })))
  const opened: [string, string][] = []
  render(
    <LocaleProvider initialLocale="en">
      <TaskInbox
        applicationId={task.applicationId}
        onOpenTask={() => {}}
        onOpenRecord={(entity, id) => opened.push([entity, id])}
      />
    </LocaleProvider>,
  )

  const link = await screen.findByRole('link', { name: 'Record' })
  expect(link.getAttribute('href')).toBe(`/records/Disclosure/${recordId}`)
  link.click()
  expect(opened).toEqual([['Disclosure', recordId]])
})

// Checkpoint D3: two users claim the same queued task; the loser's reload must not wipe
// the "already claimed" notice.
test('Claim_conflict_stays_visible_after_the_reload', async () => {
  let listed = 0
  vi.stubGlobal('fetch', vi.fn(async (url: string) => {
    if (url === '/bff/csrf')
      return new Response(JSON.stringify({ token: 'test-token' }), { status: 200 })
    if (url.includes('/claim'))
      return new Response(JSON.stringify({ error: 'stale_revision' }), { status: 409 })
    listed += 1
    return new Response(JSON.stringify(listed === 1 ? [task] : []),
      { status: 200, headers: { 'Content-Type': 'application/json' } })
  }))

  render(
    <LocaleProvider initialLocale="en">
      <TaskInbox applicationId={task.applicationId} onOpenTask={() => {}} />
    </LocaleProvider>,
  )

  ;(await screen.findByRole('button', { name: 'Claim' })).click()

  expect(await screen.findByText('Someone else claimed this task; refreshing…')).toBeTruthy()
  expect(await screen.findByText('You have no tasks.')).toBeTruthy()
  expect(listed).toBe(2)
})
