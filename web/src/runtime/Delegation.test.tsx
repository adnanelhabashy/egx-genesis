import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react'
import { afterEach, expect, test, vi } from 'vitest'
import { LocaleProvider } from '../i18n/LocaleProvider'
import Delegation from './Delegation'

afterEach(() => {
  cleanup()
  vi.restoreAllMocks()
})

const applicationId = '11111111-1111-1111-1111-111111111111'
const currentUserId = 'aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa'
const delegateId = 'bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb'

const existing = {
  id: '33333333-3333-3333-3333-333333333333',
  delegateId,
  roleName: 'examiner',
  fromDate: '2026-01-05',
  toDate: '2026-01-09',
  revokedAt: null,
}

function json(body: unknown, status = 200) {
  return new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } })
}

function renderDelegation() {
  render(
    <LocaleProvider initialLocale="en">
      <Delegation applicationId={applicationId} currentUserId={currentUserId} />
    </LocaleProvider>,
  )
}

function fill(label: string, value: string) {
  fireEvent.change(screen.getByLabelText(label), { target: { value } })
}

test('Delegation_creates_and_revokes_for_the_session_user', async () => {
  const calls: { url: string; body?: string }[] = []
  vi.stubGlobal('fetch', vi.fn(async (url: string, init?: RequestInit) => {
    calls.push({ url, body: init?.body as string | undefined })
    if (url === '/bff/csrf') return json({ token: 'test-token' })
    if (url === '/api/delegations' && init?.method === 'POST') return json({ id: 'new-id' }, 201)
    if (url.includes('/revoke')) return new Response(null, { status: 204 })
    return json({ items: [existing] })
  }))
  renderDelegation()

  expect(await screen.findByText(delegateId)).toBeTruthy()
  expect(screen.getByText('examiner')).toBeTruthy()

  fill('Delegate (user id)', delegateId)
  fill('Application Role', 'examiner')
  fill('From', '2026-01-05')
  fill('To', '2026-01-09')
  screen.getByRole('button', { name: 'Delegate' }).click()

  await waitFor(() => expect(calls.some((call) => call.url === '/api/delegations' && call.body)).toBe(true))
  const create = calls.find((call) => call.url === '/api/delegations' && call.body)!
  expect(JSON.parse(create.body!)).toEqual({
    applicationId,
    delegateId,
    roleName: 'examiner',
    fromDate: '2026-01-05',
    toDate: '2026-01-09',
  })

  screen.getByRole('button', { name: 'Revoke' }).click()
  await waitFor(() => expect(calls.some((call) => call.url.endsWith(`/${existing.id}/revoke`))).toBe(true))
})

test('Delegation_refuses_self_and_names_the_server_refusal', async () => {
  const calls: string[] = []
  vi.stubGlobal('fetch', vi.fn(async (url: string, init?: RequestInit) => {
    calls.push(url)
    if (url === '/bff/csrf') return json({ token: 'test-token' })
    if (url === '/api/delegations' && init?.method === 'POST') return json({ error: 'delegate_without_role' }, 400)
    return json({ items: [] })
  }))
  renderDelegation()

  await screen.findByText('No delegations.')
  fill('Application Role', 'examiner')
  fill('From', '2026-01-05')
  fill('To', '2026-01-09')
  fill('Delegate (user id)', currentUserId)
  screen.getByRole('button', { name: 'Delegate' }).click()
  expect(await screen.findByText('You cannot delegate to yourself.')).toBeTruthy()
  expect(calls.filter((url) => url === '/api/delegations')).toHaveLength(1) // only the initial GET

  fill('Delegate (user id)', delegateId)
  screen.getByRole('button', { name: 'Delegate' }).click()
  expect(await screen.findByText('The delegate does not hold that Role.')).toBeTruthy()
})
