import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react'
import { afterEach, expect, test, vi } from 'vitest'
import StudioShell, { definitionHref } from './StudioShell'

afterEach(() => {
  cleanup()
  vi.unstubAllGlobals()
  history.replaceState(null, '', '/')
})

const json = (body: unknown, status = 200) => new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } })

test('Shell_root_without_trailing_slash_shows_picker', async () => {
  history.replaceState(null, '', '/studio')
  const send = vi.fn((input: RequestInfo | URL) => {
    const url = String(input)
    if (url === '/api/design/applications') return Promise.resolve(json({ applications: [
      { id: '1', slug: 'claims', name: 'Claims', roles: ['creator'] } ] }))
    if (url === '/bff/user') return Promise.resolve(json({}, 401)) // signed out: no Elsa host
    return Promise.reject(new Error(`unexpected ${url}`))
  })
  vi.stubGlobal('fetch', send)
  render(<StudioShell />)
  expect(await screen.findByRole('link', { name: 'Claims' })).toBeTruthy()
  expect(send).toHaveBeenCalledTimes(2)
})

test('Shell_reaches_every_editor', async () => {
  vi.stubGlobal('fetch', vi.fn((input: RequestInfo | URL) => {
    const url = String(input)
    if (url === '/api/design/applications') return Promise.resolve(json({ applications: [
      { id: '3f2b8c1e-5d4a-4c7e-9b1f-2a6d8e0c4b71', slug: 'claims', name: 'Claims', roles: ['creator'] },
      { id: '8c4d2e6a-1b3f-4a5c-9d7e-0f2b6c8a4e13', slug: 'licensing', name: 'Licensing', roles: ['reviewer'] } ] }))
    if (url === '/api/design/applications/claims/definitions') return Promise.resolve(json({ definitions: [
      { kind: 'Form', key: 'main', draftRevision: 1, activeVersion: 1, differsFromActive: false } ] }))
    if (url === '/api/design/applications/claims/definitions/Form/main') return Promise.resolve(
      json({ content: '{"display":"form","components":[]}', revision: 1, canEdit: true }))
    return Promise.reject(new Error(`unexpected ${url}`))
  }))
  render(<StudioShell />)
  fireEvent.click(await screen.findByRole('link', { name: 'Claims' }))
  fireEvent.click(await screen.findByRole('link', { name: 'Form · main' }))
  expect(await screen.findByRole('heading', { name: 'Form · main' })).toBeTruthy()
})

function stubJsonEditor(put: (body: Record<string, unknown>) => Response) {
  const requests: { url: string; body?: Record<string, unknown> }[] = []
  vi.stubGlobal('fetch', vi.fn(async (input: RequestInfo | URL, options?: RequestInit) => {
    const url = String(input)
    if (url === '/bff/csrf') return json({ token: 't' })
    if (url === '/api/design/applications') return json({ applications: [
      { id: '3f2b8c1e-5d4a-4c7e-9b1f-2a6d8e0c4b71', slug: 'claims', name: 'Claims', roles: ['creator'] } ] })
    if (url === '/api/design/applications/claims/definitions') return json({ definitions: [
      { kind: 'Rule', key: 'intake', draftRevision: 2, activeVersion: 1, differsFromActive: true } ] })
    if (url === '/api/design/applications/claims/definitions/Rule/intake' && options?.method === 'PUT') {
      const body = JSON.parse(String(options.body)) as Record<string, unknown>
      requests.push({ url, body })
      return put(body)
    }
    if (url === '/api/design/applications/claims/definitions/Rule/intake/active')
      return json({ content: '{"when":true}', version: 1 })
    if (url === '/api/design/applications/claims/definitions/Rule/intake')
      return json({ content: '{"when":true}', revision: 2, canEdit: true })
    return Promise.reject(new Error(`unexpected ${url}`))
  }))
  return requests
}

test('Json_editor_shows_server_errors', async () => {
  const requests = stubJsonEditor(() => json({ error: 'invalid_definition', errors: [
    'components[0].type is not in the allowlist', 'name is required' ] }, 400))
  render(<StudioShell />)
  fireEvent.click(await screen.findByRole('link', { name: 'Claims' }))
  fireEvent.click(await screen.findByRole('link', { name: 'Rule · intake' }))

  const editor = await screen.findByLabelText('Rule intake JSON') as HTMLTextAreaElement
  expect(editor.value).toBe('{"when":true}')
  fireEvent.change(editor, { target: { value: '{"when":false}' } })
  fireEvent.click(screen.getByRole('button', { name: 'Save Draft' }))

  await waitFor(() => expect(screen.getByRole('alert').textContent).toContain('components[0].type is not in the allowlist'))
  expect(screen.getByRole('alert').textContent).toContain('name is required')
  expect(requests).toEqual([{ url: '/api/design/applications/claims/definitions/Rule/intake', body: { content: '{"when":false}', expectedRevision: 2 } }])
  expect((screen.getByLabelText('Rule intake JSON') as HTMLTextAreaElement).value).toBe('{"when":false}')
})

test('Stale_save_shows_409', async () => {
  const requests = stubJsonEditor(() => json({ error: 'stale_revision', currentRevision: 7 }, 409))
  render(<StudioShell />)
  fireEvent.click(await screen.findByRole('link', { name: 'Claims' }))
  fireEvent.click(await screen.findByRole('link', { name: 'Rule · intake' }))

  const editor = await screen.findByLabelText('Rule intake JSON') as HTMLTextAreaElement
  fireEvent.change(editor, { target: { value: '{"when":"mine"}' } })
  fireEvent.click(screen.getByRole('button', { name: 'Save Draft' }))

  await waitFor(() => expect(screen.getByRole('alert').textContent).toContain('someone else saved this — reload'))
  expect(screen.getByRole('alert').textContent).toContain('7')
  expect((screen.getByLabelText('Rule intake JSON') as HTMLTextAreaElement).value).toBe('{"when":"mine"}')
  expect(requests).toHaveLength(1)
})

test('Differs_status_shown', async () => {
  vi.stubGlobal('fetch', vi.fn((input: RequestInfo | URL) => {
    const url = String(input)
    if (url === '/api/design/applications') return Promise.resolve(json({ applications: [
      { id: '1', slug: 'claims', name: 'Claims', roles: ['creator'] } ] }))
    if (url === '/bff/user') return Promise.resolve(json({ platformDomain: 'egx.test', elsaStudioPort: 5237 }))
    if (url === '/api/design/applications/claims/definitions') return Promise.resolve(json({ definitions: [
      { kind: 'Form', key: 'main', draftRevision: 3, activeVersion: 2, differsFromActive: true },
      { kind: 'Workflow', key: 'approval', draftRevision: 1, activeVersion: 1, differsFromActive: false } ] }))
    return Promise.reject(new Error(`unexpected ${url}`))
  }))
  render(<StudioShell />)
  fireEvent.click(await screen.findByRole('link', { name: 'Claims' }))
  expect(await screen.findByText('Draft differs from active Version')).toBeTruthy()
  expect(screen.getByText('Draft matches active Version')).toBeTruthy()
  expect(screen.getByRole('link', { name: 'approval' }).getAttribute('href'))
    .toBe('https://claims.egx.test:5237/workflows/definitions/approval/edit')
})

test('Studio_links_workflows_to_the_application_elsa_host', () => {
  // #358: Elsa Studio runs on the Application's own host and port; the platform domain has no
  // Elsa tenant and no Keycloak redirect URI.
  expect(definitionHref('hr', 'Workflow', 'disclosure', { platformDomain: 'egx.test', port: 5237 }))
    .toBe('https://hr.egx.test:5237/workflows/definitions/disclosure/edit')
  // Without the BFF's Elsa host (deployments), the link keeps its same-origin form.
  expect(definitionHref('hr', 'Workflow', 'disclosure')).toBe('/workflows/definitions/disclosure/edit')
  expect(definitionHref('hr', 'Form', 'main', { platformDomain: 'egx.test', port: 5237 }))
    .toBe('/studio/hr/form/main')
})

test('Discard_restores', async () => {
  const active = '{"when":"active"}'
  let savedBody: Record<string, unknown> | undefined
  let listed = { kind: 'Rule', key: 'intake', draftRevision: 2, activeVersion: 1, differsFromActive: true }
  vi.stubGlobal('fetch', vi.fn(async (input: RequestInfo | URL, options?: RequestInit) => {
    const url = String(input)
    if (url === '/bff/csrf') return json({ token: 't' })
    if (url === '/api/design/applications') return json({ applications: [
      { id: '1', slug: 'claims', name: 'Claims', roles: ['creator'] } ] })
    if (url === '/api/design/applications/claims/definitions') return json({ definitions: [listed] })
    if (url === '/api/design/applications/claims/definitions/Rule/intake/active')
      return json({ content: active, version: 1 })
    if (url === '/api/design/applications/claims/definitions/Rule/intake' && options?.method === 'PUT') {
      savedBody = JSON.parse(String(options.body))
      listed = { ...listed, draftRevision: 3, differsFromActive: false }
      return json({ revision: 3 })
    }
    if (url === '/api/design/applications/claims/definitions/Rule/intake')
      return json({ content: '{"when":"edited"}', revision: 2, canEdit: true })
    return Promise.reject(new Error(`unexpected ${url}`))
  }))
  render(<StudioShell />)
  fireEvent.click(await screen.findByRole('link', { name: 'Claims' }))
  fireEvent.click(await screen.findByRole('link', { name: 'Rule · intake' }))

  const editor = await screen.findByLabelText('Rule intake JSON') as HTMLTextAreaElement
  const discard = await screen.findByRole('button', { name: 'Discard' }) as HTMLButtonElement
  expect(discard.disabled).toBe(false)
  fireEvent.click(discard)

  await waitFor(() => expect(editor.value).toBe(active))
  expect(savedBody).toEqual({ content: active, expectedRevision: 2 })
  fireEvent.click(screen.getByRole('link', { name: 'Claims' }))
  await waitFor(() => expect(screen.getByText('Draft matches active Version')).toBeTruthy())
})

test('Discard_disabled_without_active_version', async () => {
  vi.stubGlobal('fetch', vi.fn(async (input: RequestInfo | URL) => {
    const url = String(input)
    if (url === '/api/design/applications') return json({ applications: [
      { id: '1', slug: 'claims', name: 'Claims', roles: ['creator'] } ] })
    if (url === '/api/design/applications/claims/definitions') return json({ definitions: [
      { kind: 'Rule', key: 'intake', draftRevision: 1, activeVersion: null, differsFromActive: false } ] })
    if (url === '/api/design/applications/claims/definitions/Rule/intake/active')
      return json({ error: 'no_active_version' }, 404)
    if (url === '/api/design/applications/claims/definitions/Rule/intake')
      return json({ content: '{}', revision: 1, canEdit: true })
    return Promise.reject(new Error(`unexpected ${url}`))
  }))
  render(<StudioShell />)
  fireEvent.click(await screen.findByRole('link', { name: 'Claims' }))
  fireEvent.click(await screen.findByRole('link', { name: 'Rule · intake' }))
  await screen.findByLabelText('Rule intake JSON')
  await waitFor(() => expect((screen.getByRole('button', { name: 'Discard' }) as HTMLButtonElement).disabled).toBe(true))
})

test('Review_link_points_at_the_selected_application', async () => {
  history.replaceState(null, '', '/studio/claims')
  vi.stubGlobal('fetch', vi.fn((input: RequestInfo | URL) => {
    const url = String(input)
    if (url === '/api/design/applications') return Promise.resolve(json({ applications: [
      { id: '1', slug: 'claims', name: 'Claims', roles: ['creator'] } ] }))
    if (url === '/api/design/applications/claims/definitions')
      return Promise.resolve(json({ definitions: [] }))
    return Promise.reject(new Error(`unexpected ${url}`))
  }))
  render(<StudioShell />)
  const link = await screen.findByRole('link', { name: 'Review' })
  expect(link.getAttribute('href')).toBe('/review?application=claims')
})
