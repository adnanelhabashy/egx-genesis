import { cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react'
import { afterEach, expect, test, vi } from 'vitest'
import { LocaleProvider } from '../../i18n/LocaleProvider'
import { DataSourcesScreen } from './DataSourcesScreen'

afterEach(() => {
  cleanup()
  vi.restoreAllMocks()
})

const applicationId = '5b0f6a1e-5c55-4a1e-9b5e-0a4d0f9f1a11'

const row = {
  id: '33333333-3333-3333-3333-333333333333',
  applicationId,
  key: 'erp',
  name: 'ERP',
  kind: 'postgres',
  mode: 'read_only' as const,
  isProduction: false,
  secretReference: `bao://secret/data/applications/${applicationId}/erp`,
  allowedHosts: ['db.internal:5432'],
  settings: '{"host":"db.internal","port":5432,"database":"erp","username":"reader"}',
}

function json(body: unknown, status = 200) {
  return new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } })
}

function renderScreen(canManage: boolean) {
  render(<LocaleProvider initialLocale="en"><DataSourcesScreen applicationId={applicationId} canManage={canManage} /></LocaleProvider>)
}

function fill(values: Record<string, string>) {
  for (const [label, value] of Object.entries(values))
    fireEvent.change(screen.getByLabelText(label), { target: { value } })
}

/** Answers the list and every write, and records the bodies the screen sends. */
function stubApi(items: unknown[] = [], writeStatus = 201, writeBody: unknown = {}, kinds: unknown[] = []) {
  const writes: { method: string; url: string; body: Record<string, unknown> }[] = []
  vi.stubGlobal('fetch', vi.fn(async (url: string | URL | Request, init?: RequestInit) => {
    const target = String(url)
    if (target === '/bff/csrf') return json({ token: 'test-token' })
    if (target === `/api/admin/data-sources/kinds?applicationId=${applicationId}`) return json({ items: kinds })
    if (!init?.method || init.method === 'GET') return json({ items })
    writes.push({ method: init.method, url: target, body: JSON.parse(String(init.body)) })
    return json(writeBody, writeStatus)
  }))
  return writes
}

test('DataSourcesScreen', async () => {
  // No permission: the screen never asks the Admin routes.
  const denied = vi.fn(async (url: string | URL | Request) => String(url) === '/bff/user'
    ? json({ groups: [] }) : json({}, 403))
  vi.stubGlobal('fetch', denied)
  renderScreen(false)
  expect((await screen.findByRole('alert')).textContent).toBe('You do not have the Admin role.')
  expect(denied).not.toHaveBeenCalled()
  cleanup()

  // Loading, empty and load failure.
  vi.stubGlobal('fetch', vi.fn(async (url: string | URL | Request) => String(url).startsWith('/api/')
    ? new Promise<Response>(() => {}) : json({ token: 'test-token' })))
  renderScreen(true)
  expect((await screen.findByRole('status')).textContent).toBe('Loading…')
  cleanup()

  vi.stubGlobal('fetch', vi.fn(async (url: string | URL | Request) => String(url).startsWith('/api/')
    ? json({ items: [] }) : json({ token: 'test-token' })))
  renderScreen(true)
  expect(await screen.findByText('No Data Sources yet.')).toBeTruthy()
  cleanup()

  vi.stubGlobal('fetch', vi.fn(async (url: string | URL | Request) => String(url).startsWith('/api/')
    ? json({}, 500) : json({ token: 'test-token' })))
  renderScreen(true)
  expect((await screen.findByRole('alert')).textContent).toBe('Could not load the Admin data.')
  cleanup()

  // The full flow: list, test, create from a reference, rotate.
  type Call = { method: string; url: string; body?: Record<string, unknown> }
  const calls: Call[] = []
  let rows = [row]
  let testStatus = 200
  let testError = ''
  const fetcher = vi.fn(async (url: string | URL | Request, init?: RequestInit) => {
    const target = String(url)
    const method = init?.method ?? 'GET'
    const body: Record<string, unknown> | undefined = init?.body ? JSON.parse(String(init.body)) : undefined
    calls.push({ method, url: target, body })
    if (target === '/bff/csrf') return json({ token: 'test-token' })
    if (target.startsWith('/api/admin/data-sources?')) return json({ items: rows })
    if (target.startsWith('/api/admin/data-sources/kinds?')) return json({ items: [] })
    if (target === '/api/admin/data-sources' && method === 'POST') {
      const created = { ...row, id: '44444444-4444-4444-4444-444444444444', key: 'crm', name: 'CRM' }
      rows = [...rows, created]
      return json(created, 201)
    }
    if (target.endsWith('/erp/test')) {
      return testStatus === 200 ? json({ result: 'ok', writesRefused: true }) : json({ error: testError }, testStatus)
    }
    if (target === '/api/admin/data-sources/erp' && method === 'PATCH') return json(row)
    return json({}, 404)
  })
  vi.stubGlobal('fetch', fetcher)
  renderScreen(true)

  // The list names only the reference; the secret itself is never part of the row.
  expect(await screen.findByText('erp')).toBeTruthy()
  expect(screen.getByText(row.secretReference)).toBeTruthy()

  fireEvent.click(screen.getByRole('button', { name: 'Test' }))
  expect(await screen.findByText('Test passed: the account cannot write.')).toBeTruthy()

  // A refused Test run maps the server error to its message.
  testStatus = 409
  testError = 'writable_account'
  fireEvent.click(screen.getByRole('button', { name: 'Test' }))
  expect((await screen.findByRole('alert')).textContent)
    .toBe('The account can write but the source is read-only.')

  // Create carries the Secret Reference and no secret value.
  fireEvent.change(screen.getByLabelText('Key'), { target: { value: 'crm' } })
  fireEvent.change(screen.getByLabelText('Name'), { target: { value: 'CRM' } })
  fireEvent.change(screen.getByLabelText('Secret reference'), { target: { value: 'bao://secret/data/applications/x/crm' } })
  fireEvent.change(screen.getByLabelText('Allowed hosts (comma separated)'), { target: { value: 'crm.internal:5432' } })
  fill({ Host: 'crm.internal', Port: '5432', Database: 'crm', Username: 'reader' })
  fireEvent.click(screen.getByRole('button', { name: 'Add Data Source' }))
  await waitFor(() => expect(calls.some(call => call.method === 'POST'
    && call.url === '/api/admin/data-sources'
    && call.body?.secretReference === 'bao://secret/data/applications/x/crm'
    && !('secret' in (call.body ?? {})))).toBe(true))

  // Rotation reads the secret from the form and the value never reaches state or markup.
  fireEvent.change(screen.getAllByLabelText('New secret')[0], { target: { value: 'rotated-value' } })
  fireEvent.click(screen.getAllByRole('button', { name: 'Rotate secret' })[0])
  await waitFor(() => expect(calls.some(call => call.method === 'PATCH'
    && call.url === '/api/admin/data-sources/erp'
    && call.body?.secret === 'rotated-value')).toBe(true))
  expect(await screen.findByText('Secret rotated.')).toBeTruthy()
  expect(document.body.innerHTML).not.toContain('rotated-value')
})

const kinds: [string, Record<string, string>, Record<string, unknown>, string[]][] = [
  ['postgres', { Host: 'db.internal', Port: '5432', Database: 'erp', Username: 'reader' },
    { host: 'db.internal', port: 5432, database: 'erp', username: 'reader' }, ['Server', 'Base path', 'From address']],
  ['oracle', { Host: 'db.internal', Port: '1521', 'Service name': 'ERP', Username: 'reader' },
    { host: 'db.internal', port: 1521, database: 'ERP', username: 'reader' }, ['Server', 'Database']],
  ['sqlserver', { Server: 'db.internal', Port: '1433', Database: 'erp', Username: 'reader' },
    { server: 'db.internal', port: 1433, database: 'erp', username: 'reader' }, ['Host']],
  // An empty scheme is a value of its own: the secret then travels alone in its header.
  ['rest', { Host: 'api.internal', Scheme: 'http', Port: '8080', 'Base path': '/v1',
    'Authentication header': 'X-Api-Key', 'Authentication scheme': '' },
    { host: 'api.internal', scheme: 'http', port: 8080, basePath: '/v1', authHeader: 'X-Api-Key', authScheme: '' },
    ['Database', 'Username']],
  ['smtp', { Host: 'mail.internal', Port: '25', 'From address': 'noreply@egx.test', Username: 'relay',
    'Allowed recipient domains (comma separated)': 'egx.test, partner.test' },
    { host: 'mail.internal', port: 25, from: 'noreply@egx.test', username: 'relay',
      allowedRecipientDomains: ['egx.test', 'partner.test'] }, ['Database', 'Scheme']],
]

test.each(kinds)('a %s source posts exactly the settings of its kind', async (kind, values, settings, absent) => {
  const writes = stubApi()
  renderScreen(true)
  await screen.findByText('No Data Sources yet.')
  fill({ Key: 'new', Name: 'New', Kind: kind })
  for (const label of absent) expect(screen.queryByLabelText(label)).toBeNull()
  fill({ ...values, 'Secret (password or token)': 'hunter2', 'Allowed hosts (comma separated)': '10.0.0.0/24' })
  fireEvent.click(screen.getByRole('button', { name: 'Add Data Source' }))

  await waitFor(() => expect(writes).toHaveLength(1))
  expect(writes[0]).toEqual({ method: 'POST', url: '/api/admin/data-sources', body: {
    applicationId, key: 'new', name: 'New', kind, mode: 'read_only', isProduction: false,
    secretReference: null, secret: 'hunter2', allowedHosts: ['10.0.0.0/24'], settings,
  } })
  await waitFor(() => expect((screen.getByLabelText('Key') as HTMLInputElement).value).toBe(''))
  expect((screen.getByLabelText('Host') as HTMLInputElement).value).toBe('')
  expect((screen.getByLabelText('Secret (password or token)') as HTMLInputElement).value).toBe('')
})

test('the creation secret is needed, is never in the markup and is cleared after a refusal', async () => {
  const writes = stubApi([], 400, { error: 'invalid_data_source' })
  renderScreen(true)
  await screen.findByText('No Data Sources yet.')
  fill({ Key: 'new', Name: 'New', Host: 'db.internal', Port: '5432', Database: 'erp', Username: 'reader' })
  fireEvent.click(screen.getByRole('button', { name: 'Add Data Source' }))
  expect((await screen.findByRole('alert')).textContent).toBe('Enter a secret or a secret reference.')
  expect(writes).toHaveLength(0)

  const secret = screen.getByLabelText('Secret (password or token)') as HTMLInputElement
  expect(secret.type).toBe('password')
  fireEvent.change(secret, { target: { value: 'hunter2' } })
  expect(document.body.innerHTML).not.toContain('hunter2')
  fireEvent.click(screen.getByRole('button', { name: 'Add Data Source' }))
  await waitFor(() => expect(screen.getByRole('alert').textContent).toBe('Check the Data Source fields.'))
  expect(writes[0].body.secret).toBe('hunter2')
  expect(secret.value).toBe('')
  // The other fields stay, so the Admin corrects them instead of typing them again.
  expect((screen.getByLabelText('Host') as HTMLInputElement).value).toBe('db.internal')
  expect(document.body.innerHTML).not.toContain('hunter2')
})

test.each([
  ['en' as const, ['Name / Key', 'Kind', 'Mode', 'Production', 'Secret reference', 'Actions']],
  ['ar' as const, ['الاسم / المفتاح', 'النوع', 'الوضع', 'إنتاج', 'مرجع السر', 'الإجراءات']],
])('the table names every column, keeps the full reference and spans the Edit row in %s', async (locale, headers) => {
  stubApi([row])
  const { container } = render(
    <LocaleProvider initialLocale={locale}><DataSourcesScreen applicationId={applicationId} canManage /></LocaleProvider>)
  expect(await screen.findByText(row.secretReference)).toBeTruthy()
  expect(screen.getAllByRole('columnheader').map(header => header.textContent)).toEqual(headers)
  fireEvent.click(container.querySelector('button[aria-expanded]')!)
  expect(container.querySelector('td[colspan]')!.getAttribute('colspan')).toBe(String(headers.length))
})

test('Edit changes the settings and allowed hosts of a row', async () => {
  const writes = stubApi([row], 200, row)
  renderScreen(true)
  const edit = await screen.findByRole('button', { name: 'Edit erp' })
  expect(edit.getAttribute('aria-expanded')).toBe('false')
  fireEvent.click(edit)
  expect(edit.getAttribute('aria-expanded')).toBe('true')

  const form = within(screen.getByRole('form', { name: 'Edit erp' }))
  const host = form.getByLabelText('Host') as HTMLInputElement
  expect(host.value).toBe('db.internal')
  expect((form.getByLabelText('Port') as HTMLInputElement).value).toBe('5432')
  const hosts = form.getByLabelText('Allowed hosts (comma separated)') as HTMLInputElement
  expect(hosts.value).toBe('db.internal:5432')
  // The hint about private addresses is announced with the field.
  expect(document.getElementById(hosts.getAttribute('aria-describedby')!)!.textContent).toContain('10.0.0.0/24')
  fireEvent.change(host, { target: { value: '10.0.0.5' } })
  fireEvent.change(hosts, { target: { value: '10.0.0.0/24' } })
  fireEvent.click(form.getByRole('button', { name: 'Save' }))

  expect(await screen.findByText('Data Source saved.')).toBeTruthy()
  expect(writes).toEqual([{ method: 'PATCH', url: '/api/admin/data-sources/erp', body: {
    applicationId, allowedHosts: ['10.0.0.0/24'],
    settings: { host: '10.0.0.5', port: 5432, database: 'erp', username: 'reader' },
  } }])
  expect(screen.queryByRole('form', { name: 'Edit erp' })).toBeNull()
  expect(document.activeElement).toBe(edit)
})

test('Edit keeps the form open when the server refuses it, and leaves an unknown kind\'s settings alone', async () => {
  const writes = stubApi([{ ...row, kind: 'legacy', settings: '{"any":1}' }], 400, { error: 'invalid_data_source' })
  renderScreen(true)
  fireEvent.click(await screen.findByRole('button', { name: 'Edit erp' }))
  const form = within(screen.getByRole('form', { name: 'Edit erp' }))
  expect(form.queryByLabelText('Host')).toBeNull()
  fireEvent.click(form.getByRole('button', { name: 'Save' }))
  expect((await screen.findByRole('alert')).textContent).toBe('Check the Data Source fields.')
  expect(writes[0].body).toEqual({ applicationId, allowedHosts: ['db.internal:5432'] })
  expect(screen.getByRole('form', { name: 'Edit erp' })).toBeTruthy()
})

test.each([
  ['test_not_supported', 'Test is available for PostgreSQL sources only.'],
  ['invalid_settings', 'The connection settings are missing or not valid. Press Edit to correct them.'],
])('Test explains %s', async (code, text) => {
  stubApi([row], 409, { error: code })
  renderScreen(true)
  fireEvent.click(await screen.findByRole('button', { name: 'Test' }))
  expect((await screen.findByRole('alert')).textContent).toBe(text)
})

const pluginKinds = [{ key: 'sample-http', displayName: 'Sample HTTP' }]

test('an enabled connector plugin is offered, shows no settings fields and posts empty settings', async () => {
  const writes = stubApi([], 201, {}, pluginKinds)
  renderScreen(true)
  const option = await screen.findByRole('option', { name: 'Sample HTTP' }) as HTMLOptionElement
  expect(option.value).toBe('sample-http')
  // The built-in kinds stay.
  expect(screen.getAllByRole('option').map(item => (item as HTMLOptionElement).value))
    .toEqual(expect.arrayContaining(['postgres', 'oracle', 'sqlserver', 'rest', 'smtp']))

  fill({ Key: 'crm', Name: 'CRM', Kind: 'sample-http' })
  for (const label of ['Host', 'Server', 'Port', 'Database', 'Username', 'Scheme', 'Base path', 'From address'])
    expect(screen.queryByLabelText(label)).toBeNull()
  fill({ 'Secret (password or token)': 'hunter2' })
  fireEvent.click(screen.getByRole('button', { name: 'Add Data Source' }))

  await waitFor(() => expect(writes).toHaveLength(1))
  expect(writes[0].body).toEqual({
    applicationId, key: 'crm', name: 'CRM', kind: 'sample-http', mode: 'read_only', isProduction: false,
    secretReference: null, secret: 'hunter2', allowedHosts: [], settings: {},
  })
})

test.each([
  ['en' as const, 'This connector is not enabled for this Application. Enable its plugin, then try again.'],
  ['ar' as const, 'هذا الموصل غير مفعّل لهذا التطبيق. فعّل الإضافة الخاصة به ثم أعد المحاولة.'],
])('a connector disabled in the meantime is explained in %s', async (locale, text) => {
  stubApi([], 400, { error: 'connector_kind_disabled' }, pluginKinds)
  const { container } = render(
    <LocaleProvider initialLocale={locale}><DataSourcesScreen applicationId={applicationId} canManage /></LocaleProvider>)
  const option = await screen.findByRole('option', { name: 'Sample HTTP' })
  fireEvent.change(option.closest('select')!, { target: { value: 'sample-http' } })
  fireEvent.change(container.querySelector('input[name="secret"]')!, { target: { value: 'hunter2' } })
  fireEvent.submit(container.querySelector('form')!)
  await waitFor(() => expect(screen.getByRole('alert').textContent).toBe(text))
})
