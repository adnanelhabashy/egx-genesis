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

const choices = {
  roles: [{ role: 'examiner', users: [{ id: delegateId, displayName: 'Dina Delegate', username: 'dina', department: 'Listing' }] }],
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

function stubFetch(calls: { url: string; body?: string }[], createResponse: () => Response) {
  vi.stubGlobal('fetch', vi.fn(async (url: string, init?: RequestInit) => {
    calls.push({ url, body: init?.body as string | undefined })
    if (url === '/bff/csrf') return json({ token: 'test-token' })
    if (url === '/api/delegations/choices') return json(choices)
    if (url === '/api/delegations' && init?.method === 'POST') return createResponse()
    if (url.includes('/revoke')) return new Response(null, { status: 204 })
    return json({ items: [existing] })
  }))
}

async function pickAndFill() {
  fireEvent.click(await screen.findByRole('radio', { name: 'examiner' }))
  fireEvent.click(screen.getByRole('radio', { name: /Dina Delegate/ }))
  fill('From', '2026-01-05')
  fill('To', '2026-01-09')
}

test('Delegation_picks_role_and_colleague_then_creates_and_revokes', async () => {
  const calls: { url: string; body?: string }[] = []
  stubFetch(calls, () => json({ id: 'new-id' }, 201))
  renderDelegation()

  expect(await screen.findByText(delegateId)).toBeTruthy()
  await pickAndFill()
  screen.getByRole('button', { name: 'Delegate' }).click()

  await waitFor(() => expect(calls.some((call) => call.url === '/api/delegations' && call.body)).toBe(true))
  const create = calls.find((call) => call.url === '/api/delegations' && call.body)!
  expect(JSON.parse(create.body!)).toEqual({
    applicationId, delegateId, roleName: 'examiner', fromDate: '2026-01-05', toDate: '2026-01-09',
  })

  screen.getByRole('button', { name: 'Revoke' }).click()
  await waitFor(() => expect(calls.some((call) => call.url.endsWith(`/${existing.id}/revoke`))).toBe(true))
})

test('Delegation_names_the_server_refusal', async () => {
  stubFetch([], () => json({ error: 'delegate_without_role' }, 400))
  renderDelegation()

  await pickAndFill()
  screen.getByRole('button', { name: 'Delegate' }).click()
  expect(await screen.findByText('The delegate does not hold that Role.')).toBeTruthy()
})

test('Delegation_offers_no_form_when_the_caller_holds_no_role', async () => {
  vi.stubGlobal('fetch', vi.fn(async (url: string) =>
    url === '/api/delegations/choices' ? json({ roles: [] }) : json({ items: [] })))
  renderDelegation()

  expect(await screen.findByText('You hold no role you can delegate in this application.')).toBeTruthy()
})
