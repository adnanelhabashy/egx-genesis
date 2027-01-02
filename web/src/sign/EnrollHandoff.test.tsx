import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react'
import { afterEach, beforeEach, expect, test, vi } from 'vitest'
import SignPage from './SignPage'

beforeEach(() => {
  window.history.replaceState(null, '', '/sign/enroll/handoff-code-1')
  vi.restoreAllMocks()
  window.localStorage.clear()
  window.sessionStorage.clear()
})

afterEach(() => {
  cleanup()
  vi.unstubAllGlobals()
  document.documentElement.lang = ''
  document.documentElement.dir = ''
  Object.assign(navigator, { clipboard: undefined })
  window.history.replaceState(null, '', '/')
})

type Call = {
  url: string
  method: string
  credentials: RequestCredentials | undefined
  cache: RequestCache | undefined
  contentType: string | null
  body: string | null
}

function stubClipboard() {
  const clipboard = { writeText: vi.fn(async () => {}) }
  Object.assign(navigator, { clipboard })
  return clipboard
}

test('Enroll_handoff_generates_the_seed_locally_and_confirms_once', async () => {
  const calls: Call[] = []
  const fetchMock = vi.fn(async (input: string | Request, init?: RequestInit) => {
    calls.push({
      url: String(input),
      method: init?.method ?? 'GET',
      credentials: init?.credentials,
      cache: init?.cache,
      contentType: new Headers(init?.headers).get('Content-Type'),
      body: typeof init?.body === 'string' ? init.body : null,
    })
    return new Response(JSON.stringify({ confirmationCode: 'ABCD2345' }), {
      status: 200,
      headers: { 'Content-Type': 'application/json' },
    })
  })
  vi.stubGlobal('fetch', fetchMock)
  const clipboard = stubClipboard()

  render(<SignPage />)
  expect(fetchMock).not.toHaveBeenCalled()
  const secretInput = screen.getByLabelText('Secret key') as HTMLInputElement
  const secret = secretInput.value
  expect(secret).toMatch(/^[A-Z2-7]{32}$/)
  const uri = (screen.getByLabelText('Setup URI') as HTMLInputElement).value
  expect(uri.startsWith('otpauth://totp/')).toBe(true)
  expect(uri).toContain(`secret=${secret}`)
  expect(uri).toContain('issuer=EGX%20Genesis')
  expect(screen.getByText('Your setup secret (shown once)')).toBeTruthy()

  fireEvent.click(screen.getAllByRole('button', { name: 'Copy' })[0])
  await waitFor(() => expect(clipboard.writeText).toHaveBeenCalledWith(secret))
  expect(await screen.findByRole('button', { name: 'Copied' })).toBeTruthy()

  const confirm = screen.getByRole('button', { name: 'Confirm setup' }) as HTMLButtonElement
  expect(confirm.disabled).toBe(true)
  fireEvent.change(screen.getByLabelText('6-digit code'), { target: { value: '123456' } })
  expect(confirm.disabled).toBe(false)
  fireEvent.click(confirm)

  await waitFor(() => expect(calls.length).toBe(1))
  expect(calls[0].url).toBe('/api/sign/enroll/handoff-code-1/confirm')
  expect(calls[0].method).toBe('POST')
  expect(calls[0].credentials).toBe('same-origin')
  expect(calls[0].cache).toBe('no-store')
  expect(calls[0].contentType).toBe('application/json')
  expect(JSON.parse(calls[0].body!)).toEqual({ Secret: secret, Code: '123456' })

  expect(await screen.findByText('Setup confirmed. Your enrollment stays pending until the administrator activates it.')).toBeTruthy()
  expect(screen.getByText('Give this confirmation code to your administrator')).toBeTruthy()
  expect(screen.getByText('ABCD2345')).toBeTruthy()
  expect(screen.getByText('Confirmation code:')).toBeTruthy()
  expect(screen.queryByLabelText('Secret key')).toBeNull()
  expect(document.body.textContent).not.toContain(secret)
  expect(window.localStorage.length).toBe(0)
  expect(window.sessionStorage.length).toBe(0)
  expect(window.location.pathname).toBe('/sign')
})

test('Enroll_handoff_shows_a_generic_error_and_keeps_the_secret_in_memory_for_retry', async () => {
  vi.stubGlobal('fetch', vi.fn(async () => new Response(
    JSON.stringify({ error: 'internal-only-detail' }),
    { status: 400, headers: { 'Content-Type': 'application/json' } },
  )))
  render(<SignPage />)
  const secret = (screen.getByLabelText('Secret key') as HTMLInputElement).value
  fireEvent.change(screen.getByLabelText('6-digit code'), { target: { value: '654321' } })
  fireEvent.click(screen.getByRole('button', { name: 'Confirm setup' }))

  expect(await screen.findByText(/Setup could not be confirmed/)).toBeTruthy()
  expect(screen.queryByText(/internal-only-detail/)).toBeNull()
  expect((screen.getByLabelText('Secret key') as HTMLInputElement).value).toBe(secret)
  expect((screen.getByLabelText('6-digit code') as HTMLInputElement).value).toBe('')
  expect((screen.getByRole('button', { name: 'Confirm setup' }) as HTMLButtonElement).disabled).toBe(true)
  expect(window.location.pathname).toBe('/sign/enroll/handoff-code-1')
})

test('Enroll_handoff_is_bilingual_rtl_ltr_and_validates_the_code_field', async () => {
  render(<SignPage />)
  expect(document.documentElement.dir).toBe('ltr')
  expect(document.documentElement.lang).toBe('en')
  expect(screen.getByLabelText('Secret key')).toBeTruthy()
  expect(screen.getByLabelText('6-digit code').getAttribute('inputmode')).toBe('numeric')
  expect(screen.getByLabelText('6-digit code').getAttribute('maxlength')).toBe('6')

  fireEvent.click(screen.getByRole('button', { name: 'العربية' }))
  expect(await screen.findByText('مفتاح الإعداد (يُعرض مرة واحدة)')).toBeTruthy()
  expect(document.documentElement.dir).toBe('rtl')
  expect(document.documentElement.lang).toBe('ar')
  expect(screen.getByLabelText('المفتاح السري')).toBeTruthy()
  expect(screen.getByLabelText('الرمز المكوّن من 6 أرقام')).toBeTruthy()
  expect(screen.getByRole('button', { name: 'العربية' }).getAttribute('aria-pressed')).toBe('true')
  fireEvent.click(screen.getByRole('button', { name: 'English' }))
  expect(await screen.findByText('Your setup secret (shown once)')).toBeTruthy()
  expect(document.documentElement.dir).toBe('ltr')
})

test('Enroll_handoff_shows_the_pending_confirmation_code_in_arabic', async () => {
  vi.stubGlobal('fetch', vi.fn(async () => new Response(
    JSON.stringify({ confirmationCode: 'WXYZ6789' }),
    { status: 200, headers: { 'Content-Type': 'application/json' } },
  )))
  render(<SignPage />)
  fireEvent.click(screen.getByRole('button', { name: 'العربية' }))
  expect(await screen.findByText('مفتاح الإعداد (يُعرض مرة واحدة)')).toBeTruthy()
  fireEvent.change(screen.getByLabelText('الرمز المكوّن من 6 أرقام'), { target: { value: '123456' } })
  fireEvent.click(screen.getByRole('button', { name: 'تأكيد الإعداد' }))
  expect(await screen.findByText('سلّم رمز التأكيد هذا إلى المسؤول')).toBeTruthy()
  expect(screen.getByText('WXYZ6789')).toBeTruthy()
  expect(screen.getByText('رمز التأكيد:')).toBeTruthy()
  expect(document.documentElement.dir).toBe('rtl')
})
