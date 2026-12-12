import { cleanup, fireEvent, render, screen } from '@testing-library/react'
import { afterEach, expect, test, vi } from 'vitest'
import StudioShell from './StudioShell'

afterEach(() => {
  cleanup()
  vi.unstubAllGlobals()
  history.replaceState(null, '', '/')
})

const json = (body: unknown) => new Response(JSON.stringify(body), { headers: { 'Content-Type': 'application/json' } })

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
