import { afterEach, beforeEach, expect, test, vi } from 'vitest'
import { guardSession } from './sessionGuard'

const realFetch = window.fetch
const replace = vi.fn()

beforeEach(() => {
  sessionStorage.clear()
  replace.mockClear()
  vi.stubGlobal('location', { ...window.location, pathname: '/admin', search: '', origin: window.location.origin, href: window.location.href, replace })
})
afterEach(() => { window.fetch = realFetch; vi.unstubAllGlobals() })

function answerExceptUser(status: number) {
  window.fetch = vi.fn(async (input: RequestInfo | URL) =>
    new Response('{}', { status: String(input).endsWith('/bff/user') ? 200 : status })) as typeof window.fetch
  guardSession()
}

function answer(status: number) {
  window.fetch = vi.fn(async () => new Response('{}', { status })) as typeof window.fetch
  guardSession()
}

test('a signed-out visitor is sent to login and returns to the same page', async () => {
  answer(401)
  await vi.waitFor(() => expect(replace).toHaveBeenCalledWith('/bff/login?returnUrl=%2Fadmin'))
})

test('a signed-in visitor stays put', async () => {
  answer(200)
  await window.fetch('/api/anything')
  expect(replace).not.toHaveBeenCalled()
})

test('a 401 later in the session also goes to login, but only once per window', async () => {
  answerExceptUser(401)
  await window.fetch('/api/records/x')
  await window.fetch('/api/records/y')
  expect(replace).toHaveBeenCalledTimes(1)
})

test('a 401 from another origin is not a session problem', async () => {
  answerExceptUser(401)
  await window.fetch('https://other.example/api/x')
  expect(replace).not.toHaveBeenCalled()
})

test('the privacy page stays public', async () => {
  vi.stubGlobal('location', { ...window.location, pathname: '/privacy', search: '', replace })
  answer(401)
  await window.fetch('/bff/user')
  expect(replace).not.toHaveBeenCalled()
})
