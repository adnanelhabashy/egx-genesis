import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react'
import { afterEach, expect, test, vi } from 'vitest'
import { LocaleProvider } from '../../i18n/LocaleProvider'
import { InstancesScreen, type InstanceRow } from './InstancesScreen'

afterEach(() => {
  cleanup()
  vi.restoreAllMocks()
})

const applicationId = '5b0f6a1e-5c55-4a1e-9b5e-0a4d0f9f1a11'

function row(instanceId: string, releaseNo: number, currentStep: string | null, state: string): InstanceRow {
  return {
    instanceId, releaseNo, currentStep, state,
    recordId: '9f8e7d6c-5b4a-4938-8271-6a5b4c3d2e1f',
    startedAt: '2026-12-11T08:00:00Z', finishedAt: null, cancelledAt: null, cancelledBy: null,
  }
}

function json(body: unknown, status = 200) {
  return new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } })
}

test('InstancesScreen', async () => {
  const rows = [row('instance-a', 5, 'review', 'Running'), row('instance-b', 5, 'approve', 'Finished')]
  type Call = { method: string; url: string; body?: Record<string, unknown> }
  const calls: Call[] = []
  const fetcher = vi.fn(async (url: string | URL | Request, init?: RequestInit) => {
    const target = String(url)
    const method = init?.method ?? 'GET'
    const body: Record<string, unknown> | undefined = init?.body ? JSON.parse(String(init.body)) : undefined
    calls.push({ method, url: target, body })
    if (target === '/bff/csrf') return json({ token: 'test-token' })
    if (target.includes('/instances?')) return json({ items: rows, take: 50, skip: 0 })
    if (target.endsWith('/instances/cancel')) return json({ results: [
      { instanceId: 'instance-a', outcome: 'cancelled' },
      { instanceId: 'instance-b', outcome: 'already_finished' },
    ] })
    return json({}, 404)
  })

  // The screen's CSRF helper reads the token from the same-origin BFF.
  vi.stubGlobal('fetch', vi.fn(async (url: string | URL | Request) =>
    String(url) === '/bff/csrf' ? json({ token: 'test-token' }) : json({}, 404)))

  render(<LocaleProvider initialLocale="en"><InstancesScreen applicationId={applicationId}
    fetcher={fetcher as unknown as typeof fetch} /></LocaleProvider>)

  // The list loads the Application's running instances.
  expect(await screen.findByText('review')).toBeTruthy()
  expect(screen.getByText('approve')).toBeTruthy()

  // A Release and step filter goes to the server as query parameters.
  fireEvent.change(screen.getByLabelText('Release'), { target: { value: '5' } })
  fireEvent.change(screen.getByLabelText('Step'), { target: { value: 'review' } })
  await waitFor(() => expect(calls.some(call =>
    call.url.includes('release=5') && call.url.includes('step=review'))).toBe(true))

  // Bulk cancel carries every selected id and the reason; the batch's outcomes show per row.
  fireEvent.click(screen.getByRole('checkbox', { name: 'instance-a' }))
  fireEvent.click(screen.getByRole('checkbox', { name: 'instance-b' }))
  fireEvent.change(screen.getByLabelText('Reason'), { target: { value: 'Release 5 defect' } })
  fireEvent.click(screen.getByRole('button', { name: 'Cancel' }))

  await waitFor(() => expect(calls.some(call => call.method === 'POST'
    && call.url.endsWith('/instances/cancel')
    && JSON.stringify(call.body) === '{"instanceIds":["instance-a","instance-b"],"reason":"Release 5 defect"}'
  )).toBe(true))
  // The cancelled row shows both its new state and the outcome (the state filter also names it).
  expect((await screen.findAllByText('Cancelled')).length).toBe(3)
  expect(screen.getByText('Already finished')).toBeTruthy()
})

test('InstancesScreen_denies_a_non_admin', async () => {
  const fetcher = vi.fn(async (url: string | URL | Request) =>
    String(url) === '/bff/csrf' ? json({ token: 'test-token' }) : json({}, 403))
  render(<LocaleProvider initialLocale="en"><InstancesScreen applicationId={applicationId}
    fetcher={fetcher as unknown as typeof fetch} /></LocaleProvider>)
  expect((await screen.findByRole('alert')).textContent).toBe('You do not have the Admin role.')
})

test('InstancesScreen_empty_state', async () => {
  const fetcher = vi.fn(async () => json({ items: [], take: 50, skip: 0 }))
  render(<LocaleProvider initialLocale="en"><InstancesScreen applicationId={applicationId}
    fetcher={fetcher as unknown as typeof fetch} /></LocaleProvider>)
  expect(await screen.findByText('No matching instances.')).toBeTruthy()
})
