import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react'
import { afterEach, expect, test, vi } from 'vitest'
import { LocaleProvider } from '../../i18n/LocaleProvider'
import { AdminOffboard, OffboardScreen } from './OffboardScreen'

afterEach(() => {
  cleanup()
  vi.restoreAllMocks()
})

const leaverId = '8d1c2a3b-4e5f-4a6b-8c7d-9e0f1a2b3c4d'
const targetId = '1f2e3d4c-5b6a-4798-8a9b-0c1d2e3f4a5b'
const application = { id: '5b0f6a1e-5c55-4a1e-9b5e-0a4d0f9f1a11', slug: 'hr', name: 'Human Resources' }
const task = {
  id: '9a2f4b6c-1d3e-4f5a-8b7c-6d5e4f3a2b1c',
  applicationId: application.id,
  name: 'Review the transfer',
  state: 'Claimed',
  revision: 3,
}

function json(body: unknown, status = 200) {
  return new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } })
}

test('OffboardScreen', async () => {
  type Call = { method: string; url: string; body?: Record<string, unknown> }
  const calls: Call[] = []
  vi.stubGlobal('fetch', vi.fn(async (url: string, init?: RequestInit) => {
    const method = init?.method ?? 'GET'
    const body: Record<string, unknown> | undefined = init?.body ? JSON.parse(String(init.body)) : undefined
    calls.push({ method, url, body })
    if (url === '/bff/csrf') return json({ token: 'test-token' })
    if (url === '/api/admin/applications') return json({ items: [application] })
    if (url.startsWith('/api/admin/tasks?')) return json([task])
    if (url === '/api/admin/applications/hr/memberships')
      return json({ memberships: [{ userId: leaverId, creator: true, reviewer: false }], groups: [] })
    if (url === '/api/admin/applications/hr/roles')
      return json({ roles: [{ name: 'examiner', permissions: [] }] })
    if (url.startsWith('/api/admin/directory?'))
      return json({ items: [{ kind: 'user', id: targetId, displayName: 'Target User', username: 'target.user' }] })
    if (url === '/api/admin/tasks/reassign') return json({ reassigned: 1 })
    if (url.includes('/force-release')) return json({ id: task.id, revision: 4, state: 'Queued' })
    if (method === 'DELETE') return new Response(null, { status: 204 })
    return json({}, 404)
  }))

  render(<LocaleProvider initialLocale="en"><OffboardScreen userId={leaverId} /></LocaleProvider>)

  // The leaver's open task, Membership and Role grant are listed.
  expect(await screen.findByText('Review the transfer')).toBeTruthy()
  expect(screen.getByText('Human Resources: examiner')).toBeTruthy()
  expect(screen.getByRole('button', { name: 'Revoke membership' })).toBeTruthy()

  // A reason and a directory-picked target are required before reassigning.
  fireEvent.change(screen.getByLabelText('Reason'), { target: { value: 'left the bank' } })
  const reassign = screen.getByRole('button', { name: 'Reassign open tasks' })
  expect((reassign as HTMLButtonElement).disabled).toBe(true)
  fireEvent.change(screen.getByRole('searchbox', { name: 'Search users and groups' }),
    { target: { value: 'to' } })
  fireEvent.click(await screen.findByRole('button', { name: 'Target User (target.user)' }))
  expect((reassign as HTMLButtonElement).disabled).toBe(false)

  fireEvent.click(reassign)
  await waitFor(() => expect(calls.some(call => call.method === 'POST'
    && call.url === '/api/admin/tasks/reassign'
    && JSON.stringify(call.body) === JSON.stringify({
      applicationId: application.id, taskIds: [task.id], assigneeId: targetId, reason: 'left the bank',
    }))).toBe(true))

  // Force release sends the task's revision and the reason.
  fireEvent.click(screen.getByRole('button', { name: 'Force release all' }))
  await waitFor(() => expect(calls.some(call => call.method === 'POST'
    && call.url === `/api/admin/tasks/${task.id}/force-release`
    && JSON.stringify(call.body) === JSON.stringify({
      applicationId: application.id, revision: task.revision, reason: 'left the bank',
    }))).toBe(true))

  // Role and Membership revocations use #174's routes for the leaver.
  fireEvent.click(screen.getByRole('button', { name: 'Revoke role' }))
  await waitFor(() => expect(calls.some(call => call.method === 'DELETE'
    && call.url === `/api/admin/applications/hr/roles/examiner/grants/user/${leaverId}`)).toBe(true))
  fireEvent.click(screen.getByRole('button', { name: 'Revoke membership' }))
  await waitFor(() => expect(calls.some(call => call.method === 'DELETE'
    && call.url === `/api/admin/applications/hr/memberships/${leaverId}`)).toBe(true))

  // Without the Admin group the offboarding page refuses, and the directory is never queried.
  cleanup()
  const denied = vi.fn(async (url: string) => url === '/bff/user' ? json({ groups: [] }) : json({}, 403))
  vi.stubGlobal('fetch', denied)
  render(<LocaleProvider initialLocale="en"><AdminOffboard /></LocaleProvider>)
  expect((await screen.findByRole('alert')).textContent).toBe('You do not have the Admin role.')
  expect(denied.mock.calls.map(([url]) => url)).toEqual(['/bff/user'])
})
