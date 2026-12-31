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

test('Admin_starts_handoff_enrollment_and_shows_only_the_code_and_expiry', async () => {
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
      return json({ revision: 3, handoffCode: 'HANDOFF-CODE-123', expiresAt })
    }
    return json({}, 404)
  }))

  render(<LocaleProvider initialLocale="en"><AdminApp /></LocaleProvider>)
  fireEvent.click(await screen.findByRole('button', { name: 'Manage' }))
  expect(await screen.findByText('Sara Adel')).toBeTruthy()

  fireEvent.click(screen.getByRole('button', { name: 'Start authenticator setup' }))
  const codeInput = await screen.findByLabelText('One-time handoff code') as HTMLInputElement
  expect(codeInput.value).toBe('HANDOFF-CODE-123')
  expect(screen.getByText(formatDate('en', expiresAt))).toBeTruthy()
  expect(screen.getByText(/you never see it/)).toBeTruthy()

  const enroll = calls.find((call) => call.url.includes('/totp/enroll'))!
  expect(enroll.method).toBe('POST')
  expect(enroll.csrf).toBe('admin-csrf')
  expect(enroll.url).toBe(`/api/admin/applications/${application.id}/users/${memberId}/totp/enroll`)

  // Never the seed or URI, and no confirmation control on the Admin screen (ADR-0061).
  expect(screen.queryByLabelText(/secret/i)).toBeNull()
  expect(screen.queryByText(/otpauth:\/\//)).toBeNull()
  expect(screen.queryByRole('button', { name: /confirm/i })).toBeNull()
  expect(screen.queryByRole('button', { name: /verify/i })).toBeNull()
  expect(codeInput.value).not.toMatch(/^[A-Z2-7]{32}$/)
})

test('Admin_handoff_start_failure_shows_an_error_without_a_code', async () => {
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
  expect(screen.queryByLabelText('رمز التسليم لمرة واحدة')).toBeNull()
})
