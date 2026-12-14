import { cleanup, render, screen, waitFor } from '@testing-library/react'
import { afterEach, expect, test, vi } from 'vitest'
import { LocaleProvider } from '../i18n/LocaleProvider'
import TaskInbox from './TaskInbox'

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

  screen.getByRole('link', { name: 'Review disclosure' }).click()
  expect(opened).toEqual([task.id])

  screen.getByRole('button', { name: 'Claim' }).click()
  await waitFor(() => expect(calls.filter((url) => url.includes('/claim')).length).toBe(1))
  expect(calls.filter((url) => url.startsWith('/api/tasks?')).length).toBeGreaterThan(1)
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
