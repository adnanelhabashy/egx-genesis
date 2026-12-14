import { cleanup, fireEvent, render, screen } from '@testing-library/react'
import { afterEach, expect, test, vi } from 'vitest'
import { LocaleProvider } from '../../i18n/LocaleProvider'
import PartnersScreen from './PartnersScreen'

afterEach(() => { cleanup(); vi.unstubAllGlobals() })

const partnerId = '11111111-1111-1111-1111-111111111111'
const partner = { id: partnerId, name: 'CIB', administratorEmail: 'admin@cib.example' }

function json(body: unknown, status = 200) {
  return new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } })
}

test('Partner_create_form', async () => {
  const calls: { method: string; url: string; body?: Record<string, unknown> }[] = []
  let items: typeof partner[] = []
  const fetchMock = vi.fn(async (url: string, init?: RequestInit) => {
    const method = init?.method ?? 'GET'
    calls.push({ method, url, body: init?.body ? JSON.parse(String(init.body)) : undefined })
    if (url === '/bff/csrf') return json({ token: 'test-token' })
    if (method === 'POST') {
      items = [partner]
      return json({ id: partnerId, name: 'CIB', administrator: { id: '22222222-2222-2222-2222-222222222222', email: 'admin@cib.example' } }, 201)
    }
    return json({ items })
  })
  vi.stubGlobal('fetch', fetchMock)
  render(<PartnersScreen canAdminister />)

  expect(await screen.findByText('No Partners.')).toBeTruthy()
  const create = screen.getByRole('button', { name: 'Create Partner' }) as HTMLButtonElement
  expect(create.disabled).toBe(true)

  fireEvent.change(screen.getByLabelText('Name'), { target: { value: '   ' } })
  fireEvent.change(screen.getByLabelText('Administrator email'), { target: { value: 'admin@cib.example' } })
  expect(create.disabled).toBe(true)

  fireEvent.change(screen.getByLabelText('Name'), { target: { value: 'CIB' } })
  fireEvent.change(screen.getByLabelText('Administrator email'), { target: { value: 'not-an-email' } })
  expect(create.disabled).toBe(true)

  fireEvent.change(screen.getByLabelText('Administrator email'), { target: { value: 'admin@cib.example' } })
  expect(create.disabled).toBe(false)
  fireEvent.click(create)

  expect(await screen.findByText('CIB')).toBeTruthy()
  expect(screen.getByText('admin@cib.example')).toBeTruthy()
  expect(calls.find(call => call.method === 'POST')?.body)
    .toEqual({ name: 'CIB', administratorEmail: 'admin@cib.example' })
  expect(calls.filter(call => call.method === 'GET' && call.url === '/api/admin/partners')).toHaveLength(2)
})

test('Partner_screen_states', async () => {
  vi.stubGlobal('fetch', vi.fn(() => new Promise<Response>(() => {})))
  render(<PartnersScreen canAdminister />)
  expect((await screen.findByRole('status')).textContent).toBe('Loading…')
  cleanup()

  vi.stubGlobal('fetch', vi.fn(async () => json({ items: [partner] })))
  render(<PartnersScreen canAdminister />)
  expect(await screen.findByText('CIB')).toBeTruthy()
  expect(screen.getByText('admin@cib.example')).toBeTruthy()
  cleanup()

  vi.stubGlobal('fetch', vi.fn(async () => json({}, 500)))
  render(<PartnersScreen canAdminister />)
  expect((await screen.findByRole('alert')).textContent).toBe('Could not load Partners (500).')
  cleanup()

  vi.stubGlobal('fetch', vi.fn(async () => json({ items: [partner] })))
  render(<LocaleProvider initialLocale="ar"><PartnersScreen canAdminister /></LocaleProvider>)
  expect(await screen.findByText('CIB')).toBeTruthy()
  expect(screen.getByRole('button', { name: 'إنشاء الشريك' })).toBeTruthy()
  expect(document.documentElement.dir).toBe('rtl')
})

test('No_permission_state', async () => {
  const fetchMock = vi.fn(async () => json({ items: [partner] }))
  vi.stubGlobal('fetch', fetchMock)
  render(<PartnersScreen canAdminister={false} />)
  expect((await screen.findByRole('alert')).textContent)
    .toBe('You do not have permission to administer Partners.')
  expect(fetchMock).not.toHaveBeenCalled()
  expect(screen.queryByRole('button')).toBeNull()
  expect(screen.queryByRole('table')).toBeNull()
  cleanup()

  vi.stubGlobal('fetch', vi.fn(async () => json({}, 403)))
  render(<PartnersScreen canAdminister />)
  expect((await screen.findByRole('alert')).textContent)
    .toBe('You do not have permission to administer Partners.')
  expect(screen.queryByRole('button')).toBeNull()
  expect(screen.queryByLabelText('Name')).toBeNull()
})
