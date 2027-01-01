import { cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react'
import { afterEach, expect, test, vi } from 'vitest'
import { LocaleProvider } from '../../i18n/LocaleProvider'
import AdminApp from './AdminApp'

afterEach(() => {
  cleanup()
  vi.restoreAllMocks()
})

const adminUserId = '8d1c2a3b-4e5f-4a6b-8c7d-9e0f1a2b3c4d'
const workflowActorId = '3e2d1c0b-9a8f-4e7d-8c6b-5a4f3e2d1c0b'
const unknownUserId = '0c9d8e7f-6a5b-4c3d-8e2f-1a0b9c8d7e6f'
const application = { id: '5b0f6a1e-5c55-4a1e-9b5e-0a4d0f9f1a11', slug: 'hr', name: 'Human Resources' }

function json(body: unknown, status = 200) {
  return new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } })
}

function renderApp() {
  render(<LocaleProvider initialLocale="en"><AdminApp /></LocaleProvider>)
}

test('AdminApp_states', async () => {
  // Not an Admin: the nav is absent and the page refuses, before any Admin request.
  const denied = vi.fn(async (url: string) => url === '/bff/user' ? json({ groups: [] }) : json({}, 403))
  vi.stubGlobal('fetch', denied)
  renderApp()
  expect((await screen.findByRole('alert')).textContent).toBe('You do not have the Admin role.')
  expect(denied.mock.calls.map(([url]) => url)).toEqual(['/bff/user'])
  cleanup()

  // Loading, empty and error states for the Applications table.
  vi.stubGlobal('fetch', vi.fn(async (url: string) => url === '/bff/user'
    ? json({ groups: ['egx-admins'] })
    : new Promise<Response>(() => {})))
  renderApp()
  expect((await screen.findByRole('status')).textContent).toBe('Loading…')
  cleanup()

  vi.stubGlobal('fetch', vi.fn(async (url: string) => url === '/bff/user'
    ? json({ groups: ['egx-admins'] })
    : json({ items: [] })))
  renderApp()
  expect(await screen.findByText('No Applications yet.')).toBeTruthy()
  cleanup()

  vi.stubGlobal('fetch', vi.fn(async (url: string) => url === '/bff/user'
    ? json({ groups: ['egx-admins'] })
    : json({}, 500)))
  renderApp()
  expect((await screen.findByRole('alert')).textContent).toBe('Could not load the Admin data.')
  cleanup()

  // The full flow: create, open, search the directory, grant/revoke Membership and a Role.
  type Call = { method: string; url: string; body?: Record<string, unknown> }
  const calls: Call[] = []
  let memberships: { userId: string; creator: boolean; reviewer: boolean }[] = []
  let pluginEnabled = false
  let selfGranted = false
  const fetchMock = vi.fn(async (url: string, init?: RequestInit) => {
    const method = init?.method ?? 'GET'
    const body: Record<string, unknown> | undefined = init?.body ? JSON.parse(String(init.body)) : undefined
    calls.push({ method, url, body })
    if (url === '/bff/csrf') return json({ token: 'test-token' })
    if (url === '/bff/user') return json({ groups: ['egx-admins'] })
    if (url === '/api/admin/applications' && method === 'GET') return json({ items: [application] })
    if (url === '/api/admin/applications' && method === 'POST') return json({}, 201)
    if (url === '/api/admin/applications/hr/memberships') return json({ memberships, groups: [] })
    if (url === '/api/admin/applications/hr/roles')
      return json({
        roles: [
          {
            name: 'examiner', permissions: [], grants: [
              { granteeType: 'group', grantee: 'egx-examiners', self: false },
              { granteeType: 'user', grantee: unknownUserId, self: false },
              { granteeType: 'user', grantee: workflowActorId, workflow: 'afe1a752', displayName: 'Intake', self: false },
              ...(selfGranted ? [{
                granteeType: 'user', grantee: adminUserId, displayName: 'Sara Adel', username: 'sara.adel', self: true,
              }] : []),
            ],
          },
        ],
      })
    if (url === `/api/admin/applications/${application.id}/plugins` && method === 'GET') {
      return json({ plugins: [{ id: 'egx.audit-note', version: '1.0.0', licence: 'MIT', enabled: pluginEnabled }] })
    }
    if (url === `/api/admin/applications/${application.id}/plugins/egx.audit-note` && method === 'PUT') {
      pluginEnabled = body?.enabled === true
      return new Response(null, { status: 204 })
    }
    if (url === `/api/admin/storage-switches/${application.id}`)
      return json({ items: [{ entity: 'Disclosure', state: 'Approved' }] })
    if (url.startsWith('/api/admin/directory?'))
      return json({ items: [{ kind: 'user', id: adminUserId, displayName: 'Sara Adel', username: 'sara.adel' }] })
    if (url === `/api/admin/applications/hr/memberships/${adminUserId}` && method === 'PUT') {
      memberships = [{ userId: adminUserId, creator: true, reviewer: true }]
      return new Response(null, { status: 204 })
    }
    if (url === `/api/admin/applications/hr/memberships/${adminUserId}` && method === 'DELETE') {
      memberships = []
      return new Response(null, { status: 204 })
    }
    if (url.includes('/roles/examiner/grants/user/')) {
      selfGranted = method === 'PUT'
      return new Response(null, { status: 204 })
    }
    return json({}, 404)
  })
  vi.stubGlobal('fetch', fetchMock)
  renderApp()

  // Create an Application from the form.
  fireEvent.change(await screen.findByLabelText('Slug'), { target: { value: 'new-app' } })
  fireEvent.change(screen.getByLabelText('Name'), { target: { value: 'New App' } })
  fireEvent.click(screen.getByRole('button', { name: 'Create' }))
  await waitFor(() => expect(calls.some(call =>
    call.method === 'POST' && call.url === '/api/admin/applications'
      && call.body?.slug === 'new-app')).toBe(true))

  // Open an Application; its Memberships and Roles load.
  fireEvent.click(await screen.findByRole('button', { name: 'Manage' }))
  expect(await screen.findByText('examiner')).toBeTruthy()
  expect(screen.getByText('No memberships yet.')).toBeTruthy()

  // #319: each role lists who holds it; a user the directory cannot name keeps their id.
  const holders = () => within(screen.getByRole('list', { name: 'Who holds examiner' }))
    .getAllByRole('listitem').map(item => item.textContent)
  expect(holders()).toEqual(['egx-examinersGroupRevoke', `${unknownUserId}Revoke`, 'Intakeafe1a752Workflow'])
  expect(await screen.findByRole('link', { name: 'Open switch: Disclosure' })).toBeTruthy()

  // Search the directory and grant Creator+Reviewer to the Admin themselves.
  fireEvent.change(screen.getByRole('searchbox', { name: 'Search users and groups' }), { target: { value: 'ad' } })
  fireEvent.click(await screen.findByRole('button', { name: 'Sara Adel (sara.adel)' }))
  expect(screen.getByText('Selected: Sara Adel')).toBeTruthy()
  fireEvent.click(screen.getByRole('checkbox', { name: 'Creator' }))
  fireEvent.click(screen.getByRole('checkbox', { name: 'Reviewer' }))
  fireEvent.click(screen.getByRole('button', { name: 'Grant' }))

  // The self-grant is visible in the refreshed Membership list.
  expect(await screen.findByText(adminUserId)).toBeTruthy()
  expect(calls.some(call => call.method === 'PUT'
    && call.url === `/api/admin/applications/hr/memberships/${adminUserId}`
    && JSON.stringify(call.body) === '{"creator":true,"reviewer":true}')).toBe(true)

  // Application Role grants use the same picked directory identity.
  fireEvent.click(screen.getByRole('button', { name: 'Grant role' }))
  await waitFor(() => expect(calls.some(call => call.method === 'PUT'
    && call.url === `/api/admin/applications/hr/roles/examiner/grants/user/${adminUserId}`)).toBe(true))
  expect(await screen.findByText('Granted the role examiner to Sara Adel.')).toBeTruthy()
  await waitFor(() => expect(holders()).toEqual(
    ['egx-examinersGroupRevoke', `${unknownUserId}Revoke`, 'Intakeafe1a752Workflow', 'Sara Adelsara.adelYouRevoke']))
  fireEvent.click(screen.getByRole('button', { name: 'Revoke role' }))
  await waitFor(() => expect(calls.some(call => call.method === 'DELETE'
    && call.url === `/api/admin/applications/hr/roles/examiner/grants/user/${adminUserId}`)).toBe(true))
  expect(await screen.findByText('Revoked the role examiner from Sara Adel.')).toBeTruthy()
  expect(screen.queryByText('Granted the role examiner to Sara Adel.')).toBeNull()
  await waitFor(() => expect(holders()).toEqual(['egx-examinersGroupRevoke', `${unknownUserId}Revoke`, 'Intakeafe1a752Workflow']))

  // Revoking Membership removes the row.
  fireEvent.click(screen.getByRole('button', { name: 'Revoke' }))
  expect(await screen.findByText('No memberships yet.')).toBeTruthy()

  // Code Plugins list with their licence and toggle through the Admin API.
  expect(await screen.findByText('egx.audit-note')).toBeTruthy()
  expect(screen.getByText('MIT')).toBeTruthy()
  fireEvent.click(screen.getByRole('button', { name: 'Enable egx.audit-note' }))
  await waitFor(() => expect(calls.some(call => call.method === 'PUT'
    && call.url === `/api/admin/applications/${application.id}/plugins/egx.audit-note`
    && JSON.stringify(call.body) === '{"enabled":true}')).toBe(true))
  expect(await screen.findByRole('button', { name: 'Disable egx.audit-note' })).toBeTruthy()
})

test('A role nobody holds says so', async () => {
  vi.stubGlobal('fetch', vi.fn(async (url: string) => {
    if (url === '/bff/user') return json({ groups: ['egx-admins'] })
    if (url === '/api/admin/applications') return json({ items: [application] })
    if (url === '/api/admin/applications/hr/memberships') return json({ memberships: [], groups: [] })
    if (url === '/api/admin/applications/hr/roles')
      return json({ roles: [{ name: 'examiner', permissions: [], grants: [] }] })
    return json({}, 404)
  }))
  renderApp()
  fireEvent.click(await screen.findByRole('button', { name: 'Manage' }))
  expect(await screen.findByText('Not granted to anyone yet.')).toBeTruthy()
  expect(screen.queryByRole('list', { name: 'Who holds examiner' })).toBeNull()
})

test('A role is revoked from its holder\'s row, and Workflows are named', async () => {
  const workflowMember = { userId: workflowActorId, displayName: 'Intake', workflow: 'afe1a752', creator: false, reviewer: false }
  let grants = [
    { granteeType: 'group', grantee: 'egx/examiners', self: false },
    { granteeType: 'user', grantee: unknownUserId, self: false },
    { granteeType: 'user', grantee: workflowActorId, workflow: 'afe1a752', displayName: 'Intake', self: false },
  ]
  const deleted: string[] = []
  vi.stubGlobal('fetch', vi.fn(async (url: string, init?: RequestInit) => {
    if (url === '/bff/csrf') return json({ token: 'test-token' })
    if (url === '/bff/user') return json({ groups: ['egx-admins'] })
    if (url === '/api/admin/applications') return json({ items: [application] })
    if (url === '/api/admin/applications/hr/memberships') return json({ memberships: [workflowMember], groups: [] })
    if (url === '/api/admin/applications/hr/roles') return json({ roles: [{ name: 'examiner', permissions: [], grants }] })
    if (init?.method === 'DELETE') {
      deleted.push(url)
      grants = grants.filter(grant => !url.endsWith(`/${grant.granteeType}/${encodeURIComponent(grant.grantee)}`))
      return new Response(null, { status: 204 })
    }
    return json({}, 404)
  }))
  renderApp()
  fireEvent.click(await screen.findByRole('button', { name: 'Manage' }))

  const member = (await screen.findByRole('button', { name: 'Manage roles' })).closest('tr')!
  expect(member.textContent).toContain('IntakeWorkflowafe1a752')
  expect(screen.queryByText(workflowActorId)).toBeNull()

  // A user the directory no longer knows can still be revoked, without searching for them.
  fireEvent.click(await screen.findByRole('button', { name: `Revoke examiner from ${unknownUserId}` }))
  expect(await screen.findByText(`Revoked the role examiner from ${unknownUserId}.`)).toBeTruthy()
  await waitFor(() => expect(screen.queryByRole('button', { name: `Revoke examiner from ${unknownUserId}` })).toBeNull())
  fireEvent.click(screen.getByRole('button', { name: 'Revoke examiner from egx/examiners' }))
  await waitFor(() => expect(deleted).toEqual([
    `/api/admin/applications/hr/roles/examiner/grants/user/${unknownUserId}`,
    '/api/admin/applications/hr/roles/examiner/grants/group/egx%2Fexaminers',
  ]))

  // The Release manages a Workflow's roles, so its row has no button.
  await waitFor(() => expect(screen.queryByRole('button', { name: /^Revoke examiner from/ })).toBeNull())
  expect(screen.getByRole('list', { name: 'Who holds examiner' }).textContent).toContain('Intake')
})
