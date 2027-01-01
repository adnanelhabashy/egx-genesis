import { cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react'
import { afterEach, expect, test, vi } from 'vitest'
import { LocaleProvider } from '../i18n/LocaleProvider'
import DataModelDesigner from './DataModelDesigner'
import StudioShell from './StudioShell'

afterEach(() => {
  cleanup()
  vi.unstubAllGlobals()
})

const appId = '11111111-1111-1111-1111-111111111111'
const definitionUrl = '/api/design/applications/hr/definitions/DataModel/Disclosure'
const requestUrl = '/api/design/applications/hr/entities/Disclosure/storage-switch'
const switchUrl = `/api/admin/storage-switches/${appId}/Disclosure`

function json(body: unknown, status = 200) {
  return new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } })
}

/** A server with one Data Model; `state` is the switch, null when none was requested. */
function server(options: {
  published?: 'record_store' | 'managed' | null
  state?: string | null
  roles?: string[]
  onWrite?: (url: string, set: (state: string) => void) => Response
  statusCode?: number
} = {}) {
  let state = options.state ?? null
  const published = options.published === undefined ? 'record_store' : options.published
  const send = vi.fn(async (url: string, init?: RequestInit) => {
    if (url === '/bff/csrf') return json({ token: 't' })
    if (url === '/api/design/applications')
      return json({ applications: [{ id: appId, slug: 'hr', name: 'HR', roles: options.roles ?? ['reviewer'] }] })
    if (url === '/api/design/applications/hr/definitions') return json({ definitions: [] })
    if (url === definitionUrl)
      return json({ content: '{"fields":[]}', revision: 1, canEdit: options.roles?.includes('creator') ?? false })
    if (url === `${definitionUrl}/active`)
      return published === null ? json({ error: 'no_active_version' }, 404)
        : json({ content: JSON.stringify({ storage: published, fields: [] }), version: 1 })
    if (init?.method === 'POST') {
      if (options.onWrite) return options.onWrite(url, (next) => { state = next })
      state = url === requestUrl ? 'Requested' : 'Approved'
      return json({ state }, url === requestUrl ? 201 : 200)
    }
    if (url === switchUrl) {
      if (options.statusCode) return json({}, options.statusCode)
      return state === null ? json({ error: 'switch_not_found' }, 404) : json({ state })
    }
    return json({}, 404)
  })
  vi.stubGlobal('fetch', send)
  return send
}

function designer(locale: 'ar' | 'en' = 'en') {
  render(
    <LocaleProvider initialLocale={locale}>
      <DataModelDesigner application="hr" entity="Disclosure" switchApplicationId={appId} />
    </LocaleProvider>,
  )
}

const writes = (send: ReturnType<typeof server>) =>
  send.mock.calls.filter(([, init]) => init?.method === 'POST').map(([url]) => url)

test('A Reviewer requests after a confirmation, then approves', async () => {
  const send = server()
  designer()
  const section = await screen.findByRole('region', { name: 'Storage Mode switch' })
  await waitFor(() => expect(section.textContent).toContain('No switch to a Managed Table has been requested'))

  // Cancel sends nothing and returns the focus.
  fireEvent.click(within(section).getByRole('button', { name: 'Request switch' }))
  const dialog = await screen.findByRole('dialog', { name: 'Request a switch to a Managed Table?' })
  expect(dialog.textContent).toContain('one way')
  expect(dialog.textContent).toContain('cannot be undone')
  expect(dialog.textContent).toContain('the fields of this Entity cannot be changed for now')
  fireEvent.click(within(dialog).getByRole('button', { name: 'Cancel' }))
  await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull())
  expect(writes(send)).toEqual([])
  await waitFor(() => expect(document.activeElement?.textContent).toBe('Request switch'))

  fireEvent.click(within(section).getByRole('button', { name: 'Request switch' }))
  fireEvent.click(within(await screen.findByRole('dialog')).getByRole('button', { name: 'Request switch' }))
  expect(await within(section).findByText('Requested')).toBeTruthy()
  await waitFor(() => expect(screen.queryByRole('dialog')).toBeNull())
  expect(within(section).queryByRole('button', { name: 'Request switch' })).toBeNull()

  fireEvent.click(within(section).getByRole('button', { name: 'Approve switch' }))
  expect(await within(section).findByText('Approved')).toBeTruthy()
  expect(section.textContent).toContain('The Admin starts it from the Admin area.')
  expect(within(section).queryByRole('button')).toBeNull()
  // The button that had the focus is gone; the keyboard user stays in the section.
  await waitFor(() => expect(document.activeElement?.textContent).toBe('Storage Mode switch'))
  expect(writes(send)).toEqual([requestUrl, `${switchUrl}/approve`])
})

test.each([
  ['an unpublished Entity', { published: null }],
  ['a Managed Table', { published: 'managed' as const }],
])('No section for %s', async (_, options) => {
  const send = server(options)
  designer()
  await screen.findByText('Read-only: a Reviewer cannot save.')
  expect(screen.queryByRole('region', { name: 'Storage Mode switch' })).toBeNull()
  expect(send.mock.calls.some(([url]) => url === switchUrl)).toBe(false)
})

test.each([
  ['DualWrite', 'The Admin is running this switch.'],
  ['Done', 'This Entity is now a Managed Table.'],
])('A switch in %s has a state and no control', async (state, text) => {
  server({ state })
  designer()
  const section = await screen.findByRole('region', { name: 'Storage Mode switch' })
  await waitFor(() => expect(section.textContent).toContain(text))
  expect(within(section).queryByRole('button')).toBeNull()
})

test('A switch requested by someone else in the meantime reloads the state', async () => {
  server({
    onWrite: (_, set) => {
      set('Requested')
      return json({ error: 'switch_exists', message: 'exists' }, 409)
    },
  })
  designer()
  fireEvent.click(await screen.findByRole('button', { name: 'Request switch' }))
  fireEvent.click(within(await screen.findByRole('dialog')).getByRole('button', { name: 'Request switch' }))
  const section = await screen.findByRole('region', { name: 'Storage Mode switch' })
  expect(await within(section).findByRole('button', { name: 'Approve switch' })).toBeTruthy()
  expect(section.textContent).toContain('Someone else changed this switch in the meantime.')
  expect(section.textContent).not.toContain('switch_exists')
})

test.each([
  ['unknown_entity', 404, 'en', 'This Entity is not published yet.'],
  ['reverse_switch_not_supported', 400, 'en', 'This Entity is already a Managed Table.'],
  ['', 403, 'en', 'Only a Reviewer or the Admin can request or approve a switch.'],
  ['new_code', 500, 'en', 'The storage switch step failed.'],
  ['unknown_entity', 404, 'ar', 'هذا الكيان غير منشور بعد.'],
] as const)('Error %s (%i) reads as a sentence in %s', async (code, status, locale, text) => {
  server({ state: 'Requested', onWrite: () => json({ error: code }, status) })
  designer(locale)
  fireEvent.click(await screen.findByRole('button', { name: locale === 'ar' ? 'اعتماد التحويل' : 'Approve switch' }))
  const message = await screen.findByText((content) => content.includes(text))
  if (code) expect(message.textContent).not.toContain(code)
})

test('A state that cannot be loaded offers no control', async () => {
  server({ statusCode: 500 })
  designer()
  expect(await screen.findByText('Could not load the storage switch status.')).toBeTruthy()
  expect(screen.queryByRole('button', { name: 'Request switch' })).toBeNull()
})

test.each([
  [['reviewer'], true],
  [['admin'], true],
  [['creator', 'reviewer'], true],
  [['creator'], false],
])('Studio offers the switch to %s: %s', async (roles, offered) => {
  history.replaceState(null, '', '/studio/hr/DataModel/Disclosure')
  const send = server({ roles })
  render(<LocaleProvider initialLocale="en"><StudioShell /></LocaleProvider>)
  await screen.findByLabelText('Entity name')
  await waitFor(() => expect(send.mock.calls.some(([url]) => url === `${definitionUrl}/active`)).toBe(true))
  if (offered) expect(await screen.findByRole('button', { name: 'Request switch' })).toBeTruthy()
  else {
    await screen.findByRole('button', { name: /Save Draft/ })
    expect(screen.queryByRole('region', { name: 'Storage Mode switch' })).toBeNull()
    expect(send.mock.calls.some(([url]) => url.includes('storage-switch'))).toBe(false)
  }
})
