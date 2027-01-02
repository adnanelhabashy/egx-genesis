import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react'
import { afterEach, expect, test, vi } from 'vitest'
import { formatDate } from '../../i18n/format'
import { LocaleProvider } from '../../i18n/LocaleProvider'
import AdminApp from './AdminApp'

afterEach(() => {
  cleanup()
  vi.restoreAllMocks()
  vi.unstubAllGlobals()
})

const memberId = '8d1c2a3b-4e5f-4a6b-8c7d-9e0f1a2b3c4d'
const application = { id: '5b0f6a1e-5c55-4a1e-9b5e-0a4d0f9f1a11', slug: 'hr', name: 'Human Resources' }
const expiresAt = '2030-01-01T12:00:00Z'

function json(body: unknown, status = 200) {
  return new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } })
}

function stubAdmin(activate: () => Response) {
  const calls: { url: string; method: string; csrf: string | null; body: string | null }[] = []
  vi.stubGlobal('fetch', vi.fn(async (input: string | Request, init?: RequestInit) => {
    const url = String(input)
    const method = init?.method ?? 'GET'
    calls.push({
      url,
      method,
      csrf: new Headers(init?.headers).get('X-CSRF-Token'),
      body: typeof init?.body === 'string' ? init.body : null,
    })
    if (url === '/bff/user') return json({ groups: ['egx-admins'] })
    if (url === '/bff/csrf') return json({ token: 'admin-csrf' })
    if (url === '/api/admin/applications' && method === 'GET') return json({ items: [application] })
    if (url === '/api/admin/applications/hr/memberships') {
      return json({
        memberships: [{ userId: memberId, displayName: 'Sara Adel', creator: true, reviewer: false }],
        groups: [],
      })
    }
    if (url === '/api/admin/applications/hr/roles') return json({ roles: [] })
    if (url === `/api/admin/applications/${application.id}/plugins`) return json({ plugins: [] })
    if (url.startsWith(`/api/admin/applications/${application.id}/instances`)) return json({ items: [] })
    if (url === `/api/admin/applications/${application.id}/users/${memberId}/totp/enroll` && method === 'POST') {
      return json({ revision: 3, expiresAt })
    }
    if (url === `/api/admin/applications/${application.id}/users/${memberId}/totp/activate` && method === 'POST') {
      return activate()
    }
    return json({}, 404)
  }))
  return calls
}

test('Admin_starts_setup_by_email_and_activates_with_the_approver_confirmation_code', async () => {
  const calls = stubAdmin(() => new Response(null, { status: 204 }))

  render(<LocaleProvider initialLocale="en"><AdminApp /></LocaleProvider>)
  fireEvent.click(await screen.findByRole('button', { name: 'Manage' }))
  expect(await screen.findByText('Sara Adel')).toBeTruthy()

  fireEvent.click(screen.getByRole('button', { name: 'Start authenticator setup' }))
  expect(await screen.findByText('Authenticator setup link sent')).toBeTruthy()
  expect(screen.getByText(formatDate('en', expiresAt))).toBeTruthy()
  expect(screen.getByText(/registered directory email/)).toBeTruthy()
  // The Admin never receives a handoff code, token, seed or URI.
  expect(screen.queryByLabelText(/handoff/i)).toBeNull()
  expect(screen.queryByText(/otpauth:\/\//)).toBeNull()
  expect(screen.queryByText(/^[A-Z2-7]{32}$/)).toBeNull()

  const enroll = calls.find((call) => call.url.includes('/totp/enroll'))!
  expect(enroll.method).toBe('POST')
  expect(enroll.csrf).toBe('admin-csrf')
  expect(enroll.url).toBe(`/api/admin/applications/${application.id}/users/${memberId}/totp/enroll`)

  const codeInput = await screen.findByLabelText('Confirmation code') as HTMLInputElement
  const activate = screen.getByRole('button', { name: 'Activate authenticator' }) as HTMLButtonElement
  expect(activate.disabled).toBe(true)
  fireEvent.change(codeInput, { target: { value: 'ABCD2345' } })
  expect(activate.disabled).toBe(false)
  fireEvent.click(activate)

  expect(await screen.findByText('Authenticator activated.')).toBeTruthy()
  const activation = calls.find((call) => call.url.includes('/totp/activate'))!
  expect(activation.method).toBe('POST')
  expect(activation.csrf).toBe('admin-csrf')
  expect(activation.url).toBe(`/api/admin/applications/${application.id}/users/${memberId}/totp/activate`)
  expect(JSON.parse(activation.body!)).toEqual({ code: 'ABCD2345' })
})

test('Admin_setup_start_failure_shows_an_error_without_a_code_or_activation_form', async () => {
  vi.stubGlobal('fetch', vi.fn(async (input: string | Request, init?: RequestInit) => {
    const url = String(input)
    const method = init?.method ?? 'GET'
    if (url === '/bff/user') return json({ groups: ['egx-admins'] })
    if (url === '/bff/csrf') return json({ token: 'admin-csrf' })
    if (url === '/api/admin/applications' && method === 'GET') return json({ items: [application] })
    if (url === '/api/admin/applications/hr/memberships') {
      return json({ memberships: [{ userId: memberId, creator: true, reviewer: false }], groups: [] })
    }
    if (url === '/api/admin/applications/hr/roles') return json({ roles: [] })
    if (url === `/api/admin/applications/${application.id}/plugins`) return json({ plugins: [] })
    if (url.startsWith(`/api/admin/applications/${application.id}/instances`)) return json({ items: [] })
    if (url.includes('/totp/enroll')) return json({}, 500)
    return json({}, 404)
  }))

  render(<LocaleProvider initialLocale="ar"><AdminApp /></LocaleProvider>)
  fireEvent.click(await screen.findByRole('button', { name: 'إدارة' }))
  await waitFor(() => expect(screen.getByRole('button', { name: 'بدء إعداد المصادقة' })).toBeTruthy())
  fireEvent.click(screen.getByRole('button', { name: 'بدء إعداد المصادقة' }))
  expect(await screen.findByText('تعذّر بدء إعداد تطبيق المصادقة.')).toBeTruthy()
  expect(screen.queryByText('تم إرسال رابط إعداد تطبيق المصادقة')).toBeNull()
  expect(screen.queryByLabelText('رمز التأكيد')).toBeNull()
})

test('Admin_activation_rejects_a_wrong_confirmation_code_and_keeps_pending', async () => {
  const calls = stubAdmin(() => json({ error: 'invalid_code' }, 400))
  render(<LocaleProvider initialLocale="en"><AdminApp /></LocaleProvider>)
  fireEvent.click(await screen.findByRole('button', { name: 'Manage' }))
  expect(await screen.findByText('Sara Adel')).toBeTruthy()
  fireEvent.click(screen.getByRole('button', { name: 'Enter activation code' }))
  const input = await screen.findByLabelText('Confirmation code') as HTMLInputElement
  fireEvent.change(input, { target: { value: 'WRONG234' } })
  fireEvent.click(screen.getByRole('button', { name: 'Activate authenticator' }))
  expect(await screen.findByText('The confirmation code is invalid or expired.')).toBeTruthy()
  expect(calls.some((call) => call.url.includes('/totp/activate'))).toBe(true)
  expect(screen.queryByText('Authenticator activated.')).toBeNull()
})
