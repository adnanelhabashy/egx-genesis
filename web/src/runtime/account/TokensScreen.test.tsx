import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react'
import { afterEach, expect, test, vi } from 'vitest'
import { LocaleProvider } from '../../i18n/LocaleProvider'
import { t, type Locale } from '../../i18n/strings'
import TokensScreen from './TokensScreen'

afterEach(() => {
  cleanup()
  vi.restoreAllMocks()
  vi.unstubAllGlobals()
})

const existing = {
  id: '11111111-1111-1111-1111-111111111111',
  name: 'build-script',
  scopes: ['records:read'],
  lastUsedAt: '2026-01-02T10:00:00Z',
  expiresAt: '2099-03-11T00:00:00Z',
  createdAt: '2025-12-11T00:00:00Z',
  revokedAt: null,
}

function json(body: unknown, status = 200) {
  return new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } })
}

function renderScreen(locale: Locale = 'en', canAdminister = false) {
  return render(
    <LocaleProvider initialLocale={locale}>
      <TokensScreen canAdminister={canAdminister} />
    </LocaleProvider>,
  )
}

test('TokensScreen_lists_tokens_with_last_used', async () => {
  vi.stubGlobal('fetch', vi.fn(async () => json([existing])))
  renderScreen()
  expect(screen.getByText('Loading…')).toBeTruthy()
  expect(await screen.findByText('build-script')).toBeTruthy()
  expect(screen.getByText('records:read')).toBeTruthy()
  expect(screen.getByText('Active')).toBeTruthy()
  expect(screen.queryByText('Never used')).toBeNull()
})

test('TokensScreen_empty_and_error_states', async () => {
  const fetchMock = vi.fn()
    .mockResolvedValueOnce(json([]))
    .mockResolvedValueOnce(new Response('forbidden', { status: 403 }))
  vi.stubGlobal('fetch', fetchMock)
  const first = renderScreen()
  expect(await screen.findByText('No Personal API Tokens yet.')).toBeTruthy()
  first.unmount()
  renderScreen()
  expect(await screen.findByText('Could not load tokens.')).toBeTruthy()
})

test('TokensScreen_creates_shows_secret_once_and_revokes_with_csrf', async () => {
  const secret = 'ui-test-token-value-not-a-real-secret'
  const calls: { url: string; method: string; csrf?: string; body?: string }[] = []
  let createdOnce = false
  let revoked = false
  vi.stubGlobal('fetch', vi.fn(async (input: string | Request, init?: RequestInit) => {
    const url = String(input)
    const method = init?.method ?? 'GET'
    calls.push({
      url,
      method,
      csrf: new Headers(init?.headers).get('X-CSRF-Token') ?? undefined,
      body: typeof init?.body === 'string' ? init.body : undefined,
    })
    if (url === '/bff/csrf') return json({ token: 'csrf-123' })
    if (url === '/api/account/tokens' && method === 'POST') {
      createdOnce = true
      return json({ ...existing, id: '22222222-2222-2222-2222-222222222222', token: secret }, 201)
    }
    if (method === 'DELETE') {
      revoked = true
      return new Response(null, { status: 204 })
    }
    return json(createdOnce ? [{ ...existing, revokedAt: revoked ? '2026-01-03T00:00:00Z' : null }] : [])
  }))
  const clipboard = { writeText: vi.fn(async () => {}) }
  Object.assign(navigator, { clipboard })

  renderScreen()
  expect(await screen.findByText('No Personal API Tokens yet.')).toBeTruthy()

  fireEvent.click(screen.getByRole('button', { name: 'Create token' }))
  fireEvent.change(screen.getByLabelText('Name'), { target: { value: 'ci-script' } })
  fireEvent.click(screen.getByRole('checkbox', { name: 'records:write' }))
  fireEvent.click(screen.getByRole('button', { name: 'Create token' }))

  expect(await screen.findByDisplayValue(secret)).toBeTruthy()
  expect(screen.getByRole('status').textContent).toContain('Copy the token now')
  const createCall = calls.find((call) => call.method === 'POST')!
  expect(createCall.csrf).toBe('csrf-123')
  expect(JSON.parse(createCall.body!)).toEqual({
    name: 'ci-script', lifetimeDays: 90, scopes: ['records:read', 'records:write'],
  })

  fireEvent.click(screen.getByRole('button', { name: 'Copy' }))
  await waitFor(() => expect(clipboard.writeText).toHaveBeenCalledWith(secret))
  expect(await screen.findByRole('button', { name: 'Copied' })).toBeTruthy()

  fireEvent.click(screen.getByRole('button', { name: 'Done' }))
  expect(screen.queryByText(secret)).toBeNull()

  fireEvent.click(screen.getByRole('button', { name: 'Revoke' }))
  fireEvent.click(screen.getByRole('button', { name: 'Confirm revoke' }))
  await waitFor(() => expect(calls.some((call) => call.method === 'DELETE')).toBe(true))
  const revokeCall = calls.find((call) => call.method === 'DELETE')!
  expect(revokeCall.url).toContain('/api/account/tokens/')
  expect(revokeCall.csrf).toBe('csrf-123')
  expect(await screen.findByText('Revoked')).toBeTruthy()
})

test('TokensScreen_describes_each_scope_for_assistive_tech_in_both_languages', async () => {
  vi.stubGlobal('fetch', vi.fn(async () => json([])))

  for (const locale of ['en', 'ar'] as const) {
    const view = renderScreen(locale)
    fireEvent.click(screen.getByRole('button', { name: t(locale, 'tokens.create') }))
    for (const [scope, key] of [
      ['records:read', 'tokens.scopeReadHint'],
      ['records:write', 'tokens.scopeWriteHint'],
    ] as const) {
      const checkbox = screen.getByRole('checkbox', { name: scope })
      const description = document.getElementById(checkbox.getAttribute('aria-describedby')!)
      expect(description?.textContent).toBe(t(locale, key))
    }
    view.unmount()
  }
})

test('TokensScreen_names_mfa_required_and_renders_rtl_arabic', async () => {
  vi.stubGlobal('fetch', vi.fn(async (_input: string | Request, init?: RequestInit) => {
    if (_input === '/bff/csrf') return json({ token: 'csrf-123' })
    if (init?.method === 'POST') return json({ error: 'mfa_required' }, 403)
    return json([])
  }))
  renderScreen('ar')
  expect(await screen.findByText(t('ar', 'tokens.empty'))).toBeTruthy()
  expect(document.documentElement.dir).toBe('rtl')

  fireEvent.click(screen.getByRole('button', { name: t('ar', 'tokens.create') }))
  fireEvent.change(screen.getByLabelText(t('ar', 'tokens.name')), { target: { value: 'ci' } })
  fireEvent.click(screen.getByRole('button', { name: t('ar', 'tokens.create') }))
  expect(await screen.findByText(t('ar', 'tokens.mfaRequired'))).toBeTruthy()
})
