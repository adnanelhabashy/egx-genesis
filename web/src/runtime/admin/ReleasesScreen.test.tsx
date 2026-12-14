import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react'
import { afterEach, expect, test, vi } from 'vitest'
import { LocaleProvider } from '../../i18n/LocaleProvider'
import ReleasesScreen from './ReleasesScreen'

afterEach(() => {
  cleanup()
  vi.restoreAllMocks()
})

const publisherId = '8d6f4a2c-1b3e-4f5a-9c7d-2e1f0a3b4c5d'
const releases = [
  {
    releaseNo: 2,
    publishedBy: publisherId,
    publishedAt: '2026-12-11T09:00:00Z',
    manifest: { schemaVersion: 2, definitions: [{ kind: 'Form', key: 'leave', version: 2 }], workflows: [] },
  },
  {
    releaseNo: 1,
    publishedBy: publisherId,
    publishedAt: '2026-12-10T09:00:00Z',
    manifest: { schemaVersion: 2, definitions: [{ kind: 'Form', key: 'leave', version: 1 }], workflows: [] },
  },
]
const hosts = [
  { name: 'egx-web-1', activeRelease: 2, lastResult: 'confirmed', lastRefreshedAt: '2026-12-11T09:00:00Z' },
  { name: 'egx-web-2', activeRelease: 1, lastResult: 'failed', lastRefreshedAt: '2026-12-11T08:59:00Z' },
]

function json(body: unknown, status = 200) {
  return new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } })
}

function renderScreen(canRollback = true, locale: 'en' | 'ar' = 'en') {
  render(
    <LocaleProvider initialLocale={locale}>
      <ReleasesScreen applicationSlug="vacation" canRollback={canRollback} />
    </LocaleProvider>,
  )
}

test('Releases_list_renders', async () => {
  // Loading, empty, error and 403 states for the Release list.
  vi.stubGlobal('fetch', vi.fn(() => new Promise<Response>(() => {})))
  renderScreen()
  expect((await screen.findAllByRole('status'))[0].textContent).toBe('Loading…')
  cleanup()

  vi.stubGlobal('fetch', vi.fn(async (url: string) => url.includes('/releases')
    ? json({ releases: [] })
    : json({ hosts: [] })))
  renderScreen()
  expect(await screen.findByText('No Releases yet')).toBeTruthy()
  cleanup()

  vi.stubGlobal('fetch', vi.fn(async () => json({}, 500)))
  renderScreen()
  expect((await screen.findAllByRole('alert'))[0].textContent).toBe('Could not load the Releases.')
  cleanup()

  vi.stubGlobal('fetch', vi.fn(async () => json({}, 403)))
  renderScreen()
  expect(await screen.findByText('You do not have permission')).toBeTruthy()
  cleanup()

  // A 403 on the host call says so and leaves the Release list usable.
  vi.stubGlobal('fetch', vi.fn(async (url: string) => url.includes('/releases')
    ? json({ releases })
    : json({}, 403)))
  renderScreen()
  expect(await screen.findByText('Host status is Admin-only')).toBeTruthy()
  expect(screen.getByText('Form/leave@2')).toBeTruthy()
  cleanup()

  // A caller who may not roll back gets the list without the Rollback action.
  vi.stubGlobal('fetch', vi.fn(async (url: string) => url.includes('/releases')
    ? json({ releases })
    : json({ hosts })))
  renderScreen(false)
  expect(await screen.findByText('Form/leave@2')).toBeTruthy()
  expect(screen.queryByRole('button', { name: 'Rollback' })).toBeNull()
  cleanup()

  // The full flow: rows, the host table and a Rollback that needs a reason.
  type Call = { method: string; url: string; body?: Record<string, unknown> }
  const calls: Call[] = []
  let active = releases
  vi.stubGlobal('fetch', vi.fn(async (url: string, init?: RequestInit) => {
    const method = init?.method ?? 'GET'
    const body: Record<string, unknown> | undefined = init?.body ? JSON.parse(String(init.body)) : undefined
    calls.push({ method, url, body })
    if (url === '/bff/csrf') return json({ token: 'test-token' })
    if (url === '/api/design/applications/vacation/releases') return json({ releases: active })
    if (url === '/api/admin/hosts?application=vacation') return json({ hosts })
    if (url === '/api/design/applications/vacation/rollback') {
      active = releases.filter(release => release.releaseNo === Number(body?.releaseNo))
      return json({ release: body?.releaseNo })
    }
    return json({}, 404)
  }))
  renderScreen()

  // Every Release shows its number, publisher, publish time and pinned kinds.
  expect(await screen.findAllByText(publisherId)).toHaveLength(2)
  expect(screen.getByText('Form/leave@2')).toBeTruthy()
  expect(screen.getByText('Form/leave@1')).toBeTruthy()

  // Each host shows its active Release and last refresh result.
  expect(screen.getByText('egx-web-1')).toBeTruthy()
  expect(screen.getByText('egx-web-2')).toBeTruthy()
  expect(screen.getByText('confirmed')).toBeTruthy()
  expect(screen.getByText('failed')).toBeTruthy()
  cleanup()

  // The refresh result is translated: the Arabic screen never shows the raw value.
  renderScreen(true, 'ar')
  expect(await screen.findByText('مؤكد')).toBeTruthy()
  expect(screen.queryByText('confirmed')).toBeNull()
  expect(screen.getByText('فشل')).toBeTruthy()
  cleanup()

  renderScreen()
  expect(await screen.findAllByText(publisherId)).toHaveLength(2)

  // The Rollback dialog needs a non-empty reason before it posts anything.
  fireEvent.click(screen.getAllByRole('button', { name: 'Rollback' })[1])
  expect(screen.getByRole('dialog', { name: 'Roll back to Release 1' })).toBeTruthy()
  const confirm = screen.getByRole('button', { name: 'Roll back' }) as HTMLButtonElement
  expect(confirm.disabled).toBe(true)
  fireEvent.change(screen.getByLabelText('Reason'), { target: { value: 'bad totals' } })
  expect(confirm.disabled).toBe(false)
  fireEvent.click(confirm)

  await waitFor(() => expect(calls.some(call => call.method === 'POST'
    && call.url === '/api/design/applications/vacation/rollback'
    && JSON.stringify(call.body) === JSON.stringify({ releaseNo: 1, reason: 'bad totals' }))).toBe(true))

  // The list reloads without the Release that is no longer there.
  await waitFor(() => expect(screen.queryByText('Form/leave@2')).toBeNull())
  expect(screen.getByText('Form/leave@1')).toBeTruthy()
})

test('Releases_list_shows_v1_manifest_rows', async () => {
  // A Release published before Manifest v2 (#210) has no Definition pins and must not break the list.
  const legacy = { releaseNo: 1, publishedBy: publisherId, publishedAt: '2026-12-09T09:00:00Z',
    manifest: { workflows: [], pinnedVersion: 1 } }
  vi.stubGlobal('fetch', vi.fn(async (url: string) => url.includes('/releases')
    ? json({ releases: [releases[0], legacy] })
    : json({ hosts })))
  renderScreen()
  expect(await screen.findByText('Form/leave@2')).toBeTruthy()
  expect(screen.getAllByRole('row')).toHaveLength(1 + 2 + 1 + hosts.length)
})
