import { cleanup, render, screen } from '@testing-library/react'
import { afterEach, expect, test, vi } from 'vitest'
import { LocaleProvider } from '../../i18n/LocaleProvider'
import { StorageSwitchList } from './StorageSwitchList'

afterEach(() => {
  cleanup()
  vi.unstubAllGlobals()
})

function list(body: unknown, status = 200, locale: 'ar' | 'en' = 'en') {
  const send = vi.fn(async (_url: string) => new Response(JSON.stringify(body), { status }))
  vi.stubGlobal('fetch', send)
  render(<LocaleProvider initialLocale={locale}><StorageSwitchList applicationId="app-1" /></LocaleProvider>)
  return send
}

test('Lists each switch with its state and a link to its screen', async () => {
  const send = list({ items: [{ entity: 'Disclosure', state: 'Approved' }, { entity: 'Notice', state: 'Done' }] })
  expect((await screen.findByRole('link', { name: 'Open switch: Disclosure' })).getAttribute('href'))
    .toBe('/admin/applications/app-1/entities/Disclosure/storage-switch')
  expect(screen.getByText('Approved')).toBeTruthy()
  expect(screen.getByRole('link', { name: 'Open switch: Notice' })).toBeTruthy()
  expect(screen.getByText('Done')).toBeTruthy()
  expect(send).toHaveBeenCalledWith('/api/admin/storage-switches/app-1', { credentials: 'same-origin' })
})

test('Says so when there are none, in both languages', async () => {
  list({ items: [] })
  expect(await screen.findByText('No Storage Mode switch has been requested in this Application.')).toBeTruthy()
  cleanup()
  list({ items: [] }, 200, 'ar')
  expect(await screen.findByText('لم يُطلب أي تحويل لوضع التخزين في هذا التطبيق.')).toBeTruthy()
})

test('A failed load is a sentence, not an empty list', async () => {
  list({}, 500)
  expect((await screen.findByRole('alert')).textContent).toBe('Could not load the storage switch status.')
  expect(screen.queryByText(/No Storage Mode switch/)).toBeNull()
})
