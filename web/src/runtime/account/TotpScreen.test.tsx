import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react'
import { afterEach, expect, test, vi } from 'vitest'
import { LocaleProvider } from '../../i18n/LocaleProvider'
import { t, type Locale } from '../../i18n/strings'
import TotpScreen from './TotpScreen'

afterEach(() => {
  cleanup()
  vi.restoreAllMocks()
  vi.unstubAllGlobals()
  document.documentElement.lang = ''
  document.documentElement.dir = ''
  Object.assign(navigator, { clipboard: undefined })
})

function json(body: unknown, status = 200) {
  return new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } })
}

function renderScreen(locale: Locale = 'en') {
  return render(
    <LocaleProvider initialLocale={locale}>
      <TotpScreen userId="user-1" />
    </LocaleProvider>,
  )
}

type Call = { url: string; method: string; csrf: string | null; body: string | null; cache: RequestCache | undefined }

test('TotpScreen_enrolls_with_a_local_seed_confirms_and_resets_with_csrf', async () => {
  let confirmed = false
  const calls: Call[] = []
  vi.stubGlobal('fetch', vi.fn(async (input: string | Request, init?: RequestInit) => {
    const url = String(input)
    const method = init?.method ?? 'GET'
    const headers = new Headers(init?.headers)
    calls.push({
      url,
      method,
      csrf: headers.get('X-CSRF-Token'),
      body: typeof init?.body === 'string' ? init.body : null,
      cache: init?.cache,
    })
    if (url === '/bff/csrf') return json({ token: 'csrf-1' })
    if (url === '/api/account/totp' && method === 'GET') return json({ confirmed })
    if (url === '/api/account/totp/enroll' && method === 'POST') {
      // The server echoes a different seed only as part of the old contract; the UI must use
      // the seed generated on this device.
      return json({ secret: 'SHOULD-NOT-BE-USED', uri: 'otpauth://totp/server', revision: 2 })
    }
    if (url === '/api/account/totp/confirm' && method === 'POST') {
      confirmed = true
      return new Response(null, { status: 204 })
    }
    if (url === '/api/account/totp/reset' && method === 'POST') {
      confirmed = false
      return new Response(null, { status: 204 })
    }
    return json({}, 404)
  }))
  const clipboard = { writeText: vi.fn(async () => {}) }
  Object.assign(navigator, { clipboard })

  renderScreen()
  expect(await screen.findByText('Authenticator app is not set up yet.')).toBeTruthy()
  expect(calls.find((call) => call.url === '/api/account/totp')?.cache).toBe('no-store')

  fireEvent.click(screen.getByRole('button', { name: 'Set up authenticator' }))
  const secretInput = await screen.findByLabelText('Secret key') as HTMLInputElement
  const secret = secretInput.value
  expect(secret).toMatch(/^[A-Z2-7]{32}$/)
  expect(secret).not.toBe('SHOULD-NOT-BE-USED')
  expect(screen.getByText('Copy the secret now; it is not shown again.')).toBeTruthy()
  await waitFor(() => expect(document.activeElement).toBe(screen.getByRole('heading', { name: 'Add this secret to your authenticator app' })))

  const enroll = calls.find((call) => call.url === '/api/account/totp/enroll')!
  expect(enroll.method).toBe('POST')
  expect(enroll.csrf).toBe('csrf-1')
  expect(JSON.parse(enroll.body!)).toEqual({ secret })

  const uriInput = screen.getByLabelText('Setup URI') as HTMLInputElement
  expect(uriInput.value.startsWith('otpauth://totp/')).toBe(true)
  expect(uriInput.value).toContain(`secret=${secret}`)
  expect(uriInput.value).not.toContain('server')

  const copyButtons = screen.getAllByRole('button', { name: 'Copy' })
  fireEvent.click(copyButtons[0])
  await waitFor(() => expect(clipboard.writeText).toHaveBeenCalledWith(secret))
  expect(await screen.findByRole('button', { name: 'Copied' })).toBeTruthy()

  const confirmButton = screen.getByRole('button', { name: 'Confirm' })
  expect((confirmButton as HTMLButtonElement).disabled).toBe(true)
  const codeInput = screen.getByLabelText('6-digit code')
  expect(codeInput.getAttribute('inputmode')).toBe('numeric')
  fireEvent.change(codeInput, { target: { value: '123456' } })
  expect((confirmButton as HTMLButtonElement).disabled).toBe(false)
  fireEvent.click(confirmButton)

  expect(await screen.findByText('Authenticator app is set up.')).toBeTruthy()
  expect(screen.queryByLabelText('Secret key')).toBeNull()
  const confirm = calls.find((call) => call.url === '/api/account/totp/confirm')!
  expect(confirm.csrf).toBe('csrf-1')
  expect(JSON.parse(confirm.body!)).toEqual({ code: '123456' })
  expect(confirm.cache).toBe('no-store')

  fireEvent.click(screen.getByRole('button', { name: 'Reset authenticator' }))
  expect(screen.getByText(/revokes pending approval links/)).toBeTruthy()
  fireEvent.click(screen.getByRole('button', { name: 'Confirm reset' }))
  expect(await screen.findByText('Authenticator app is not set up yet.')).toBeTruthy()
  const reset = calls.find((call) => call.url === '/api/account/totp/reset')!
  expect(reset.csrf).toBe('csrf-1')
  expect(screen.getByText('Authenticator reset.')).toBeTruthy()
})

test('TotpScreen_shows_validation_errors_and_renders_ar_and_en_directions', async () => {
  vi.stubGlobal('fetch', vi.fn(async (input: string | Request, init?: RequestInit) => {
    const url = String(input)
    const method = init?.method ?? 'GET'
    if (url === '/bff/csrf') return json({ token: 'csrf-1' })
    if (url === '/api/account/totp' && method === 'GET') return json({ confirmed: false })
    if (url === '/api/account/totp/enroll' && method === 'POST') return json({ revision: 1 })
    if (url === '/api/account/totp/confirm' && method === 'POST') return json({ error: 'invalid_code' }, 400)
    return json({}, 404)
  }))

  const arabic = renderScreen('ar')
  expect(await screen.findByText(t('ar', 'totp.statusPending'))).toBeTruthy()
  expect(document.documentElement.dir).toBe('rtl')
  expect(document.documentElement.lang).toBe('ar')
  fireEvent.click(screen.getByRole('button', { name: t('ar', 'totp.start') }))
  expect(await screen.findByLabelText(t('ar', 'totp.codeLabel'))).toBeTruthy()
  const arabicInput = screen.getByLabelText(t('ar', 'totp.codeLabel'))
  fireEvent.change(arabicInput, { target: { value: '123456' } })
  fireEvent.click(screen.getByRole('button', { name: t('ar', 'totp.confirm') }))
  expect(await screen.findByText(t('ar', 'totp.confirmFailed'))).toBeTruthy()
  expect(arabicInput.getAttribute('aria-invalid')).toBe('true')
  arabic.unmount()
  cleanup()

  renderScreen('en')
  expect(await screen.findByText(t('en', 'totp.statusPending'))).toBeTruthy()
  expect(document.documentElement.dir).toBe('ltr')
  expect(document.documentElement.lang).toBe('en')
  fireEvent.click(screen.getByRole('button', { name: t('en', 'totp.start') }))
  const englishInput = await screen.findByLabelText(t('en', 'totp.codeLabel'))
  expect(englishInput.getAttribute('aria-describedby')).toBeTruthy()
  expect(screen.getByText(t('en', 'totp.codeHint'))).toBeTruthy()
  expect(screen.getByRole('button', { name: t('en', 'totp.confirm') })).toBeTruthy()
})
