import { cleanup, fireEvent, render, screen, within } from '@testing-library/react'
import { afterEach, expect, test, vi } from 'vitest'
import { formatDate } from '../../i18n/format'
import PartnerUsersScreen from './PartnerUsersScreen'
const partnerId = '11111111-1111-1111-1111-111111111111'
const user = { id: '22222222-2222-2222-2222-222222222222', email: 'partner@egx.com', roles: [], lastConfirmedAt: null }
afterEach(() => { cleanup(); vi.unstubAllGlobals() })
test('Invite_form_requires_email', async () => {
  const fetchMock = vi.fn(async () => new Response(JSON.stringify({ items: [user] }), { status: 200, headers: { 'Content-Type': 'application/json' } }))
  vi.stubGlobal('fetch', fetchMock)
  render(<PartnerUsersScreen partnerId={partnerId} canAdminister />)
  await screen.findByText('partner@egx.com')
  fireEvent.change(screen.getByLabelText('Email'), { target: { value: '' } })
  expect(fetchMock).toHaveBeenCalledWith(`/api/partners/${partnerId}/users`, { credentials: 'same-origin' })
  expect((screen.getByRole('button', { name: 'Invite' }) as HTMLButtonElement).disabled).toBe(true)
})

function json(body: unknown, status = 200) {
  return new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } })
}

test('Partner_users_actions', async () => {
  const calls: { method: string; url: string; body?: Record<string, unknown> }[] = []
  let items: { id: string; email: string; roles: string[]; lastConfirmedAt: string | null }[] = [user]
  const invited = { id: '33333333-3333-3333-3333-333333333333', email: 'new@egx.com', roles: [], lastConfirmedAt: null }
  const fetchMock = vi.fn(async (url: string, init?: RequestInit) => {
    const method = init?.method ?? 'GET'
    const body: Record<string, unknown> | undefined = init?.body ? JSON.parse(String(init.body)) : undefined
    calls.push({ method, url, body })
    if (url === '/bff/csrf') return json({ token: 'test-token' })
    if (url === `/api/partners/${partnerId}/users` && method === 'GET') return json({ items })
    if (url === `/api/partners/${partnerId}/users` && method === 'POST') {
      items = [...items, invited]
      return json(invited, 201)
    }
    if (url === `/api/partners/${partnerId}/users/${user.id}/roles` && method === 'PUT') {
      const grant = (body?.grant as string[]) ?? []
      const revoke = (body?.revoke as string[]) ?? []
      items = items.map(item => item.id === user.id
        ? { ...item, roles: [...item.roles.filter(role => !revoke.includes(role)), ...grant] }
        : item)
      return new Response(null, { status: 204 })
    }
    if (url === `/api/partners/${partnerId}/access-reviews/2026-12-14/confirm` && method === 'POST') {
      items = items.map(item => ({ ...item, lastConfirmedAt: '2026-12-14T10:00:00Z' }))
      return new Response(null, { status: 204 })
    }
    if (url === `/api/partners/${partnerId}/users/${invited.id}` && method === 'DELETE') {
      items = items.filter(item => item.id !== invited.id)
      return new Response(null, { status: 204 })
    }
    return json({}, 404)
  })
  vi.stubGlobal('fetch', fetchMock)
  render(<PartnerUsersScreen partnerId={partnerId} canAdminister />)

  await screen.findByText('partner@egx.com')
  expect(screen.getByText('Last confirmed: Never')).toBeTruthy()

  fireEvent.change(screen.getByLabelText('Email'), { target: { value: 'not-an-email' } })
  expect((screen.getByRole('button', { name: 'Invite' }) as HTMLButtonElement).disabled).toBe(true)
  fireEvent.change(screen.getByLabelText('Email'), { target: { value: 'new@egx.com' } })
  fireEvent.click(screen.getByRole('button', { name: 'Invite' }))
  await screen.findByText('new@egx.com')
  expect(calls.find(call => call.method === 'POST' && call.url === `/api/partners/${partnerId}/users`)?.body)
    .toEqual({ email: 'new@egx.com' })

  const userRow = within(screen.getByRole('row', { name: /partner@egx\.com/ }))
  fireEvent.change(userRow.getByLabelText('Role'), { target: { value: 'PartnerClerk' } })
  fireEvent.click(userRow.getByRole('button', { name: 'Grant' }))
  await screen.findByText('PartnerClerk')
  expect(calls.find(call => call.method === 'PUT')?.body).toEqual({ grant: ['PartnerClerk'] })
  fireEvent.change(userRow.getByLabelText('Role'), { target: { value: 'PartnerClerk' } })
  fireEvent.click(userRow.getByRole('button', { name: 'Revoke' }))
  await userRow.findByText('None')
  expect(calls.find(call => call.method === 'PUT' && call.body?.revoke)?.body)
    .toEqual({ revoke: ['PartnerClerk'] })

  fireEvent.change(screen.getByLabelText('Review period start'), { target: { value: '2026-12-14' } })
  fireEvent.click(screen.getByRole('button', { name: 'Confirm review' }))
  await userRow.findByText(formatDate('en', '2026-12-14T10:00:00Z'))
  expect(calls.some(call => call.method === 'POST'
    && call.url === `/api/partners/${partnerId}/access-reviews/2026-12-14/confirm`)).toBe(true)

  const invitedRow = within(screen.getByRole('row', { name: /new@egx\.com/ }))
  fireEvent.click(invitedRow.getByRole('button', { name: 'Remove' }))
  await screen.findByText('partner@egx.com')
  expect(screen.queryByText('new@egx.com')).toBeNull()
  expect(calls.some(call => call.method === 'DELETE'
    && call.url === `/api/partners/${partnerId}/users/${invited.id}`)).toBe(true)
})

test('Partner_users_states_and_localized_confirmation', async () => {
  vi.stubGlobal('fetch', vi.fn(() => new Promise<Response>(() => {})))
  render(<PartnerUsersScreen partnerId={partnerId} canAdminister />)
  expect((await screen.findByRole('status')).textContent).toBe('Loading…')
  cleanup()

  vi.stubGlobal('fetch', vi.fn(async () => json({ items: [] })))
  render(<PartnerUsersScreen partnerId={partnerId} canAdminister />)
  expect(await screen.findByText('No Partner Users.')).toBeTruthy()
  cleanup()

  vi.stubGlobal('fetch', vi.fn(async () => json({}, 500)))
  render(<PartnerUsersScreen partnerId={partnerId} canAdminister />)
  expect((await screen.findByRole('alert')).textContent).toBe('Could not load Partner Users (500).')
  cleanup()

  const confirmed = { ...user, lastConfirmedAt: '2026-09-01T00:00:00Z' }
  vi.stubGlobal('fetch', vi.fn(async () => json({ items: [confirmed] })))
  const { LocaleProvider } = await import('../../i18n/LocaleProvider')
  render(<LocaleProvider initialLocale="ar"><PartnerUsersScreen partnerId={partnerId} canAdminister /></LocaleProvider>)
  const when = await screen.findByText(formatDate('ar', confirmed.lastConfirmedAt))
  expect(when.tagName).toBe('TIME')
  expect(when.getAttribute('dateTime')).toBe(confirmed.lastConfirmedAt)
  expect(when.parentElement?.textContent).toBe(`آخر تأكيد: ${formatDate('ar', confirmed.lastConfirmedAt)}`)
  expect(document.documentElement.dir).toBe('rtl')
})

test('Partner_users_design_time_role_refused', async () => {
  const fetchMock = vi.fn(async (url: string, init?: RequestInit) => {
    if (url === '/bff/csrf') return json({ token: 'test-token' })
    if (init?.method === 'PUT') return json({ error: 'design_time_role' }, 400)
    return json({ items: [user] })
  })
  vi.stubGlobal('fetch', fetchMock)
  render(<PartnerUsersScreen partnerId={partnerId} canAdminister />)
  await screen.findByText('partner@egx.com')

  fireEvent.change(screen.getByLabelText('Role'), { target: { value: 'admin' } })
  fireEvent.click(screen.getByRole('button', { name: 'Grant' }))
  expect((await screen.findByRole('alert')).textContent)
    .toBe('EGX and Studio roles cannot be granted or revoked here.')
  expect(screen.getByText('None')).toBeTruthy()
})

test('No_permission_state', async () => {
  const fetchMock = vi.fn(async () => json({ items: [user] }))
  vi.stubGlobal('fetch', fetchMock)
  render(<PartnerUsersScreen partnerId={partnerId} canAdminister={false} />)
  expect((await screen.findByRole('alert')).textContent)
    .toBe('You do not have permission to administer Partner Users.')
  expect(fetchMock).not.toHaveBeenCalled()
  expect(screen.queryByRole('button')).toBeNull()
  expect(screen.queryByRole('table')).toBeNull()
  cleanup()

  vi.stubGlobal('fetch', vi.fn(async () => json({ error: 'not_partner_administrator' }, 403)))
  render(<PartnerUsersScreen partnerId={partnerId} canAdminister />)
  expect((await screen.findByRole('alert')).textContent)
    .toBe('You do not have permission to administer Partner Users.')
  expect(screen.queryByRole('button')).toBeNull()
  expect(screen.queryByRole('table')).toBeNull()
  expect(screen.queryByLabelText('Email')).toBeNull()
})
